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

internal sealed partial class ShaderPreviewRenderer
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
        internal bool LastFrameHdrpNormalBufferBuilt { get; private set; }
        internal bool LastFrameHdrpDepthPyramidBuilt { get; private set; }
        internal bool LastFrameHdrpColorPyramidBuilt { get; private set; }
        internal int LastFrameHdrpDepthPrepassCount { get; private set; }
        internal bool LastFrameHdrpSsrSharedColorPyramid { get; private set; }
        internal int LastFrameHdrpSsrSharedDepthLevels { get; private set; }
        internal int LastFrameHdrpAuxiliaryPassCount { get; private set; }
        internal double LastFrameHdrpAuxiliaryCpuMilliseconds { get; private set; }
        private Scene3DHdrpFrameSettings? _hdrpDecalSettings;
        private GpuTextureHandle _hdrpLightLayerTarget;
        private readonly GpuTextureHandle[] _hdrpGBufferExtra = new GpuTextureHandle[3];
        private long _targetColorMutationVersion;
        private long _hdrpColorPyramidBuiltFrameId = -1;
        private long _hdrpColorPyramidBuiltTargetVersion = -1;
        private GpuTextureHandle _hdrpColorPyramidSource;
        private bool _hdrpColorPyramidBuiltBySsr;

        private void MarkTargetColorMutated() => _targetColorMutationVersion++;

        private void SortHdrpDecalsPreservingSourceIndices()
        {
            if (_hdrpDecals.Count <= 1)
            {
                return;
            }
            if (_hdrpDecalsSrcIdxScratch.Count == _hdrpDecals.Count)
            {
                SortHdrpDecalsWithSourceIndices();
            }
            else
            {
                _hdrpDecals.Sort(_decalSortComparison);
            }
        }

        private void AllocateLightLayerTarget(int width, int height)
        {
            _hdrpLightLayerTarget = _device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.ShaderResource | PreviewTextureUsage.RenderTarget));
            _hdrpGBufferExtra[0] = _gbuffer2;
            _hdrpGBufferExtra[1] = _gbuffer3;
            _hdrpGBufferExtra[2] = _hdrpLightLayerTarget;
        }

        private void RenderHdrpPrepass(
            List<Scene3DShaderDraw> forward,
            SceneFrameContext frame,
            BitsetReadOnlySet rendered,
            CancellationToken token) =>
            RenderHdrpPrepass(forward, frame, rendered, token, requireFullOpaqueDepth: false, out _, out _);

        private void RenderHdrpPrepass(
            List<Scene3DShaderDraw> forward,
            SceneFrameContext frame,
            BitsetReadOnlySet rendered,
            CancellationToken token,
            bool requireFullOpaqueDepth,
            out bool renderedForwardFullDepth,
            out bool renderedDeferredFullDepth)
        {
            _hdrpSinglePassGBufferActive = false;
            LastFrameSkippedHdrpDepthPrepass = false;
            renderedForwardFullDepth = false;
            renderedDeferredFullDepth = false;

            var effectiveHdrp = frame.ResolvedHdrpFrameSettings ?? _hdrpDecalSettings ?? frame.SceneLighting?.Environment?.HdrpSettings;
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
                bool useRayBoxCull = !requireFullOpaqueDepth && !PipelineUniformContext.IsOrthographic(frame.RenderProjection);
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
                LastFrameHdrpDepthPrepassCount++;
                if (!useRayBoxCull)
                {
                    renderedForwardFullDepth = true;
                    renderedDeferredFullDepth = true;
                }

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
                    SortHdrpDecalsPreservingSourceIndices();
                    DrawGeometryList(_hdrpDecals, frame, rendered, token, _hdrpDBuffer[0], _hdrpDBuffer[1], _hdrpDecalExtra);
                }
                _device.ClearBindings();
                return;
            }

            frame.HdrpDecalPrepassActive = false;
            bool ssaoActive = IsHdrpSsaoActive(frame);
            bool hasMeshDecals = _hdrpDecals.Count > 0;
            bool allowSinglePass = !hasMeshDecals && !ssaoActive && !_hasHdrpForwardDepthEqual && !ForceHdrpDepthPrepass && !requireFullOpaqueDepth;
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
            if (!hasMeshDecals && !anyDepthEqual && !requireFullOpaqueDepth) return;
            PrepareHdrpDecalCuller(frame);
            bool prevFullPrepass = _hdrpDecalFullPrepass;
            if (requireFullOpaqueDepth)
            {
                _hdrpDecalFullPrepass = true;
            }
            try
            {
                if (requireFullOpaqueDepth || anyDepthEqual || _hdrpDecalFullPrepass || _hdrpDecalBounds.Count > 0)
                {
                    bool gpuCullActive = IsGpuOcclusionCullingActive(frame.Options);
                    bool ranDepthPass = false;
                    if (requireFullOpaqueDepth || _hasHdrpForwardDepthEqual || _hdrpDecalFullPrepass || _hdrpDecalBounds.Count > 0)
                    {
                        if (forward.Count > 0)
                        {
                            if (gpuCullActive)
                            {
                                DrawOpaqueListGpuCulled(default, forward, frame, rendered, token, depthOnly: true);
                            }
                            else
                            {
                                DrawGeometryList(forward, frame, rendered, token, default, depthOnly: true);
                            }
                            ranDepthPass = true;
                        }
                        if (requireFullOpaqueDepth || _hdrpDecalFullPrepass)
                        {
                            renderedForwardFullDepth = true;
                        }
                    }
                    if (_hdrpDeferredScratch.Count > 0)
                    {
                        if (gpuCullActive)
                        {
                            DrawOpaqueListGpuCulled(default, _hdrpDeferredScratch, frame, rendered, token, depthOnly: true);
                        }
                        else
                        {
                            DrawGeometryList(_hdrpDeferredScratch, frame, rendered, token, default, depthOnly: true);
                        }
                        ranDepthPass = true;
                    }
                    if (requireFullOpaqueDepth || _hdrpDecalFullPrepass)
                    {
                        renderedDeferredFullDepth = true;
                    }
                    if (ranDepthPass)
                    {
                        LastFrameHdrpDepthPrepassCount++;
                    }
                }
            }
            finally
            {
                _hdrpDecalFullPrepass = prevFullPrepass;
            }
            if (!hasMeshDecals) return;
            SortHdrpDecalsPreservingSourceIndices();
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
                    mat.DecalMeshDepthBias != 0f ||
                    mat.DecalMeshViewBias != 0f ||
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
            float orderA = GetMaterialByKey(a.MaterialKey).DrawOrder;
            float orderB = GetMaterialByKey(b.MaterialKey).DrawOrder;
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
                _hdrpDBuffer[i] = _device.CreateTexture(new PreviewTextureDesc(width, height, formats[i],
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray, Srgb: i == 0)
                {
                    OptimizedClearColor = HdrpDecalClear[i]
                });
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

        private static readonly PreviewTextureFormat[] HdrpMotionVectorsFormats = [PreviewTextureFormat.Rgba16Float];

        private static readonly byte[] HdrpDepthPyramidReducePsBytecode = Convert.FromBase64String("RFhCQzKORmbB/Pd0olrHGIVHwqkBAAAAPAcAAAUAAAA0AAAArAAAAOAAAAAUAQAAwAYAAFJERUZwAAAAAAAAAAAAAAABAAAAHAAAAAAE//8AgQAARwAAADwAAAACAAAABQAAAAQAAAD/////AQAAAAEAAAABAAAAU2NlbmVEZXB0aABNaWNyb3NvZnQgKFIpIEhMU0wgU2hhZGVyIENvbXBpbGVyIDEwLjEAq0lTR04sAAAAAQAAAAgAAAAgAAAAAAAAAAEAAAADAAAAAAAAAA8DAABTVl9Qb3NpdGlvbgBPU0dOLAAAAAEAAAAIAAAAIAAAAAAAAAAAAAAAAwAAAAAAAAABDgAAU1ZfVGFyZ2V0AKurU0hEUqQFAABAAAAAaQEAAFgYAAQAcBAAAQAAAFVVAABkIAAEMhAQAAAAAAABAAAAZQAAAxIgEAAAAAAAaAAAAggAAAA9EAAH8gAQAAAAAAABQAAAAAAAAEZ+EAABAAAAGwAABcIAEAAAAAAABhQQAAAAAAApAAAHMgAQAAEAAADmChAAAAAAAAFAAAABAAAAHgAACsIAEAABAAAABgQQAAAAAAACQAAAAAAAAAAAAAD//////////yQAAArCABAAAQAAAKYOEAABAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAlAAAHMgAQAAIAAADmChAAAQAAAEYAEAABAAAANgAABUIAEAACAAAAAUAAAAAAAAAtAAAH8gAQAAMAAABGChAAAgAAAEZ+EAABAAAAHgAACmIAEAADAAAABgEQAAEAAAACQAAAAAAAAAEAAAABAAAAAAAAACUAAAcyABAABAAAAOYKEAABAAAAlgUQAAMAAAA2AAAFwgAQAAQAAABWCRAAAgAAAC0AAAfyABAABQAAAIYPEAAEAAAARn4QAAEAAAA2AAAFggAQAAIAAAAaABAABAAAAC0AAAfyABAABgAAAMYKEAACAAAARn4QAAEAAAAtAAAH8gAQAAcAAABGDxAABAAAAEZ+EAABAAAANAAAByIAEAACAAAACgAQAAMAAAAKABAABQAAADQAAAcSABAAAwAAAAoAEAAGAAAACgAQAAcAAAA0AAAHIgAQAAIAAAAaABAAAgAAAAoAEAADAAAAAQAACjIAEAADAAAARgAQAAAAAAACQAAAAQAAAAEAAAAAAAAAAAAAACcAAAoyABAAAwAAAEYAEAADAAAAAkAAAAAAAAAAAAAAAAAAAAAAAABVAAAHMgAQAAAAAABGABAAAAAAAAFAAAABAAAAHgAACjIAEAAAAAAARgAQAAAAAAACQAAA//////////8AAAAAAAAAACQAAAoyABAAAAAAAEYAEAAAAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAgAAAHMgAQAAAAAABGABAAAAAAAOYKEAAAAAAAAQAABzIAEAAAAAAARgAQAAAAAABGABAAAwAAAB4AAAoyABAAAwAAAEYAEAABAAAAAkAAAAIAAAACAAAAAAAAAAAAAAAhAAAHwgAQAAAAAACmDhAAAQAAAAYEEAADAAAAAQAABzIAEAAAAAAA5goQAAAAAABGABAAAAAAAB8ABAMKABAAAAAAADYAAAXCABAAAwAAAKYOEAAEAAAALQAAB/IAEAABAAAAhg8QAAMAAABGfhAAAQAAADYAAAXSABAABQAAAAYPEAADAAAANgAABSIAEAAFAAAAOgAQAAIAAAAtAAAH8gAQAAUAAABGDhAABQAAAEZ+EAABAAAANAAAB0IAEAAAAAAACgAQAAEAAAAKABAABQAAADQAAAciABAAAgAAACoAEAAAAAAAGgAQAAIAAAAVAAABHwAEAxoAEAAAAAAANgAABdIAEAABAAAABgoQAAIAAAA2AAAFIgAQAAEAAAAaABAAAwAAAC0AAAfyABAABQAAAEYOEAABAAAARn4QAAEAAAA2AAAF0gAQAAEAAAAGDxAABAAAAC0AAAfyABAAAQAAAEYOEAABAAAARn4QAAEAAAA0AAAHQgAQAAAAAAAKABAAAQAAAAoAEAAFAAAANAAAByIAEAACAAAAKgAQAAAAAAAaABAAAgAAABUAAAEBAAAHEgAQAAAAAAAaABAAAAAAAAoAEAAAAAAAHwAEAwoAEAAAAAAANgAACMIAEAADAAAAAkAAAAAAAAAAAAAAAAAAAAAAAAAtAAAH8gAQAAAAAABGDhAAAwAAAEZ+EAABAAAANAAABxIgEAAAAAAACgAQAAAAAAAaABAAAgAAABIAAAE2AAAFEiAQAAAAAAAaABAAAgAAABUAAAE+AAABU1RBVHQAAAA3AAAACAAAAAAAAAACAAAACAAAAAwAAAAFAAAAAgAAAAMAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAJAAAAAAAAAAAAAAAAAAAACwAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==");

        private GpuTextureHandle _hdrpColorPyramid;
        private GpuTextureHandle _hdrpColorPyramidArray;
        private GpuTextureHandle[] _hdrpColorPyramidScratch = [];
        private int _hdrpColorPyramidWidth;
        private int _hdrpColorPyramidHeight;
        private int _hdrpColorPyramidMipCount;
        private Vec4 _hdrpColorPyramidPrevUvScaleLimit = Vec4.One;

        private GpuTextureHandle _hdrpDepthPyramid;
        private GpuTextureHandle _hdrpDepthPyramidArray;
        private GpuTextureHandle[] _hdrpDepthPyramidScratch = [];
        private GpuGraphicsPipelineHandle _hdrpDepthCopyPipeline;
        private GpuGraphicsPipelineHandle _hdrpDepthPyramidReducePipeline;
        private int _hdrpDepthPyramidWidth;
        private int _hdrpDepthPyramidHeight;
        private int _hdrpDepthPyramidMipCount;

        private GpuTextureHandle _hdrpNormalBuffer;
        private GpuTextureHandle _hdrpNormalBufferArray;
        private int _hdrpNormalBufferWidth;
        private int _hdrpNormalBufferHeight;

        private GpuTextureHandle _hdrpMotionVectorsTexture;
        private GpuTextureHandle _hdrpMotionVectorsArray;
        private int _hdrpMotionVectorsWidth;
        private int _hdrpMotionVectorsHeight;

        private SceneMesh _hdrpCustomPassQuadMesh;
        private bool _hdrpCustomPassQuadInitialized;

        private const int HdrpCustomPassKeyBase = -10_000_000;
        private int _nextHdrpCustomPassKey = HdrpCustomPassKeyBase;
        private readonly Dictionary<(int InjectionPoint, int OrderIndex), int> _hdrpCustomPassKeys = new();
        private readonly List<(int InjectionPoint, int OrderIndex, int MaterialKey)> _hdrpCustomPassOrdered = new();

        internal void SetHdrpCustomPassMaterial(int injectionPoint, int orderIndex, ShaderPreviewScene scene)
        {
            ArgumentNullException.ThrowIfNull(scene);
            ObjectDisposedException.ThrowIf(_disposed, this);

            using (_device.EnterContextScope())
            {
                var slot = (injectionPoint, orderIndex);
                if (!_hdrpCustomPassKeys.TryGetValue(slot, out int key))
                {
                    key = _nextHdrpCustomPassKey--;
                    _hdrpCustomPassKeys.Add(slot, key);
                    _hdrpCustomPassOrdered.Add((injectionPoint, orderIndex, key));
                    _hdrpCustomPassOrdered.Sort(static (a, b) =>
                    {
                        int rankA = SrpCustomPassReader.GetHdrpInjectionFrameRank(a.InjectionPoint);
                        int rankB = SrpCustomPassReader.GetHdrpInjectionFrameRank(b.InjectionPoint);
                        int cmp = rankA.CompareTo(rankB);
                        return cmp != 0 ? cmp : a.OrderIndex.CompareTo(b.OrderIndex);
                    });
                }
                AddMaterialCore(key, scene, allowScreenQuad: true);
            }
        }

        internal void ClearHdrpCustomPassMaterials()
        {
            if (_disposed || _hdrpCustomPassKeys.Count == 0)
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                foreach (int key in _hdrpCustomPassKeys.Values)
                {
                    RemoveMaterial(key);
                }
                ClearHdrpCustomPassTracking();
            }
        }

        private void ClearHdrpCustomPassTracking()
        {
            _hdrpCustomPassKeys.Clear();
            _hdrpCustomPassOrdered.Clear();
            _nextHdrpCustomPassKey = HdrpCustomPassKeyBase;
        }

        private void EnsureHdrpCustomPassQuadMesh()
        {
            if (_hdrpCustomPassQuadInitialized)
            {
                return;
            }

            var vertices = new ShaderPreviewRenderer.Vertex[]
            {
                new(new Vec4(-1f, -1f, 0f, 1f), new Vec4(0f, 0f, 1f, 0f), new Vec4(1f, 0f, 0f, 1f), Vec4.One, new Vec4(0f, 0f, 0f, 0f), BlendWeights: Vec4.UnitX),
                new(new Vec4( 1f, -1f, 0f, 1f), new Vec4(0f, 0f, 1f, 0f), new Vec4(1f, 0f, 0f, 1f), Vec4.One, new Vec4(1f, 0f, 0f, 0f), BlendWeights: Vec4.UnitX),
                new(new Vec4( 1f,  1f, 0f, 1f), new Vec4(0f, 0f, 1f, 0f), new Vec4(1f, 0f, 0f, 1f), Vec4.One, new Vec4(1f, 1f, 0f, 0f), BlendWeights: Vec4.UnitX),
                new(new Vec4(-1f,  1f, 0f, 1f), new Vec4(0f, 0f, 1f, 0f), new Vec4(1f, 0f, 0f, 1f), Vec4.One, new Vec4(0f, 1f, 0f, 0f), BlendWeights: Vec4.UnitX)
            };
            uint[] indices = [0, 1, 2, 0, 2, 3];
            _hdrpCustomPassQuadMesh = CreateSceneMesh(vertices, indices, new Vec3(-1f, -1f, 0f), new Vec3(1f, 1f, 0f));
            _hdrpCustomPassQuadInitialized = true;
        }

        private static CompiledPass SelectHdrpCustomPass(SceneMaterial mat, Scene3DHdrpCustomPassDescriptor? desc)
        {
            if (desc != null && !string.IsNullOrWhiteSpace(desc.MaterialPassName))
            {
                for (int i = 0; i < mat.Passes.Length; i++)
                {
                    if (string.Equals(mat.Passes[i].Operation.Pass.PassName, desc.MaterialPassName, StringComparison.OrdinalIgnoreCase))
                    {
                        return mat.Passes[i];
                    }
                }
            }
            if (desc != null && desc.FullScreenPassIndex >= 0 && desc.FullScreenPassIndex < mat.Passes.Length)
            {
                return mat.Passes[desc.FullScreenPassIndex];
            }
            return mat.Passes[0];
        }

        private void EnsureHdrpColorPyramidResources(int width, int height, bool needArray)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(w, h);
            var usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource;

            if (!_hdrpColorPyramid.IsValid || _hdrpColorPyramidWidth != w || _hdrpColorPyramidHeight != h)
            {
                ReleaseHdrpColorPyramidTargets();
                _hdrpColorPyramid = _device.CreateTexture(new PreviewTextureDesc(
                    w, h, PreviewTextureFormat.Rgba16Float, usage,
                    MipLevels: mipCount, ArraySize: 1, GenerateMips: mipCount > 1));
                _device.TagTextureCategory(_hdrpColorPyramid, GpuMemoryCategory.RenderTargets);
                _hdrpColorPyramidWidth = w;
                _hdrpColorPyramidHeight = h;
                _hdrpColorPyramidMipCount = mipCount;
                _hdrpColorPyramidPrevUvScaleLimit = new Vec4(1f, 1f, 1f - 0.5f / w, 1f - 0.5f / h);
            }

            if (needArray && !_hdrpColorPyramidArray.IsValid)
            {
                _hdrpColorPyramidArray = _device.CreateTexture(new PreviewTextureDesc(
                    w, h, PreviewTextureFormat.Rgba16Float, usage,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray,
                    MipLevels: mipCount, ArraySize: 1));
                _device.TagTextureCategory(_hdrpColorPyramidArray, GpuMemoryCategory.RenderTargets);
            }
        }

        private GpuTextureHandle PopulateSharedColorPyramid(
            GpuTextureHandle source,
            int width,
            int height,
            long frameId,
            long targetVersion,
            out int mipCount,
            bool needArray = false,
            bool callerIsSsr = false)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            EnsureHdrpColorPyramidResources(w, h, needArray);
            mipCount = _hdrpColorPyramidMipCount;
            if (_hdrpColorPyramidBuiltFrameId == frameId
                && _hdrpColorPyramidBuiltTargetVersion == targetVersion
                && _hdrpColorPyramidSource == source)
            {
                if (callerIsSsr || _hdrpColorPyramidBuiltBySsr)
                {
                    LastFrameHdrpSsrSharedColorPyramid = true;
                }
                return _hdrpColorPyramid;
            }

            _device.CopySubresource(source, 0, 0, _hdrpColorPyramid, 0, 0);
            if (_hdrpColorPyramidMipCount > 1)
            {
                _device.GenerateTextureMips(_hdrpColorPyramid);
            }
            _hdrpColorPyramidBuiltFrameId = frameId;
            _hdrpColorPyramidBuiltTargetVersion = targetVersion;
            _hdrpColorPyramidSource = source;
            _hdrpColorPyramidBuiltBySsr = callerIsSsr;
            return _hdrpColorPyramid;
        }

        private void EnsureHdrpDepthPyramidResources(int width, int height, bool needArray)
        {
            if (!_hdrpDepthCopyPipeline.IsValid)
            {
                _hdrpDepthCopyPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpDeferredLighting.PlanarDepth.Value),
                    State: CreateFullscreenPassState(),
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0,
                    ColorTargetFormats: [PreviewTextureFormat.R32Float]));
            }
            if (!_hdrpDepthPyramidReducePipeline.IsValid)
            {
                _hdrpDepthPyramidReducePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpDepthPyramidReducePsBytecode),
                    State: CreateFullscreenPassState(),
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0,
                    ColorTargetFormats: [PreviewTextureFormat.R32Float]));
            }

            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(w, h);
            var usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource;

            if (!_hdrpDepthPyramid.IsValid || _hdrpDepthPyramidWidth != w || _hdrpDepthPyramidHeight != h)
            {
                ReleaseHdrpDepthPyramidTargets();
                _hdrpDepthPyramid = _device.CreateTexture(new PreviewTextureDesc(
                    w, h, PreviewTextureFormat.R32Float, usage,
                    MipLevels: mipCount, ArraySize: 1));
                _device.TagTextureCategory(_hdrpDepthPyramid, GpuMemoryCategory.RenderTargets);

                _hdrpDepthPyramidScratch = new GpuTextureHandle[mipCount];
                int mw = w;
                int mh = h;
                for (int mip = 0; mip < mipCount; mip++)
                {
                    _hdrpDepthPyramidScratch[mip] = _device.CreateTexture(new PreviewTextureDesc(
                        mw, mh, PreviewTextureFormat.R32Float, usage));
                    _device.TagTextureCategory(_hdrpDepthPyramidScratch[mip], GpuMemoryCategory.RenderTargets);
                    mw = Math.Max(1, mw >> 1);
                    mh = Math.Max(1, mh >> 1);
                }

                _hdrpDepthPyramidWidth = w;
                _hdrpDepthPyramidHeight = h;
                _hdrpDepthPyramidMipCount = mipCount;
            }

            if (needArray && !_hdrpDepthPyramidArray.IsValid)
            {
                _hdrpDepthPyramidArray = _device.CreateTexture(new PreviewTextureDesc(
                    w, h, PreviewTextureFormat.R32Float, usage,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray,
                    MipLevels: mipCount, ArraySize: 1));
                _device.TagTextureCategory(_hdrpDepthPyramidArray, GpuMemoryCategory.RenderTargets);
            }
        }

        private void EnsureHdrpNormalBufferResources(int width, int height, bool needArray)
        {
            var usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination;
            var neutralClear = new Vec4(0.5f, 0.5f, 0.5f, 0.5f);

            if (!_hdrpNormalBuffer.IsValid || _hdrpNormalBufferWidth != width || _hdrpNormalBufferHeight != height)
            {
                ReleaseTexture(_hdrpNormalBuffer);
                ReleaseTexture(_hdrpNormalBufferArray);
                _hdrpNormalBufferArray = default;
                _hdrpNormalBuffer = _device.CreateTexture(new PreviewTextureDesc(
                    width, height, PreviewTextureFormat.Rgba8Unorm, usage | PreviewTextureUsage.CopySource)
                {
                    OptimizedClearColor = neutralClear
                });
                _device.TagTextureCategory(_hdrpNormalBuffer, GpuMemoryCategory.RenderTargets);
                _hdrpNormalBufferWidth = width;
                _hdrpNormalBufferHeight = height;
            }

            if (needArray && !_hdrpNormalBufferArray.IsValid)
            {
                _hdrpNormalBufferArray = _device.CreateTexture(new PreviewTextureDesc(
                    width, height, PreviewTextureFormat.Rgba8Unorm, usage,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray, ArraySize: 1)
                {
                    OptimizedClearColor = neutralClear
                });
                _device.TagTextureCategory(_hdrpNormalBufferArray, GpuMemoryCategory.RenderTargets);
            }
        }

        private void BuildHdrpNormalBuffer(SceneFrameContext frameCtx, bool needArray)
        {
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            EnsureHdrpNormalBufferResources(frameCtx.Width, frameCtx.Height, needArray);
            _device.ClearBindings();
            if (_gbuffer1.IsValid && _gbufferWidth == frameCtx.Width && _gbufferHeight == frameCtx.Height
                && (_lastDeferredGBufferLayouts & DeferredGBufferLayouts.Hdrp) != 0)
            {
                _device.CopyColor(_gbuffer1, _hdrpNormalBuffer, resolveMultisample: false);
                if (needArray)
                {
                    _device.CopySubresource(_hdrpNormalBuffer, 0, 0, _hdrpNormalBufferArray, 0, 0);
                }
            }
            else
            {
                var neutral = new Vec4(0.5f, 0.5f, 0.5f, 0.5f);
                _device.ClearColor(_hdrpNormalBuffer, neutral);
                if (needArray)
                {
                    _device.ClearColor(_hdrpNormalBufferArray, neutral);
                }
            }
            frameCtx.HdrpNormalBufferReady = true;
            LastFrameHdrpNormalBufferBuilt = true;
            LastFrameHdrpAuxiliaryPassCount++;
            LastFrameHdrpAuxiliaryCpuMilliseconds += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        private void BuildHdrpColorPyramid(SceneFrameContext frameCtx, bool needArray)
        {
            if (!_target.IsValid)
            {
                return;
            }

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            _device.ClearBindings();
            bool alreadyBuilt = _hdrpColorPyramid.IsValid
                && _hdrpColorPyramidWidth == frameCtx.Width
                && _hdrpColorPyramidHeight == frameCtx.Height
                && _hdrpColorPyramidBuiltFrameId == frameCtx.FrameId
                && _hdrpColorPyramidBuiltTargetVersion == _targetColorMutationVersion
                && _hdrpColorPyramidSource == _target;
            PopulateSharedColorPyramid(_target, frameCtx.Width, frameCtx.Height, frameCtx.FrameId, _targetColorMutationVersion, out _, needArray);
            if (!alreadyBuilt)
            {
                LastFrameHdrpAuxiliaryPassCount++;
            }

            if (needArray)
            {
                for (int mip = 0; mip < _hdrpColorPyramidMipCount; mip++)
                {
                    _device.CopySubresource(_hdrpColorPyramid, mip, 0, _hdrpColorPyramidArray, mip, 0);
                }
            }

            var currentUvScaleLimit = new Vec4(1f, 1f, 1f - 0.5f / frameCtx.Width, 1f - 0.5f / frameCtx.Height);
            frameCtx.HdrpColorPyramidScale = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height);
            frameCtx.HdrpColorPyramidUvScaleAndLimitPrev = _hdrpColorPyramidPrevUvScaleLimit;
            frameCtx.HdrpColorPyramidUvScaleAndLimitCurrent = currentUvScaleLimit;
            _hdrpColorPyramidPrevUvScaleLimit = currentUvScaleLimit;
            frameCtx.HdrpColorPyramidReady = true;
            LastFrameHdrpColorPyramidBuilt = true;
            LastFrameHdrpAuxiliaryCpuMilliseconds += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        private void BuildHdrpDepthPyramid(SceneFrameContext frameCtx, bool needArray)
        {
            if (!_depthTexture.IsValid)
            {
                return;
            }

            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            EnsureHdrpDepthPyramidResources(frameCtx.Width, frameCtx.Height, needArray);
            _device.ClearBindings();
            var mip0 = _hdrpDepthPyramidScratch[0];
            _device.SetRenderPass(new PreviewRenderPassDesc(mip0, default, _hdrpDepthCopyPipeline, 0, 0, frameCtx.Width, frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthTexture);
            _device.DrawVertices(3);
            _device.ClearBindings();
            _device.CopySubresource(mip0, 0, 0, _hdrpDepthPyramid, 0, 0);
            if (needArray)
            {
                _device.CopySubresource(mip0, 0, 0, _hdrpDepthPyramidArray, 0, 0);
            }
            LastFrameHdrpAuxiliaryPassCount++;

            bool canShareSsrDepth = _ssrDepthLevels != null
                && _ssrDepthLevelsFrameId == frameCtx.FrameId
                && _ssrDepthLevelsReversedZ
                && _ssrDepthLevelsSourceWidth == frameCtx.Width
                && _ssrDepthLevelsSourceHeight == frameCtx.Height;

            var prev = mip0;
            int mw = frameCtx.Width;
            int mh = frameCtx.Height;
            for (int mip = 1; mip < _hdrpDepthPyramidMipCount; mip++)
            {
                int prevW = mw;
                int prevH = mh;
                mw = Math.Max(1, mw >> 1);
                mh = Math.Max(1, mh >> 1);
                if (canShareSsrDepth && mip <= _ssrDepthLevels!.Length
                    && (prevW & 1) == 0 && (prevH & 1) == 0
                    && _ssrDepthLevels[mip - 1].IsValid)
                {
                    var ssrLevel = _ssrDepthLevels[mip - 1];
                    _device.CopySubresource(ssrLevel, 0, 0, _hdrpDepthPyramid, mip, 0);
                    if (needArray)
                    {
                        _device.CopySubresource(ssrLevel, 0, 0, _hdrpDepthPyramidArray, mip, 0);
                    }
                    prev = ssrLevel;
                    LastFrameHdrpSsrSharedDepthLevels++;
                    continue;
                }

                canShareSsrDepth = false;
                var scratch = _hdrpDepthPyramidScratch[mip];
                _device.SetRenderPass(new PreviewRenderPassDesc(scratch, default, _hdrpDepthPyramidReducePipeline, 0, 0, mw, mh));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, prev);
                _device.DrawVertices(3);
                _device.ClearBindings();
                _device.CopySubresource(scratch, 0, 0, _hdrpDepthPyramid, mip, 0);
                if (needArray)
                {
                    _device.CopySubresource(scratch, 0, 0, _hdrpDepthPyramidArray, mip, 0);
                }
                prev = scratch;
                LastFrameHdrpAuxiliaryPassCount++;
            }

            frameCtx.HdrpDepthPyramidScale = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height);
            frameCtx.HdrpDepthPyramidReady = true;
            LastFrameHdrpDepthPyramidBuilt = true;
            LastFrameHdrpAuxiliaryCpuMilliseconds += System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        private HdrpAuxiliaryTextureMask CollectActiveHdrpCustomPassAuxiliaryTextures(
            SceneFrameContext frameCtx,
            bool afterOpaqueOnly)
        {
            if (_hdrpCustomPassOrdered.Count == 0)
            {
                return HdrpAuxiliaryTextureMask.None;
            }

            var mask = HdrpAuxiliaryTextureMask.None;
            var descriptors = frameCtx.SceneLighting?.Environment?.HdrpCustomPasses;
            for (int idx = 0; idx < _hdrpCustomPassOrdered.Count; idx++)
            {
                var entry = _hdrpCustomPassOrdered[idx];
                if (afterOpaqueOnly && entry.InjectionPoint == 0)
                {
                    continue;
                }
                if (!TryGetMaterial(entry.MaterialKey, out var mat) || mat.Passes.Length == 0)
                {
                    continue;
                }

                if (descriptors != null)
                {
                    bool inactive = false;
                    for (int d = 0; d < descriptors.Count; d++)
                    {
                        var candidate = descriptors[d];
                        if (candidate != null && candidate.InjectionPoint == entry.InjectionPoint && candidate.OrderIndex == entry.OrderIndex)
                        {
                            inactive = !candidate.IsActive;
                            break;
                        }
                    }
                    if (inactive)
                    {
                        continue;
                    }
                }

                mask |= mat.HdrpAuxiliaryTextures;
            }
            return mask;
        }

        private HdrpShadowBufferVariants CollectActiveHdrpCustomPassShadowVariants(SceneFrameContext frameCtx)
        {
            if (_hdrpCustomPassOrdered.Count == 0)
            {
                return HdrpShadowBufferVariants.None;
            }

            var mask = HdrpShadowBufferVariants.None;
            var descriptors = frameCtx.SceneLighting?.Environment?.HdrpCustomPasses;
            for (int idx = 0; idx < _hdrpCustomPassOrdered.Count; idx++)
            {
                var entry = _hdrpCustomPassOrdered[idx];
                if (!TryGetMaterial(entry.MaterialKey, out var mat) || mat.Passes.Length == 0)
                {
                    continue;
                }

                if (descriptors != null)
                {
                    bool inactive = false;
                    for (int d = 0; d < descriptors.Count; d++)
                    {
                        var candidate = descriptors[d];
                        if (candidate != null && candidate.InjectionPoint == entry.InjectionPoint && candidate.OrderIndex == entry.OrderIndex)
                        {
                            inactive = !candidate.IsActive;
                            break;
                        }
                    }
                    if (inactive)
                    {
                        continue;
                    }
                }

                mask |= mat.HdrpShadowVariants;
            }
            return mask;
        }

        private void RenderHdrpMotionVectors(SceneFrameContext frameCtx, CancellationToken token)
        {
            bool anyMotionPass = false;
            for (int i = 0; i < _opaqueLinearScratch.Count; i++)
            {
                var d = _opaqueLinearScratch[i];
                if (!d.IsFallbackPbr && TryGetMaterial(d.MaterialKey, out var m) && m.HdrpMotionVectorsPass != null)
                {
                    anyMotionPass = true;
                    break;
                }
            }
            if (!anyMotionPass)
            {
                for (int i = 0; i < _hdrpDeferredScratch.Count; i++)
                {
                    var d = _hdrpDeferredScratch[i];
                    if (!d.IsFallbackPbr && TryGetMaterial(d.MaterialKey, out var m) && m.HdrpMotionVectorsPass != null)
                    {
                        anyMotionPass = true;
                        break;
                    }
                }
            }
            if (!anyMotionPass && HasActiveWalkAvatar)
            {
                anyMotionPass = true;
            }
            if (!anyMotionPass)
            {
                return;
            }

            if (!_hdrpMotionVectorsTexture.IsValid || _hdrpMotionVectorsWidth != frameCtx.Width || _hdrpMotionVectorsHeight != frameCtx.Height)
            {
                ReleaseTexture(_hdrpMotionVectorsTexture);
                ReleaseTexture(_hdrpMotionVectorsArray);
                var motionClear = new Vec4(1e4f, 1e4f, 0f, -1f);
                _hdrpMotionVectorsTexture = _device.CreateTexture(new PreviewTextureDesc(
                    frameCtx.Width, frameCtx.Height, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource)
                {
                    OptimizedClearColor = motionClear
                });
                _hdrpMotionVectorsArray = _device.CreateTexture(new PreviewTextureDesc(
                    frameCtx.Width, frameCtx.Height, PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    Dimension: ShaderPreviewTextureDimension.Texture2DArray, ArraySize: 1)
                {
                    OptimizedClearColor = motionClear
                });
                _device.TagTextureCategory(_hdrpMotionVectorsTexture, GpuMemoryCategory.RenderTargets);
                _device.TagTextureCategory(_hdrpMotionVectorsArray, GpuMemoryCategory.RenderTargets);
                _hdrpMotionVectorsWidth = frameCtx.Width;
                _hdrpMotionVectorsHeight = frameCtx.Height;
            }

            _device.ClearBindings();
            _device.ClearColor(_hdrpMotionVectorsTexture, new Vec4(1e4f, 1e4f, 0f, -1f));
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            DrawMotionList(_opaqueLinearScratch);
            DrawMotionList(_hdrpDeferredScratch);
            if (HasActiveWalkAvatar)
            {
                DrawWalkAvatarMotionVectorsPass(_hdrpMotionVectorsTexture, frameCtx);
            }
            _device.ClearBindings();
            _device.CopySubresource(_hdrpMotionVectorsTexture, 0, 0, _hdrpMotionVectorsArray, 0, 0);
            frameCtx.HdrpMotionVectorsReady = true;

            void DrawMotionList(List<Scene3DShaderDraw> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = list[i];
                    if (item.IsFallbackPbr || !TryGetMaterial(item.MaterialKey, out var mat) || mat.HdrpMotionVectorsPass is not { } mvPass)
                    {
                        continue;
                    }
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = IsMirroredTransform(item.WorldUnity)
                    };
                    try
                    {
                        DrawRealObject(_hdrpMotionVectorsTexture, mat, mvPass, in mesh, ref matrixCache, ref bindState,
                            frameCtx, ref drawCtx, useOverlayTransparentBlend: false, rebindPerDrawCbSlot, drawSeq: ++_drawSeq, depthOnly: false);
                    }
                    catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, "MotionVectors")))
                        {
                            Logger.Warning($"HDRP MotionVectors pass skipped: {ex.Message}");
                        }
                    }
                }
            }
        }

        private void DrawHdrpTransparentAuxPasses(SceneFrameContext frameCtx, BitsetReadOnlySet rendered, CancellationToken token, int stage)
        {
            if (_transparentScratch.Count == 0)
            {
                return;
            }

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool depthOnly = stage is 0 or 2;

            for (int i = 0; i < _transparentScratch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = _transparentScratch[i];
                if (item.IsFallbackPbr || !TryGetMaterial(item.MaterialKey, out var mat))
                {
                    continue;
                }
                var pass = stage switch
                {
                    0 => mat.HdrpTransparentDepthPrepassPass,
                    1 => mat.HdrpTransparentBackfacePass,
                    _ => mat.HdrpTransparentDepthPostpassPass
                };
                if (pass == null)
                {
                    continue;
                }
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = IsMirroredTransform(item.WorldUnity)
                };
                try
                {
                    DrawRealObject(depthOnly ? default : _target, mat, pass, in mesh, ref matrixCache, ref bindState,
                        frameCtx, ref drawCtx, useOverlayTransparentBlend: stage == 1, rebindPerDrawCbSlot, drawSeq: ++_drawSeq, depthOnly: depthOnly);
                    if (stage == 1)
                    {
                        rendered.Add(item.ItemIndex);
                    }
                }
                catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((item.MaterialKey, pass.Operation.Pass.PassName)))
                    {
                        Logger.Warning($"HDRP transparent pass '{pass.Operation.Pass.PassName}' skipped: {ex.Message}");
                    }
                }
            }
        }

        private void ExecuteHdrpCustomPassesAtPoint(int injectionPoint, SceneFrameContext frameCtx, BitsetReadOnlySet rendered, CancellationToken token)
        {
            if (_hdrpCustomPassOrdered.Count == 0)
            {
                return;
            }

            var descriptors = frameCtx.SceneLighting?.Environment?.HdrpCustomPasses;
            for (int idx = 0; idx < _hdrpCustomPassOrdered.Count; idx++)
            {
                var entry = _hdrpCustomPassOrdered[idx];
                if (entry.InjectionPoint != injectionPoint)
                {
                    continue;
                }

                token.ThrowIfCancellationRequested();
                if (!TryGetMaterial(entry.MaterialKey, out var mat) || mat.Passes.Length == 0)
                {
                    continue;
                }

                Scene3DHdrpCustomPassDescriptor? desc = null;
                if (descriptors != null)
                {
                    for (int d = 0; d < descriptors.Count; d++)
                    {
                        var candidate = descriptors[d];
                        if (candidate != null && candidate.InjectionPoint == entry.InjectionPoint && candidate.OrderIndex == entry.OrderIndex)
                        {
                            desc = candidate;
                            break;
                        }
                    }
                }

                if (desc is { IsActive: false })
                {
                    continue;
                }

                bool isDrawRenderers = desc != null
                    && desc.ClassName.Contains("DrawRenderers", StringComparison.OrdinalIgnoreCase);

                try
                {
                    var selectedPass = SelectHdrpCustomPass(mat, desc);
                    if (!isDrawRenderers)
                    {
                        if (injectionPoint != 0)
                        {
                            CopyTargetToOpaqueCopy();
                        }
                        var pass = selectedPass.Operation.Pass;
                        bool procedural = selectedPass.Operation.ProceduralVertexCount > 0
                            || selectedPass.Gpu.VertexAttributes.Length == 0;
                        PreviewVertexAttribute[] vertexAttrs;
                        PreviewVertexLayoutKind vertexLayout = PreviewVertexLayoutKind.Monolithic240;
                        if (procedural)
                        {
                            vertexAttrs = Array.Empty<PreviewVertexAttribute>();
                        }
                        else
                        {
                            EnsureHdrpCustomPassQuadMesh();
                            vertexAttrs = selectedPass.Gpu.VertexAttributes;
                            vertexLayout = ResolveMeshVertexLayout(in _hdrpCustomPassQuadMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                        }
                        var pipeline = GetOrCreateGraphicsPipeline(
                            pass.Vertex,
                            pass.Fragment,
                            pass.State,
                            vertexAttrs,
                            depthOnly: false,
                            frontCounterClockwise: true,
                            geometry: pass.Geometry,
                            hull: pass.Hull,
                            domain: pass.Domain,
                            vertexLayout: vertexLayout);
                        var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            _target, default, pipeline, vpX, vpY, vpW, vpH,
                            StencilReference: pass.State.Stencil?.Reference ?? 0));
                        var dummyDrawCtx = default(DrawContext);
                        EnsureMaterialFrameValues(mat, frameCtx);
                        BindCompiledStageResources(mat, selectedPass, selectedPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            selectedPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx);
                        BindCompiledStageResources(mat, selectedPass, selectedPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                            frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in dummyDrawCtx);
                        if (procedural)
                        {
                            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                            int vertCount = selectedPass.Operation.ProceduralVertexCount > 0 ? selectedPass.Operation.ProceduralVertexCount : 3;
                            _device.DrawVertices(vertCount);
                        }
                        else
                        {
                            var quadBindState = default(PassBindState);
                            BindMeshGeometry(in _hdrpCustomPassQuadMesh, vertexLayout, PreviewPrimitiveTopology.TriangleList, ref quadBindState);
                            _device.DrawIndexed(_hdrpCustomPassQuadMesh.Count, ResolveDrawStartIndex(in _hdrpCustomPassQuadMesh));
                        }
                        _device.ClearBindings();
                        MarkTargetColorMutated();
                    }
                    else
                    {
                        uint layerMask = desc!.LayerMask;
                        var bindState = default(PassBindState);
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
                        DrawCustomPassList(_opaqueLinearScratch);
                        DrawCustomPassList(_hdrpDeferredScratch);
                        DrawCustomPassList(_transparentScratch);
                        _device.ClearBindings();
                        MarkTargetColorMutated();

                        void DrawCustomPassList(List<Scene3DShaderDraw> list)
                        {
                            for (int i = 0; i < list.Count; i++)
                            {
                                token.ThrowIfCancellationRequested();
                                var item = list[i];
                                if ((layerMask & (1u << (item.Layer & 31))) == 0u)
                                {
                                    continue;
                                }
                                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                                var drawCtx = default(DrawContext);
                                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                                var matrixCache = new DrawMatrixCache
                                {
                                    World = item.WorldUnity,
                                    IsMirrored = IsMirroredTransform(item.WorldUnity)
                                };
                                DrawRealObject(_target, mat, selectedPass, in mesh, ref matrixCache, ref bindState,
                                    frameCtx, ref drawCtx, useOverlayTransparentBlend: mat.Transparent, rebindPerDrawCbSlot, drawSeq: ++_drawSeq);
                            }
                        }
                    }
                }
                catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                {
                    if (_warnedPassErrors.Add((entry.MaterialKey, $"CustomPass_{injectionPoint}_{entry.OrderIndex}")))
                    {
                        Logger.Warning($"HDRP custom pass ({injectionPoint}, {entry.OrderIndex}) skipped: {ex.Message}");
                    }
                }
            }
        }

        private static long EstimateMipChainBytes(int width, int height, int mipCount, long bytesPerPixel)
        {
            long total = 0L;
            int mw = Math.Max(1, width);
            int mh = Math.Max(1, height);
            for (int mip = 0; mip < mipCount; mip++)
            {
                total += (long)mw * mh * bytesPerPixel;
                mw = Math.Max(1, mw >> 1);
                mh = Math.Max(1, mh >> 1);
            }
            return total;
        }

        private long EstimateHdrpAuxiliaryTargetBytes()
        {
            long total = 0L;
            if (_hdrpColorPyramid.IsValid)
            {
                long pyramidBytes = EstimateMipChainBytes(_hdrpColorPyramidWidth, _hdrpColorPyramidHeight, _hdrpColorPyramidMipCount, 8L);
                long scratchBytes = _hdrpColorPyramidScratch.Length > 0 && _hdrpColorPyramidMipCount > 1
                    ? pyramidBytes - (long)_hdrpColorPyramidWidth * _hdrpColorPyramidHeight * 8L
                    : 0L;
                total += pyramidBytes + (_hdrpColorPyramidArray.IsValid ? pyramidBytes : 0L) + scratchBytes;
            }
            if (_hdrpDepthPyramid.IsValid)
            {
                long pyramidBytes = EstimateMipChainBytes(_hdrpDepthPyramidWidth, _hdrpDepthPyramidHeight, _hdrpDepthPyramidMipCount, 4L);
                total += pyramidBytes + (_hdrpDepthPyramidArray.IsValid ? pyramidBytes : 0L) + pyramidBytes;
            }
            if (_hdrpNormalBuffer.IsValid)
            {
                long baseBytes = (long)_hdrpNormalBufferWidth * _hdrpNormalBufferHeight * 4L;
                total += baseBytes + (_hdrpNormalBufferArray.IsValid ? baseBytes : 0L);
            }
            if (_hdrpMotionVectorsTexture.IsValid)
            {
                long baseBytes = (long)_hdrpMotionVectorsWidth * _hdrpMotionVectorsHeight * 8L;
                total += baseBytes + (_hdrpMotionVectorsArray.IsValid ? baseBytes : 0L);
            }
            return total;
        }

        private void ReleaseHdrpColorPyramidTargets()
        {
            ReleaseTexture(_hdrpColorPyramid);
            ReleaseTexture(_hdrpColorPyramidArray);
            for (int i = 0; i < _hdrpColorPyramidScratch.Length; i++)
            {
                ReleaseTexture(_hdrpColorPyramidScratch[i]);
            }
            _hdrpColorPyramid = default;
            _hdrpColorPyramidArray = default;
            _hdrpColorPyramidScratch = [];
            _hdrpColorPyramidWidth = 0;
            _hdrpColorPyramidHeight = 0;
            _hdrpColorPyramidMipCount = 0;
            _hdrpColorPyramidBuiltFrameId = -1;
            _hdrpColorPyramidBuiltTargetVersion = -1;
            _hdrpColorPyramidSource = default;
            _hdrpColorPyramidBuiltBySsr = false;
        }

        private void ReleaseHdrpDepthPyramidTargets()
        {
            ReleaseTexture(_hdrpDepthPyramid);
            ReleaseTexture(_hdrpDepthPyramidArray);
            for (int i = 0; i < _hdrpDepthPyramidScratch.Length; i++)
            {
                ReleaseTexture(_hdrpDepthPyramidScratch[i]);
            }
            _hdrpDepthPyramid = default;
            _hdrpDepthPyramidArray = default;
            _hdrpDepthPyramidScratch = [];
            _hdrpDepthPyramidWidth = 0;
            _hdrpDepthPyramidHeight = 0;
            _hdrpDepthPyramidMipCount = 0;
        }

        private GpuTextureHandle _hdrpFallback2DArray;

        private GpuTextureHandle EnsureHdrpFallback2DArray()
        {
            if (!_hdrpFallback2DArray.IsValid)
            {
                ReadOnlySpan<byte> zeroPixel = stackalloc byte[4];
                _hdrpFallback2DArray = _device.CreateTexture(
                    new PreviewTextureDesc(
                        1, 1, PreviewTextureFormat.Rgba8Unorm,
                        PreviewTextureUsage.ShaderResource,
                        Dimension: ShaderPreviewTextureDimension.Texture2DArray,
                        ArraySize: 1),
                    zeroPixel);
                _device.TagTextureCategory(_hdrpFallback2DArray, GpuMemoryCategory.Textures);
            }
            return _hdrpFallback2DArray;
        }

        private void ReleaseHdrpAuxiliaryRenderTargets()
        {
            ReleaseHdrpColorPyramidTargets();
            ReleaseHdrpDepthPyramidTargets();
            ReleaseTexture(_hdrpNormalBuffer);
            ReleaseTexture(_hdrpNormalBufferArray);
            ReleaseTexture(_hdrpMotionVectorsTexture);
            ReleaseTexture(_hdrpMotionVectorsArray);
            _hdrpNormalBuffer = default;
            _hdrpNormalBufferArray = default;
            _hdrpNormalBufferWidth = 0;
            _hdrpNormalBufferHeight = 0;
            _hdrpMotionVectorsTexture = default;
            _hdrpMotionVectorsArray = default;
            _hdrpMotionVectorsWidth = 0;
            _hdrpMotionVectorsHeight = 0;
        }

        private void DisposeHdrpAuxiliaryResources()
        {
            ReleaseHdrpAuxiliaryRenderTargets();
            ReleaseTexture(_hdrpFallback2DArray);
            _hdrpFallback2DArray = default;
            ReleaseHdrpAutoExposureCurveResources();
            ReleaseGraphicsPipeline(_hdrpDepthCopyPipeline);
            ReleaseGraphicsPipeline(_hdrpDepthPyramidReducePipeline);
            ReleaseGraphicsPipeline(_ssrDepthPipeline);
            _hdrpDepthCopyPipeline = default;
            _hdrpDepthPyramidReducePipeline = default;
            _ssrDepthPipeline = default;
            if (_hdrpCustomPassQuadInitialized)
            {
                ReleaseSceneMesh(in _hdrpCustomPassQuadMesh);
                _hdrpCustomPassQuadMesh = default;
                _hdrpCustomPassQuadInitialized = false;
            }
            if (!_disposed)
            {
                ClearHdrpCustomPassMaterials();
            }
            else
            {
                ClearHdrpCustomPassTracking();
            }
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

            bool keepFragment = pass.State.AlphaToMask || compiled.NeedsFragmentInDepth;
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
