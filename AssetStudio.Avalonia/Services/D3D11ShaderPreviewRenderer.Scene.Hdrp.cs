using System;
using System.Collections.Generic;
using System.IO;
using BitOperations = System.Numerics.BitOperations;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private static readonly PreviewTextureFormat[] Decal3 = [PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.Rgba8Unorm];
        private static readonly PreviewTextureFormat[] Decal3HighPrecision = [Decal3[0], PreviewTextureFormat.Rgba16Float, Decal3[2]];
        private static readonly PreviewTextureFormat[] Decal4 = [.. Decal3, PreviewTextureFormat.Rg8Unorm];
        private static readonly PreviewTextureFormat[] Decal4HighPrecision = [.. Decal3HighPrecision, PreviewTextureFormat.Rg8Unorm];
        private static readonly PreviewTextureFormat[] HdrpDecalPrepassFormats = [PreviewTextureFormat.Rgba8Unorm];
        private static readonly PreviewTextureFormat[] UrpDBuffer1Formats = [PreviewTextureFormat.Rgba8Unorm];
        private static readonly PreviewTextureFormat[] UrpDBuffer2Formats = [PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.Rgba8Unorm];
        private static readonly PreviewTextureFormat[] UrpDBuffer3Formats = [PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.Rgba8Unorm];
        private static readonly PreviewTextureFormat[] UrpDepthNormalsFormats = [PreviewTextureFormat.Rgba16Float];
        private static readonly PreviewTextureFormat[] UrpDepthNormalsWithLayersFormats = [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.R8Unorm];
        private static readonly Vec4[] UrpDBufferClear = [new(0, 0, 0, 1), new(0.5f, 0.5f, 0.5f, 1), new(0, 0, 0, 1)];
        private static PreviewTextureFormat[] DecalFormats(Scene3DHdrpFrameSettings settings) => settings.DecalBufferCount switch
        {
            3 => settings.HighPrecisionDecalNormal ? Decal3HighPrecision : Decal3,
            4 => settings.HighPrecisionDecalNormal ? Decal4HighPrecision : Decal4,
            _ => throw new InvalidOperationException("The HDRP decal pass requires three or four render targets.")
        };
        private static readonly Vec4[] HdrpDecalClear = [new(0, 0, 0, 1), new(.5f, .5f, .5f, 1), new(0, 0, 0, 1), Vec4.One];
        private readonly record struct DecalScreenBounds(
            float MinX, float MaxX, float MinY, float MaxY, float FarthestZ,
            Vec3 RayMin, Vec3 RayMax);
        private readonly List<Scene3DShaderDraw> _hdrpDecals = [];
        private readonly List<DecalScreenBounds> _hdrpDecalBounds = [];
        private DecalScreenBounds _hdrpDecalUnion;
        private bool _hdrpDecalFullPrepass;
        private bool _hdrpPrepassReversedZ;
        private bool _hdrpPrepassPerspective;
        private readonly Comparison<Scene3DShaderDraw> _decalSortComparison;
        private readonly GpuTextureHandle[] _hdrpDBuffer = new GpuTextureHandle[4];
        private GpuTextureHandle[] _hdrpDecalExtra = [];
        private int _decalWidth, _decalHeight;
        private PreviewTextureFormat[] _decalFormats = [];
        private bool _decalBufferDirty;
        private bool _hasHdrpForwardDepthEqual;
        private bool _hasHdrpDeferredDepthEqual;
        private bool _hasHdrpDeferredRequiresPrepass;
        private bool _hdrpSinglePassGBufferActive;
        internal bool LastFrameSkippedHdrpDepthPrepass { get; private set; }
        private Scene3DHdrpFrameSettings? _hdrpDecalSettings;
        private GpuTextureHandle _hdrpLightLayerTarget;
        private readonly GpuTextureHandle[] _hdrpGBufferExtra = new GpuTextureHandle[3];

        private void AllocateLightLayerTarget(int width, int height)
        {
            _hdrpLightLayerTarget = _device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget));
            _hdrpGBufferExtra[0] = _gbuffer2;
            _hdrpGBufferExtra[1] = _gbuffer3;
            _hdrpGBufferExtra[2] = _hdrpLightLayerTarget;
        }

        private void RenderHdrpPrepass(List<Scene3DShaderDraw> forward, SceneFrameContext frame, BitsetReadOnlySet rendered, CancellationToken token)
        {
            _hdrpSinglePassGBufferActive = false;
            LastFrameSkippedHdrpDepthPrepass = false;

            var effectiveHdrp = _hdrpDecalSettings ?? frame.SceneLighting?.Environment?.HdrpSettings;
            if (effectiveHdrp is { Decals: true, DecalBufferCount: 3 or 4 } hdrp)
            {
                EnsureHdrpDBuffer(frame.Width, frame.Height, DecalFormats(hdrp));
                if (_decalBufferDirty)
                {
                    _device.ClearBindings();
                    for (int i = 0; i < _decalFormats.Length; i++) _device.ClearColor(_hdrpDBuffer[i], HdrpDecalClear[i]);
                    _decalBufferDirty = false;
                }
            }

            CollectVisibleHdrpDecalProjectors(frame, effectiveHdrp);
            if (_visibleHdrpProjectorsScratch.Count > 0)
            {
                bool useDecalLayers = effectiveHdrp is { DecalLayers: true };
                frame.HdrpDecalPrepassActive = useDecalLayers;
                if (useDecalLayers)
                {
                    EnsureHdrpDecalPrepassTexture(frame.Width, frame.Height);
                    _device.ClearBindings();
                    _device.ClearColor(_hdrpDecalPrepassTexture, Vec4.Zero);
                }

                // Exact 6-plane camera frustum + convex eye-to-decal-volume ray-AABB cull for prepass geometry.
                Span<Vec4> frustumPlanes = stackalloc Vec4[6];
                SceneVisibility.ExtractFrustumPlanes6(in frame.ViewProj, IsReversedZProjection(in frame.RenderProjection), frustumPlanes);
                bool useRayBoxCull = !PipelineUniformContext.IsOrthographic(frame.RenderProjection);
                var unionRayMin = frame.Eye;
                var unionRayMax = frame.Eye;
                if (useRayBoxCull)
                {
                    for (int p = 0; p < _visibleHdrpProjectorsScratch.Count; p++)
                    {
                        var proj = _visibleHdrpProjectorsScratch[p].Projector;
                        unionRayMin = Vec3.Min(unionRayMin, proj.WorldBoundsMinLH);
                        unionRayMax = Vec3.Max(unionRayMax, proj.WorldBoundsMaxLH);
                    }
                    if (_hdrpDecals.Count > 0)
                    {
                        PrepareHdrpDecalCuller(frame);
                        if (_hdrpDecalFullPrepass)
                        {
                            useRayBoxCull = false;
                        }
                        else if (_hdrpDecalBounds.Count > 0)
                        {
                            unionRayMin = Vec3.Min(unionRayMin, _hdrpDecalUnion.RayMin);
                            unionRayMax = Vec3.Max(unionRayMax, _hdrpDecalUnion.RayMax);
                        }
                    }
                    var margin = Vec3.Max(Vec3.One, Vec3.Max(Vec3.Abs(unionRayMin), Vec3.Abs(unionRayMax))) * 1e-4f;
                    unionRayMin -= margin;
                    unionRayMax += margin;
                }

                DrawHdrpDecalBufferPrepass(forward, frame, token, useDecalLayers, frustumPlanes, useRayBoxCull, unionRayMin, unionRayMax);
                DrawHdrpDecalBufferPrepass(_hdrpDeferredScratch, frame, token, useDecalLayers, frustumPlanes, useRayBoxCull, unionRayMin, unionRayMax);

                _device.ClearBindings();
                CopyCameraDepth(CameraDepthViews.Texture2DArray);
                _device.ClearBindings();

                if (_decalFormats.Length == 0)
                {
                    EnsureHdrpDBuffer(frame.Width, frame.Height, Decal4);
                    for (int i = 0; i < _decalFormats.Length; i++) _device.ClearColor(_hdrpDBuffer[i], HdrpDecalClear[i]);
                }

                _decalBufferDirty = true;
                DrawVisibleHdrpDecalProjectors(frame, token);
                if (_hdrpDecals.Count > 0)
                {
                    if (_hdrpDecals.Count > 1) _hdrpDecals.Sort(_decalSortComparison);
                    DrawGeometryList(_hdrpDecals, frame, rendered, token, _hdrpDBuffer[0], _hdrpDBuffer[1], _hdrpDecalExtra);
                }
                _device.ClearBindings();
                return;
            }

            frame.HdrpDecalPrepassActive = false;
            bool ssaoActive = IsHdrpSsaoActive(frame);
            bool hasMeshDecals = _hdrpDecals.Count > 0;
            bool allowSinglePass = !hasMeshDecals && !ssaoActive && !_hasHdrpForwardDepthEqual && !ForceHdrpDepthPrepass;
            if (allowSinglePass && _hasHdrpDeferredDepthEqual)
            {
                _hdrpSinglePassGBufferActive = true;
                if (!_hasHdrpDeferredRequiresPrepass)
                {
                    LastFrameSkippedHdrpDepthPrepass = true;
                    return;
                }
            }

            bool anyDepthEqual = _hasHdrpForwardDepthEqual
                || _hasHdrpDeferredRequiresPrepass
                || (_hasHdrpDeferredDepthEqual && !_hdrpSinglePassGBufferActive);
            if (!hasMeshDecals && !anyDepthEqual) return;
            PrepareHdrpDecalCuller(frame);
            if (anyDepthEqual || _hdrpDecalFullPrepass || _hdrpDecalBounds.Count > 0)
            {
                bool gpuCullActive = IsGpuOcclusionCullingActive(frame.Options);
                if (_hasHdrpForwardDepthEqual || _hdrpDecalFullPrepass || _hdrpDecalBounds.Count > 0)
                {
                    if (gpuCullActive)
                    {
                        DrawOpaqueListGpuCulled(default, forward, frame, rendered, token, depthOnly: true);
                    }
                    else
                    {
                        DrawGeometryList(forward, frame, rendered, token, default, depthOnly: true);
                    }
                }
                if (gpuCullActive)
                {
                    DrawOpaqueListGpuCulled(default, _hdrpDeferredScratch, frame, rendered, token, depthOnly: true);
                }
                else
                {
                    DrawGeometryList(_hdrpDeferredScratch, frame, rendered, token, default, depthOnly: true);
                }
            }
            if (!hasMeshDecals) return;
            if (_hdrpDecals.Count > 1) _hdrpDecals.Sort(_decalSortComparison);
            _device.ClearBindings();
            _decalBufferDirty = true;
            DrawGeometryList(_hdrpDecals, frame, rendered, token, _hdrpDBuffer[0], _hdrpDBuffer[1], _hdrpDecalExtra);
            _device.ClearBindings();
        }

        private void PrepareHdrpDecalCuller(SceneFrameContext frame)
        {
            _hdrpDecalBounds.Clear();
            _hdrpDecalFullPrepass = false;
            bool reversedZ = IsReversedZProjection(in frame.RenderProjection);
            bool perspective = !PipelineUniformContext.IsOrthographic(frame.RenderProjection);
            _hdrpPrepassReversedZ = reversedZ;
            _hdrpPrepassPerspective = perspective;

            if (_hdrpDecals.Count == 0) return;

            float xyPad = MathF.Max(2f / Math.Max(1, Math.Min(frame.Width, frame.Height)), 1e-4f);
            const float zPad = 1e-5f;

            float unionMinX = float.PositiveInfinity, unionMaxX = float.NegativeInfinity;
            float unionMinY = float.PositiveInfinity, unionMaxY = float.NegativeInfinity;
            float unionFarthestZ = reversedZ ? float.PositiveInfinity : float.NegativeInfinity;
            var unionRayMin = new Vec3(float.PositiveInfinity);
            var unionRayMax = new Vec3(float.NegativeInfinity);

            for (int i = 0; i < _hdrpDecals.Count; i++)
            {
                var draw = _hdrpDecals[i];
                var mat = GetMaterialByKey(draw.MaterialKey);
                var scene = mat.Scene;
                var passState = mat.Passes[0].Operation.Pass.State;
                // Only the stock, unbiased DBufferMesh pass guarantees original vertex bounds and standard depth occlusion.
                if (scene.ShaderName != "HDRP/Decal" ||
                    scene.Values.GetValueOrDefault("_DecalMeshDepthBias").X != 0f ||
                    scene.Values.GetValueOrDefault("_DecalMeshViewBias").X != 0f ||
                    passState.ZTest is not (ShaderPreviewDepth.LEqual or ShaderPreviewDepth.Less) ||
                    !passState.ZClip ||
                    passState.OffsetFactor != 0f ||
                    passState.OffsetUnits != 0)
                {
                    _hdrpDecalFullPrepass = true;
                    return;
                }

                ref readonly var mesh = ref GetMeshByKey(draw.MeshKey);
                var mvp = draw.WorldUnity * frame.ViewProj;
                if (!SceneVisibility.TryProjectBoxToNdc(mesh.LocalMin, mesh.LocalMax, in mvp, reversedZ, zClip: true,
                    out float minX, out float maxX, out float minY, out float maxY, out float minZ, out float maxZ))
                {
                    continue;
                }

                minX = MathF.Max(-1f, minX - xyPad);
                maxX = MathF.Min(1f, maxX + xyPad);
                minY = MathF.Max(-1f, minY - xyPad);
                maxY = MathF.Min(1f, maxY + xyPad);
                float farthestZ = reversedZ
                    ? MathF.Max(0f, minZ - zPad)
                    : MathF.Min(1f, maxZ + zPad);

                Vec3 rayMin, rayMax;
                if (perspective)
                {
                    // Every perspective ray reaching this decal stays inside the AABB spanning the eye and the decal.
                    ComputeDrawWorldAabb(in draw, out var dLow, out var dHigh);
                    rayMin = Vec3.Min(frame.Eye, dLow);
                    rayMax = Vec3.Max(frame.Eye, dHigh);
                    var margin = Vec3.Max(Vec3.One, Vec3.Max(Vec3.Abs(rayMin), Vec3.Abs(rayMax))) * 1e-5f;
                    rayMin -= margin;
                    rayMax += margin;
                }
                else
                {
                    rayMin = new(float.NegativeInfinity);
                    rayMax = new(float.PositiveInfinity);
                }

                _hdrpDecalBounds.Add(new(minX, maxX, minY, maxY, farthestZ, rayMin, rayMax));
                if (minX < unionMinX) unionMinX = minX;
                if (maxX > unionMaxX) unionMaxX = maxX;
                if (minY < unionMinY) unionMinY = minY;
                if (maxY > unionMaxY) unionMaxY = maxY;
                unionFarthestZ = reversedZ
                    ? MathF.Min(unionFarthestZ, farthestZ)
                    : MathF.Max(unionFarthestZ, farthestZ);
                unionRayMin = Vec3.Min(unionRayMin, rayMin);
                unionRayMax = Vec3.Max(unionRayMax, rayMax);
            }

            if (_hdrpDecalBounds.Count > 0)
            {
                _hdrpDecalUnion = new(unionMinX, unionMaxX, unionMinY, unionMaxY, unionFarthestZ, unionRayMin, unionRayMax);
            }
        }

        private bool ShouldDrawHdrpDepthPrepassItem(in Scene3DShaderDraw item, SceneMaterial material, SceneFrameContext frame)
        {
            var depthPass = material.HdrpDepthPass;
            if (depthPass == null) return false;
            if (_hdrpSinglePassGBufferActive && material.CanUseSinglePassHdrpGBuffer) return false;
            if (material.RequiresHdrpDepthPrepass || _hdrpDecalFullPrepass) return true;
            if (_hdrpDecalBounds.Count == 0) return false;

            ComputeDrawWorldAabb(in item, out var low, out var high);
            bool perspective = _hdrpPrepassPerspective;
            if (perspective &&
                (low.X > _hdrpDecalUnion.RayMax.X || high.X < _hdrpDecalUnion.RayMin.X ||
                 low.Y > _hdrpDecalUnion.RayMax.Y || high.Y < _hdrpDecalUnion.RayMin.Y ||
                 low.Z > _hdrpDecalUnion.RayMax.Z || high.Z < _hdrpDecalUnion.RayMin.Z))
            {
                return false;
            }

            bool reversedZ = _hdrpPrepassReversedZ;
            bool zClip = depthPass.Operation.Pass.State.ZClip;
            if (!SceneVisibility.TryProjectBoxToNdc(low, high, in frame.ViewProj, reversedZ, zClip,
                out float minX, out float maxX, out float minY, out float maxY, out float minZ, out float maxZ))
            {
                return false;
            }

            float closestZ = reversedZ ? maxZ : minZ;
            if (maxX < _hdrpDecalUnion.MinX || minX > _hdrpDecalUnion.MaxX ||
                maxY < _hdrpDecalUnion.MinY || minY > _hdrpDecalUnion.MaxY ||
                (reversedZ ? closestZ < _hdrpDecalUnion.FarthestZ : closestZ > _hdrpDecalUnion.FarthestZ))
            {
                return false;
            }

            if (_hdrpDecalBounds.Count == 1) return true;

            for (int i = 0; i < _hdrpDecalBounds.Count; i++)
            {
                var d = _hdrpDecalBounds[i];
                if (maxX >= d.MinX && minX <= d.MaxX &&
                    maxY >= d.MinY && minY <= d.MaxY &&
                    (reversedZ ? closestZ >= d.FarthestZ : closestZ <= d.FarthestZ) &&
                    (!perspective || (low.X <= d.RayMax.X && high.X >= d.RayMin.X &&
                                      low.Y <= d.RayMax.Y && high.Y >= d.RayMin.Y &&
                                      low.Z <= d.RayMax.Z && high.Z >= d.RayMin.Z)))
                {
                    return true;
                }
            }
            return false;
        }

        private int CompareDecals(Scene3DShaderDraw a, Scene3DShaderDraw b)
        {
            float orderA = GetMaterialByKey(a.MaterialKey).Scene.Values.GetValueOrDefault("_DrawOrder").X;
            float orderB = GetMaterialByKey(b.MaterialKey).Scene.Values.GetValueOrDefault("_DrawOrder").X;
            int order = orderA.CompareTo(orderB);
            return order != 0 ? order : a.ItemIndex.CompareTo(b.ItemIndex);
        }

        private static float Bits(uint value) => BitConverter.UInt32BitsToSingle(value);

        private static uint HdrpLobes(Scene3DHdrpLight? light) =>
            (light is { AffectDiffuse: false } ? 0u : 1u) | (light is { AffectSpecular: false } ? 0u : 2u);

        private static Scene3DShaderDraw PlaceHeightFog(in Scene3DShaderDraw draw, System.Numerics.Matrix4x4 basis, Vec3 eye, float far)
        {
            var world = System.Numerics.Matrix4x4.CreateScale(far - 1) * basis;
            world.Translation = eye;
            return draw with { WorldUnity = world, WorldCenterUnity = eye, ViewDepth = 0 };
        }

        private void EnsureHdrpDBuffer(int width, int height, PreviewTextureFormat[] formats)
        {
            if (_decalWidth == width && _decalHeight == height && _decalFormats == formats) return;
            ReleaseHdrpDBuffer();
            for (int i = 0; i < formats.Length; i++)
                _hdrpDBuffer[i] = _device.CreateTexture(new(width, height, formats[i],
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray, Srgb: i == 0));
            _hdrpDecalExtra = _hdrpDBuffer[2..formats.Length];
            _decalWidth = width;
            _decalHeight = height;
            _decalFormats = formats;
            _decalBufferDirty = true;
        }

        private void ReleaseHdrpDBuffer()
        {
            foreach (var texture in _hdrpDBuffer) ReleaseTexture(texture);
            Array.Clear(_hdrpDBuffer);
            _hdrpDecalExtra = [];
            _decalWidth = 0;
            _decalHeight = 0;
            _decalFormats = [];
        }

        private readonly Dictionary<(LegacyShaderPreviewPass Pass, bool FrontCcw, PreviewVertexLayoutKind Layout), (GpuGraphicsPipelineHandle Pipeline, bool KeepFragment)> _hdrpDepthPipelines = new();

        private (GpuGraphicsPipelineHandle Pipeline, bool KeepFragment) GetHdrpDepthPipeline(
            CompiledPass compiled,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var pass = compiled.Operation.Pass;
            var key = (pass, frontCounterClockwise, vertexLayout);
            if (_hdrpDepthPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            bool keepFragment = pass.State.AlphaToMask || ShaderPreviewRenderer.NeedsFragmentInDepthPass(pass.Fragment.Bytecode);
            var pipeline = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State,
                compiled.Gpu.VertexAttributes, depthOnly: true, frontCounterClockwise: frontCounterClockwise,
                keepFragmentForDepthOnly: keepFragment, geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain,
                vertexLayout: vertexLayout);
            var entry = (pipeline, keepFragment);
            _hdrpDepthPipelines.Add(key, entry);
            return entry;
        }
    }
}
