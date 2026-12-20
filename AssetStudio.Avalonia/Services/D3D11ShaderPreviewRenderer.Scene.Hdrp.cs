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
                ExtractFrustumPlanes6(in frame.ViewProj, IsReversedZProjection(in frame.RenderProjection), frustumPlanes);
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
                if (!TryProjectBoxToNdc(mesh.LocalMin, mesh.LocalMax, in mvp, reversedZ, zClip: true,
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
            if (!TryProjectBoxToNdc(low, high, in frame.ViewProj, reversedZ, zClip,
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

        private static bool TryProjectBoxToNdc(
            Vec3 low, Vec3 high, in System.Numerics.Matrix4x4 matrix, bool reversedZ, bool zClip,
            out float minX, out float maxX, out float minY, out float maxY, out float minZ, out float maxZ)
        {
            if (!IsFiniteVec3(low) || !IsFiniteVec3(high))
            {
                minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                return true;
            }

            var extent = high - low;
            var c0 = Vec4.Transform(new Vec4(low, 1f), matrix);
            var dx = new Vec4(matrix.M11, matrix.M12, matrix.M13, matrix.M14) * extent.X;
            var dy = new Vec4(matrix.M21, matrix.M22, matrix.M23, matrix.M24) * extent.Y;
            var dz = new Vec4(matrix.M31, matrix.M32, matrix.M33, matrix.M34) * extent.Z;

            Span<Vec4> corners = stackalloc Vec4[8];
            corners[0] = c0;
            corners[1] = c0 + dx;
            corners[2] = c0 + dy;
            corners[3] = corners[2] + dx;
            corners[4] = c0 + dz;
            corners[5] = corners[4] + dx;
            corners[6] = corners[4] + dy;
            corners[7] = corners[6] + dx;

            int outMask = 0x7F;
            bool anyNearCross = false;
            for (int i = 0; i < 8; i++)
            {
                var c = corners[i];
                if (!IsFiniteVec4(c))
                {
                    minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                    return true;
                }

                int m = 0;
                if (c.X < -c.W) m |= 1;
                if (c.X > c.W) m |= 2;
                if (c.Y < -c.W) m |= 4;
                if (c.Y > c.W) m |= 8;
                if (c.W <= 0f) m |= 16;
                if (c.Z < 0f) m |= 32;
                if (c.Z > c.W) m |= 64;
                outMask &= m;

                float nearDist = reversedZ ? (c.W - c.Z) : c.Z;
                if (nearDist < 0f || c.W <= 1e-6f) anyNearCross = true;
            }

            int rejectMask = zClip ? 0x7F : 0x1F;
            if ((outMask & rejectMask) != 0)
            {
                minX = maxX = minY = maxY = minZ = maxZ = 0f;
                return false;
            }

            minX = float.PositiveInfinity; maxX = float.NegativeInfinity;
            minY = float.PositiveInfinity; maxY = float.NegativeInfinity;
            minZ = float.PositiveInfinity; maxZ = float.NegativeInfinity;

            if (!anyNearCross)
            {
                for (int i = 0; i < 8; i++)
                {
                    var c = corners[i];
                    float invW = 1f / c.W;
                    AccumulateNdc(c.X * invW, c.Y * invW, c.Z * invW,
                        ref minX, ref maxX, ref minY, ref maxY, ref minZ, ref maxZ);
                }
            }
            else
            {
                if (!zClip)
                {
                    minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                    return true;
                }

                int kept = 0;
                for (int i = 0; i < 8; i++)
                {
                    var c = corners[i];
                    float d = reversedZ ? (c.W - c.Z) : c.Z;
                    if (d >= 0f)
                    {
                        if (c.W <= 1e-6f)
                        {
                            minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                            return true;
                        }
                        float invW = 1f / c.W;
                        AccumulateNdc(c.X * invW, c.Y * invW, c.Z * invW,
                            ref minX, ref maxX, ref minY, ref maxY, ref minZ, ref maxZ);
                        kept++;
                    }
                }

                ReadOnlySpan<byte> edges =
                [
                    0, 1, 2, 3, 4, 5, 6, 7,
                    0, 2, 1, 3, 4, 6, 5, 7,
                    0, 4, 1, 5, 2, 6, 3, 7
                ];
                for (int e = 0; e < 24; e += 2)
                {
                    var a = corners[edges[e]];
                    var b = corners[edges[e + 1]];
                    double da = reversedZ ? ((double)a.W - a.Z) : a.Z;
                    double db = reversedZ ? ((double)b.W - b.Z) : b.Z;
                    if ((da < 0.0) != (db < 0.0))
                    {
                        double t = da / (da - db);
                        double s = 1.0 - t;
                        double pw = a.W * s + b.W * t;
                        if (pw <= 1e-6 || !double.IsFinite(pw))
                        {
                            minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                            return true;
                        }
                        double invW = 1.0 / pw;
                        float nx = (float)((a.X * s + b.X * t) * invW);
                        float ny = (float)((a.Y * s + b.Y * t) * invW);
                        float nz = (float)((a.Z * s + b.Z * t) * invW);
                        if (!float.IsFinite(nx) || !float.IsFinite(ny) || !float.IsFinite(nz))
                        {
                            minX = -1f; maxX = 1f; minY = -1f; maxY = 1f; minZ = 0f; maxZ = 1f;
                            return true;
                        }
                        AccumulateNdc(nx, ny, nz, ref minX, ref maxX, ref minY, ref maxY, ref minZ, ref maxZ);
                        kept++;
                    }
                }

                if (kept == 0)
                {
                    minX = maxX = minY = maxY = minZ = maxZ = 0f;
                    return false;
                }
            }

            if (maxX < -1f || minX > 1f || maxY < -1f || minY > 1f)
            {
                return false;
            }
            if (zClip && (reversedZ ? maxZ < 0f : minZ > 1f))
            {
                return false;
            }

            minX = MathF.Max(-1f, minX);
            maxX = MathF.Min(1f, maxX);
            minY = MathF.Max(-1f, minY);
            maxY = MathF.Min(1f, maxY);
            minZ = Math.Clamp(minZ, 0f, 1f);
            maxZ = Math.Clamp(maxZ, 0f, 1f);
            return true;

            static void AccumulateNdc(float nx, float ny, float nz,
                ref float loX, ref float hiX, ref float loY, ref float hiY, ref float loZ, ref float hiZ)
            {
                if (nx < loX) loX = nx;
                if (nx > hiX) hiX = nx;
                if (ny < loY) loY = ny;
                if (ny > hiY) hiY = ny;
                if (nz < loZ) loZ = nz;
                if (nz > hiZ) hiZ = nz;
            }

            static bool IsFiniteVec3(Vec3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
            static bool IsFiniteVec4(Vec4 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z) && float.IsFinite(v.W);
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

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct HdrpGpuLight(
            Vec4 PositionRange,
            Vec4 ColorLayers,
            Vec4 ForwardAngle,
            Vec4 Attenuation,
            Vec4 ShadowTintDimmer,
            Vec4 ShadowMeta,
            Vec4 RightIesCut,
            Vec4 UpCookieMode,
            Vec4 Size,
            Vec4 CookieScaleOffset);
        private readonly record struct PreparedHdrpLight(
            int SourceIndex,
            int GpuLightType,
            Vec3 PositionOrNegForward,
            Vec3 BoundCenterLH,
            float BoundRadius,
            Vec3 LinearColorIntensity,
            Vec4 ForwardAngleScale,
            Vec4 Attenuation,
            Vec4 RightIesCut,
            Vec4 UpCookieMode,
            Vec4 Size,
            Vec4 CookieScaleOffset,
            float Range,
            float Scale,
            float FadeDistance,
            float FadeDistanceSq,
            float InnerFadeSq,
            float InvFadeBand,
            float LayersBits,
            bool IsDirectional,
            bool HasFade);
        private HdrpGpuLight[] _hdrpLights = [];
        private int[] _hdrpVisibleLightSourceIndices = [];
        private int _hdrpVisibleLightCount;
        private int _hdrpVisibleTileCount;
        private long _hdrpTilesPreparedFrameId;
        private long _hdrpTileCookieVersion = -1;
        private long _hdrpLightTileVersion;
        private PreparedHdrpLight[] _hdrpPreparedLights = [];
        private int _hdrpPreparedLightCount;
        private uint[] _hdrpTileMasks = [];
        private GpuBufferHandle _hdrpLightBuffer, _hdrpTileBuffer;
        private int _hdrpLightBufferBytes, _hdrpTileBufferBytes;
        private (Mat4 ViewProjection, Vec3 Eye, int Width, int Height, bool ShadowsActive, long CookieVersion) _hdrpTileCamera;
        private Scene3DLightInfo[]? _hdrpTileLights;
        private uint _hdrpTileWords;
        private GpuBufferHandle _hdrpDirectionalLightsBuffer;
        private int _hdrpDirectionalLightsBufferBytes;
        private GpuBufferHandle _hdrpDirectionalLightsBuffer176;
        private int _hdrpDirectionalLightsBuffer176Bytes;
        private byte[] _hdrpDirectionalLightsScratch = [];
        private byte[] _hdrpDirectionalLightsScratch176 = [];
        private long _hdrpDirectionalLightsVersion;
        private long _hdrpDirectionalLights176Version = -1;
        private uint _hdrpDirectionalLightCount;
        private bool _hdrpDirectionalLightsInitialized;
        private bool _hdrpDirectionalCachedUseSceneLights;
        private Scene3DLightInfo? _hdrpDirectionalCachedMainLight;
        private Scene3DLightInfo[]? _hdrpDirectionalCachedAdditionalLights;
        private Vec3 _hdrpDirectionalCachedFallbackDirLH;
        private Vec3 _hdrpDirectionalCachedFallbackColorLinear;
        private bool _hdrpDirectionalCachedShadowActive;
        private int _hdrpDirectionalCachedShadowIndex;
        private float _hdrpDirectionalCachedShadowDimmer;
        private Vec3 _hdrpDirectionalCachedShadowTintLinear;
        private float _hdrpDirectionalCachedShadowPenumbraTint;

        private GpuBufferHandle _hdrpForwardLightDatasBuffer;
        private int _hdrpForwardLightDatasBufferBytes;
        private byte[] _hdrpForwardLightDatasScratch = [];
        private long _hdrpForwardLightDatasVersion = -1;

        // On-demand 2D Light Cookie Atlas (1024x1024, 6 mips, up to 16 256x256 tiles; 0 GPU cost if unused)
        private const int HdrpCookieAtlasSize = 1024;
        private const int HdrpCookieTileSize = 256;
        private const int HdrpCookieGridDim = HdrpCookieAtlasSize / HdrpCookieTileSize;
        private const int HdrpMaxCookies = HdrpCookieGridDim * HdrpCookieGridDim;
        private const int HdrpCookieMipCount = 6;
        private readonly Dictionary<string, Vec4> _hdrpCookieTiles = new(StringComparer.OrdinalIgnoreCase);
        private int _hdrpCookieNextSlot;
        private long _hdrpCookieAtlasVersion;
        private GpuTextureHandle _hdrpCookieAtlas;
        private GpuTextureHandle _hdrpCookieScratchA;
        private GpuTextureHandle _hdrpCookieScratchB;
        private GpuTextureHandle _hdrpWhite2D;
        private GpuGraphicsPipelineHandle _hdrpCookieBlit2DPipeline;
        private GpuGraphicsPipelineHandle _hdrpCookieBlitCubeOctPipeline;
        private GpuGraphicsPipelineHandle _hdrpCookieDownsamplePipeline;
        private GpuBufferHandle _hdrpCookieCb;
        private bool _hdrpCookieResourcesInitialized;

        public void SetHdrpLightCookies(IReadOnlyDictionary<string, ShaderPreviewTexture>? cookies)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using (_device.EnterContextScope())
            {
                _hdrpCookieTiles.Clear();
                _hdrpCookieNextSlot = 0;

                if (cookies is { Count: > 0 })
                {
                    foreach (var (key, texture) in cookies)
                    {
                        if (string.IsNullOrWhiteSpace(key) || texture == null) continue;
                        AddHdrpLightCookieLocked(key, texture);
                    }
                }

                _hdrpCookieAtlasVersion++;
            }
        }

        public void AddHdrpLightCookie(string assetUniqueId, ShaderPreviewTexture texture)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(assetUniqueId) || texture == null)
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                if (AddHdrpLightCookieLocked(assetUniqueId, texture))
                {
                    _hdrpCookieAtlasVersion++;
                }
            }
        }

        private bool AddHdrpLightCookieLocked(string key, ShaderPreviewTexture texture)
        {
            if (_hdrpCookieTiles.ContainsKey(key) || _hdrpCookieNextSlot >= HdrpMaxCookies)
            {
                return false;
            }
            if (texture.Dimension is not (ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Cube))
            {
                return false;
            }

            EnsureHdrpCookieResources();
            var srcGpu = GetOrUploadSharedTexture(texture, $"__hdrp_cookie_{key}");
            if (!srcGpu.Image.IsValid)
            {
                return false;
            }

            int slot = _hdrpCookieNextSlot++;
            int tileX = (slot % HdrpCookieGridDim) * HdrpCookieTileSize;
            int tileY = (slot / HdrpCookieGridDim) * HdrpCookieTileSize;
            bool alphaOnly = texture.Format == PreviewTextureFormat.A8Unorm;
            bool isCube = texture.Dimension == ShaderPreviewTextureDimension.Cube;

            _device.ClearBindings();

            // 1. Decode/project source cookie into 256x256 scratchA.
            var blitParams = new Vec4(alphaOnly ? 1f : 0f, 1f, 1f, 0f);
            _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [blitParams]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpCookieScratchA,
                DepthTarget: default,
                Pipeline: isCube ? _hdrpCookieBlitCubeOctPipeline : _hdrpCookieBlit2DPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: HdrpCookieTileSize,
                ViewportHeight: HdrpCookieTileSize));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srcGpu.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // 2. Copy scratchA -> cookie atlas mip 0 at tile rect.
            var copyParams = new Vec4(0f, 1f, 1f, 0f);
            _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [copyParams]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpCookieAtlas,
                DepthTarget: default,
                Pipeline: _hdrpCookieBlit2DPipeline,
                ViewportX: tileX,
                ViewportY: tileY,
                ViewportWidth: HdrpCookieTileSize,
                ViewportHeight: HdrpCookieTileSize,
                RenderTargetArraySlice: -1,
                RenderTargetMipSlice: 0));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieScratchA);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // 3. Ping-pong tile-clamped 4-tap downsample into mips 1..5 (zero cross-tile bleed, zero SRV/RTV hazard).
            GpuTextureHandle srcTex = _hdrpCookieScratchA;
            int srcTexDim = HdrpCookieTileSize;
            GpuTextureHandle dstTex = _hdrpCookieScratchB;
            int dstTexDim = HdrpCookieTileSize >> 1;
            int activeDim = HdrpCookieTileSize;

            for (int mip = 1; mip < HdrpCookieMipCount; mip++)
            {
                int nextDim = Math.Max(1, HdrpCookieTileSize >> mip);
                float maxU = activeDim / (float)srcTexDim;
                float halfTexel = 0.5f / srcTexDim;
                var downParams = new Vec4(maxU, maxU, halfTexel, halfTexel);
                _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [downParams]);

                // Write atlas mip directly from srcTex.
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpCookieAtlas,
                    DepthTarget: default,
                    Pipeline: _hdrpCookieDownsamplePipeline,
                    ViewportX: tileX >> mip,
                    ViewportY: tileY >> mip,
                    ViewportWidth: nextDim,
                    ViewportHeight: nextDim,
                    RenderTargetArraySlice: -1,
                    RenderTargetMipSlice: mip));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srcTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();

                if (mip + 1 < HdrpCookieMipCount)
                {
                    // Also populate dstTex so next mip reads it cleanly.
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: dstTex,
                        DepthTarget: default,
                        Pipeline: _hdrpCookieDownsamplePipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: nextDim,
                        ViewportHeight: nextDim));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srcTex);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                    _device.DrawVertices(3);
                    _device.ClearBindings();

                    (srcTex, dstTex) = (dstTex, srcTex);
                    (srcTexDim, dstTexDim) = (dstTexDim, srcTexDim);
                    activeDim = nextDim;
                }
            }

            const float invAtlas = 1f / HdrpCookieAtlasSize;
            float tileScale = HdrpCookieTileSize * invAtlas;
            _hdrpCookieTiles[key] = new Vec4(tileScale, tileScale, tileX * invAtlas, tileY * invAtlas);
            return true;
        }

        private void EnsureHdrpCookieResources()
        {
            EnsureCubemapBakeResources();
            if (_hdrpCookieResourcesInitialized)
            {
                return;
            }

            _hdrpCookieAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpCookieAtlasSize,
                Height: HdrpCookieAtlasSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                MipLevels: HdrpCookieMipCount,
                ArraySize: 1));
            _hdrpCookieScratchA = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpCookieTileSize,
                Height: HdrpCookieTileSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                MipLevels: 1,
                ArraySize: 1));
            _hdrpCookieScratchB = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpCookieTileSize >> 1,
                Height: HdrpCookieTileSize >> 1,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                MipLevels: 1,
                ArraySize: 1));

            var fsState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false };
            var fsVs = SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs);
            _hdrpCookieBlit2DPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: HdrpDeferredLighting.CookieBlit2DFragment.Value,
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpCookieBlitCubeOctPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: HdrpDeferredLighting.CookieBlitCubeOctFragment.Value,
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpCookieDownsamplePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: HdrpDeferredLighting.CookieDownsampleFragment.Value,
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpCookieCb = _device.CreateBuffer<Vec4>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpCookieResourcesInitialized = true;
        }

        private GpuTextureHandle EnsureHdrpWhite2D()
        {
            if (_hdrpWhite2D.IsValid)
            {
                return _hdrpWhite2D;
            }

            var white = SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]);
            _hdrpWhite2D = GetOrUploadSharedTexture(white, "__hdrp_white_2d").Image;
            return _hdrpWhite2D;
        }

        private bool TryResolveHdrpCookieRect(Scene3DAssetRef? maybeRef, out Vec4 scaleOffset)
        {
            if (maybeRef is { IsValid: true } cookieRef && _hdrpCookieTiles.Count > 0)
            {
                if (_hdrpCookieTiles.TryGetValue(cookieRef.EffectiveUniqueId, out scaleOffset))
                {
                    return true;
                }
                string fallbackKey = $"{cookieRef.SourceFileName}#{cookieRef.PathId}";
                if (_hdrpCookieTiles.TryGetValue(fallbackKey, out scaleOffset))
                {
                    return true;
                }
            }

            scaleOffset = default;
            return false;
        }

        private GpuBufferHandle GetOrUpdateHdrpDirectionalLightsBuffer(int declaredStride)
        {
            if (declaredStride != HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17)
            {
                return _hdrpDirectionalLightsBuffer;
            }

            if (_hdrpDirectionalLightsBuffer176.IsValid && _hdrpDirectionalLights176Version == _hdrpDirectionalLightsVersion)
            {
                return _hdrpDirectionalLightsBuffer176;
            }

            const int stride176 = HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17;
            int count = (int)_hdrpDirectionalLightCount;
            int uploadBytes = Math.Max(1, count) * stride176;
            if (_hdrpDirectionalLightsScratch176.Length < uploadBytes)
            {
                _hdrpDirectionalLightsScratch176 = new byte[uploadBytes];
            }

            if (count == 0)
            {
                _hdrpDirectionalLightsScratch176.AsSpan(0, stride176).Clear();
            }
            else if (_hdrpDirectionalCachedUseSceneLights)
            {
                int slot = 0;
                if (_hdrpDirectionalCachedMainLight is { Kind: LightType.Directional, IsRealtimeContributor: true } mainLight)
                {
                    WriteSceneDirectionalLightWithStride(
                        _hdrpDirectionalLightsScratch176.AsSpan(slot++ * stride176, stride176),
                        mainLight,
                        shadowIndex: _hdrpDirectionalCachedShadowIndex,
                        shadowTintLinear: _hdrpDirectionalCachedShadowTintLinear,
                        shadowDimmer: _hdrpDirectionalCachedShadowDimmer,
                        penumbraTint: _hdrpDirectionalCachedShadowPenumbraTint);
                }
                var addLights = _hdrpDirectionalCachedAdditionalLights;
                if (addLights != null)
                {
                    for (int i = 0; i < addLights.Length && slot < count; i++)
                    {
                        var l = addLights[i];
                        if (l.Kind == LightType.Directional && l.IsRealtimeContributor)
                        {
                            WriteSceneDirectionalLightWithStride(
                                _hdrpDirectionalLightsScratch176.AsSpan(slot++ * stride176, stride176),
                                l,
                                shadowIndex: -1,
                                shadowTintLinear: default,
                                shadowDimmer: 0f,
                                penumbraTint: 0f);
                        }
                    }
                }
            }
            else
            {
                HdrpRenderPipelineProvider.WriteDirectionalLightDataHdrp17(
                    _hdrpDirectionalLightsScratch176.AsSpan(0, stride176),
                    forwardLH: -_hdrpDirectionalCachedFallbackDirLH,
                    linearColorIntensity: _hdrpDirectionalCachedFallbackColorLinear,
                    lightLayers: uint.MaxValue,
                    affectDiffuse: true,
                    affectSpecular: true,
                    shadowIndex: _hdrpDirectionalCachedShadowIndex,
                    shadowTintLinear: _hdrpDirectionalCachedShadowTintLinear,
                    shadowDimmer: _hdrpDirectionalCachedShadowDimmer,
                    penumbraTint: _hdrpDirectionalCachedShadowPenumbraTint);
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpDirectionalLightsBuffer176,
                ref _hdrpDirectionalLightsBuffer176Bytes,
                _hdrpDirectionalLightsScratch176.AsSpan(0, uploadBytes),
                stride176);
            _hdrpDirectionalLights176Version = _hdrpDirectionalLightsVersion;
            return _hdrpDirectionalLightsBuffer176;
        }

        private GpuBufferHandle GetOrUpdateHdrpForwardLightDatasBuffer(SceneFrameContext frameCtx)
        {
            if (_hdrpTilesPreparedFrameId != frameCtx.FrameId)
            {
                PrepareHdrpLightTiles(frameCtx);
            }
            if (_hdrpForwardLightDatasBuffer.IsValid && _hdrpForwardLightDatasVersion == _hdrpLightTileVersion)
            {
                return _hdrpForwardLightDatasBuffer;
            }

            const int stride = HdrpRenderPipelineProvider.PunctualLightDataStride;
            int count = _hdrpVisibleLightCount;
            int uploadBytes = Math.Max(1, count) * stride;
            if (_hdrpForwardLightDatasScratch.Length < uploadBytes)
            {
                _hdrpForwardLightDatasScratch = new byte[uploadBytes];
            }

            if (count == 0)
            {
                _hdrpForwardLightDatasScratch.AsSpan(0, stride).Clear();
            }
            else
            {
                for (int i = 0; i < count; i++)
                {
                    ref readonly var gl = ref _hdrpLights[i];
                    int lightType = unchecked((int)BitConverter.SingleToUInt32Bits(gl.ShadowMeta.Y));
                    int shadowIdx = unchecked((int)BitConverter.SingleToUInt32Bits(gl.ShadowMeta.X));
                    uint layers = BitConverter.SingleToUInt32Bits(gl.ColorLayers.W);
                    uint lobes = BitConverter.SingleToUInt32Bits(gl.Attenuation.W);
                    int cookieMode = unchecked((int)BitConverter.SingleToUInt32Bits(gl.UpCookieMode.W));
                    bool isArea = lightType is HdrpRenderPipelineProvider.HdrpLightTypeTube
                        or HdrpRenderPipelineProvider.HdrpLightTypeRectangle
                        or HdrpRenderPipelineProvider.HdrpLightTypeDisc;

                    HdrpRenderPipelineProvider.WritePunctualLightData(
                        _hdrpForwardLightDatasScratch.AsSpan(i * stride, stride),
                        lightType: lightType,
                        positionRWS: new Vec3(gl.PositionRange.X, gl.PositionRange.Y, gl.PositionRange.Z),
                        forwardLH: new Vec3(gl.ForwardAngle.X, gl.ForwardAngle.Y, gl.ForwardAngle.Z),
                        linearColorIntensity: new Vec3(gl.ColorLayers.X, gl.ColorLayers.Y, gl.ColorLayers.Z),
                        range: gl.ShadowMeta.W,
                        lightLayers: layers,
                        angleScale: gl.ForwardAngle.W,
                        angleOffset: gl.Attenuation.X,
                        rangeAttenuationScale: MathF.Max(0f, gl.PositionRange.W),
                        rangeAttenuationBias: gl.Attenuation.Y,
                        radiusSq: gl.Attenuation.Z,
                        affectDiffuse: (lobes & 1u) != 0u,
                        affectSpecular: (lobes & 2u) != 0u,
                        shadowIndex: shadowIdx,
                        shadowTintLinear: new Vec3(gl.ShadowTintDimmer.X, gl.ShadowTintDimmer.Y, gl.ShadowTintDimmer.Z),
                        shadowDimmer: gl.ShadowTintDimmer.W,
                        penumbraTint: gl.ShadowMeta.Z,
                        rightLH: new Vec3(gl.RightIesCut.X, gl.RightIesCut.Y, gl.RightIesCut.Z),
                        upLH: new Vec3(gl.UpCookieMode.X, gl.UpCookieMode.Y, gl.UpCookieMode.Z),
                        size: isArea ? gl.Size : null,
                        cookieMode: cookieMode,
                        cookieScaleOffset: gl.CookieScaleOffset,
                        iesCut: gl.RightIesCut.W);
                }
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpForwardLightDatasBuffer,
                ref _hdrpForwardLightDatasBufferBytes,
                _hdrpForwardLightDatasScratch.AsSpan(0, uploadBytes),
                stride);
            _hdrpForwardLightDatasVersion = _hdrpLightTileVersion;
            return _hdrpForwardLightDatasBuffer;
        }

        private void WriteSceneDirectionalLightWithStride(
            Span<byte> dest,
            Scene3DLightInfo light,
            int shadowIndex,
            Vec3 shadowTintLinear,
            float shadowDimmer,
            float penumbraTint)
        {
            var forward = light.EffectiveDirectionRH;
            forward.X = -forward.X;
            var linearColor = SrgbVectorToLinear(light.EffectiveColorRgb) * light.Intensity;
            int cookieMode = 0;
            Vec4 cookieRect = default;
            if (TryResolveHdrpCookieRect(light.Hdrp?.CookieTextureRef, out var resolvedRect))
            {
                cookieRect = resolvedRect;
                cookieMode = light.Hdrp is { CookieMode: > 0 } hd ? hd.CookieMode : 2;
            }
            HdrpRenderPipelineProvider.WriteDirectionalLightData(
                dest,
                forwardLH: forward,
                linearColorIntensity: linearColor,
                lightLayers: light.RenderingLayerMask,
                affectDiffuse: light.Hdrp?.AffectDiffuse ?? true,
                affectSpecular: light.Hdrp?.AffectSpecular ?? true,
                shadowIndex: shadowIndex,
                shadowTintLinear: shadowTintLinear,
                shadowDimmer: shadowDimmer,
                penumbraTint: penumbraTint,
                shadowMaskChannel: light.Hdrp?.ShadowMaskChannel ?? light.OcclusionMaskChannel,
                cookieMode: cookieMode,
                cookieScaleOffset: cookieRect);
        }

        private void PrepareHdrpDirectionalLights(SceneFrameContext frame)
        {
            var lighting = frame.SceneLighting;
            bool useSceneLights = lighting is { UseSceneLights: true };
            var mainLight = useSceneLights ? lighting!.MainLightInfo : null;
            var additionalLights = useSceneLights ? lighting!.AdditionalLights : null;
            int additionalCount = additionalLights?.Count ?? 0;
            var fallbackDirLH = useSceneLights ? default : frame.MainLightDirLH;
            var fallbackColor = useSceneLights ? default : frame.MainLightColorLinear;
            bool dirShadowActive = frame.HdrpDirectionalShadowActive;
            int dirShadowIndex = dirShadowActive ? frame.HdrpDirectionalShadowIndex : -1;
            float dirShadowDimmer = dirShadowActive ? frame.HdrpDirectionalShadowDimmer : 0f;
            var dirShadowTint = dirShadowActive ? frame.HdrpDirectionalShadowTintLinear : default;
            float dirShadowPenumbra = dirShadowActive ? frame.HdrpDirectionalShadowPenumbraTint : 0f;

            if (_hdrpDirectionalLightsInitialized
                && _hdrpDirectionalLightsBuffer.IsValid
                && _hdrpDirectionalCachedUseSceneLights == useSceneLights
                && Equals(_hdrpDirectionalCachedMainLight, mainLight)
                && AdditionalLightsEqual(_hdrpDirectionalCachedAdditionalLights, additionalLights, additionalCount)
                && _hdrpDirectionalCachedFallbackDirLH == fallbackDirLH
                && _hdrpDirectionalCachedFallbackColorLinear == fallbackColor
                && _hdrpDirectionalCachedShadowActive == dirShadowActive
                && _hdrpDirectionalCachedShadowIndex == dirShadowIndex
                && _hdrpDirectionalCachedShadowDimmer == dirShadowDimmer
                && _hdrpDirectionalCachedShadowTintLinear == dirShadowTint
                && _hdrpDirectionalCachedShadowPenumbraTint == dirShadowPenumbra)
            {
                frame.HdrpDirectionalLightCount = _hdrpDirectionalLightCount;
                return;
            }

            const int stride = HdrpRenderPipelineProvider.DirectionalLightDataStride;
            int count = 0;
            if (useSceneLights)
            {
                if (mainLight is { Kind: LightType.Directional, IsRealtimeContributor: true })
                {
                    count++;
                }
                for (int i = 0; i < additionalCount; i++)
                {
                    var l = additionalLights![i];
                    if (l.Kind == LightType.Directional && l.IsRealtimeContributor)
                    {
                        count++;
                    }
                }
            }
            else if (fallbackColor.LengthSquared() > 1e-8f)
            {
                count = 1;
            }

            int uploadBytes = Math.Max(1, count) * stride;
            if (_hdrpDirectionalLightsScratch.Length < uploadBytes)
            {
                _hdrpDirectionalLightsScratch = new byte[uploadBytes];
            }

            if (count == 0)
            {
                _hdrpDirectionalLightsScratch.AsSpan(0, stride).Clear();
            }
            else if (useSceneLights)
            {
                int slot = 0;
                if (mainLight is { Kind: LightType.Directional, IsRealtimeContributor: true })
                {
                    WriteSceneDirectionalLight(
                        _hdrpDirectionalLightsScratch.AsSpan(slot++ * stride, stride),
                        mainLight,
                        shadowIndex: dirShadowIndex,
                        shadowTintLinear: dirShadowTint,
                        shadowDimmer: dirShadowDimmer,
                        penumbraTint: dirShadowPenumbra);
                }
                for (int i = 0; i < additionalCount; i++)
                {
                    var l = additionalLights![i];
                    if (l.Kind == LightType.Directional && l.IsRealtimeContributor)
                    {
                        WriteSceneDirectionalLight(
                            _hdrpDirectionalLightsScratch.AsSpan(slot++ * stride, stride),
                            l,
                            shadowIndex: -1,
                            shadowTintLinear: default,
                            shadowDimmer: 0f,
                            penumbraTint: 0f);
                    }
                }
            }
            else
            {
                HdrpRenderPipelineProvider.WriteDirectionalLightData(
                    _hdrpDirectionalLightsScratch.AsSpan(0, stride),
                    forwardLH: -fallbackDirLH,
                    linearColorIntensity: fallbackColor,
                    lightLayers: uint.MaxValue,
                    affectDiffuse: true,
                    affectSpecular: true,
                    shadowIndex: dirShadowIndex,
                    shadowTintLinear: dirShadowTint,
                    shadowDimmer: dirShadowDimmer,
                    penumbraTint: dirShadowPenumbra);
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpDirectionalLightsBuffer,
                ref _hdrpDirectionalLightsBufferBytes,
                _hdrpDirectionalLightsScratch.AsSpan(0, uploadBytes),
                stride);

            _hdrpDirectionalCachedUseSceneLights = useSceneLights;
            _hdrpDirectionalCachedMainLight = mainLight;
            if (additionalCount == 0)
            {
                _hdrpDirectionalCachedAdditionalLights = Array.Empty<Scene3DLightInfo>();
            }
            else
            {
                var snapshot = new Scene3DLightInfo[additionalCount];
                for (int i = 0; i < additionalCount; i++)
                {
                    snapshot[i] = additionalLights![i];
                }
                _hdrpDirectionalCachedAdditionalLights = snapshot;
            }
            _hdrpDirectionalCachedFallbackDirLH = fallbackDirLH;
            _hdrpDirectionalCachedFallbackColorLinear = fallbackColor;
            _hdrpDirectionalCachedShadowActive = dirShadowActive;
            _hdrpDirectionalCachedShadowIndex = dirShadowIndex;
            _hdrpDirectionalCachedShadowDimmer = dirShadowDimmer;
            _hdrpDirectionalCachedShadowTintLinear = dirShadowTint;
            _hdrpDirectionalCachedShadowPenumbraTint = dirShadowPenumbra;
            _hdrpDirectionalLightCount = (uint)count;
            _hdrpDirectionalLightsVersion++;
            _hdrpDirectionalLightsInitialized = true;
            frame.HdrpDirectionalLightCount = _hdrpDirectionalLightCount;

            void WriteSceneDirectionalLight(
                Span<byte> dest,
                Scene3DLightInfo light,
                int shadowIndex,
                Vec3 shadowTintLinear,
                float shadowDimmer,
                float penumbraTint) =>
                WriteSceneDirectionalLightWithStride(dest, light, shadowIndex, shadowTintLinear, shadowDimmer, penumbraTint);
        }

        private void ReleaseHdrpDirectionalLights()
        {
            ReleaseBuffer(_hdrpDirectionalLightsBuffer);
            ReleaseBuffer(_hdrpDirectionalLightsBuffer176);
            ReleaseBuffer(_hdrpForwardLightDatasBuffer);
            ReleaseTexture(_hdrpCookieAtlas);
            ReleaseTexture(_hdrpCookieScratchA);
            ReleaseTexture(_hdrpCookieScratchB);
            ReleaseBuffer(_hdrpCookieCb);
            _hdrpDirectionalLightsBuffer = default;
            _hdrpDirectionalLightsBufferBytes = 0;
            _hdrpDirectionalLightsBuffer176 = default;
            _hdrpDirectionalLightsBuffer176Bytes = 0;
            _hdrpDirectionalLights176Version = -1;
            _hdrpForwardLightDatasBuffer = default;
            _hdrpForwardLightDatasBufferBytes = 0;
            _hdrpForwardLightDatasVersion = -1;
            _hdrpCookieAtlas = default;
            _hdrpCookieScratchA = default;
            _hdrpCookieScratchB = default;
            _hdrpWhite2D = default;
            if (_hdrpCookieBlit2DPipeline.IsValid) _device.DestroyGraphicsPipeline(_hdrpCookieBlit2DPipeline);
            if (_hdrpCookieBlitCubeOctPipeline.IsValid) _device.DestroyGraphicsPipeline(_hdrpCookieBlitCubeOctPipeline);
            if (_hdrpCookieDownsamplePipeline.IsValid) _device.DestroyGraphicsPipeline(_hdrpCookieDownsamplePipeline);
            _hdrpCookieBlit2DPipeline = default;
            _hdrpCookieBlitCubeOctPipeline = default;
            _hdrpCookieDownsamplePipeline = default;
            _hdrpCookieCb = default;
            _hdrpCookieResourcesInitialized = false;
            _hdrpCookieTiles.Clear();
            _hdrpCookieNextSlot = 0;
            _hdrpDirectionalLightCount = 0;
            _hdrpDirectionalLightsInitialized = false;
            _hdrpDirectionalCachedMainLight = null;
            _hdrpDirectionalCachedAdditionalLights = null;
        }

        private void RebuildPreparedHdrpLights(IReadOnlyList<Scene3DLightInfo> source)
        {
            if (_hdrpTileLights?.Length != source.Count) _hdrpTileLights = new Scene3DLightInfo[source.Count];
            if (_hdrpPreparedLights.Length < source.Count)
                _hdrpPreparedLights = new PreparedHdrpLight[checked((int)BitOperations.RoundUpToPowerOf2((uint)source.Count))];

            int preparedCount = 0;
            for (int i = 0; i < source.Count; i++)
            {
                var light = source[i];
                _hdrpTileLights[i] = light;
                if (!light.IsRealtimeContributor) continue;

                var forward = light.EffectiveDirectionRH;
                forward.X = -forward.X;
                forward = NormalizeDirectionOrDefault(forward, new Vec3(0f, -1f, 0f));
                var linearColorIntensity = SrgbVectorToLinear(light.EffectiveColorRgb) * light.Intensity;
                float layersBits = Bits(light.RenderingLayerMask & 0xFFFFu);
                float lobesBits = Bits(HdrpLobes(light.Hdrp));
                float radius = light.Hdrp?.Radius ?? 0f;
                float radiusSq = radius * radius;
                int gpuLightType = light.Hdrp is { } hdType
                    ? hdType.ResolveGpuLightType(light.Kind)
                    : (int)light.Kind switch
                    {
                        1 => HdrpRenderPipelineProvider.HdrpLightTypeDirectional,
                        0 => HdrpRenderPipelineProvider.HdrpLightTypeSpot,
                        2 => HdrpRenderPipelineProvider.HdrpLightTypePoint,
                        3 => HdrpRenderPipelineProvider.HdrpLightTypeRectangle,
                        4 => HdrpRenderPipelineProvider.HdrpLightTypeDisc,
                        5 => HdrpRenderPipelineProvider.HdrpLightTypePyramidSpot,
                        6 => HdrpRenderPipelineProvider.HdrpLightTypeBoxSpot,
                        7 => HdrpRenderPipelineProvider.HdrpLightTypeTube,
                        _ => HdrpRenderPipelineProvider.HdrpLightTypePoint
                    };

                if (gpuLightType == HdrpRenderPipelineProvider.HdrpLightTypeDirectional)
                {
                    _hdrpPreparedLights[preparedCount++] = new(
                        SourceIndex: i,
                        GpuLightType: gpuLightType,
                        PositionOrNegForward: -forward,
                        BoundCenterLH: default,
                        BoundRadius: 0f,
                        LinearColorIntensity: linearColorIntensity,
                        ForwardAngleScale: new(forward, 0f),
                        Attenuation: new(1f, 1f, radiusSq, lobesBits),
                        RightIesCut: new(Vec3.UnitX, 1f),
                        UpCookieMode: new(Vec3.UnitY, 0f),
                        Size: default,
                        CookieScaleOffset: default,
                        Range: 0f,
                        Scale: -1f,
                        FadeDistance: 0f,
                        FadeDistanceSq: 0f,
                        InnerFadeSq: 0f,
                        InvFadeBand: 0f,
                        LayersBits: layersBits,
                        IsDirectional: true,
                        HasFade: false);
                    continue;
                }

                if (!(light.Range > 0f)) continue;
                var position = light.DirectionOrPositionRH;
                position.X = -position.X;
                float bias = 1f;
                bool hasFade = false;
                float fadeDist = 0f, fadeDistSq = 0f, innerFadeSq = 0f, invFadeBand = 0f;
                if (light.Hdrp is { } hd)
                {
                    fadeDist = hd.FadeDistance;
                    if (fadeDist > 0f && float.IsFinite(fadeDist))
                    {
                        hasFade = true;
                        if (fadeDist < 1e18f)
                        {
                            fadeDistSq = fadeDist * fadeDist;
                            float inner = 0.9f * fadeDist;
                            innerFadeSq = inner * inner;
                        }
                        else
                        {
                            fadeDistSq = float.PositiveInfinity;
                            innerFadeSq = 0f;
                        }
                        invFadeBand = 1f / (0.1f * fadeDist);
                    }
                    if (!hd.ApplyRangeAttenuation) bias = 16777216f;
                }

                // Resolve orthonormal light basis (RightLH, UpLH) in Unity LH coordinates with cross(right, up) == +forward.
                Vec3 right = light.Hdrp is { RightLH: var rRaw } && rRaw.LengthSquared() > 1e-8f ? Vec3.Normalize(rRaw) : default;
                Vec3 up = light.Hdrp is { UpLH: var uRaw } && uRaw.LengthSquared() > 1e-8f ? Vec3.Normalize(uRaw) : default;
                if (right.LengthSquared() < 1e-6f || up.LengthSquared() < 1e-6f)
                {
                    var refUp = MathF.Abs(forward.Y) < 0.99f ? Vec3.UnitY : Vec3.UnitZ;
                    right = Vec3.Normalize(Vec3.Cross(refUp, forward));
                    up = Vec3.Normalize(Vec3.Cross(forward, right));
                }
                else if (Vec3.Dot(Vec3.Cross(right, up), forward) < 0f)
                {
                    right = -right;
                }

                float shapeWidth = light.Hdrp is { } hdW && float.IsFinite(hdW.ShapeWidth) && hdW.ShapeWidth > 1e-4f ? hdW.ShapeWidth : 0.5f;
                float shapeHeight = light.Hdrp is { } hdH && float.IsFinite(hdH.ShapeHeight) && hdH.ShapeHeight > 1e-4f ? hdH.ShapeHeight : 0.5f;
                float aspectRatio = light.Hdrp is { } hdA && float.IsFinite(hdA.AspectRatio) && hdA.AspectRatio > 1e-4f ? hdA.AspectRatio : 1f;
                float barnDoorAngle = light.Hdrp is { } hdBda && float.IsFinite(hdBda.BarnDoorAngle) ? Math.Clamp(hdBda.BarnDoorAngle, 0f, 90f) : 90f;
                float barnDoorLen = light.Hdrp is { } hdBdl && float.IsFinite(hdBdl.BarnDoorLength) ? MathF.Max(hdBdl.BarnDoorLength, 0f) : 0.05f;
                float cosBarnDoor = MathF.Cos(barnDoorAngle * (MathF.PI / 180f));
                float iesCut = light.Hdrp is { SpotIesCutoffPercent: > 0f } hdIes && float.IsFinite(hdIes.SpotIesCutoffPercent)
                    ? Math.Clamp(hdIes.SpotIesCutoffPercent * 0.01f, 0.01f, 1f)
                    : 1f;

                bool isRectOrDisc = gpuLightType is HdrpRenderPipelineProvider.HdrpLightTypeRectangle or HdrpRenderPipelineProvider.HdrpLightTypeDisc;
                float scale = isRectOrDisc
                    ? (bias > 1.5f ? 4096f : 1f)
                    : MathF.Sqrt(bias) / (light.Range * light.Range);

                float angleScale = 0f, angleOffset = 1f;
                Vec3 scaledRight = right;
                Vec3 scaledUp = up;
                if (gpuLightType == HdrpRenderPipelineProvider.HdrpLightTypeSpot)
                {
                    float spotDeg = Math.Clamp(light.SpotAngle, 1f, 179f);
                    float outer = MathF.Cos(spotDeg * (MathF.PI / 360f));
                    float inner = MathF.Cos(Math.Clamp(light.InnerSpotAngle, 0f, spotDeg) * (MathF.PI / 360f));
                    angleScale = 1f / MathF.Max(0.0001f, inner - outer);
                    angleOffset = -outer * angleScale;
                    float cotHalf = 1f / MathF.Tan(spotDeg * (MathF.PI / 360f));
                    scaledRight = right * cotHalf;
                    scaledUp = up * cotHalf;
                }
                else if (gpuLightType == HdrpRenderPipelineProvider.HdrpLightTypePyramidSpot)
                {
                    float spotDeg = Math.Clamp(light.SpotAngle, 1f, 179f);
                    float cotHalf = 1f / MathF.Tan(spotDeg * (MathF.PI / 360f));
                    if (aspectRatio >= 1f)
                    {
                        scaledRight = right * (cotHalf / aspectRatio);
                        scaledUp = up * cotHalf;
                    }
                    else
                    {
                        scaledRight = right * cotHalf;
                        scaledUp = up * (cotHalf * aspectRatio);
                    }
                }
                else if (gpuLightType == HdrpRenderPipelineProvider.HdrpLightTypeBoxSpot)
                {
                    scaledRight = right * (2f / shapeWidth);
                    scaledUp = up * (2f / shapeHeight);
                }

                uint cookieMode = 0u;
                Vec4 cookieScaleOffset = default;
                if (TryResolveHdrpCookieRect(light.Hdrp?.CookieTextureRef, out var resolvedCookieRect))
                {
                    cookieScaleOffset = resolvedCookieRect;
                    int reqMode = light.Hdrp?.CookieMode ?? 0;
                    cookieMode = reqMode > 0 ? (uint)reqMode : 1u;
                }

                HdrpLightTiles.ComputeLightBoundingSphere(
                    gpuLightType, position, forward, light.Range, shapeWidth, shapeHeight,
                    out var boundCenter, out float boundRadius);

                _hdrpPreparedLights[preparedCount++] = new(
                    SourceIndex: i,
                    GpuLightType: gpuLightType,
                    PositionOrNegForward: position,
                    BoundCenterLH: boundCenter,
                    BoundRadius: boundRadius,
                    LinearColorIntensity: linearColorIntensity,
                    ForwardAngleScale: new(forward, angleScale),
                    Attenuation: new(angleOffset, bias, radiusSq, lobesBits),
                    RightIesCut: new(scaledRight, iesCut),
                    UpCookieMode: new(scaledUp, Bits(cookieMode)),
                    Size: new(shapeWidth, shapeHeight, cosBarnDoor, barnDoorLen),
                    CookieScaleOffset: cookieScaleOffset,
                    Range: light.Range,
                    Scale: scale,
                    FadeDistance: fadeDist,
                    FadeDistanceSq: fadeDistSq,
                    InnerFadeSq: innerFadeSq,
                    InvFadeBand: invFadeBand,
                    LayersBits: layersBits,
                    IsDirectional: false,
                    HasFade: hasFade);
            }
            _hdrpPreparedLightCount = preparedCount;
            _hdrpTileCookieVersion = _hdrpCookieAtlasVersion;
        }

        private uint PrepareHdrpLightTiles(SceneFrameContext frame)
        {
            if (_hdrpTilesPreparedFrameId == frame.FrameId)
            {
                return _hdrpTileWords;
            }
            return PrepareHdrpLightTilesCore(frame, deferUploadForShadows: false);
        }

        private uint PrepareHdrpLightTilesCore(SceneFrameContext frame, bool deferUploadForShadows)
        {
            if (frame.SceneLighting is not { UseSceneLights: true, AdditionalLights.Count: > 0 } lighting)
            {
                _hdrpTileCamera = default;
                if (_hdrpVisibleLightCount != 0)
                {
                    _hdrpLightTileVersion++;
                }
                _hdrpVisibleLightCount = 0;
                _hdrpVisibleTileCount = 0;
                _hdrpTileWords = 0;
                _hdrpTilesPreparedFrameId = frame.FrameId;
                return 0;
            }

            var source = lighting.AdditionalLights;
            bool shadowsActive = deferUploadForShadows;
            var camera = (frame.ViewProj, frame.Eye, frame.Width, frame.Height, shadowsActive, _hdrpCookieAtlasVersion);
            bool lightsSame = AdditionalLightsEqual(_hdrpTileLights, source, source.Count) && _hdrpTileCookieVersion == _hdrpCookieAtlasVersion;
            if (!deferUploadForShadows && _hdrpTileCamera == camera && lightsSame)
            {
                _hdrpTilesPreparedFrameId = frame.FrameId;
                return _hdrpTileWords;
            }

            _hdrpTileCamera = default;
            if (!lightsSame)
            {
                RebuildPreparedHdrpLights(source);
            }

            var grid = new HdrpLightTiles(frame.Width, frame.Height, in frame.ViewProj);
            int tileCount = grid.Count;
            int count = 0;
            var prepared = _hdrpPreparedLights;
            int preparedCount = _hdrpPreparedLightCount;
            var eye = frame.Eye;
            float noShadowBits = Bits(unchecked((uint)-1));

            for (int i = 0; i < preparedCount; i++)
            {
                ref readonly var light = ref prepared[i];
                var bounds = grid.FullScreen;
                var position = light.PositionOrNegForward;
                float fade = 1f;
                if (!light.IsDirectional)
                {
                    var relative = position - eye;
                    if (light.HasFade)
                    {
                        float distSq = relative.LengthSquared();
                        if (distSq >= light.FadeDistanceSq) continue;
                        if (distSq > light.InnerFadeSq)
                        {
                            fade = Math.Clamp((light.FadeDistance - MathF.Sqrt(distSq)) * light.InvFadeBand, 0f, 1f);
                            if (fade == 0f) continue;
                        }
                    }
                    if (!grid.TryProject(light.BoundCenterLH, light.BoundRadius, out bounds)) continue;
                    position = relative;
                }
                int wordOffset = checked((count >> 5) * tileCount);
                if ((count & 31) == 0)
                {
                    EnsureCapacity(ref _hdrpTileMasks, checked(wordOffset + tileCount));
                    Array.Clear(_hdrpTileMasks, wordOffset, tileCount);
                }
                grid.Include(_hdrpTileMasks.AsSpan(wordOffset, tileCount), bounds, 1u << (count & 31));
                EnsureCapacity(ref _hdrpLights, count + 1);
                EnsureCapacity(ref _hdrpVisibleLightSourceIndices, count + 1);
                _hdrpVisibleLightSourceIndices[count] = light.SourceIndex;
                _hdrpLights[count++] = new(
                    PositionRange: new(position, light.Scale),
                    ColorLayers: new(fade == 1f ? light.LinearColorIntensity : light.LinearColorIntensity * fade, light.LayersBits),
                    ForwardAngle: light.ForwardAngleScale,
                    Attenuation: light.Attenuation,
                    ShadowTintDimmer: default,
                    ShadowMeta: new(noShadowBits, Bits((uint)light.GpuLightType), 0f, light.Range),
                    RightIesCut: light.RightIesCut,
                    UpCookieMode: light.UpCookieMode,
                    Size: light.Size,
                    CookieScaleOffset: light.CookieScaleOffset);
            }

            int wordCount = (count + 31) / 32;
            _hdrpVisibleLightCount = count;
            _hdrpVisibleTileCount = tileCount;
            _hdrpTileWords = (uint)wordCount;
            _hdrpTilesPreparedFrameId = frame.FrameId;
            if (!deferUploadForShadows)
            {
                UploadHdrpLightTileBuffers(count, wordCount, tileCount);
                _hdrpTileCamera = camera;
            }
            return _hdrpTileWords;

            static void EnsureCapacity<T>(ref T[] storage, int length)
            {
                if (length > storage.Length)
                    Array.Resize(ref storage, checked((int)BitOperations.RoundUpToPowerOf2((uint)length)));
            }
        }

        private void UploadHdrpLightTileBuffers(int lightCount, int wordCount, int tileCount)
        {
            if (lightCount != 0)
            {
                UploadOrResizeMutableStructuredBuffer(ref _hdrpLightBuffer, ref _hdrpLightBufferBytes,
                    MemoryMarshal.AsBytes(_hdrpLights.AsSpan(0, lightCount)), Marshal.SizeOf<HdrpGpuLight>());
                UploadOrResizeMutableStructuredBuffer(ref _hdrpTileBuffer, ref _hdrpTileBufferBytes,
                    MemoryMarshal.AsBytes(_hdrpTileMasks.AsSpan(0, checked(wordCount * tileCount))), sizeof(uint));
            }
            _hdrpLightTileVersion++;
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

        // --- HDRP 14 Volume Sky, Dynamic Exposure, IBL & Color Grading ---

        private const int HdrpProcSkySize = 64;
        private const int HdrpSkyStripFaceSize = 16;

        private readonly record struct HdrpSkyCacheKey(
            Scene3DHdrpSkyType SkyType,
            long SkyCubemapsGeneration,
            string HdriCubemapId,
            EvaluatedHdrpSkyBase SkyBase,
            EvaluatedHdrpPhysicallyBasedSky PhysicallyBased,
            EvaluatedHdrpGradientSky Gradient,
            Vec3 SunDirLH,
            Vec3 SunColorLinear);

        private readonly Dictionary<string, ShaderPreviewRenderer.GpuTexture> _hdrpSkyCubemaps = new(StringComparer.OrdinalIgnoreCase);
        private long _hdrpSkyCubemapsGeneration;
        private GpuTextureHandle _hdrpExposureTexture;
        private GpuSamplerHandle _hdrpPointClampSampler;
        private float _hdrpExposureLastValue = float.NaN;
        private GpuTextureHandle _hdrpBlackCube;

        private GpuTextureHandle _hdrpSkyProcRawCube;
        private GpuTextureHandle _hdrpSkyHdriRawCube;
        private GpuTextureHandle _hdrpSkyCube;
        private GpuTextureHandle _hdrpSkyCubeArray;
        private GpuTextureHandle _hdrpSkyStripTarget;
        private GpuGraphicsPipelineHandle _hdrpSkyCopyPipeline;
        private GpuGraphicsPipelineHandle _hdrpSkyStripPipeline;
        private GpuGraphicsPipelineHandle _hdrpSkyBackdropPipeline;
        private GpuGraphicsPipelineHandle _hdrpSkyBackdropDepthPipeline;
        private GpuBufferHandle _hdrpSkyCopyCb;
        private GpuBufferHandle _hdrpSkyStripCb;
        private GpuBufferHandle _hdrpSkyBackdropCb;
        private bool _hdrpSkyResourcesInitialized;
        private HdrpSkyCacheKey _hdrpSkyCacheKey;
        private bool _hdrpSkyBaked;
        private UnityShaderShVectors _hdrpSkySh;
        private GpuTextureHandle _hdrpStudioCube;
        private GpuTextureHandle _hdrpStudioCubeArray;
        private UnityShaderShVectors _hdrpStudioSh;
        private bool _hdrpStudioBaked;
        private Half[]? _hdrpSkyCpuFaceScratch;
        private readonly Dictionary<(GpuTextureHandle Source, bool Rgbm, bool Octahedral), GpuTextureHandle> _hdrpPrefilteredProbes = new();

        // Spatial Box-Projected Multi-Probe Reflections (8-slot LRU TextureCubeArray + StructuredBuffer)
        private const int HdrpMaxActiveProbes = 8;
        private const int HdrpProbeFaceSize = SkyboxCubemapSize;
        private const int HdrpProbeMipCount = 7;
        private const int HdrpProbePadding = 16; // One texel on either side at mip 3.
        private static ReadOnlySpan<int> HdrpProbeSamples => [1, 21, 34, 55, 89, 89, 89];

        [StructLayout(LayoutKind.Sequential)]
        private struct HdrpGpuReflectionProbe
        {
            public Vec4 CapturePosRWS_Multiplier;
            public Vec4 InfPosRWS_Weight;
            public Vec4 Right_InfExtX;
            public Vec4 Up_InfExtY;
            public Vec4 Forward_InfExtZ;
            public Vec4 BlendPos_SliceIdx;
            public Vec4 BlendNeg_Flags;
            public Vec4 ProxyExt_MinProjDist;
            public uint Layers;
            public float MaxMip;
            public uint Pad0;
            public uint Pad1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HdrpProbeFilterCb
        {
            public uint FaceIndex;
            public uint SampleCount;
            public float DecodeScale;
            public float DecodeExponent;
            public float ProjectionScale;
            public Vec3 Padding;
        }

        private readonly record struct HdrpProbeCandidate(
            int ProbeIndex,
            Scene3DReflectionProbeInfo Info,
            CompiledReflectionProbe Compiled,
            Vec3 InfCenterLH,
            Vec3 RightLH,
            Vec3 UpLH,
            Vec3 ForwardLH,
            Vec3 InfExtents,
            bool ContainsEye,
            float Volume,
            float DistSq);

        private static readonly Comparison<HdrpProbeCandidate> HdrpProbeRankComparison = static (a, b) =>
        {
            int c = b.ContainsEye.CompareTo(a.ContainsEye);
            if (c != 0) return c;
            c = b.Info.Importance.CompareTo(a.Info.Importance);
            if (c != 0) return c;
            c = a.Volume.CompareTo(b.Volume);
            if (c != 0) return c;
            c = a.DistSq.CompareTo(b.DistSq);
            return c != 0 ? c : a.ProbeIndex.CompareTo(b.ProbeIndex);
        };

        private static readonly Comparison<HdrpProbeCandidate> HdrpProbeEvalOrderComparison = static (a, b) =>
        {
            int c = b.Info.Importance.CompareTo(a.Info.Importance);
            if (c != 0) return c;
            c = a.Volume.CompareTo(b.Volume);
            if (c != 0) return c;
            c = a.DistSq.CompareTo(b.DistSq);
            return c != 0 ? c : a.ProbeIndex.CompareTo(b.ProbeIndex);
        };
        private static readonly IComparer<HdrpProbeCandidate> HdrpProbeEvalOrderComparer =
            Comparer<HdrpProbeCandidate>.Create(HdrpProbeEvalOrderComparison);

        private GpuTextureHandle _hdrpActiveProbeCubeArray;
        private GpuTextureHandle _hdrpBlackCubeArray;
        private GpuBufferHandle _hdrpActiveProbesBuffer;
        private int _hdrpActiveProbesBufferBytes;
        private readonly GpuTextureHandle[] _hdrpProbeSlotSource = new GpuTextureHandle[HdrpMaxActiveProbes];
        private readonly long[] _hdrpProbeSlotLastFrame = new long[HdrpMaxActiveProbes];
        private readonly GpuTextureHandle[] _hdrpProbeSelectedCube = new GpuTextureHandle[HdrpMaxActiveProbes];
        private readonly int[] _hdrpProbeSelectedSlot = new int[HdrpMaxActiveProbes];
        private readonly HdrpGpuReflectionProbe[] _hdrpActiveProbesScratch = new HdrpGpuReflectionProbe[HdrpMaxActiveProbes];
        private readonly List<HdrpProbeCandidate> _hdrpProbeCandidatesScratch = new();
        private GpuGraphicsPipelineHandle _hdrpProbeFilterPipeline;
        private GpuBufferHandle _hdrpProbeFilterCb;
        private readonly GpuBufferHandle[] _hdrpProbeKernels = new GpuBufferHandle[HdrpProbeMipCount];
        private bool _hdrpMultiProbeInitialized;

        // Cached DiffusionProfile tables (16 slots for ShaderVariablesGlobal CB patching + deferred cb1)
        private readonly Vec4[] _hdrpDpShapeParams = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpTransmissionTints = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpWorldScales = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpDualLobe = new Vec4[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly uint[] _hdrpDpHashTable = new uint[HdrpRenderPipelineProvider.MaxDiffusionProfiles];
        private readonly Vec4[] _hdrpDpCbScratch = new Vec4[HdrpDeferredLighting.DiffusionProfileConstantVectorCount];
        private int _hdrpDpCount = 1;
        private uint _hdrpDpTexturingModeFlags;
        private uint _hdrpDpTransmissionFlags;
        private IReadOnlyList<Scene3DHdrpDiffusionProfile>? _hdrpDpCachedSource;
        private bool _hdrpDpInitialized;
        private GpuBufferHandle _hdrpDiffusionProfilesCb;

        private GpuGraphicsPipelineHandle _hdrpTonemapResolvePipeline;
        private GpuBufferHandle _hdrpCameraColorBuffer;
        private HdrpCameraColorCb _hdrpCameraColorLast;
        private bool _hdrpTonemapInitialized;

        public void SetHdrpSkyCubemaps(IReadOnlyDictionary<string, ShaderPreviewTexture>? cubemaps)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using (_device.EnterContextScope())
            {
                _hdrpSkyCubemaps.Clear();
                if (cubemaps != null)
                {
                    foreach (var (key, texture) in cubemaps)
                    {
                        if (string.IsNullOrWhiteSpace(key) || texture == null || texture.Dimension != ShaderPreviewTextureDimension.Cube)
                        {
                            continue;
                        }

                        var gpuTex = GetOrUploadSharedTexture(texture, $"__hdrp_sky_{key}");
                        _hdrpSkyCubemaps[key] = gpuTex;
                    }
                }

                _hdrpSkyCubemapsGeneration++;
                _hdrpSkyBaked = false;
            }
        }

        public void AddHdrpSkyCubemap(string assetUniqueId, ShaderPreviewTexture cubemap)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(assetUniqueId) || cubemap == null || cubemap.Dimension != ShaderPreviewTextureDimension.Cube)
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                var gpuTex = GetOrUploadSharedTexture(cubemap, $"__hdrp_sky_{assetUniqueId}");
                _hdrpSkyCubemaps[assetUniqueId] = gpuTex;
                _hdrpSkyCubemapsGeneration++;
                _hdrpSkyBaked = false;
            }
        }

        private void EnsureHdrpExposureTexture()
        {
            if (_hdrpExposureTexture.IsValid)
            {
                return;
            }

            Span<float> initial = [1f, 1f, 1f, 1f];
            var sub = new PreviewTextureSubresource(0, 16, 16, 16);
            _hdrpExposureTexture = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba32Float,
                    Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    MipLevels: 1,
                    ArraySize: 1,
                    Mutable: true),
                MemoryMarshal.AsBytes(initial),
                [sub]);
            _hdrpPointClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            _hdrpExposureLastValue = 1f;
        }

        private void UpdateHdrpExposureTexture(float exposure, float inverseExposure)
        {
            EnsureHdrpExposureTexture();
            if (exposure == _hdrpExposureLastValue)
            {
                return;
            }

            Span<float> data = [exposure, inverseExposure, 1f, 1f];
            _device.UpdateTexture2D(_hdrpExposureTexture, MemoryMarshal.AsBytes(data), rowPitch: 16);
            _hdrpExposureLastValue = exposure;
        }

        private GpuTextureHandle EnsureHdrpBlackCube()
        {
            if (_hdrpBlackCube.IsValid)
            {
                return _hdrpBlackCube;
            }

            var blackCube = SoftUniformDefaults.CreateSolidCube([0, 0, 0, 255]);
            _hdrpBlackCube = GetOrUploadSharedTexture(blackCube, "__hdrp_black_cube").Image;
            return _hdrpBlackCube;
        }

        private void EnsureHdrpSkyResources()
        {
            EnsureCubemapBakeResources();
            if (_hdrpSkyResourcesInitialized)
            {
                return;
            }

            _hdrpSkyProcRawCube = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpProcSkySize,
                Height: HdrpProcSkySize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: 1,
                ArraySize: 6,
                Mutable: true));

            _hdrpSkyHdriRawCube = _device.CreateTexture(new PreviewTextureDesc(
                Width: SkyboxCubemapSize,
                Height: SkyboxCubemapSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: 1,
                ArraySize: 6));

            _hdrpSkyCube = _device.CreateTexture(new PreviewTextureDesc(
                Width: SkyboxCubemapSize,
                Height: SkyboxCubemapSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: SkyboxCubemapMips,
                ArraySize: 6));

            _hdrpSkyCubeArray = _device.CreateTexture(new PreviewTextureDesc(
                Width: SkyboxCubemapSize,
                Height: SkyboxCubemapSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.TextureCubeArray,
                MipLevels: SkyboxCubemapMips,
                ArraySize: 6));

            _hdrpSkyStripTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpSkyStripFaceSize * 6,
                Height: HdrpSkyStripFaceSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                MipLevels: 1,
                ArraySize: 1));

            var fullscreenAlways = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            };
            var fullscreenReversedFar = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = false,
                Blend = false
            };

            _hdrpSkyCopyPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.CubemapPrefilterVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSkyCopyPs),
                State: fullscreenAlways,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpSkyStripPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSkyStripPs),
                State: fullscreenAlways,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpSkyBackdropPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSkyBackdropPs),
                State: fullscreenAlways,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpSkyBackdropDepthPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSkyBackdropPs),
                State: fullscreenReversedFar,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpSkyCopyCb = _device.CreateBuffer<HdrpSkyCopyCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpSkyStripCb = _device.CreateBuffer<HdrpSkyStripCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpSkyBackdropCb = _device.CreateBuffer<HdrpSkyBackdropCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpSkyResourcesInitialized = true;
        }

        private void ResolveHdrpFrameEnvironment(SceneFrameContext frameCtx, CancellationToken token)
        {
            var env = frameCtx.SceneLighting?.Environment;
            if (env?.HdrpVolumes is { } volumeStack)
            {
                var evaluated = HdrpVolumeSettings.Evaluate(volumeStack, frameCtx.Eye, frameCtx.SceneLighting?.Camera);
                frameCtx.HasHdrpVolumeState = true;
                frameCtx.HdrpVolumeState = evaluated;
                frameCtx.HdrpExposureMultiplier = evaluated.Exposure.ExposureMultiplier;
                frameCtx.HdrpInverseExposureMultiplier = evaluated.Exposure.InverseExposureMultiplier;
            }
            else
            {
                frameCtx.HasHdrpVolumeState = false;
                frameCtx.HdrpVolumeState = default;
                frameCtx.HdrpExposureMultiplier = 1f;
                frameCtx.HdrpInverseExposureMultiplier = 1f;
            }

            frameCtx.HdrpSsaoReady = false;
            frameCtx.HdrpBloomTexture = default;
            PrepareHdrpAutoExposureFrame(frameCtx);

            frameCtx.HasHdrpSky = false;
            frameCtx.HasHdrpLightingIbl = false;
            frameCtx.HdrpSkyCube = default;
            frameCtx.HdrpSkyCubeArray = default;
            frameCtx.HdrpDeferredIblCube = default;
            frameCtx.HdrpDeferredIblMaxMip = 0f;
            frameCtx.HdrpDeferredIblIntensity = 0f;
            frameCtx.HdrpDeferredIblLayers = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLayers
                : 255u;
            frameCtx.HdrpActiveProbeCount = 0;

            UpdateHdrpDiffusionProfiles(env?.HdrpVolumes?.DiffusionProfiles, frameCtx);
            frameCtx.HdrpFog = frameCtx.HasHdrpVolumeState
                ? HdrpRenderPipelineProvider.ComputeHdrpFogShaderParams(frameCtx.HdrpVolumeState.Fog, frameCtx.Options.EnableFog, frameCtx.Eye.Y)
                : default;
            bool hasCookies = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0;
            frameCtx.HdrpCookieAtlasSize = hasCookies
                ? new Vec4(HdrpCookieAtlasSize, HdrpCookieAtlasSize, 1f / HdrpCookieAtlasSize, 1f / HdrpCookieAtlasSize)
                : Vec4.One;
            frameCtx.HdrpCookieAtlasData = new Vec4(1f, 1f, 0f, 0f);

            if (frameCtx.HasHdrpVolumeState && frameCtx.HdrpVolumeState.SkyType != Scene3DHdrpSkyType.None)
            {
                EnsureHdrpSkyBaked(frameCtx, token);
                if (_hdrpSkyBaked)
                {
                    frameCtx.HasHdrpSky = true;
                    frameCtx.HasHdrpLightingIbl = true;
                    frameCtx.HdrpSkyCube = _hdrpSkyCube;
                    frameCtx.HdrpSkyCubeArray = _hdrpSkyCubeArray;
                    frameCtx.AmbientSh = _hdrpSkySh;
                }
            }

            ApplyAdaptiveProbeVolumeToFrame(frameCtx);
            UpdateTemporalAndEffectsFrameState(frameCtx);

            float reflectionMult = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLightingMultiplier
                : 1f;
            float probeMult = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionProbeIntensityMultiplier
                : 1f;
            uint probeLayerMask = frameCtx.SceneLighting?.Camera?.Hdrp?.ProbeLayerMask ?? uint.MaxValue;

            // Keep _EnvironmentCube bound to the HDRP sky cubemap for deferred probe fallback + SkyColor mip-fog.
            if (frameCtx.HasHdrpSky)
            {
                frameCtx.HdrpDeferredIblCube = frameCtx.HdrpSkyCube;
                frameCtx.HdrpDeferredIblMaxMip = SkyboxCubemapMips - 1;
                frameCtx.HdrpDeferredIblIntensity = reflectionMult;
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(frameCtx.HdrpSkyCube, _cubemapLinearClampSampler);
                frameCtx.DefaultSpecCubeHdrLinear = new Vec4(reflectionMult, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                frameCtx.DefaultSpecCubeHdrFallback = new Vec4(reflectionMult, 0f, 0f, 0f);
            }
            else if (frameCtx.SceneLighting is { UseSceneLights: false })
            {
                EnsureHdrpStudioIblBaked(token);
                float invExp = float.IsFinite(frameCtx.HdrpInverseExposureMultiplier) && frameCtx.HdrpInverseExposureMultiplier > 0f
                    ? frameCtx.HdrpInverseExposureMultiplier
                    : 1f;
                float studioScale = Math.Clamp(invExp, 0.2f, 4096f);
                float iblIntensity = reflectionMult * studioScale;

                frameCtx.HasHdrpLightingIbl = true;
                frameCtx.AmbientSh = ScaleShVectors(_hdrpStudioSh, studioScale);
                frameCtx.HdrpSkyCube = _hdrpStudioCube;
                frameCtx.HdrpSkyCubeArray = _hdrpStudioCubeArray;
                frameCtx.HdrpDeferredIblCube = _hdrpStudioCube;
                frameCtx.HdrpDeferredIblMaxMip = SkyboxCubemapMips - 1;
                frameCtx.HdrpDeferredIblIntensity = iblIntensity;
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(_hdrpStudioCube, _cubemapLinearClampSampler);
                frameCtx.DefaultSpecCubeHdrLinear = new Vec4(iblIntensity, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                frameCtx.DefaultSpecCubeHdrFallback = new Vec4(iblIntensity, 0f, 0f, 0f);
            }
            else
            {
                if (!frameCtx.ApvActive)
                {
                    frameCtx.AmbientSh = env is { HasRenderSettings: true, AmbientMode: 4, AmbientProbeSh: { } probe }
                        ? SphericalHarmonicsL2.ToUnityShaderVectors(probe)
                        : default;
                    var sh = frameCtx.AmbientSh;
                    var ambient = Vec3.Max(Vec3.Zero, new Vec3(sh.ShAr.W, sh.ShAg.W, sh.ShAb.W));
                    frameCtx.AmbientSkyLinear = ambient;
                    frameCtx.AmbientEquatorLinear = ambient;
                    frameCtx.AmbientGroundLinear = ambient;
                }

                // The frame context is reused. Clear the previous sky before selecting local probes.
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(EnsureHdrpBlackCube(), EnsureLinearClampSampler());
                frameCtx.DefaultSpecCubeHdrLinear = default;
                frameCtx.DefaultSpecCubeHdrGamma = default;
                frameCtx.DefaultSpecCubeHdrFallback = default;
            }

            frameCtx.HdrpSceneReflection = frameCtx.DefaultSpecCube;
            frameCtx.HdrpSceneReflectionParams = frameCtx.DefaultSpecCubeHdrFallback;
            UpdateHdrpActiveReflectionProbes(frameCtx, reflectionMult, probeMult, probeLayerMask, token);
        }

        internal static bool HasExplicitHdrpSkyNoneOverride(Scene3DHdrpVolumeStack? stack)
        {
            if (stack == null)
            {
                return false;
            }
            if (stack.DefaultProfile?.VisualEnvironment?.SkyType == Scene3DHdrpSkyType.None)
            {
                return true;
            }
            if (stack.Volumes is { Count: > 0 } volumes)
            {
                for (int i = 0; i < volumes.Count; i++)
                {
                    if (volumes[i].VisualEnvironment?.SkyType == Scene3DHdrpSkyType.None)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static UnityShaderShVectors ScaleShVectors(in UnityShaderShVectors sh, float scale) => new(
            sh.ShAr * scale,
            sh.ShAg * scale,
            sh.ShAb * scale,
            sh.ShBr * scale,
            sh.ShBg * scale,
            sh.ShBb * scale,
            sh.ShC * scale);

        private void EnsureHdrpStudioIblBaked(CancellationToken token)
        {
            if (_hdrpStudioBaked && _hdrpStudioCube.IsValid && _hdrpStudioCubeArray.IsValid)
            {
                return;
            }

            EnsureHdrpSkyResources();
            if (!_hdrpStudioCube.IsValid)
            {
                _hdrpStudioCube = _device.CreateTexture(new PreviewTextureDesc(
                    Width: SkyboxCubemapSize,
                    Height: SkyboxCubemapSize,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Cube,
                    MipLevels: SkyboxCubemapMips,
                    ArraySize: 6));
            }
            if (!_hdrpStudioCubeArray.IsValid)
            {
                _hdrpStudioCubeArray = _device.CreateTexture(new PreviewTextureDesc(
                    Width: SkyboxCubemapSize,
                    Height: SkyboxCubemapSize,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.TextureCubeArray,
                    MipLevels: SkyboxCubemapMips,
                    ArraySize: 6));
            }

            var studioSkyBase = new EvaluatedHdrpSkyBase(
                Rotation: 0f,
                IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier,
                Exposure: 0f,
                Multiplier: 1f,
                UpperHemisphereLuxValue: 1f,
                DesiredLuxValue: 1f,
                IntensityMultiplier: 1f);
            var studioState = new EvaluatedHdrpVolumeState(
                SkyType: Scene3DHdrpSkyType.Gradient,
                SkyAmbientMode: Scene3DHdrpSkyAmbientMode.Dynamic,
                HdriSky: default,
                PhysicallyBasedSky: default,
                GradientSky: new EvaluatedHdrpGradientSky(
                    Sky: studioSkyBase,
                    Top: new Vec3(0.62f, 0.70f, 0.82f),
                    Middle: new Vec3(0.48f, 0.50f, 0.54f),
                    Bottom: new Vec3(0.20f, 0.20f, 0.22f),
                    GradientDiffusion: 1.0f),
                IndirectLighting: default,
                Exposure: default,
                TonemappingMode: Scene3DHdrpTonemappingMode.Neutral,
                ColorAdjustments: default,
                Shadows: default);

            _hdrpSkyCpuFaceScratch ??= new Half[HdrpProcSkySize * HdrpProcSkySize * 4];
            _hdrpStudioSh = BuildProceduralHdrpSkyCubemapAndSh(studioState, default, default, _hdrpSkyCpuFaceScratch);

            PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpStudioCube, SkyboxCubemapSize, token);
            PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpStudioCubeArray, SkyboxCubemapSize, token);
            _device.ClearBindings();
            _hdrpStudioBaked = true;
        }

        private void UpdateHdrpDiffusionProfiles(
            IReadOnlyList<Scene3DHdrpDiffusionProfile>? profiles,
            SceneFrameContext frameCtx)
        {
            if (!_hdrpDpInitialized || !ReferenceEquals(_hdrpDpCachedSource, profiles))
            {
                _hdrpDpCount = HdrpRenderPipelineProvider.PackDiffusionProfiles(
                    profiles,
                    _hdrpDpShapeParams,
                    _hdrpDpTransmissionTints,
                    _hdrpDpWorldScales,
                    _hdrpDpDualLobe,
                    _hdrpDpHashTable,
                    out _hdrpDpTexturingModeFlags,
                    out _hdrpDpTransmissionFlags);
                _hdrpDpCachedSource = profiles;
                _hdrpLitProfileVersion++;
                _hdrpDpInitialized = true;

                _hdrpDpShapeParams.CopyTo(_hdrpDpCbScratch, 0);
                _hdrpDpTransmissionTints.CopyTo(_hdrpDpCbScratch, 16);
                _hdrpDpWorldScales.CopyTo(_hdrpDpCbScratch, 32);
                if (!_hdrpDiffusionProfilesCb.IsValid)
                {
                    _hdrpDiffusionProfilesCb = _device.CreateBuffer<Vec4>(_hdrpDpCbScratch, PreviewBufferKind.Constant, mutable: true);
                }
                else
                {
                    _device.UpdateBuffer<Vec4>(_hdrpDiffusionProfilesCb, _hdrpDpCbScratch);
                }
            }

            frameCtx.HdrpDpShapeParams = _hdrpDpShapeParams;
            frameCtx.HdrpDpTransmissionTints = _hdrpDpTransmissionTints;
            frameCtx.HdrpDpWorldScales = _hdrpDpWorldScales;
            frameCtx.HdrpDpDualLobe = _hdrpDpDualLobe;
            frameCtx.HdrpDpHashTable = _hdrpDpHashTable;
            frameCtx.HdrpDpCount = (uint)_hdrpDpCount;
            frameCtx.HdrpDpTexturingModeFlags = _hdrpDpTexturingModeFlags;
            frameCtx.HdrpDpTransmissionFlags = _hdrpDpTransmissionFlags;
        }

        private void EnsureHdrpMultiProbeResources()
        {
            EnsureLinearClampSampler();
            if (_hdrpMultiProbeInitialized)
            {
                return;
            }

            var fsState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false };
            _hdrpProbeFilterPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: HdrpDeferredLighting.ProbeFilterFragment.Value,
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpProbeFilterCb = _device.CreateBuffer<HdrpProbeFilterCb>([default], PreviewBufferKind.Constant, mutable: true);
            Span<Vec4> kernel = stackalloc Vec4[HdrpProbeSamples[^1]];
            for (int mip = 0; mip < HdrpProbeMipCount; mip++)
            {
                BuildHdrpProbeKernel(mip, kernel);
                _hdrpProbeKernels[mip] = _device.CreateBuffer<Vec4>(kernel, PreviewBufferKind.Constant, mutable: false);
            }
            _hdrpMultiProbeInitialized = true;
        }

        private GpuTextureHandle EnsureHdrpBlackCubeArray()
        {
            if (_hdrpBlackCubeArray.IsValid)
            {
                return _hdrpBlackCubeArray;
            }

            var blackArr = SoftUniformDefaults.CreateSolidCubeArray([0, 0, 0, 255], 1);
            _hdrpBlackCubeArray = GetOrUploadSharedTexture(blackArr, "__hdrp_black_cube_array").Image;
            return _hdrpBlackCubeArray;
        }

        private void UpdateHdrpActiveReflectionProbes(
            SceneFrameContext frameCtx,
            float reflectionMult,
            float probeMult,
            uint probeLayerMask,
            CancellationToken token)
        {
            if (_hdrpProbeInfos.Length == 0 || _reflectionProbes.Count == 0 || reflectionMult <= 1e-5f || probeMult <= 1e-5f)
            {
                frameCtx.HdrpActiveProbeCount = 0;
                return;
            }

            Span<Vec4> frustumPlanes = stackalloc Vec4[6];
            ExtractFrustumPlanes6(in frameCtx.ViewProj, IsReversedZProjection(in frameCtx.RenderProjection), frustumPlanes);

            _hdrpProbeCandidatesScratch.Clear();
            var eye = frameCtx.Eye;
            int probeCount = Math.Min(_hdrpProbeInfos.Length, _reflectionProbes.Count);

            for (int i = 0; i < probeCount; i++)
            {
                var info = _hdrpProbeInfos[i];
                if (!info.IsEnabled || info.ProbeType != 0 || (info.LightLayerMask & probeLayerMask) == 0u)
                {
                    continue;
                }

                if (!float.IsFinite(info.Intensity) || !float.IsFinite(info.ProbeWeight))
                    throw new InvalidDataException($"Invalid intensity or weight for HDRP probe {info.Name}.");
                if (info.Intensity <= 0f || info.ProbeWeight <= 0f)
                {
                    continue;
                }

                var compiled = _reflectionProbes[i];
                if (!compiled.Cubemap.Image.IsValid)
                {
                    continue;
                }

                var centerRh = info.WorldPositionRH + info.BoxOffsetRH;
                var infCenterLH = new Vec3(-centerRh.X, centerRh.Y, centerRh.Z);
                if (!float.IsFinite(infCenterLH.X) || !float.IsFinite(infCenterLH.Y) || !float.IsFinite(infCenterLH.Z))
                {
                    continue;
                }

                var qWorldToLocal = info.WorldToProbeRotationUnity.LengthSquared() > 1e-8f
                    ? System.Numerics.Quaternion.Normalize(info.WorldToProbeRotationUnity)
                    : System.Numerics.Quaternion.Identity;
                var qLocalToWorld = System.Numerics.Quaternion.Conjugate(qWorldToLocal);
                var right = Vec3.Transform(Vec3.UnitX, qLocalToWorld);
                var up = Vec3.Transform(Vec3.UnitY, qLocalToWorld);
                var fwd = Vec3.Transform(Vec3.UnitZ, qLocalToWorld);

                Vec3 infExt;
                float boundRadius;
                float volume;
                if (info.IsSphereInfluence)
                {
                    float r = float.IsFinite(info.SphereRadius) ? MathF.Max(info.SphereRadius, 0f) : 0f;
                    if (r <= 1e-4f) continue;
                    infExt = new Vec3(r, r, r);
                    boundRadius = r;
                    volume = (4f / 3f) * MathF.PI * r * r * r;
                }
                else
                {
                    var half = Vec3.Abs(info.BoxSize) * 0.5f;
                    if (!float.IsFinite(half.X) || !float.IsFinite(half.Y) || !float.IsFinite(half.Z)
                        || half.X <= 1e-4f || half.Y <= 1e-4f || half.Z <= 1e-4f)
                    {
                        continue;
                    }
                    if (!info.IsHdrpProbe)
                    {
                        float pad = float.IsFinite(info.BlendDistance) ? MathF.Max(info.BlendDistance, 0f) : 0f;
                        half += new Vec3(pad);
                    }
                    infExt = half;
                    boundRadius = half.Length();
                    volume = 8f * half.X * half.Y * half.Z;
                }

                // Frustum cull influence bounding sphere against the 6 camera planes.
                bool visible = true;
                for (int p = 0; p < 6; p++)
                {
                    var pl = frustumPlanes[p];
                    float len = MathF.Sqrt(pl.X * pl.X + pl.Y * pl.Y + pl.Z * pl.Z);
                    if (pl.X * infCenterLH.X + pl.Y * infCenterLH.Y + pl.Z * infCenterLH.Z + pl.W < -boundRadius * len)
                    {
                        visible = false;
                        break;
                    }
                }
                if (!visible)
                {
                    continue;
                }

                var dEye = eye - infCenterLH;
                float distSq = dEye.LengthSquared();
                bool containsEye;
                if (info.IsSphereInfluence)
                {
                    containsEye = distSq <= infExt.X * infExt.X;
                }
                else
                {
                    float lx = MathF.Abs(Vec3.Dot(dEye, right));
                    float ly = MathF.Abs(Vec3.Dot(dEye, up));
                    float lz = MathF.Abs(Vec3.Dot(dEye, fwd));
                    containsEye = lx <= infExt.X && ly <= infExt.Y && lz <= infExt.Z;
                }

                _hdrpProbeCandidatesScratch.Add(new HdrpProbeCandidate(
                    i, info, compiled, infCenterLH, right, up, fwd, infExt, containsEye, volume, distSq));
            }

            if (_hdrpProbeCandidatesScratch.Count == 0)
            {
                frameCtx.HdrpActiveProbeCount = 0;
                return;
            }

            if (frameCtx.HasHdrpLitDraws)
                PrepareHdrpLitProbes(reflectionMult * probeMult,
                    frameCtx.HdrpSceneReflectionParams.X * ResolveFallbackHdrpExposureScale(frameCtx), token);
            if (!frameCtx.HasHdrpMaterials)
                return;

            if (_hdrpProbeCandidatesScratch.Count > 1)
            {
                _hdrpProbeCandidatesScratch.Sort(HdrpProbeRankComparison);
            }

            int activeCount = Math.Min(_hdrpProbeCandidatesScratch.Count, HdrpMaxActiveProbes);

            // Keep DefaultSpecCube set to the highest-priority eye-containing probe for Forward shaders.
            if (_hdrpProbeCandidatesScratch[0].ContainsEye)
            {
                var best = _hdrpProbeCandidatesScratch[0];
                var bestCube128 = FilterHdrpProbe(best.Compiled, octahedral: false, token);
                float bestInt = reflectionMult * probeMult * MathF.Max(0f, best.Info.Intensity);
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(bestCube128, _cubemapLinearClampSampler);
                frameCtx.DefaultSpecCubeHdrLinear = new Vec4(bestInt, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                frameCtx.DefaultSpecCubeHdrFallback = new Vec4(bestInt, 0f, 0f, 0f);
            }

            if (_hdrpDeferredScratch.Count == 0)
                return;

            // Sort selected <= 8 probes into HDRP evaluation order (Importance desc, volume asc, dist asc).
            if (activeCount > 1)
            {
                _hdrpProbeCandidatesScratch.Sort(0, activeCount, HdrpProbeEvalOrderComparer);
            }

            EnsureHdrpMultiProbeResources();
            if (!_hdrpActiveProbeCubeArray.IsValid)
            {
                _hdrpActiveProbeCubeArray = _device.CreateTexture(new PreviewTextureDesc(
                    Width: HdrpProbeFaceSize,
                    Height: HdrpProbeFaceSize,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    Dimension: ShaderPreviewTextureDimension.TextureCubeArray,
                    MipLevels: HdrpProbeMipCount,
                    ArraySize: HdrpMaxActiveProbes * 6));
            }

            // 2-pass LRU allocation so active probes this frame never evict one another.
            long frameId = frameCtx.FrameId;
            for (int i = 0; i < activeCount; i++)
            {
                var cand = _hdrpProbeCandidatesScratch[i];
                var cube128 = FilterHdrpProbe(cand.Compiled, octahedral: false, token);
                _hdrpProbeSelectedCube[i] = cube128;
                int hitSlot = -1;
                for (int s = 0; s < HdrpMaxActiveProbes; s++)
                {
                    if (_hdrpProbeSlotSource[s] == cube128)
                    {
                        hitSlot = s;
                        _hdrpProbeSlotLastFrame[s] = frameId;
                        break;
                    }
                }
                _hdrpProbeSelectedSlot[i] = hitSlot;
            }

            for (int i = 0; i < activeCount; i++)
            {
                if (_hdrpProbeSelectedSlot[i] >= 0) continue;

                int evictSlot = 0;
                long oldestFrame = long.MaxValue;
                for (int s = 0; s < HdrpMaxActiveProbes; s++)
                {
                    if (_hdrpProbeSlotLastFrame[s] == frameId) continue;
                    if (!_hdrpProbeSlotSource[s].IsValid)
                    {
                        evictSlot = s;
                        break;
                    }
                    if (_hdrpProbeSlotLastFrame[s] < oldestFrame)
                    {
                        oldestFrame = _hdrpProbeSlotLastFrame[s];
                        evictSlot = s;
                    }
                }

                var srcCube = _hdrpProbeSelectedCube[i];
                for (int face = 0; face < 6; face++)
                {
                    int dstSlice = evictSlot * 6 + face;
                    for (int mip = 0; mip < HdrpProbeMipCount; mip++)
                    {
                        _device.CopySubresource(srcCube, mip, face, _hdrpActiveProbeCubeArray, mip, dstSlice);
                    }
                }

                _hdrpProbeSlotSource[evictSlot] = srcCube;
                _hdrpProbeSlotLastFrame[evictSlot] = frameId;
                _hdrpProbeSelectedSlot[i] = evictSlot;
            }

            for (int i = 0; i < activeCount; i++)
            {
                var cand = _hdrpProbeCandidatesScratch[i];
                var info = cand.Info;
                uint slotIdx = (uint)_hdrpProbeSelectedSlot[i];

                uint infShape = info.IsSphereInfluence ? 1u : 0u;
                uint proxyShape = info.IsHdrpProbe
                    ? (!info.BoxProjection && !info.IsSphereInfluence && info.ProxyShape == 0
                        ? 2u
                        : (info.UseInfluenceVolumeAsProxyVolume ? infShape : (uint)Math.Clamp(info.ProxyShape, 0, 2)))
                    : (info.BoxProjection ? 0u : 2u);
                uint flags = infShape | (proxyShape << 2) | (proxyShape != 2u ? 16u : 0u);

                GetHdrpBlendDistances(info, out var blendPos, out var blendNeg);

                Vec3 proxyExt;
                if (proxyShape == 0u)
                {
                    var pBox = info.IsHdrpProbe && !info.UseInfluenceVolumeAsProxyVolume && info.ProxyBoxSize.LengthSquared() > 1e-6f
                        ? info.ProxyBoxSize
                        : info.BoxSize;
                    proxyExt = Vec3.Max(Vec3.Abs(pBox) * 0.5f, new Vec3(1e-3f));
                }
                else if (proxyShape == 1u)
                {
                    float pr = info.IsHdrpProbe && !info.UseInfluenceVolumeAsProxyVolume && info.ProxySphereRadius > 1e-4f
                        ? info.ProxySphereRadius
                        : cand.InfExtents.X;
                    proxyExt = new Vec3(MathF.Max(pr, 1e-3f));
                }
                else
                {
                    proxyExt = Vec3.One;
                }

                var capOff = info.CapturePositionProxySpace;
                var capturePosLH = cand.InfCenterLH
                    + cand.RightLH * (float.IsFinite(capOff.X) ? capOff.X : 0f)
                    + cand.UpLH * (float.IsFinite(capOff.Y) ? capOff.Y : 0f)
                    + cand.ForwardLH * (float.IsFinite(capOff.Z) ? capOff.Z : 0f);
                float minProjDist = float.IsFinite(info.MinProjectionDistance) ? MathF.Max(info.MinProjectionDistance, 0f) : 0f;
                float weight = Math.Clamp(float.IsFinite(info.ProbeWeight) ? info.ProbeWeight : 1f, 0f, 1f);
                float mult = reflectionMult * probeMult * MathF.Max(0f, float.IsFinite(info.Intensity) ? info.Intensity : 1f);

                _hdrpActiveProbesScratch[i] = new HdrpGpuReflectionProbe
                {
                    InfPosRWS_Weight = new Vec4(cand.InfCenterLH - eye, weight),
                    Right_InfExtX = new Vec4(cand.RightLH, cand.InfExtents.X),
                    Up_InfExtY = new Vec4(cand.UpLH, cand.InfExtents.Y),
                    Forward_InfExtZ = new Vec4(cand.ForwardLH, cand.InfExtents.Z),
                    BlendPos_SliceIdx = new Vec4(blendPos, Bits(slotIdx)),
                    BlendNeg_Flags = new Vec4(blendNeg, Bits(flags)),
                    ProxyExt_MinProjDist = new Vec4(proxyExt, minProjDist),
                    CapturePosRWS_Multiplier = new Vec4(capturePosLH - eye, mult),
                    Layers = info.LightLayerMask,
                    MaxMip = HdrpProbeMipCount - 1,
                    Pad0 = 0u,
                    Pad1 = 0u
                };
            }

            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpActiveProbesBuffer,
                ref _hdrpActiveProbesBufferBytes,
                MemoryMarshal.AsBytes(_hdrpActiveProbesScratch.AsSpan(0, activeCount)),
                Marshal.SizeOf<HdrpGpuReflectionProbe>());
            frameCtx.HdrpActiveProbeCount = (uint)activeCount;
        }

        private static void GetHdrpBlendDistances(Scene3DReflectionProbeInfo info, out Vec3 blendPos, out Vec3 blendNeg)
        {
            if (info.IsSphereInfluence)
            {
                float sb = float.IsFinite(info.SphereBlendDistance) && info.SphereBlendDistance > 0f
                    ? info.SphereBlendDistance
                    : (float.IsFinite(info.BlendDistance) ? MathF.Max(info.BlendDistance, 0f) : 0f);
                float safeSb = MathF.Max(sb, 1e-4f);
                blendPos = new Vec3(safeSb, safeSb, safeSb);
                blendNeg = blendPos;
            }
            else if (info.IsHdrpProbe)
            {
                var bp = info.BlendDistancePositive;
                var bn = info.BlendDistanceNegative;
                bool hasAsym = (float.IsFinite(bp.X) && bp.X > 1e-5f) || (float.IsFinite(bp.Y) && bp.Y > 1e-5f) || (float.IsFinite(bp.Z) && bp.Z > 1e-5f)
                    || (float.IsFinite(bn.X) && bn.X > 1e-5f) || (float.IsFinite(bn.Y) && bn.Y > 1e-5f) || (float.IsFinite(bn.Z) && bn.Z > 1e-5f);
                if (hasAsym)
                {
                    blendPos = new Vec3(
                        float.IsFinite(bp.X) ? MathF.Max(bp.X, 1e-4f) : 1e-4f,
                        float.IsFinite(bp.Y) ? MathF.Max(bp.Y, 1e-4f) : 1e-4f,
                        float.IsFinite(bp.Z) ? MathF.Max(bp.Z, 1e-4f) : 1e-4f);
                    blendNeg = new Vec3(
                        float.IsFinite(bn.X) ? MathF.Max(bn.X, 1e-4f) : 1e-4f,
                        float.IsFinite(bn.Y) ? MathF.Max(bn.Y, 1e-4f) : 1e-4f,
                        float.IsFinite(bn.Z) ? MathF.Max(bn.Z, 1e-4f) : 1e-4f);
                }
                else
                {
                    float b = float.IsFinite(info.BlendDistance) ? MathF.Max(info.BlendDistance, 1e-4f) : 1e-4f;
                    blendPos = new Vec3(b, b, b);
                    blendNeg = blendPos;
                }
            }
            else
            {
                float b = float.IsFinite(info.BlendDistance) ? MathF.Max(info.BlendDistance, 1e-4f) : 1e-4f;
                blendPos = new Vec3(b, b, b);
                blendNeg = blendPos;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private readonly record struct HdrpProbeVolume(
            Vec4 CenterAndShape, Vec4 Right, Vec4 Up, Vec4 Forward, Vec4 InversePositiveBlend, Vec4 InverseNegativeBlend)
        {
            public static HdrpProbeVolume FromCandidate(in HdrpProbeCandidate candidate, float skyIntensity)
            {
                GetHdrpBlendDistances(candidate.Info, out var positive, out var negative);
                return new(new Vec4(candidate.InfCenterLH, candidate.Info.IsSphereInfluence ? 1f : 0f),
                    new Vec4(candidate.RightLH, candidate.InfExtents.X),
                    new Vec4(candidate.UpLH, candidate.InfExtents.Y),
                    new Vec4(candidate.ForwardLH, candidate.InfExtents.Z),
                    new Vec4(Vec3.One / positive, candidate.Info.Importance), new Vec4(Vec3.One / negative, skyIntensity));
            }
        }

        private void PrepareHdrpLitProbes(float multiplier, float skyIntensity, CancellationToken token)
        {
            int remaining = 0;
            foreach (var candidate in _hdrpProbeCandidatesScratch)
            {
                var probe = candidate.Compiled;
                probe.HdrpVisibleRender = _renderCallSeq;
                probe.Volume = HdrpProbeVolume.FromCandidate(in candidate, skyIntensity);
                float intensity = multiplier * candidate.Info.Intensity * Math.Clamp(candidate.Info.ProbeWeight, 0f, 1f);
                probe.HdrpProjectionParams = new Vec4(intensity, 0f, (float)HdrpProbePadding / HdrpProjectionSize(probe.FaceSize), 0f);
                if (!probe.HdrpProjection.IsValid)
                    remaining++;
            }
            if (remaining == 0)
                return;

            PrepareDraws(_opaqueLinearScratch);
            if (remaining != 0) PrepareDraws(_transparentScratch);

            void PrepareDraws(List<Scene3DShaderDraw> draws)
            {
                foreach (ref readonly var draw in CollectionsMarshal.AsSpan(draws))
                {
                    if (!draw.IsFallbackPbr || !GetFallbackMaterialByKey(draw.MaterialKey).IsLit)
                        continue;

                    var center = draw.WorldBoundsExtentUnity != default || draw.WorldCenterUnity != default
                        ? draw.WorldCenterUnity : draw.WorldUnity.Translation;
                    ResolveReflectionProbes(in draw, center, true, out var first, out var second, out _);
                    Prepare(first);
                    Prepare(second);
                    if (remaining == 0) break;
                }
            }

            void Prepare(CompiledReflectionProbe? probe)
            {
                if (probe == null || probe.HdrpVisibleRender != _renderCallSeq || probe.HdrpProjection.IsValid)
                    return;
                probe.HdrpProjection = FilterHdrpProbe(probe, octahedral: true, token);
                remaining--;
            }
        }

        private static int HdrpProjectionSize(int faceSize) => checked(Math.Max(faceSize, 32) * (faceSize < 512 ? 4 : 2));

        private GpuTextureHandle FilterHdrpProbe(CompiledReflectionProbe probe, bool octahedral, CancellationToken token)
        {
            var key = (probe.Cubemap.Image, probe.HdrLinear.W != 0f, octahedral);
            if (_hdrpPrefilteredProbes.TryGetValue(key, out var cached))
            {
                return cached;
            }

            EnsureHdrpMultiProbeResources();
            int size = octahedral ? HdrpProjectionSize(probe.FaceSize) : HdrpProbeFaceSize;
            int faces = octahedral ? 1 : 6;
            // The HDRP reflection atlas stores positive RGB radiance without alpha.
            // Keep the full range of floating-point sources and the deferred cube array.
            var format = octahedral && !UrpRenderPipelineProvider.IsHdrTextureFormat(probe.SourceFormat)
                ? PreviewTextureFormat.R11G11B10Float : PreviewTextureFormat.Rgba16Float;
            var target = _device.CreateTexture(new PreviewTextureDesc(
                Width: size,
                Height: size,
                Format: format,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                Dimension: octahedral ? ShaderPreviewTextureDimension.Texture2D : ShaderPreviewTextureDimension.Cube,
                MipLevels: HdrpProbeMipCount,
                ArraySize: faces));

            try
            {
                // Unity reconstructs the specular mip chain from the original radiance.
                var cb = new HdrpProbeFilterCb();
                if (probe.HdrLinear.W != 0f)
                {
                    var decode = UrpRenderPipelineProvider.ComputeSpecCubeHdrParams(probe.SourceFormat, isHdrProbe: true);
                    cb.DecodeScale = decode.X;
                    cb.DecodeExponent = decode.Y;
                }
                for (int mip = 0; mip < HdrpProbeMipCount; mip++)
                {
                    int mipSize = size >> mip;
                    cb.SampleCount = (uint)HdrpProbeSamples[mip];
                    if (octahedral)
                    {
                        int padding = Math.Max(HdrpProbePadding, 2 << mip);
                        cb.ProjectionScale = 1f + (float)padding / (size - HdrpProbePadding);
                    }
                    for (int face = 0; face < faces; face++)
                    {
                        token.ThrowIfCancellationRequested();
                        cb.FaceIndex = (uint)face;
                        _device.UpdateBuffer<HdrpProbeFilterCb>(_hdrpProbeFilterCb, [cb]);
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: target,
                            DepthTarget: default,
                            Pipeline: _hdrpProbeFilterPipeline,
                            ViewportX: 0,
                            ViewportY: 0,
                            ViewportWidth: mipSize,
                            ViewportHeight: mipSize,
                            RenderTargetArraySlice: face,
                            RenderTargetMipSlice: mip));
                        _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpProbeFilterCb);
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, _hdrpProbeKernels[mip]);
                        _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, probe.Cubemap.Image);
                        _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                        _device.DrawVertices(3);
                    }
                }
                _device.ClearBindings();
                _hdrpPrefilteredProbes.Add(key, target);
                return target;
            }
            catch
            {
                _device.ClearBindings();
                ReleaseTexture(target);
                throw;
            }
        }

        internal static void BuildHdrpProbeKernel(int mip, Span<Vec4> samples)
        {
            samples.Clear();
            if (mip == 0)
            {
                samples[0] = new Vec4(0f, 0f, 1f, 1f);
                return;
            }

            // Invert the HDRP roughness-to-LOD curve, then integrate the visible GGX lobe.
            float lod = mip / (float)(HdrpProbeMipCount - 1);
            float p = (1.7f - MathF.Sqrt(2.89f - 2.8f * lod)) / 1.4f;
            float a2 = p * p * p * p;
            int count = HdrpProbeSamples[mip];
            int sequenceLength = (int)MathF.Floor((count - 0.5f) * (1f + a2)) + 1;
            float weightSum = 0f;
            for (int i = 0; i < count; i++)
            {
                float u = (i + 0.5f) / sequenceLength;
                float nh2 = (1f - u) / (1f + (a2 - 1f) * u);
                float nl = 2f * nh2 - 1f;
                float radius = MathF.Sqrt(MathF.Max(0f, 1f - nl * nl));
                var (sin, cos) = MathF.SinCos(MathF.Tau * (i * 0.61803398875f % 1f));
                float weight = nl / (nl + MathF.Sqrt(nl * nl * (1f - a2) + a2));
                samples[i] = new Vec4(radius * cos, radius * sin, nl, weight);
                weightSum += weight;
            }
            for (int i = 0; i < count; i++)
                samples[i].W /= weightSum;
        }

        private void ClearHdrpPrefilteredProbes()
        {
            foreach (var tex in _hdrpPrefilteredProbes.Values)
            {
                ReleaseTexture(tex);
            }
            _hdrpPrefilteredProbes.Clear();
            Array.Clear(_hdrpProbeSlotSource);
            Array.Clear(_hdrpProbeSlotLastFrame);
        }

        private void EnsureHdrpSkyBaked(SceneFrameContext frameCtx, CancellationToken token)
        {
            var state = frameCtx.HdrpVolumeState;
            string hdriId = state.SkyType == Scene3DHdrpSkyType.Hdri ? state.HdriSky.Cubemap.EffectiveUniqueId : string.Empty;
            var sunDir = state.SkyType == Scene3DHdrpSkyType.PhysicallyBased ? frameCtx.MainLightDirLH : default;
            var sunColor = state.SkyType == Scene3DHdrpSkyType.PhysicallyBased ? frameCtx.MainLightColorLinear : default;

            var key = new HdrpSkyCacheKey(
                state.SkyType,
                state.SkyType == Scene3DHdrpSkyType.Hdri ? _hdrpSkyCubemapsGeneration : 0L,
                hdriId,
                state.ActiveSky,
                state.SkyType == Scene3DHdrpSkyType.PhysicallyBased ? state.PhysicallyBasedSky : default,
                state.SkyType == Scene3DHdrpSkyType.Gradient ? state.GradientSky : default,
                sunDir,
                sunColor);

            if (_hdrpSkyBaked && _hdrpSkyCacheKey == key)
            {
                return;
            }

            if (state.SkyType == Scene3DHdrpSkyType.Hdri)
            {
                if (!TryResolveHdrpSkyCubemap(state.HdriSky.Cubemap, out var sourceCube))
                {
                    _hdrpSkyBaked = false;
                    return;
                }

                EnsureHdrpSkyResources();
                float rotRad = state.HdriSky.Sky.Rotation * (MathF.PI / 180f);
                var (sinRot, cosRot) = MathF.SinCos(rotRad);
                float intensity = MathF.Max(0f, state.HdriSky.Sky.IntensityMultiplier);

                for (int face = 0; face < 6; face++)
                {
                    token.ThrowIfCancellationRequested();
                    var cb = new HdrpSkyCopyCb
                    {
                        FaceIndex = (uint)face,
                        CosRot = cosRot,
                        SinRot = sinRot,
                        Intensity = intensity
                    };
                    _device.UpdateBuffer<HdrpSkyCopyCb>(_hdrpSkyCopyCb, [cb]);
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: _hdrpSkyHdriRawCube,
                        DepthTarget: default,
                        Pipeline: _hdrpSkyCopyPipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: SkyboxCubemapSize,
                        ViewportHeight: SkyboxCubemapSize,
                        RenderTargetArraySlice: face,
                        RenderTargetMipSlice: 0));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSkyCopyCb.Slot, _hdrpSkyCopyCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sourceCube.Image);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                    _device.DrawVertices(3);
                }

                _device.ClearBindings();
                PrefilterCubemapToTarget(_hdrpSkyHdriRawCube, SkyboxCubemapSize, _hdrpSkyCube, SkyboxCubemapSize, token);
                PrefilterCubemapToTarget(_hdrpSkyHdriRawCube, SkyboxCubemapSize, _hdrpSkyCubeArray, SkyboxCubemapSize, token);
                _device.ClearBindings();

                // Project 6-face strip (16x16 per face at mip 1) to exact L2 SH once on sky change.
                var stripCb = new HdrpSkyStripCb { SampleMip = 1f };
                _device.UpdateBuffer<HdrpSkyStripCb>(_hdrpSkyStripCb, [stripCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpSkyStripTarget,
                    DepthTarget: default,
                    Pipeline: _hdrpSkyStripPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: HdrpSkyStripFaceSize * 6,
                    ViewportHeight: HdrpSkyStripFaceSize));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSkyStripCb.Slot, _hdrpSkyStripCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpSkyCube);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();

                var stripPixels = ReadRawHdrPixelsView(_hdrpSkyStripTarget, HdrpSkyStripFaceSize * 6, HdrpSkyStripFaceSize);
                _hdrpSkySh = IntegrateCubemapStripToSh(stripPixels, HdrpSkyStripFaceSize);
                _hdrpSkyCacheKey = key;
                _hdrpSkyBaked = true;
                return;
            }

            if (state.SkyType is Scene3DHdrpSkyType.Gradient or Scene3DHdrpSkyType.PhysicallyBased)
            {
                EnsureHdrpSkyResources();
                _hdrpSkyCpuFaceScratch ??= new Half[HdrpProcSkySize * HdrpProcSkySize * 4];
                _hdrpSkySh = BuildProceduralHdrpSkyCubemapAndSh(state, sunDir, sunColor, _hdrpSkyCpuFaceScratch);

                PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpSkyCube, SkyboxCubemapSize, token);
                PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpSkyCubeArray, SkyboxCubemapSize, token);
                _device.ClearBindings();

                _hdrpSkyCacheKey = key;
                _hdrpSkyBaked = true;
                return;
            }

            _hdrpSkyBaked = false;
        }

        private bool TryResolveHdrpSkyCubemap(Scene3DAssetRef cubemapRef, out ShaderPreviewRenderer.GpuTexture gpuTex)
        {
            if (cubemapRef.IsValid)
            {
                if (_hdrpSkyCubemaps.TryGetValue(cubemapRef.EffectiveUniqueId, out gpuTex))
                {
                    return true;
                }

                string fallbackKey = $"{cubemapRef.SourceFileName}#{cubemapRef.PathId}";
                if (_hdrpSkyCubemaps.TryGetValue(fallbackKey, out gpuTex))
                {
                    return true;
                }
            }

            gpuTex = default;
            return false;
        }

        private void PrefilterCubemapToTarget(
            GpuTextureHandle sourceCube,
            int sourceSize,
            GpuTextureHandle destinationCube,
            int destinationSize,
            CancellationToken token)
        {
            for (int mip = 0; mip < SkyboxCubemapMips; mip++)
            {
                int mipSize = Math.Max(1, destinationSize >> mip);
                float roughness = mip == 0 ? 0f : mip / (float)(SkyboxCubemapMips - 1);
                uint sampleCount = mip == 0 ? 1u : 32u;

                for (int face = 0; face < 6; face++)
                {
                    token.ThrowIfCancellationRequested();
                    var cb = CubemapPrefilterCb.CreateDefault((uint)face, roughness, sourceSize, sampleCount);
                    _device.UpdateBuffer<CubemapPrefilterCb>(_cubemapPrefilterCb, [cb]);

                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: destinationCube,
                        DepthTarget: default,
                        Pipeline: _cubemapPrefilterPipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: mipSize,
                        ViewportHeight: mipSize,
                        RenderTargetArraySlice: face,
                        RenderTargetMipSlice: mip));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, CubemapPrefilterCb.Slot, _cubemapPrefilterCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.CubemapPrefilterSourceSlot, sourceCube);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.CubemapPrefilterSamplerSlot, _cubemapLinearClampSampler);
                    _device.DrawVertices(3);
                }
            }
        }

        private UnityShaderShVectors BuildProceduralHdrpSkyCubemapAndSh(
            in EvaluatedHdrpVolumeState state,
            Vec3 sunDirLH,
            Vec3 sunColorLinear,
            Half[] faceBuffer)
        {
            bool isGradient = state.SkyType == Scene3DHdrpSkyType.Gradient;
            float rotRad = state.ActiveSky.Rotation * (MathF.PI / 180f);
            var (sinRot, cosRot) = MathF.SinCos(rotRad);
            float intensity = MathF.Max(0f, state.SkyIntensityMultiplier);

            // GradientSky parameters (serialized linear HDR colors in HDRP)
            var gradTop = Vec3.Max(state.GradientSky.Top, Vec3.Zero);
            var gradMid = Vec3.Max(state.GradientSky.Middle, Vec3.Zero);
            var gradBot = Vec3.Max(state.GradientSky.Bottom, Vec3.Zero);
            float gradDiff = MathF.Max(state.GradientSky.GradientDiffusion, 1e-4f);

            // PhysicallyBasedSky parameters (tints serialized sRGB -> convert to linear)
            var pbs = state.PhysicallyBasedSky;
            var airTint = SrgbVectorToLinear(pbs.AirTint);
            var aerosolTint = SrgbVectorToLinear(pbs.AerosolTint);
            var groundTint = SrgbVectorToLinear(pbs.GroundTint);
            var horizonTint = SrgbVectorToLinear(pbs.HorizonTint);
            var zenithTint = SrgbVectorToLinear(pbs.ZenithTint);

            var betaR = new Vec3(
                MathF.Max(pbs.AirDensityR, 0f),
                MathF.Max(pbs.AirDensityG, 0f),
                MathF.Max(pbs.AirDensityB, 0f)) * airTint;
            var betaM = new Vec3(MathF.Max(pbs.AerosolDensity, 0f)) * aerosolTint * 0.08f;
            float g = Math.Clamp(pbs.AerosolAnisotropy, -0.95f, 0.95f);
            float g2 = g * g;
            float horizonShiftPower = MathF.Pow(2f, Math.Clamp(pbs.HorizonZenithShift, -1f, 1f) * 2f);
            float saturation = Math.Clamp(pbs.ColorSaturation, 0f, 2f);

            Vec3 effSunDir;
            Vec3 effSunColor;
            if (sunColorLinear.LengthSquared() > 1e-4f && sunDirLH.LengthSquared() > 1e-6f)
            {
                effSunDir = Vec3.Normalize(sunDirLH);
                if (effSunDir.Y < 0.04f)
                {
                    effSunDir = Vec3.Normalize(new Vec3(effSunDir.X, 0.04f, effSunDir.Z));
                }
                effSunColor = Vec3.Clamp(sunColorLinear, new Vec3(0.15f), new Vec3(12f));
            }
            else
            {
                effSunDir = Vec3.Normalize(new Vec3(0.3f, 0.35f, 0.88f));
                effSunColor = new Vec3(0.45f, 0.52f, 0.65f);
            }

            float sunAirmassR = SphericalAirmass(effSunDir.Y, 120f);
            float sunAirmassM = SphericalAirmass(effSunDir.Y, 80f);
            var sunTrans = ExpVec3(-(betaR * sunAirmassR + betaM * sunAirmassM));
            var horizonAvg = EvaluatePhysicallyBasedUpper(
                dirY: 0.02f,
                cosTheta: 0f,
                betaR, betaM, g, g2, effSunColor, sunTrans, horizonTint, zenithTint, horizonShiftPower, intensity);
            var groundColor = (effSunColor * MathF.Max(effSunDir.Y, 0.1f) * 0.35f + horizonAvg * 0.5f) * groundTint * intensity;

            Span<double> shR = stackalloc double[9];
            Span<double> shG = stackalloc double[9];
            Span<double> shB = stackalloc double[9];
            double weightSum = 0.0;

            const float invSize = 1f / HdrpProcSkySize;
            int rowPitch = HdrpProcSkySize * 8;

            for (int face = 0; face < 6; face++)
            {
                int o = 0;
                for (int y = 0; y < HdrpProcSkySize; y++)
                {
                    float vc = 1f - 2f * ((y + 0.5f) * invSize);
                    for (int x = 0; x < HdrpProcSkySize; x++)
                    {
                        float uc = 2f * ((x + 0.5f) * invSize) - 1f;
                        var dir = CubemapFaceUvToDir(face, uc, vc);
                        var rotDir = new Vec3(dir.X * cosRot - dir.Z * sinRot, dir.Y, dir.X * sinRot + dir.Z * cosRot);

                        Vec3 rgb;
                        if (isGradient)
                        {
                            if (rotDir.Y >= 0f)
                            {
                                float t = MathF.Pow(Math.Clamp(rotDir.Y, 0f, 1f), gradDiff);
                                rgb = Vec3.Lerp(gradMid, gradTop, t) * intensity;
                            }
                            else
                            {
                                float t = MathF.Pow(Math.Clamp(-rotDir.Y, 0f, 1f), gradDiff);
                                rgb = Vec3.Lerp(gradMid, gradBot, t) * intensity;
                            }
                        }
                        else
                        {
                            float cosTheta = Math.Clamp(Vec3.Dot(rotDir, effSunDir), -1f, 1f);
                            var upper = EvaluatePhysicallyBasedUpper(
                                MathF.Max(rotDir.Y, 0f),
                                cosTheta,
                                betaR, betaM, g, g2, effSunColor, sunTrans, horizonTint, zenithTint, horizonShiftPower, intensity);
                            if (rotDir.Y >= 0f)
                            {
                                rgb = upper;
                            }
                            else
                            {
                                float gt = Math.Clamp(-rotDir.Y / 0.12f, 0f, 1f);
                                gt = gt * gt * (3f - 2f * gt);
                                rgb = Vec3.Lerp(upper, groundColor, gt);
                            }

                            if (MathF.Abs(saturation - 1f) > 1e-4f)
                            {
                                float luma = rgb.X * 0.2126729f + rgb.Y * 0.7151522f + rgb.Z * 0.0721750f;
                                rgb = Vec3.Max(new Vec3(luma) + (rgb - new Vec3(luma)) * saturation, Vec3.Zero);
                            }
                        }

                        rgb = SanitizeHdrColor(rgb);
                        faceBuffer[o++] = (Half)rgb.X;
                        faceBuffer[o++] = (Half)rgb.Y;
                        faceBuffer[o++] = (Half)rgb.Z;
                        faceBuffer[o++] = (Half)1f;

                        double w = 1.0 / Math.Pow(1.0 + uc * uc + vc * vc, 1.5);
                        AccumulateShSample(dir, rgb, w, shR, shG, shB);
                        weightSum += w;
                    }
                }

                _device.UpdateTexture2D(
                    _hdrpSkyProcRawCube,
                    MemoryMarshal.AsBytes(faceBuffer.AsSpan()),
                    rowPitch,
                    arraySlice: face,
                    mipLevel: 0);
            }

            return FinalizeSh(shR, shG, shB, weightSum);

            static float SphericalAirmass(float y, float rOverH)
            {
                float ry = rOverH * MathF.Max(y, 0f);
                return MathF.Sqrt(ry * ry + 2f * rOverH + 1f) - ry;
            }

            static Vec3 ExpVec3(Vec3 v) => new(MathF.Exp(v.X), MathF.Exp(v.Y), MathF.Exp(v.Z));

            static Vec3 EvaluatePhysicallyBasedUpper(
                float dirY,
                float cosTheta,
                Vec3 betaR,
                Vec3 betaM,
                float g,
                float g2,
                Vec3 sunColor,
                Vec3 sunTrans,
                Vec3 horizonTint,
                Vec3 zenithTint,
                float shiftPower,
                float intensity)
            {
                float airR = SphericalAirmass(dirY, 120f);
                float airM = SphericalAirmass(dirY, 80f);
                var tauR = betaR * airR;
                var tauM = betaM * airM;
                var transmittance = ExpVec3(-(tauR + tauM));

                float phaseR = (3f / (16f * MathF.PI)) * (1f + cosTheta * cosTheta);
                float mieDenom = MathF.Max(1f + g2 - 2f * g * cosTheta, 1e-4f);
                float phaseM = (1f - g2) / (4f * MathF.PI * mieDenom * MathF.Sqrt(mieDenom));

                var sigmaT = Vec3.Max(tauR + tauM, new Vec3(1e-4f));
                var singleScatter = sunColor * sunTrans * ((tauR * phaseR + tauM * phaseM) / sigmaT) * (Vec3.One - transmittance);
                var multiScatter = sunColor * (sunTrans * 0.12f + new Vec3(0.04f)) * (Vec3.One - ExpVec3(-(tauR * 0.85f + tauM * 0.5f)));
                var sky = (singleScatter * 3.5f + multiScatter) * intensity;

                float zenithT = MathF.Pow(Math.Clamp(dirY, 0f, 1f), shiftPower);
                var tint = Vec3.Lerp(horizonTint, zenithTint, zenithT);
                return sky * tint;
            }
        }

        private static UnityShaderShVectors IntegrateCubemapStripToSh(ReadOnlySpan<Half> stripRgba, int faceSize)
        {
            int stripWidth = faceSize * 6;
            if (stripRgba.Length < stripWidth * faceSize * 4)
            {
                return default;
            }

            Span<double> shR = stackalloc double[9];
            Span<double> shG = stackalloc double[9];
            Span<double> shB = stackalloc double[9];
            double weightSum = 0.0;
            float invSize = 1f / faceSize;

            for (int y = 0; y < faceSize; y++)
            {
                float vc = 1f - 2f * ((y + 0.5f) * invSize);
                int rowOffset = y * stripWidth;
                for (int face = 0; face < 6; face++)
                {
                    int faceBase = (rowOffset + face * faceSize) * 4;
                    for (int x = 0; x < faceSize; x++)
                    {
                        float uc = 2f * ((x + 0.5f) * invSize) - 1f;
                        int idx = faceBase + x * 4;
                        var rgb = SanitizeHdrColor(new Vec3((float)stripRgba[idx], (float)stripRgba[idx + 1], (float)stripRgba[idx + 2]));
                        var dir = CubemapFaceUvToDir(face, uc, vc);
                        double w = 1.0 / Math.Pow(1.0 + uc * uc + vc * vc, 1.5);
                        AccumulateShSample(dir, rgb, w, shR, shG, shB);
                        weightSum += w;
                    }
                }
            }

            return FinalizeSh(shR, shG, shB, weightSum);
        }

        private static Vec3 CubemapFaceUvToDir(int face, float uc, float vc)
        {
            var raw = face switch
            {
                0 => new Vec3(1f, vc, -uc),
                1 => new Vec3(-1f, vc, uc),
                2 => new Vec3(uc, 1f, -vc),
                3 => new Vec3(uc, -1f, vc),
                4 => new Vec3(uc, vc, 1f),
                _ => new Vec3(-uc, vc, -1f)
            };
            return Vec3.Normalize(raw);
        }

        private static Vec3 SanitizeHdrColor(Vec3 rgb) => new(
            float.IsFinite(rgb.X) ? Math.Clamp(rgb.X, 0f, 65504f) : 0f,
            float.IsFinite(rgb.Y) ? Math.Clamp(rgb.Y, 0f, 65504f) : 0f,
            float.IsFinite(rgb.Z) ? Math.Clamp(rgb.Z, 0f, 65504f) : 0f);

        private static void AccumulateShSample(
            Vec3 dir,
            Vec3 rgb,
            double weight,
            Span<double> shR,
            Span<double> shG,
            Span<double> shB)
        {
            double x = dir.X;
            double y = dir.Y;
            double z = dir.Z;

            Span<double> basis =
            [
                SphericalHarmonicsL2.C0,
                SphericalHarmonicsL2.C1 * y,
                SphericalHarmonicsL2.C1 * z,
                SphericalHarmonicsL2.C1 * x,
                SphericalHarmonicsL2.C2 * (x * y),
                SphericalHarmonicsL2.C2 * (y * z),
                SphericalHarmonicsL2.C3 * (3.0 * z * z - 1.0),
                SphericalHarmonicsL2.C2 * (x * z),
                SphericalHarmonicsL2.C4 * (x * x - y * y)
            ];

            double wr = rgb.X * weight;
            double wg = rgb.Y * weight;
            double wb = rgb.Z * weight;
            for (int i = 0; i < 9; i++)
            {
                double b = basis[i];
                shR[i] += wr * b;
                shG[i] += wg * b;
                shB[i] += wb * b;
            }
        }

        private static UnityShaderShVectors FinalizeSh(
            ReadOnlySpan<double> shR,
            ReadOnlySpan<double> shG,
            ReadOnlySpan<double> shB,
            double weightSum)
        {
            if (weightSum <= 1e-9)
            {
                return default;
            }

            double norm = 4.0 * Math.PI / weightSum;
            // Lambertian cosine-lobe convolution divided by PI, multiplied by real SH basis constants for Unity shader packing.
            ReadOnlySpan<double> scale =
            [
                norm * 1.0 * SphericalHarmonicsL2.C0,
                norm * (2.0 / 3.0) * SphericalHarmonicsL2.C1,
                norm * (2.0 / 3.0) * SphericalHarmonicsL2.C1,
                norm * (2.0 / 3.0) * SphericalHarmonicsL2.C1,
                norm * 0.25 * SphericalHarmonicsL2.C2,
                norm * 0.25 * SphericalHarmonicsL2.C2,
                norm * 0.25 * SphericalHarmonicsL2.C3,
                norm * 0.25 * SphericalHarmonicsL2.C2,
                norm * 0.25 * SphericalHarmonicsL2.C4
            ];

            Span<float> packed = stackalloc float[SphericalHarmonicsL2.CoefficientCount];
            for (int i = 0; i < 9; i++)
            {
                double s = scale[i];
                packed[i] = (float)(shR[i] * s);
                packed[9 + i] = (float)(shG[i] * s);
                packed[18 + i] = (float)(shB[i] * s);
            }

            return SphericalHarmonicsL2.ToUnityShaderVectors(packed);
        }

        private bool DrawHdrpSkyBackdrop(
            GpuTextureHandle colorTarget,
            GpuTextureHandle depthTarget,
            SceneFrameContext frameCtx)
        {
            bool heightFog = frameCtx.HdrpFog.Enabled && !frameCtx.AdvancedPostFx.HasVolumetricFog;
            if (!frameCtx.Options.EnableSkybox && !heightFog)
            {
                return false;
            }

            var camHdrp = frameCtx.SceneLighting?.Camera?.Hdrp;
            var clearMode = camHdrp?.ClearColorMode ?? Scene3DHdrpClearColorMode.Sky;
            if (clearMode == Scene3DHdrpClearColorMode.None)
            {
                return false;
            }

            bool solidColor = clearMode == Scene3DHdrpClearColorMode.Color
                || (heightFog && (!frameCtx.Options.EnableSkybox || !frameCtx.HasHdrpSky));
            bool studioBackdrop = !solidColor
                && !frameCtx.HasHdrpSky
                && frameCtx.HasHdrpLightingIbl
                && !HasExplicitHdrpSkyNoneOverride(frameCtx.SceneLighting?.Environment?.HdrpVolumes);
            if (!frameCtx.HasHdrpVolumeState && !studioBackdrop)
            {
                return false;
            }
            if (!solidColor && !frameCtx.HasHdrpSky && !studioBackdrop)
            {
                return false;
            }

            EnsureHdrpSkyResources();
            if (!studioBackdrop && heightFog && _depthTexture.IsValid)
            {
                DrawHdrpSkyWithFog(colorTarget, solidColor, camHdrp?.BackgroundColorHdr ?? Vec4.Zero, frameCtx);
                return true;
            }

            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!System.Numerics.Matrix4x4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                invVp = System.Numerics.Matrix4x4.Identity;
            }

            var viewForward = HdrpDeferredLighting.ViewForward(frameCtx.View, frameCtx.RenderProjection);
            float skyExposure = studioBackdrop ? 1f : frameCtx.HdrpExposureMultiplier;
            float skyAutoExposure = !studioBackdrop && frameCtx.HdrpAutoExposureActive ? 1f : 0f;
            var cb = new HdrpSkyBackdropCb
            {
                InvViewProj = invVp,
                SkyParams = new Vec4(skyExposure, solidColor ? 1f : 0f, viewForward.W, skyAutoExposure),
                BackgroundColorHdr = camHdrp?.BackgroundColorHdr ?? Vec4.Zero,
                OrthoForward = new Vec4(-viewForward.X, -viewForward.Y, -viewForward.Z, 0f)
            };
            _device.UpdateBuffer<HdrpSkyBackdropCb>(_hdrpSkyBackdropCb, [cb]);

            var skyCube = frameCtx.HdrpSkyCube.IsValid ? frameCtx.HdrpSkyCube : EnsureHdrpBlackCube();
            var expTex = _hdrpExposureTexture.IsValid ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: colorTarget,
                DepthTarget: depthTarget,
                Pipeline: depthTarget.IsValid ? _hdrpSkyBackdropDepthPipeline : _hdrpSkyBackdropPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSkyBackdropCb.Slot, _hdrpSkyBackdropCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, skyCube);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, expTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            return true;
        }

        private void DrawHdrpSkyWithFog(
            GpuTextureHandle colorTarget,
            bool solidColor,
            Vec4 backgroundColorHdr,
            SceneFrameContext frameCtx)
        {
            if (!_hdrpResolvePipeline.IsValid)
                _hdrpResolvePipeline = CreateDeferredResolvePipeline(HdrpDeferredLighting.SceneFragment.Value);

            Span<Vec4> cb = stackalloc Vec4[HdrpDeferredLighting.SceneConstantVectorCount];
            cb.Clear();
            HdrpDeferredLighting.WriteCamera(cb, frameCtx.View, frameCtx.RenderProjection, frameCtx.Width, frameCtx.Height);
            cb[9] = new(frameCtx.HdrpAutoExposureActive ? -1f : frameCtx.HdrpExposureMultiplier, 0f, SkyboxCubemapMips - 1, Bits(255u));
            FillHdrpFogAndExtraResolveCb(cb, frameCtx, skyOnlyPass: true, skySolidColor: solidColor, skyBackgroundHdr: backgroundColorHdr);

            if (!_hdrpResolveCb.IsValid)
                _hdrpResolveCb = _device.CreateBuffer<Vec4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<Vec4>(_hdrpResolveCb, cb);

            var skyCube = frameCtx.HdrpSkyCube.IsValid ? frameCtx.HdrpSkyCube : EnsureHdrpBlackCube();
            var expTex = _hdrpExposureTexture.IsValid ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: colorTarget,
                DepthTarget: default,
                Pipeline: _hdrpResolvePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpResolveCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, _depthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 8, skyCube);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 19, expTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private void FillHdrpFogAndExtraResolveCb(
            Span<Vec4> cb,
            SceneFrameContext frameCtx,
            bool skyOnlyPass,
            bool skySolidColor,
            Vec4 skyBackgroundHdr)
        {
            var fog = frameCtx.HdrpFog;

            // cb[14]: _ActiveProbeCount, _FogEnabled, _SkyOnlyPass, _SkyClearMode
            cb[14] = new Vec4(
                Bits(skyOnlyPass ? 0u : frameCtx.HdrpActiveProbeCount),
                Bits(fog.Enabled && !frameCtx.AdvancedPostFx.HasVolumetricFog ? 1u : 0u),
                Bits(skyOnlyPass ? 1u : 0u),
                Bits(skySolidColor ? 1u : 0u));

            // cb[15]: _CookieAtlasSize
            cb[15] = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                ? new Vec4(HdrpCookieAtlasSize, HdrpCookieAtlasSize, 1f / HdrpCookieAtlasSize, 1f / HdrpCookieAtlasSize)
                : Vec4.One;

            // cb[16..19]: _FogColorAndMode, _FogHeightAndExtinction, _FogMipAndMaxDist, _SkyBackgroundColor
            cb[16] = new Vec4(fog.FogColor.X, fog.FogColor.Y, fog.FogColor.Z, fog.ColorMode);
            cb[17] = new Vec4(fog.HeightFogBaseHeightRWS, fog.HeightFogExponents.X, fog.HeightFogExponents.Y, fog.HeightFogBaseExtinction);
            cb[18] = new Vec4(fog.MipFogParameters.X, fog.MipFogParameters.Y, fog.MipFogParameters.Z, fog.MaxFogDistance);
            cb[19] = new Vec4(skyBackgroundHdr.X, skyBackgroundHdr.Y, skyBackgroundHdr.Z, SkyboxCubemapMips - 1);

            FillHdrpScreenLighting(cb[20..28], frameCtx, skyOnlyPass);
        }

        private static void FillHdrpScreenLighting(Span<Vec4> cb, SceneFrameContext frameCtx, bool skyOnlyPass)
        {
            var relVp = HdrpDeferredLighting.RelativeView(frameCtx.View) * frameCtx.RenderProjection;
            MemoryMarshal.Write(MemoryMarshal.AsBytes(cb[..4]), in relVp);
            cb[4] = new Vec4(
                frameCtx.RenderProjection.M31,
                frameCtx.RenderProjection.M32,
                frameCtx.RenderProjection.M33,
                frameCtx.RenderProjection.M34);

            // cb[5..7]: _ContactShadowParams0/1/2 (.w on cb[7] encodes SSAO DirectLightingStrength; <0 = SSAO disabled)
            float ssaoDirectStrength = !skyOnlyPass && frameCtx.HdrpSsaoReady && frameCtx.HasHdrpVolumeState
                ? Math.Clamp(frameCtx.HdrpVolumeState.AmbientOcclusion.DirectLightingStrength, 0f, 1f)
                : -1f;
            if (!skyOnlyPass
                && frameCtx.Options.EnableShadows
                && frameCtx.HasHdrpVolumeState
                && frameCtx.HdrpVolumeState.ContactShadows is { Enable: true, Opacity: > 1e-4f, Length: > 1e-4f } cs)
            {
                float maxDist = MathF.Max(cs.MaxDistance, 0.05f);
                float minDist = Math.Clamp(cs.MinDistance, 0f, maxDist);
                float fadeDist = Math.Clamp(cs.FadeDistance, 1e-4f, maxDist);
                float fadeInDist = Math.Clamp(cs.FadeInDistance, 1e-6f, maxDist);
                float distScale = float.IsFinite(cs.DistanceScaleFactor) ? Math.Clamp(cs.DistanceScaleFactor, 0f, 1f) : 0.5f;
                float rayBias = float.IsFinite(cs.RayBias) ? Math.Clamp(cs.RayBias, 0f, 1f) * 0.01f : 0.002f;
                float thickness = float.IsFinite(cs.ThicknessScale) ? Math.Clamp(cs.ThicknessScale, 0.02f, 1f) * 10f : 1.5f;
                int samples = cs.SampleCount;

                cb[5] = new Vec4(MathF.Max(cs.Length, 1e-4f), Math.Clamp(cs.Opacity, 0f, 1f), distScale, rayBias);
                cb[6] = new Vec4(minDist, maxDist, 1f / fadeDist, 1f / fadeInDist);
                cb[7] = new Vec4(thickness, samples, 1f, ssaoDirectStrength);
            }
            else
            {
                cb[5] = default;
                cb[6] = default;
                cb[7] = new Vec4(0f, 0f, 0f, ssaoDirectStrength);
            }
        }

        private int ResolveHdrpGeneration(SceneFrameContext frameCtx)
        {
            if (frameCtx.SceneLighting?.Environment?.HdrpSettings is { HdrpGeneration: > 0 } envGen)
                return envGen.HdrpGeneration;
            if (_hdrpDecalSettings is { HdrpGeneration: > 0 } decGen)
                return decGen.HdrpGeneration;
            if (_hdrpDeferredScratch.Count > 0
                && TryGetMaterial(_hdrpDeferredScratch[0].MaterialKey, out var mat)
                && mat.Scene.HdrpSettings is { HdrpGeneration: > 0 } matGen)
                return matGen.HdrpGeneration;
            return 14;
        }

        private void EnsureHdrpTonemapPipeline()
        {
            if (_hdrpTonemapInitialized)
            {
                return;
            }

            EnsureFullscreenPostPipelines();
            _hdrpTonemapResolvePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpTonemapResolvePs),
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpCameraColorBuffer = _device.CreateBuffer<HdrpCameraColorCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpCameraColorLast = new HdrpCameraColorCb
            {
                CameraColor = new Vec4(float.NaN),
                ColorFilterAndHue = new Vec4(float.NaN)
            };
            _hdrpTonemapInitialized = true;
        }

        private HdrpCameraColorCb BuildHdrpTonemapCb(
            SceneFrameContext frameCtx,
            int width,
            int height,
            out GpuTextureHandle bloomTex,
            out GpuTextureHandle autoExpTex)
        {
            ref readonly var state = ref frameCtx.HdrpVolumeState;
            var cameraColor = state.ToCameraColor(hdrGrading: true);
            var filter = state.ColorAdjustments.ColorFilter;
            float hue = float.IsFinite(state.ColorAdjustments.HueShift) ? state.ColorAdjustments.HueShift / 360f : 0f;

            bool useAutoExp = frameCtx.HdrpAutoExposureActive && frameCtx.HdrpAutoExposureStateTex.IsValid;
            autoExpTex = useAutoExp ? frameCtx.HdrpAutoExposureStateTex : EnsureHdrpNeutralAutoExpTexture();

            bool bloomActive = state.Bloom.Intensity > 0.001f && frameCtx.HdrpBloomTexture.IsValid;
            bloomTex = bloomActive ? frameCtx.HdrpBloomTexture : EnsureHdrpBlack2D();
            Vec4 bloomCurve = default;
            Vec4 bloomTintInt = default;
            if (bloomActive)
            {
                ComputeHdrpBloomThresholdCurve(state.Bloom.Threshold, out float lthresh, out var curve);
                float uberInt = MathF.Pow(2f, Math.Clamp(state.Bloom.Intensity, 0f, 1f)) - 1f;
                var tint = Vec3.Max(state.Bloom.TintLinear, Vec3.Zero);
                float tintLum = tint.X * 0.2126f + tint.Y * 0.7152f + tint.Z * 0.0722f;
                var tintNorm = tintLum > 1e-5f ? (tint / tintLum) : Vec3.One;
                bloomCurve = new Vec4(lthresh, curve.X, curve.Y, curve.Z);
                bloomTintInt = new Vec4(tintNorm, uberInt);
            }

            Vec4 vigParams0 = default;
            Vec4 vigParams1 = new(1f, 1f, 0f, useAutoExp ? 1f : 0f);
            Vec4 vigColor = default;
            if (state.Vignette.Mode == 0 && state.Vignette.Intensity > 0.001f)
            {
                var v = state.Vignette;
                float cx = float.IsFinite(v.Center.X) ? v.Center.X : 0.5f;
                float cy = float.IsFinite(v.Center.Y) ? v.Center.Y : 0.5f;
                float intensity3 = Math.Clamp(v.Intensity, 0f, 1f) * 3f;
                float smooth5 = Math.Clamp(v.Smoothness, 0.01f, 1f) * 5f;
                float roundness = Math.Clamp(v.Roundness, 0f, 1f);
                float roundnessPow = (1f - roundness) * 6f + roundness;
                float aspectX = v.Rounded && height > 0 ? (float)width / height : 1f;
                var vc = Vec3.Max(v.ColorLinear, Vec3.Zero);
                vigParams0 = new Vec4(cx, cy, intensity3, smooth5);
                vigParams1 = new Vec4(roundnessPow, aspectX, Math.Clamp(v.Opacity, 0f, 1f), useAutoExp ? 1f : 0f);
                vigColor = new Vec4(vc, 0f);
            }

            bool hasWhiteBalance = false;
            Vec4 wbCoeffs = default;
            bool hasLgg = false;
            Vec4 lggLift = default;
            Vec4 lggGamma = default;
            Vec4 lggGain = default;
            bool hasSmh = false;
            Vec4 smhShadows = default;
            Vec4 smhMidtones = default;
            Vec4 smhHighlights = default;
            Vec4 smhRanges = default;
            Vec4 postFxFlags = default;

            if (frameCtx.AdvancedPostFx.HasHdrpExtendedColorGrading)
            {
                wbCoeffs = new Vec4(1f, 1f, 1f, 0f);
                lggGamma = new Vec4(1f, 1f, 1f, 0f);
                lggGain = new Vec4(1f, 1f, 1f, 0f);
                smhShadows = new Vec4(1f, 1f, 1f, 0f);
                smhMidtones = new Vec4(1f, 1f, 1f, 0f);
                smhHighlights = new Vec4(1f, 1f, 1f, 0f);
                smhRanges = new Vec4(0f, 0.3f, 0.55f, 1f);

                if (frameCtx.AdvancedPostFx.WhiteBalance is { } wb)
                {
                    float temp = float.IsFinite(wb.Temperature) ? Math.Clamp(wb.Temperature, -100f, 100f) : 0f;
                    float tint = float.IsFinite(wb.Tint) ? Math.Clamp(wb.Tint, -100f, 100f) : 0f;
                    if (MathF.Abs(temp) > 1e-4f || MathF.Abs(tint) > 1e-4f)
                    {
                        wbCoeffs = new Vec4(ComputeWhiteBalanceLmsCoeffs(temp, tint), 0f);
                        hasWhiteBalance = true;
                    }
                }
                if (frameCtx.AdvancedPostFx.LiftGammaGain is { } lgg)
                {
                    PrepareUrpLiftGammaGain(lgg, out var lift, out var invGamma, out var gain);
                    if (lift.LengthSquared() > 1e-8f
                        || Vec3.DistanceSquared(invGamma, Vec3.One) > 1e-8f
                        || Vec3.DistanceSquared(gain, Vec3.One) > 1e-8f)
                    {
                        lggLift = new Vec4(lift, 0f);
                        lggGamma = new Vec4(invGamma, 0f);
                        lggGain = new Vec4(gain, 0f);
                        hasLgg = true;
                    }
                }
                if (frameCtx.AdvancedPostFx.ShadowsMidtonesHighlights is { } smh)
                {
                    PrepareUrpShadowsMidtonesHighlights(smh, out var shadows, out var midtones, out var highlights, out smhRanges);
                    if (Vec3.DistanceSquared(shadows, Vec3.One) > 1e-8f
                        || Vec3.DistanceSquared(midtones, Vec3.One) > 1e-8f
                        || Vec3.DistanceSquared(highlights, Vec3.One) > 1e-8f)
                    {
                        smhShadows = new Vec4(shadows, 0f);
                        smhMidtones = new Vec4(midtones, 0f);
                        smhHighlights = new Vec4(highlights, 0f);
                        hasSmh = true;
                    }
                }
                if (hasWhiteBalance || hasLgg || hasSmh)
                {
                    postFxFlags = new Vec4(0f, hasWhiteBalance ? 1f : 0f, hasLgg ? 1f : 0f, hasSmh ? 1f : 0f);
                }
                else
                {
                    wbCoeffs = default;
                    lggGamma = default;
                    lggGain = default;
                    smhShadows = default;
                    smhMidtones = default;
                    smhHighlights = default;
                    smhRanges = default;
                }
            }

            return new HdrpCameraColorCb
            {
                CameraColor = cameraColor.ShaderParameters,
                ColorFilterAndHue = new Vec4(
                    float.IsFinite(filter.X) ? MathF.Max(0f, filter.X) : 1f,
                    float.IsFinite(filter.Y) ? MathF.Max(0f, filter.Y) : 1f,
                    float.IsFinite(filter.Z) ? MathF.Max(0f, filter.Z) : 1f,
                    hue),
                BloomCurve = bloomCurve,
                BloomTintAndIntensity = bloomTintInt,
                VignetteParams0 = vigParams0,
                VignetteParams1 = vigParams1,
                VignetteColor = vigColor,
                WhiteBalanceCoeffs = wbCoeffs,
                LggLift = lggLift,
                LggGamma = lggGamma,
                LggGain = lggGain,
                SmhShadows = smhShadows,
                SmhMidtones = smhMidtones,
                SmhHighlights = smhHighlights,
                SmhRanges = smhRanges,
                PostFxFlags = postFxFlags
            };
        }

        private byte[] ExecuteGpuHdrpTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureHdrpTonemapPipeline();
            var cb = BuildHdrpTonemapCb(frameCtx, width, height, out var bloomTex, out var autoExpTex);
            return ExecuteGpuPostFxTonemapAndPresentCore(
                hdrTarget, bloomTex, autoExpTex, in cb, width, height, frameId, options, frameCtx, out sharedHandle, out presentSlotIndex);
        }

        private HdrpCameraColorCb BuildUrpTonemapCb(
            SceneFrameContext frameCtx,
            Scene3DCameraColor urpColor,
            int width,
            int height,
            out GpuTextureHandle bloomTex,
            out GpuTextureHandle autoExpTex)
        {
            var filter = urpColor.ColorFilter;
            float hue = float.IsFinite(urpColor.HueShift) ? urpColor.HueShift / 360f : 0f;
            autoExpTex = EnsureHdrpNeutralAutoExpTexture();

            var urpBloom = urpColor.Bloom;
            bool bloomActive = urpBloom.Enabled
                && float.IsFinite(urpBloom.Intensity)
                && urpBloom.Intensity > 0.001f
                && frameCtx.HdrpBloomTexture.IsValid;
            bloomTex = bloomActive ? frameCtx.HdrpBloomTexture : EnsureHdrpBlack2D();
            Vec4 bloomTintInt = default;
            if (bloomActive)
            {
                var tintNorm = NormalizeUrpBloomTintLinear(urpBloom.TintLinear);
                bloomTintInt = new Vec4(tintNorm, MathF.Max(0f, urpBloom.Intensity));
            }

            Vec4 vigParams0 = default;
            Vec4 vigParams1 = new(1f, 1f, 1f, 0f);
            Vec4 vigColor = default;
            var urpVig = urpColor.Vignette;
            if (urpVig.Enabled && float.IsFinite(urpVig.Intensity) && urpVig.Intensity > 0.001f)
            {
                float cx = float.IsFinite(urpVig.Center.X) ? urpVig.Center.X : 0.5f;
                float cy = float.IsFinite(urpVig.Center.Y) ? urpVig.Center.Y : 0.5f;
                float intensity3 = Math.Clamp(urpVig.Intensity, 0f, 1f) * 3f;
                float smooth5 = Math.Clamp(float.IsFinite(urpVig.Smoothness) ? urpVig.Smoothness : 0.2f, 0.01f, 1f) * 5f;
                float aspectX = urpVig.Rounded && height > 0 ? (float)width / height : 1f;
                var vc = new Vec3(
                    float.IsFinite(urpVig.ColorLinear.X) ? MathF.Max(0f, urpVig.ColorLinear.X) : 0f,
                    float.IsFinite(urpVig.ColorLinear.Y) ? MathF.Max(0f, urpVig.ColorLinear.Y) : 0f,
                    float.IsFinite(urpVig.ColorLinear.Z) ? MathF.Max(0f, urpVig.ColorLinear.Z) : 0f);
                vigParams0 = new Vec4(cx, cy, intensity3, smooth5);
                vigParams1 = new Vec4(1f, aspectX, 1f, 0f);
                vigColor = new Vec4(vc, 0f);
            }

            bool hasWhiteBalance = false;
            Vec4 wbCoeffs = new(1f, 1f, 1f, 0f);
            if (urpColor.WhiteBalanceState is { } wb)
            {
                float temp = float.IsFinite(wb.Temperature) ? Math.Clamp(wb.Temperature, -100f, 100f) : 0f;
                float tint = float.IsFinite(wb.Tint) ? Math.Clamp(wb.Tint, -100f, 100f) : 0f;
                if (MathF.Abs(temp) > 1e-4f || MathF.Abs(tint) > 1e-4f)
                {
                    wbCoeffs = new Vec4(ComputeWhiteBalanceLmsCoeffs(temp, tint), 0f);
                    hasWhiteBalance = true;
                }
            }

            bool hasLgg = false;
            Vec4 lggLift = default;
            Vec4 lggGamma = new(1f, 1f, 1f, 0f);
            Vec4 lggGain = new(1f, 1f, 1f, 0f);
            if (urpColor.LiftGammaGainState is { } lgg)
            {
                PrepareUrpLiftGammaGain(lgg, out var lift, out var invGamma, out var gain);
                if (lift.LengthSquared() > 1e-8f
                    || Vec3.DistanceSquared(invGamma, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(gain, Vec3.One) > 1e-8f)
                {
                    lggLift = new Vec4(lift, 0f);
                    lggGamma = new Vec4(invGamma, 0f);
                    lggGain = new Vec4(gain, 0f);
                    hasLgg = true;
                }
            }

            bool hasSmh = false;
            Vec4 smhShadows = new(1f, 1f, 1f, 0f);
            Vec4 smhMidtones = new(1f, 1f, 1f, 0f);
            Vec4 smhHighlights = new(1f, 1f, 1f, 0f);
            Vec4 smhRanges = new(0f, 0.3f, 0.55f, 1f);
            if (urpColor.ShadowsMidtonesHighlightsState is { } smh)
            {
                PrepareUrpShadowsMidtonesHighlights(smh, out var shadows, out var midtones, out var highlights, out smhRanges);
                if (Vec3.DistanceSquared(shadows, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(midtones, Vec3.One) > 1e-8f
                    || Vec3.DistanceSquared(highlights, Vec3.One) > 1e-8f)
                {
                    smhShadows = new Vec4(shadows, 0f);
                    smhMidtones = new Vec4(midtones, 0f);
                    smhHighlights = new Vec4(highlights, 0f);
                    hasSmh = true;
                }
            }

            return new HdrpCameraColorCb
            {
                CameraColor = urpColor.ShaderParameters,
                ColorFilterAndHue = new Vec4(
                    float.IsFinite(filter.X) ? MathF.Max(0f, filter.X) : 1f,
                    float.IsFinite(filter.Y) ? MathF.Max(0f, filter.Y) : 1f,
                    float.IsFinite(filter.Z) ? MathF.Max(0f, filter.Z) : 1f,
                    hue),
                BloomCurve = default,
                BloomTintAndIntensity = bloomTintInt,
                VignetteParams0 = vigParams0,
                VignetteParams1 = vigParams1,
                VignetteColor = vigColor,
                WhiteBalanceCoeffs = wbCoeffs,
                LggLift = lggLift,
                LggGamma = lggGamma,
                LggGain = lggGain,
                SmhShadows = smhShadows,
                SmhMidtones = smhMidtones,
                SmhHighlights = smhHighlights,
                SmhRanges = smhRanges,
                PostFxFlags = new Vec4(
                    bloomActive ? 1f : 0f,
                    hasWhiteBalance ? 1f : 0f,
                    hasLgg ? 1f : 0f,
                    hasSmh ? 1f : 0f)
            };
        }

        private byte[] ExecuteGpuUrpPostFxTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            Scene3DCameraColor urpColor,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureHdrpTonemapPipeline();
            var cb = BuildUrpTonemapCb(frameCtx, urpColor, width, height, out var bloomTex, out var autoExpTex);
            return ExecuteGpuPostFxTonemapAndPresentCore(
                hdrTarget, bloomTex, autoExpTex, in cb, width, height, frameId, options, frameCtx, out sharedHandle, out presentSlotIndex);
        }

        internal static Vec3 NormalizeUrpBloomTintLinear(Vec3 tintLinear)
        {
            var tint = new Vec3(
                float.IsFinite(tintLinear.X) ? MathF.Max(0f, tintLinear.X) : 1f,
                float.IsFinite(tintLinear.Y) ? MathF.Max(0f, tintLinear.Y) : 1f,
                float.IsFinite(tintLinear.Z) ? MathF.Max(0f, tintLinear.Z) : 1f);
            float tintLum = tint.X * 0.2126729f + tint.Y * 0.7151522f + tint.Z * 0.0721750f;
            return tintLum > 1e-5f ? (tint / tintLum) : Vec3.One;
        }

        internal static Vec3 ComputeWhiteBalanceLmsCoeffs(float temperature, float tint)
        {
            float t1 = temperature / 65f;
            float t2 = tint / 65f;
            float x = 0.31271f - t1 * (t1 < 0f ? 0.1f : 0.05f);
            float y = (2.87f * x - 3f * x * x - 0.27509507f) + t2 * 0.05f;
            y = MathF.Max(y, 1e-4f);
            float X = x / y;
            float Z = (1f - x - y) / y;
            float L = MathF.Max(0.7328f * X + 0.4296f - 0.1624f * Z, 1e-4f);
            float M = MathF.Max(-0.7036f * X + 1.6975f + 0.0061f * Z, 1e-4f);
            float S = MathF.Max(0.0030f * X + 0.0136f + 0.9834f * Z, 1e-4f);
            return new Vec3(0.949237f / L, 1.03542f / M, 1.08728f / S);
        }

        private static void PrepareUrpLiftGammaGain(
            Scene3DUrpLiftGammaGainState lgg,
            out Vec3 lift,
            out Vec3 invGamma,
            out Vec3 gain)
        {
            static float Luma(Vec3 c) => c.X * 0.2126729f + c.Y * 0.7151522f + c.Z * 0.0721750f;
            static Vec3 SafeRgb(Vec4 v) => new(
                float.IsFinite(v.X) ? MathF.Max(0f, v.X) : 1f,
                float.IsFinite(v.Y) ? MathF.Max(0f, v.Y) : 1f,
                float.IsFinite(v.Z) ? MathF.Max(0f, v.Z) : 1f);
            static float SafeW(Vec4 v) => float.IsFinite(v.W) ? Math.Clamp(v.W, -1f, 1f) : 0f;

            var liftRgb = SafeRgb(lgg.Lift);
            float liftLum = Luma(liftRgb);
            lift = ((liftRgb - new Vec3(liftLum)) + new Vec3(SafeW(lgg.Lift))) * 0.15f;

            var gammaRgb = SafeRgb(lgg.Gamma);
            float gammaLum = Luma(gammaRgb);
            var gamma = (gammaRgb - new Vec3(gammaLum)) + new Vec3(SafeW(lgg.Gamma) + 1f);
            invGamma = new Vec3(
                1f / MathF.Max(gamma.X, 0.01f),
                1f / MathF.Max(gamma.Y, 0.01f),
                1f / MathF.Max(gamma.Z, 0.01f));

            var gainRgb = SafeRgb(lgg.Gain);
            float gainLum = Luma(gainRgb);
            gain = Vec3.Max((gainRgb - new Vec3(gainLum)) + new Vec3(SafeW(lgg.Gain) + 1f), Vec3.Zero);
        }

        private static void PrepareUrpShadowsMidtonesHighlights(
            Scene3DUrpShadowsMidtonesHighlightsState smh,
            out Vec3 shadows,
            out Vec3 midtones,
            out Vec3 highlights,
            out Vec4 ranges)
        {
            static Vec3 PrepareChannel(Vec4 v)
            {
                if (v == Vec4.One)
                {
                    return Vec3.One;
                }
                var rgb = new Vec3(
                    float.IsFinite(v.X) ? MathF.Max(0f, v.X) : 1f,
                    float.IsFinite(v.Y) ? MathF.Max(0f, v.Y) : 1f,
                    float.IsFinite(v.Z) ? MathF.Max(0f, v.Z) : 1f);
                float w = float.IsFinite(v.W) ? Math.Clamp(v.W, -1f, 1f) : 0f;
                float wScale = w < 0f ? w * 0.89f : w * 0.5f;
                return Vec3.Max(rgb + new Vec3(wScale), Vec3.Zero);
            }

            shadows = PrepareChannel(smh.Shadows);
            midtones = PrepareChannel(smh.Midtones);
            highlights = PrepareChannel(smh.Highlights);

            float sStart = float.IsFinite(smh.ShadowsStart) ? MathF.Max(0f, smh.ShadowsStart) : 0f;
            float sEnd = float.IsFinite(smh.ShadowsEnd) ? MathF.Max(sStart + 1e-4f, smh.ShadowsEnd) : MathF.Max(sStart + 1e-4f, 0.3f);
            float hStart = float.IsFinite(smh.HighlightsStart) ? MathF.Max(0f, smh.HighlightsStart) : 0.55f;
            float hEnd = float.IsFinite(smh.HighlightsEnd) ? MathF.Max(hStart + 1e-4f, smh.HighlightsEnd) : MathF.Max(hStart + 1e-4f, 1f);
            ranges = new Vec4(sStart, sEnd, hStart, hEnd);
        }

        private static bool HdrpCameraColorCbEquals(in HdrpCameraColorCb a, in HdrpCameraColorCb b) =>
            a.CameraColor == b.CameraColor
            && a.ColorFilterAndHue == b.ColorFilterAndHue
            && a.BloomCurve == b.BloomCurve
            && a.BloomTintAndIntensity == b.BloomTintAndIntensity
            && a.VignetteParams0 == b.VignetteParams0
            && a.VignetteParams1 == b.VignetteParams1
            && a.VignetteColor == b.VignetteColor
            && a.WhiteBalanceCoeffs == b.WhiteBalanceCoeffs
            && a.LggLift == b.LggLift
            && a.LggGamma == b.LggGamma
            && a.LggGain == b.LggGain
            && a.SmhShadows == b.SmhShadows
            && a.SmhMidtones == b.SmhMidtones
            && a.SmhHighlights == b.SmhHighlights
            && a.SmhRanges == b.SmhRanges
            && a.PostFxFlags == b.PostFxFlags;

        private byte[] ExecuteGpuPostFxTonemapAndPresentCore(
            GpuTextureHandle hdrTarget,
            GpuTextureHandle bloomTex,
            GpuTextureHandle autoExpTex,
            in HdrpCameraColorCb cb,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            SceneFrameContext frameCtx,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            if (!HdrpCameraColorCbEquals(in cb, in _hdrpCameraColorLast))
            {
                _device.UpdateBuffer(_hdrpCameraColorBuffer, MemoryMarshal.CreateReadOnlySpan(in cb, 1));
                _hdrpCameraColorLast = cb;
            }

            bool externalPresent = HasExternalPresentTarget;
            bool requestShared = !externalPresent && options.UseSharedPresent && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            EnsureUnifiedPresentTargets(width, height, requestShared, frameId);

            sharedHandle = 0;
            presentSlotIndex = -1;

            if (TryAcquireSharedPresentSlot(out int slot, out GpuTextureHandle targetSlot))
            {
                try
                {
                    RunHdrpTonemapPass(hdrTarget, bloomTex, autoExpTex, targetSlot, width, height);
                    RenderWalkAvatarOverlayIfActive(targetSlot, width, height, frameCtx);
                    if (slot >= 0)
                    {
                        sharedHandle = _presentSlotHandles[slot];
                        presentSlotIndex = slot;
                    }

                    if (options.RequireCpuReadback)
                    {
                        return ReadPresentPixels(targetSlot, width, height, options.ReuseReadbackBuffer);
                    }

                    return Array.Empty<byte>();
                }
                finally
                {
                    if (slot >= 0)
                    {
                        _device.ReleaseSharedTexture(targetSlot);
                    }
                }
            }

            if (requestShared || externalPresent)
            {
                throw CreateSharedPresentUnavailableException();
            }

            if (!_presentReadbackTarget.IsValid || _presentWidth != width || _presentHeight != height)
            {
                ReleaseTexture(_presentReadbackTarget);
                _presentReadbackTarget = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            }

            RunHdrpTonemapPass(hdrTarget, bloomTex, autoExpTex, _presentReadbackTarget, width, height);
            RenderWalkAvatarOverlayIfActive(_presentReadbackTarget, width, height, frameCtx);
            return options.RequireCpuReadback
                ? ReadPresentPixels(_presentReadbackTarget, width, height, options.ReuseReadbackBuffer)
                : Array.Empty<byte>();
        }

        private void RunHdrpTonemapPass(
            GpuTextureHandle hdrSource,
            GpuTextureHandle bloomTex,
            GpuTextureHandle autoExpTex,
            GpuTextureHandle presentDestination,
            int width,
            int height)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: presentDestination,
                DepthTarget: default,
                Pipeline: _hdrpTonemapResolvePipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: width,
                ViewportHeight: height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveSourceTexSlot, hdrSource);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, bloomTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, autoExpTex);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpCameraColorCb.Slot, _hdrpCameraColorBuffer);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private void DisposeHdrpSkyAndPostResources()
        {
            DisposeHdrpPostFxResources();
            ClearHdrpPrefilteredProbes();
            _hdrpSkyCubemaps.Clear();
            ReleaseTexture(_hdrpExposureTexture);
            ReleaseSampler(_hdrpPointClampSampler);
            ReleaseTexture(_hdrpSkyProcRawCube);
            ReleaseTexture(_hdrpSkyHdriRawCube);
            ReleaseTexture(_hdrpSkyCube);
            ReleaseTexture(_hdrpSkyCubeArray);
            ReleaseTexture(_hdrpStudioCube);
            ReleaseTexture(_hdrpStudioCubeArray);
            ReleaseTexture(_hdrpSkyStripTarget);
            ReleaseBuffer(_hdrpSkyCopyCb);
            ReleaseBuffer(_hdrpSkyStripCb);
            ReleaseBuffer(_hdrpSkyBackdropCb);
            ReleaseBuffer(_hdrpCameraColorBuffer);
            ReleaseTexture(_hdrpActiveProbeCubeArray);
            ReleaseBuffer(_hdrpActiveProbesBuffer);
            ReleaseBuffer(_hdrpProbeFilterCb);
            foreach (var kernel in _hdrpProbeKernels)
                ReleaseBuffer(kernel);
            Array.Clear(_hdrpProbeKernels);
            ReleaseBuffer(_hdrpDiffusionProfilesCb);

            _hdrpExposureTexture = default;
            _hdrpPointClampSampler = default;
            _hdrpExposureLastValue = float.NaN;
            _hdrpBlackCube = default;
            _hdrpBlackCubeArray = default;
            _hdrpActiveProbeCubeArray = default;
            _hdrpActiveProbesBuffer = default;
            _hdrpActiveProbesBufferBytes = 0;
            _hdrpProbeFilterPipeline = default;
            _hdrpProbeFilterCb = default;
            _hdrpMultiProbeInitialized = false;
            _hdrpProbeCandidatesScratch.Clear();
            _hdrpDiffusionProfilesCb = default;
            _hdrpDpCachedSource = null;
            _hdrpDpInitialized = false;
            _hdrpSkyProcRawCube = default;
            _hdrpSkyHdriRawCube = default;
            _hdrpSkyCube = default;
            _hdrpSkyCubeArray = default;
            _hdrpStudioCube = default;
            _hdrpStudioCubeArray = default;
            _hdrpStudioSh = default;
            _hdrpStudioBaked = false;
            _hdrpSkyStripTarget = default;
            _hdrpSkyCopyPipeline = default;
            _hdrpSkyStripPipeline = default;
            _hdrpSkyBackdropPipeline = default;
            _hdrpSkyBackdropDepthPipeline = default;
            _hdrpSkyCopyCb = default;
            _hdrpSkyStripCb = default;
            _hdrpSkyBackdropCb = default;
            _hdrpSkyResourcesInitialized = false;
            _hdrpSkyBaked = false;
            _hdrpSkyCpuFaceScratch = null;
            _hdrpTonemapResolvePipeline = default;
            _hdrpCameraColorBuffer = default;
            _hdrpTonemapInitialized = false;
        }

        // --- HDRP 14 Real-Time Shadow Atlases (Directional CSM + Punctual Spot/Point) ---

        private const int HdrpPunctualAtlasSize = 2048;
        private const int HdrpPunctualTileSize = 512;
        private const int HdrpPunctualGridDim = HdrpPunctualAtlasSize / HdrpPunctualTileSize;
        private const int HdrpMaxPunctualTiles = HdrpPunctualGridDim * HdrpPunctualGridDim;
        private const int HdrpMaxPointShadowLights = 2;
        private const int HdrpMaxTotalShadowSlots = 4 + HdrpMaxPunctualTiles;

        private static readonly Vec3[] HdrpPointFaceForwards =
        [
            new(1f, 0f, 0f),
            new(-1f, 0f, 0f),
            new(0f, 1f, 0f),
            new(0f, -1f, 0f),
            new(0f, 0f, 1f),
            new(0f, 0f, -1f)
        ];

        private readonly record struct HdrpCasterBounds(
            Vec3 Min,
            Vec3 Max,
            Vec3 Center,
            Vec3 Extent,
            bool IsAnimated);

        private readonly record struct HdrpPunctualCandidate(
            int VisibleIndex,
            int SourceIndex,
            Scene3DLightInfo Light,
            Vec3 PositionWS,
            Vec3 ForwardLH,
            float Score,
            bool IsPoint);

        private readonly record struct HdrpAllocatedPunctualShadow(
            int VisibleIndex,
            int SourceIndex,
            int TileBaseIndex,
            int ShadowSlotBase,
            int TileCount,
            Scene3DLightInfo Light,
            Vec3 PositionWS,
            Vec3 ForwardLH,
            float FovDeg,
            float NearPlane,
            float FarPlane,
            float NormalBias,
            float SlopeBias,
            ulong IntersectingCasterHash,
            bool AnyAnimatedCaster);

        private readonly record struct HdrpDirectionalShadowCacheKey(
            Mat4 View,
            Mat4 Projection,
            Vec3 Eye,
            Vec3 LightForwardLH,
            int TileSize,
            float NormalBias,
            float SlopeBias,
            EvaluatedHdrpShadowSettings Settings,
            ulong CasterHash,
            int CasterCount);

        private struct HdrpPunctualTileSlot
        {
            public bool Valid;
            public int SourceLightIndex;
            public int FaceIndex;
            public bool IsPoint;
            public Vec3 PositionWS;
            public Vec3 ForwardLH;
            public float FovDeg;
            public float NearPlane;
            public float FarPlane;
            public float SlopeBias;
            public ulong IntersectingCasterHash;
            public bool AnyAnimatedCaster;
            public float LastTime;
            public long LastUsedFrameId;
        }

        private struct HdrpCascadeCacheEntry
        {
            public bool Valid;
            public Vec3 LightForwardLH;
            public int TileSize;
            public float SlopeBias;
            public float HalfExtent;
            public float Cx;
            public float Cy;
            public float RawCasterMaxZ;
            public float NearWorldZ;
            public float FarWorldZ;
            public Vec3 OriginWS;
            public Mat4 OrthoRev;
            public ulong CastersHash;
            public int CasterCount;
            public bool AnyAnimated;
            public float LastTime;
        }

        private static List<int>[] CreatePunctualIndexLists()
        {
            var lists = new List<int>[HdrpMaxPunctualTiles];
            for (int i = 0; i < lists.Length; i++)
            {
                lists[i] = new List<int>();
            }
            return lists;
        }

        private readonly List<Scene3DShaderDraw> _hdrpShadowCastersScratch = new();
        private HdrpCasterBounds[] _hdrpCasterBoundsScratch = [];
        private Vec3[] _hdrpShadowMinsScratch = [];
        private Vec3[] _hdrpShadowMaxsScratch = [];
        private readonly Scene3DFlatLbvh _hdrpShadowLbvh = new();
        private int _hdrpShadowLbvhCount;
        private ulong _hdrpShadowLbvhHash;
        private readonly List<int>[] _hdrpCascadeCulledIndices = [new(), new(), new(), new()];
        private readonly List<int>[] _hdrpPunctualSphereIndices = CreatePunctualIndexLists();
        private readonly List<int> _hdrpPunctualFaceIndices = new();
        private readonly HdrpCascadeCacheEntry[] _hdrpCascadeCache = new HdrpCascadeCacheEntry[4];
        private readonly bool[] _hdrpCascadeCacheHitScratch = new bool[4];
        private readonly float[] _hdrpCascadeCxScratch = new float[4];
        private readonly float[] _hdrpCascadeCyScratch = new float[4];
        private readonly float[] _hdrpCascadeHalfExtentScratch = new float[4];
        private readonly float[] _hdrpCascadeTexelSizeScratch = new float[4];
        private readonly float[] _hdrpCascadeRawMaxZScratch = new float[4];
        private readonly float[] _hdrpCascadeNearZScratch = new float[4];
        private readonly float[] _hdrpCascadeFarZScratch = new float[4];
        private readonly float[] _hdrpCascadeLightFarScratch = new float[4];
        private readonly Vec3[] _hdrpCascadeOriginScratch = new Vec3[4];
        private readonly Mat4[] _hdrpCascadeOrthoRevScratch = new Mat4[4];
        internal int LastFrameHdrpShadowCascadeRedraws { get; private set; }
        internal int LastFrameHdrpShadowCascadeCacheHits { get; private set; }
        internal int LastFrameHdrpShadowDrawCount { get; private set; }
        private readonly Dictionary<string, Vec4> _sharedHdrpShadowCasterFrameValues = new(StringComparer.Ordinal);
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ShaderPreviewCull Cull, bool FrontCcw, int SlopeBiasQuarter, PreviewVertexLayoutKind Layout), (GpuGraphicsPipelineHandle Pipeline, bool KeepFragment)> _hdrpShadowCasterPipelines = new();
        private readonly List<HdrpPunctualCandidate> _hdrpPunctualCandidatesScratch = new();
        private readonly List<HdrpAllocatedPunctualShadow> _hdrpAllocatedPunctualScratch = new();
        private readonly HdrpPunctualTileSlot[] _hdrpPunctualTileSlots = new HdrpPunctualTileSlot[HdrpMaxPunctualTiles];
        private readonly int[] _hdrpPunctualAssignedTile = new int[HdrpMaxPunctualTiles];
        private readonly bool[] _hdrpPunctualTileNeedsRender = new bool[HdrpMaxPunctualTiles];
        private static readonly Comparison<HdrpPunctualCandidate> HdrpPunctualCandidateComparison = static (a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.SourceIndex.CompareTo(b.SourceIndex);
        };

        private GpuSamplerHandle _hdrpShadowComparisonSampler;
        private GpuTextureHandle _hdrpShadowDummyDepth;
        private GpuGraphicsPipelineHandle _hdrpShadowTileClearPipeline;
        private GpuTextureHandle _hdrpCascadeShadowAtlas;
        private int _hdrpCascadeAtlasWidth;
        private int _hdrpCascadeAtlasHeight;
        private GpuTextureHandle _hdrpPunctualShadowAtlas;
        private GpuBufferHandle _hdrpDirectionalShadowDataBuffer;
        private int _hdrpDirectionalShadowDataBufferBytes;
        private GpuBufferHandle _hdrpDirectionalShadowDataBuffer104;
        private int _hdrpDirectionalShadowDataBuffer104Bytes;
        private long _hdrpDirShadowDataVersion;
        private long _hdrpDirShadowData104Version = -1;
        private readonly byte[] _hdrpDirectionalShadowDataScratch = new byte[HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14];
        private GpuBufferHandle _hdrpShadowDatasBuffer;
        private int _hdrpShadowDatasBufferBytes;
        private GpuBufferHandle _hdrpShadowDatasBuffer240;
        private int _hdrpShadowDatasBuffer240Bytes;
        private int _hdrpShadowDatasSlotCount;
        private long _hdrpShadowDatasVersion;
        private long _hdrpShadowDatas240Version = -1;
        private readonly byte[] _hdrpShadowDatasScratch = new byte[HdrpMaxTotalShadowSlots * HdrpRenderPipelineProvider.HdShadowDataStride];
        private readonly byte[] _hdrpShadowDatasScratch240 = new byte[HdrpMaxTotalShadowSlots * HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17];

        private GpuBufferHandle GetOrUpdateHdrpDirectionalShadowDataBuffer(int declaredStride)
        {
            if (declaredStride != HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14)
            {
                return _hdrpDirectionalShadowDataBuffer;
            }
            if (_hdrpDirectionalShadowDataBuffer104.IsValid && _hdrpDirShadowData104Version == _hdrpDirShadowDataVersion)
            {
                return _hdrpDirectionalShadowDataBuffer104;
            }
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpDirectionalShadowDataBuffer104,
                ref _hdrpDirectionalShadowDataBuffer104Bytes,
                _hdrpDirectionalShadowDataScratch,
                HdrpRenderPipelineProvider.DirectionalShadowDataStrideHdrp14);
            _hdrpDirShadowData104Version = _hdrpDirShadowDataVersion;
            return _hdrpDirectionalShadowDataBuffer104;
        }

        private GpuBufferHandle GetOrUpdateHdrpShadowDatasBuffer(int declaredStride)
        {
            if (declaredStride != HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17)
            {
                return _hdrpShadowDatasBuffer;
            }
            if (_hdrpShadowDatasBuffer240.IsValid && _hdrpShadowDatas240Version == _hdrpShadowDatasVersion)
            {
                return _hdrpShadowDatasBuffer240;
            }
            int slots = Math.Clamp(_hdrpShadowDatasSlotCount, 1, HdrpMaxTotalShadowSlots);
            const int s208 = HdrpRenderPipelineProvider.HdShadowDataStride;
            const int s240 = HdrpRenderPipelineProvider.HdShadowDataStrideHdrp17;
            for (int i = 0; i < slots; i++)
            {
                var src = _hdrpShadowDatasScratch.AsSpan(i * s208, s208);
                var dst = _hdrpShadowDatasScratch240.AsSpan(i * s240, s240);
                src.Slice(0, 128).CopyTo(dst.Slice(0, 128));
                dst.Slice(128, 32).Clear();
                src.Slice(128, 80).CopyTo(dst.Slice(160, 80));
            }
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpShadowDatasBuffer240,
                ref _hdrpShadowDatasBuffer240Bytes,
                _hdrpShadowDatasScratch240.AsSpan(0, slots * s240),
                s240);
            _hdrpShadowDatas240Version = _hdrpShadowDatasVersion;
            return _hdrpShadowDatasBuffer240;
        }
        private bool _hdrpShadowBaseInitialized;
        private long _hdrpShadowPassSeq;
        private HdrpDirectionalShadowCacheKey _hdrpDirShadowCacheKey;
        private bool _hdrpDirShadowCached;
        private float _hdrpDirShadowLastTime;
        private bool _hdrpDirShadowHasAnimatedCasters;

        private void EnsureHdrpShadowBaseResources()
        {
            if (_hdrpShadowBaseInitialized)
            {
                return;
            }

            _hdrpShadowComparisonSampler = _device.CreateSampler(new PreviewSamplerDesc(
                FilterMode: 1,
                WrapMode: 1,
                Anisotropy: 1,
                MipBias: 0f,
                Comparison: true,
                ComparisonFunc: ShaderPreviewDepth.GEqual,
                BorderZero: true));

            _hdrpShadowDummyDepth = _device.CreateTexture(new PreviewTextureDesc(
                Width: 1,
                Height: 1,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.ClearDepth(_hdrpShadowDummyDepth, 0f, clearStencil: false);

            _hdrpShadowTileClearPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: null,
                State: new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = true,
                    Blend = false,
                    ColorMask = 0
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0,
                DepthOnly: true));

            _hdrpDirectionalShadowDataScratch.AsSpan().Clear();
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpDirectionalShadowDataBuffer,
                ref _hdrpDirectionalShadowDataBufferBytes,
                _hdrpDirectionalShadowDataScratch,
                HdrpRenderPipelineProvider.DirectionalShadowDataStride);

            _hdrpShadowDatasScratch.AsSpan(0, HdrpRenderPipelineProvider.HdShadowDataStride).Clear();
            UploadOrResizeMutableStructuredBuffer(
                ref _hdrpShadowDatasBuffer,
                ref _hdrpShadowDatasBufferBytes,
                _hdrpShadowDatasScratch.AsSpan(0, HdrpRenderPipelineProvider.HdShadowDataStride),
                HdrpRenderPipelineProvider.HdShadowDataStride);

            _hdrpShadowBaseInitialized = true;
        }

        private void EnsureHdrpCascadeShadowAtlas(int width, int height)
        {
            if (_hdrpCascadeShadowAtlas.IsValid && _hdrpCascadeAtlasWidth == width && _hdrpCascadeAtlasHeight == height)
            {
                return;
            }

            ReleaseTexture(_hdrpCascadeShadowAtlas);
            _hdrpCascadeShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _hdrpCascadeAtlasWidth = width;
            _hdrpCascadeAtlasHeight = height;
            _hdrpDirShadowCached = false;
            Array.Clear(_hdrpCascadeCache);
        }

        private void EnsureHdrpPunctualShadowAtlas()
        {
            if (_hdrpPunctualShadowAtlas.IsValid)
            {
                return;
            }

            _hdrpPunctualShadowAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpPunctualAtlasSize,
                Height: HdrpPunctualAtlasSize,
                Format: PreviewTextureFormat.Depth32Float,
                Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                IncludeStencil: false));
            _device.ClearDepth(_hdrpPunctualShadowAtlas, 0f, clearStencil: false);
            Array.Clear(_hdrpPunctualTileSlots);
        }

        private void ClearHdrpShadowAtlasTile(GpuTextureHandle atlasTarget, int viewportX, int viewportY, int tileSize)
        {
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: default,
                DepthTarget: atlasTarget,
                Pipeline: _hdrpShadowTileClearPipeline,
                ViewportX: viewportX,
                ViewportY: viewportY,
                ViewportWidth: tileSize,
                ViewportHeight: tileSize));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.DrawVertices(3);
        }

        private (GpuGraphicsPipelineHandle Pipeline, bool KeepFragment) GetHdrpShadowCasterPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            ShaderPreviewCull cullOverride,
            bool frontCounterClockwise,
            float slopeBias,
            PreviewVertexLayoutKind vertexLayout)
        {
            int slopeBiasQuarter = (int)MathF.Round(Math.Clamp(slopeBias, 0f, 4f) * 4f);
            var key = (pass, cullOverride, frontCounterClockwise, slopeBiasQuarter, vertexLayout);
            if (_hdrpShadowCasterPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            bool keepFragment = pass.State.AlphaToMask || ShaderPreviewRenderer.NeedsFragmentInDepthPass(pass.Fragment.Bytecode);
            float effectiveSlope = slopeBiasQuarter * 0.25f;
            // GetOrCreateGraphicsPipeline calls AdaptStateForReversedZ, flipping LEqual->GEqual and negating depth bias.
            var state = new ShaderPreviewState
            {
                Cull = cullOverride,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true,
                ZClip = pass.State.ZClip,
                Blend = false,
                OffsetFactor = effectiveSlope > 0f ? MathF.Max(effectiveSlope * 2f, 1f) : 0f,
                OffsetUnits = effectiveSlope > 0f ? 2 : 0
            };
            var pipeline = GetOrCreateGraphicsPipeline(
                pass.Vertex,
                pass.Fragment,
                state,
                gpu.VertexAttributes,
                depthOnly: true,
                frontCounterClockwise: frontCounterClockwise,
                keepFragmentForDepthOnly: keepFragment,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                vertexLayout: vertexLayout);
            var entry = (pipeline, keepFragment);
            _hdrpShadowCasterPipelines.Add(key, entry);
            return entry;
        }

        private void ExecuteHdrpShadowPass(
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token)
        {
            frameCtx.HdrpDirectionalShadowActive = false;
            frameCtx.HdrpPunctualShadowActive = false;
            frameCtx.HdrpCascadeShadowCount = 0;
            frameCtx.HdrpDirectionalShadowIndex = -1;
            frameCtx.HdrpCascadeShadowAtlasSize = Vec4.One;
            frameCtx.HdrpShadowAtlasSize = Vec4.One;
            frameCtx.HdrpDirectionalShadowTintLinear = default;
            frameCtx.HdrpDirectionalShadowDimmer = 0f;
            frameCtx.HdrpDirectionalShadowPenumbraTint = 0f;
            LastFrameHdrpShadowCascadeRedraws = 0;
            LastFrameHdrpShadowCascadeCacheHits = 0;
            LastFrameHdrpShadowDrawCount = 0;

            if (!frameCtx.Options.EnableShadows || _hdrpShadowCastersScratch.Count == 0)
            {
                PrepareHdrpDirectionalLights(frameCtx);
                return;
            }

            EnsureHdrpShadowBaseResources();

            // Precompute world AABBs and a deterministic transform hash across all HDRP shadow casters once per frame.
            int casterCount = _hdrpShadowCastersScratch.Count;
            if (_hdrpCasterBoundsScratch.Length < casterCount)
            {
                int cap = checked((int)BitOperations.RoundUpToPowerOf2((uint)casterCount));
                _hdrpCasterBoundsScratch = new HdrpCasterBounds[cap];
                _hdrpShadowMinsScratch = new Vec3[cap];
                _hdrpShadowMaxsScratch = new Vec3[cap];
            }

            ulong allCastersHash = 14695981039346656037UL;
            bool anyAnimatedCaster = false;
            for (int i = 0; i < casterCount; i++)
            {
                var item = _hdrpShadowCastersScratch[i];
                if (item.CastShadows == Renderer.ShadowCastingModeShadowsOnly)
                {
                    rendered.Add(item.ItemIndex);
                }
                ComputeDrawWorldAabb(in item, out var minW, out var maxW);
                var center = 0.5f * (minW + maxW);
                var extent = 0.5f * (maxW - minW);
                bool animated = TryGetMaterial(item.MaterialKey, out var mat) && mat.Scene.IsAnimated;
                anyAnimatedCaster |= animated;
                _hdrpCasterBoundsScratch[i] = new HdrpCasterBounds(minW, maxW, center, extent, animated);
                _hdrpShadowMinsScratch[i] = minW;
                _hdrpShadowMaxsScratch[i] = maxW;
                allCastersHash = HashShadowCaster(allCastersHash, in item);
            }

            if (!ForceBruteForceShadowCulling && (_hdrpShadowLbvhCount != casterCount || _hdrpShadowLbvhHash != allCastersHash))
            {
                _hdrpShadowLbvh.Rebuild(_hdrpShadowMinsScratch.AsSpan(0, casterCount), _hdrpShadowMaxsScratch.AsSpan(0, casterCount));
                _hdrpShadowLbvhCount = casterCount;
                _hdrpShadowLbvhHash = allCastersHash;
            }

            int totalShadowSlots = 0;
            bool hasDirShadow = false;
            var lighting = frameCtx.SceneLighting;
            bool useSceneLights = lighting is { UseSceneLights: true };

            // 1. Directional CSM
            Scene3DLightInfo? dirLight = null;
            if (useSceneLights && lighting!.MainLightInfo is { Kind: LightType.Directional, IsRealtimeContributor: true } mainDir)
            {
                bool casts = mainDir.Hdrp is { CastsShadows: true } hd
                    ? hd.ShadowDimmer > 1e-4f
                    : (mainDir.Hdrp == null && mainDir.ShadowType != 0 && mainDir.ShadowStrength > 1e-4f);
                if (casts)
                {
                    dirLight = mainDir;
                }
            }

            if (dirLight != null)
            {
                var hd = dirLight.Hdrp;
                var shadowSettings = frameCtx.HasHdrpVolumeState
                    ? frameCtx.HdrpVolumeState.Shadows
                    : new EvaluatedHdrpShadowSettings(
                        InterCascadeBorders: true,
                        MaxShadowDistance: 500f,
                        DirectionalTransmissionMultiplier: 1f,
                        CascadeShadowSplitCount: 4,
                        CascadeShadowSplit0: 0.05f,
                        CascadeShadowSplit1: 0.15f,
                        CascadeShadowSplit2: 0.30f,
                        CascadeShadowBorder0: 0.2f,
                        CascadeShadowBorder1: 0.2f,
                        CascadeShadowBorder2: 0.2f,
                        CascadeShadowBorder3: 0.2f);
                int cascadeCount = Math.Clamp(shadowSettings.CascadeShadowSplitCount, 1, 4);
                int tileSize = Math.Clamp(hd is { ShadowResolution: > 0 } hdRes ? hdRes.ShadowResolution : 1024, 256, 1024);
                int atlasW = cascadeCount > 1 ? tileSize * 2 : tileSize;
                int atlasH = cascadeCount > 1 ? tileSize * 2 : tileSize;
                float slopeBias = hd is { } hdSlope ? Math.Clamp(hdSlope.SlopeBias, 0f, 4f) : 0.5f;
                float normalBias = hd is { } hdNormal ? Math.Clamp(hdNormal.NormalBias, 0f, 4f) : 0.75f;
                float dimmer = hd is { } hdDim ? Math.Clamp(hdDim.ShadowDimmer, 0f, 1f) : Math.Clamp(dirLight.ShadowStrength, 0f, 1f);
                var tintLinear = hd is { } hdTint ? hdTint.ShadowTintLinear : default;
                float penumbraTint = hd is { PenumbraTint: true } ? 1f : 0f;

                var lightForwardLH = dirLight.EffectiveDirectionRH;
                lightForwardLH.X = -lightForwardLH.X;
                lightForwardLH = NormalizeDirectionOrDefault(lightForwardLH, new Vec3(0f, -1f, 0f));

                EnsureHdrpCascadeShadowAtlas(atlasW, atlasH);

                var dirCacheKey = new HdrpDirectionalShadowCacheKey(
                    frameCtx.View,
                    frameCtx.RenderProjection,
                    frameCtx.Eye,
                    lightForwardLH,
                    tileSize,
                    normalBias,
                    slopeBias,
                    shadowSettings,
                    allCastersHash,
                    casterCount);

                bool dirCacheHit = !ForceDisableShadowCache
                    && _hdrpDirShadowCached
                    && _hdrpDirShadowCacheKey == dirCacheKey
                    && (!_hdrpDirShadowHasAnimatedCasters || _hdrpDirShadowLastTime == frameCtx.Time);

                if (dirCacheHit)
                {
                    LastFrameHdrpShadowCascadeCacheHits = cascadeCount;
                }
                else
                {
                    ComputeHdrpDirectionalCascades(
                        frameCtx,
                        lightForwardLH,
                        shadowSettings,
                        cascadeCount,
                        tileSize,
                        atlasW,
                        atlasH,
                        normalBias,
                        slopeBias,
                        casterCount,
                        allCastersHash,
                        anyAnimatedCaster,
                        token);
                    _hdrpDirShadowCacheKey = dirCacheKey;
                    _hdrpDirShadowCached = !ForceDisableShadowCache;
                    _hdrpDirShadowLastTime = frameCtx.Time;
                    _hdrpDirShadowHasAnimatedCasters = anyAnimatedCaster;
                }

                totalShadowSlots = cascadeCount;
                hasDirShadow = true;
                frameCtx.HdrpDirectionalShadowActive = true;
                frameCtx.HdrpCascadeShadowCount = (uint)cascadeCount;
                frameCtx.HdrpDirectionalShadowIndex = 0;
                frameCtx.HdrpCascadeShadowAtlasSize = new Vec4(atlasW, atlasH, 1f / atlasW, 1f / atlasH);
                frameCtx.HdrpDirectionalShadowTintLinear = tintLinear;
                frameCtx.HdrpDirectionalShadowDimmer = dimmer;
                frameCtx.HdrpDirectionalShadowPenumbraTint = penumbraTint;
            }

            // 2. Punctual Spot & Point Shadow Atlas (2048x2048, up to 16 512x512 tiles)
            if (useSceneLights && lighting!.AdditionalLights is { Count: > 0 } addLights)
            {
                PrepareHdrpLightTilesCore(frameCtx, deferUploadForShadows: true);
                int visCount = _hdrpVisibleLightCount;
                if (visCount > 0)
                {
                    _hdrpPunctualCandidatesScratch.Clear();
                    var eye = frameCtx.Eye;
                    for (int visIdx = 0; visIdx < visCount; visIdx++)
                    {
                        int srcIdx = _hdrpVisibleLightSourceIndices[visIdx];
                        var l = addLights[srcIdx];
                        int gpuType = unchecked((int)BitConverter.SingleToUInt32Bits(_hdrpLights[visIdx].ShadowMeta.Y));
                        if (gpuType is not (HdrpRenderPipelineProvider.HdrpLightTypePoint
                            or HdrpRenderPipelineProvider.HdrpLightTypeSpot
                            or HdrpRenderPipelineProvider.HdrpLightTypePyramidSpot)
                            || !(l.Range > 0.05f))
                        {
                            continue;
                        }
                        bool casts = l.Hdrp is { CastsShadows: true } hd
                            ? hd.ShadowDimmer > 1e-4f
                            : (l.Hdrp == null && l.ShadowType != 0 && l.ShadowStrength > 1e-4f);
                        if (!casts)
                        {
                            continue;
                        }

                        var posWS = l.DirectionOrPositionRH;
                        posWS.X = -posWS.X;
                        float distSq = Vec3.DistanceSquared(posWS, eye);
                        float fadeDist = l.Hdrp is { ShadowFadeDistance: > 0f } hdFade ? hdFade.ShadowFadeDistance : 10000f;
                        if (float.IsFinite(fadeDist) && distSq >= fadeDist * fadeDist)
                        {
                            continue;
                        }

                        var fwdLH = l.EffectiveDirectionRH;
                        fwdLH.X = -fwdLH.X;
                        fwdLH = NormalizeDirectionOrDefault(fwdLH, new Vec3(0f, -1f, 0f));

                        var col = _hdrpLights[visIdx].ColorLayers;
                        float lum = col.X * 0.2126f + col.Y * 0.7152f + col.Z * 0.0722f;
                        float score = lum * MathF.Min(l.Range, 250f) / MathF.Max(1f, MathF.Sqrt(distSq));
                        _hdrpPunctualCandidatesScratch.Add(new HdrpPunctualCandidate(
                            visIdx, srcIdx, l, posWS, fwdLH, score, gpuType == HdrpRenderPipelineProvider.HdrpLightTypePoint));
                    }

                    if (_hdrpPunctualCandidatesScratch.Count > 1)
                    {
                        _hdrpPunctualCandidatesScratch.Sort(HdrpPunctualCandidateComparison);
                    }

                    _hdrpAllocatedPunctualScratch.Clear();
                    int tilesUsed = 0;
                    int pointCount = 0;
                    for (int i = 0; i < _hdrpPunctualCandidatesScratch.Count && tilesUsed < HdrpMaxPunctualTiles; i++)
                    {
                        var cand = _hdrpPunctualCandidatesScratch[i];
                        int needed = cand.IsPoint ? 6 : 1;
                        if (cand.IsPoint && pointCount >= HdrpMaxPointShadowLights)
                        {
                            continue;
                        }
                        if (tilesUsed + needed > HdrpMaxPunctualTiles)
                        {
                            continue;
                        }

                        var l = cand.Light;
                        var hd = l.Hdrp;
                        float fovDeg = cand.IsPoint
                            ? 90f
                            : Math.Clamp(hd is { UseCustomSpotShadowCone: true } hdCone ? hdCone.CustomSpotShadowCone : l.SpotAngle, 1f, 176f);
                        float near = Math.Clamp(hd is { ShadowNearPlane: > 0f } hdNear ? hdNear.ShadowNearPlane : 0.1f, 0.05f, MathF.Max(0.06f, l.Range * 0.5f));
                        float far = MathF.Max(near + 0.1f, l.Range);
                        float normalBias = hd is { } hdN ? Math.Clamp(hdN.NormalBias, 0f, 4f) : 0.75f;
                        float slopeBias = hd is { } hdS ? Math.Clamp(hdS.SlopeBias, 0f, 4f) : 0.5f;

                        // Query and hash casters intersecting this punctual light's range sphere via LBVH.
                        int allocIdx = _hdrpAllocatedPunctualScratch.Count;
                        var sphereList = _hdrpPunctualSphereIndices[allocIdx];
                        sphereList.Clear();
                        if (!ForceBruteForceShadowCulling)
                        {
                            _hdrpShadowLbvh.QuerySphere(cand.PositionWS, far, sphereList, shadowCastersOnly: false);
                            if (sphereList.Count > 1)
                            {
                                CollectionsMarshal.AsSpan(sphereList).Sort();
                            }
                        }
                        else
                        {
                            float rangeSq = far * far;
                            for (int c = 0; c < casterCount; c++)
                            {
                                ref readonly var cb = ref _hdrpCasterBoundsScratch[c];
                                if (AabbIntersectsSphereSq(cb.Min, cb.Max, cand.PositionWS, rangeSq))
                                {
                                    sphereList.Add(c);
                                }
                            }
                        }

                        ulong localHash = 14695981039346656037UL;
                        bool localAnimated = false;
                        for (int sIdx = 0; sIdx < sphereList.Count; sIdx++)
                        {
                            int c = sphereList[sIdx];
                            var item = _hdrpShadowCastersScratch[c];
                            localHash = HashShadowCaster(localHash, in item);
                            localAnimated |= _hdrpCasterBoundsScratch[c].IsAnimated;
                        }

                        int slotBase = totalShadowSlots + tilesUsed;
                        _hdrpAllocatedPunctualScratch.Add(new HdrpAllocatedPunctualShadow(
                            cand.VisibleIndex,
                            cand.SourceIndex,
                            tilesUsed,
                            slotBase,
                            needed,
                            l,
                            cand.PositionWS,
                            cand.ForwardLH,
                            fovDeg,
                            near,
                            far,
                            normalBias,
                            slopeBias,
                            localHash,
                            localAnimated));
                        tilesUsed += needed;
                        if (cand.IsPoint) pointCount++;
                    }

                    if (_hdrpAllocatedPunctualScratch.Count > 0)
                    {
                        EnsureHdrpPunctualShadowAtlas();

                        // Per-tile LRU cache lookup: punctual shadow depth maps are 100% camera-independent,
                        // so camera movement or light rank swaps keep existing tiles resident at zero GPU cost.
                        int flatTileCount = 0;
                        for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
                        {
                            var alloc = _hdrpAllocatedPunctualScratch[i];
                            bool isPoint = alloc.TileCount == 6;
                            for (int face = 0; face < alloc.TileCount; face++)
                            {
                                int hitSlot = -1;
                                for (int s = 0; s < HdrpMaxPunctualTiles; s++)
                                {
                                    ref var slot = ref _hdrpPunctualTileSlots[s];
                                    if (!ForceDisableShadowCache
                                        && slot.Valid
                                        && slot.LastUsedFrameId != frameCtx.FrameId
                                        && slot.SourceLightIndex == alloc.SourceIndex
                                        && slot.FaceIndex == face
                                        && slot.IsPoint == isPoint
                                        && slot.PositionWS == alloc.PositionWS
                                        && slot.ForwardLH == alloc.ForwardLH
                                        && slot.FovDeg == alloc.FovDeg
                                        && slot.NearPlane == alloc.NearPlane
                                        && slot.FarPlane == alloc.FarPlane
                                        && slot.SlopeBias == alloc.SlopeBias
                                        && slot.IntersectingCasterHash == alloc.IntersectingCasterHash
                                        && (!alloc.AnyAnimatedCaster || slot.LastTime == frameCtx.Time))
                                    {
                                        hitSlot = s;
                                        slot.LastUsedFrameId = frameCtx.FrameId;
                                        break;
                                    }
                                }
                                _hdrpPunctualAssignedTile[flatTileCount] = hitSlot;
                                _hdrpPunctualTileNeedsRender[flatTileCount] = hitSlot < 0;
                                flatTileCount++;
                            }
                        }

                        bool anyTileMiss = false;
                        for (int flat = 0; flat < flatTileCount; flat++)
                        {
                            if (_hdrpPunctualAssignedTile[flat] >= 0) continue;
                            anyTileMiss = true;
                            int bestSlot = -1;
                            long oldestFrame = long.MaxValue;
                            for (int s = 0; s < HdrpMaxPunctualTiles; s++)
                            {
                                ref readonly var slot = ref _hdrpPunctualTileSlots[s];
                                if (slot.LastUsedFrameId == frameCtx.FrameId) continue;
                                if (!slot.Valid)
                                {
                                    bestSlot = s;
                                    break;
                                }
                                if (slot.LastUsedFrameId < oldestFrame)
                                {
                                    oldestFrame = slot.LastUsedFrameId;
                                    bestSlot = s;
                                }
                            }
                            _hdrpPunctualAssignedTile[flat] = bestSlot;
                            _hdrpPunctualTileSlots[bestSlot].LastUsedFrameId = frameCtx.FrameId;
                        }

                        if (anyTileMiss)
                        {
                            _device.ClearBindings();
                        }

                        int flatCursor = 0;
                        for (int i = 0; i < _hdrpAllocatedPunctualScratch.Count; i++)
                        {
                            var alloc = _hdrpAllocatedPunctualScratch[i];
                            WriteAndRenderPunctualShadow(frameCtx, in alloc, flatCursor, _hdrpPunctualSphereIndices[i], token);
                            flatCursor += alloc.TileCount;

                            var hd = alloc.Light.Hdrp;
                            float dimmer = hd is { } hdDim ? Math.Clamp(hdDim.ShadowDimmer, 0f, 1f) : Math.Clamp(alloc.Light.ShadowStrength, 0f, 1f);
                            var tintLinear = hd is { } hdTint ? hdTint.ShadowTintLinear : default;
                            float penumbraTint = hd is { PenumbraTint: true } ? 1f : 0f;

                            var gpuLight = _hdrpLights[alloc.VisibleIndex];
                            _hdrpLights[alloc.VisibleIndex] = gpuLight with
                            {
                                ShadowTintDimmer = new Vec4(tintLinear, dimmer),
                                ShadowMeta = new Vec4(Bits(unchecked((uint)alloc.ShadowSlotBase)), gpuLight.ShadowMeta.Y, penumbraTint, gpuLight.ShadowMeta.W)
                            };
                        }

                        if (anyTileMiss)
                        {
                            _device.ClearBindings();
                        }

                        totalShadowSlots += tilesUsed;
                        frameCtx.HdrpPunctualShadowActive = true;
                        frameCtx.HdrpShadowAtlasSize = new Vec4(
                            HdrpPunctualAtlasSize, HdrpPunctualAtlasSize,
                            1f / HdrpPunctualAtlasSize, 1f / HdrpPunctualAtlasSize);
                    }
                }

                UploadHdrpLightTileBuffers(_hdrpVisibleLightCount, (int)_hdrpTileWords, _hdrpVisibleTileCount);
                _hdrpTileCamera = (frameCtx.ViewProj, frameCtx.Eye, frameCtx.Width, frameCtx.Height, true, _hdrpCookieAtlasVersion);
            }

            if (hasDirShadow)
            {
                UploadOrResizeMutableStructuredBuffer(
                    ref _hdrpDirectionalShadowDataBuffer,
                    ref _hdrpDirectionalShadowDataBufferBytes,
                    _hdrpDirectionalShadowDataScratch.AsSpan(0, HdrpRenderPipelineProvider.DirectionalShadowDataStride),
                    HdrpRenderPipelineProvider.DirectionalShadowDataStride);
                _hdrpDirShadowDataVersion++;
            }
            if (totalShadowSlots > 0)
            {
                UploadOrResizeMutableStructuredBuffer(
                    ref _hdrpShadowDatasBuffer,
                    ref _hdrpShadowDatasBufferBytes,
                    _hdrpShadowDatasScratch.AsSpan(0, totalShadowSlots * HdrpRenderPipelineProvider.HdShadowDataStride),
                    HdrpRenderPipelineProvider.HdShadowDataStride);
                _hdrpShadowDatasSlotCount = totalShadowSlots;
                _hdrpShadowDatasVersion++;
            }

            PrepareHdrpDirectionalLights(frameCtx);
        }

        private void ComputeHdrpDirectionalCascades(
            SceneFrameContext frameCtx,
            Vec3 lightForwardLH,
            in EvaluatedHdrpShadowSettings settings,
            int cascadeCount,
            int tileSize,
            int atlasW,
            int atlasH,
            float normalBias,
            float slopeBias,
            int casterCount,
            ulong allCastersHash,
            bool anyAnimatedCaster,
            CancellationToken token)
        {
            BuildHdrpLightBasis(lightForwardLH, out var xAxis, out var yAxis, out var zAxis);
            var lightViewPureRot = new Mat4(
                xAxis.X, yAxis.X, zAxis.X, 0f,
                xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                0f, 0f, 0f, 1f);

            float maxDist = MathF.Min(MathF.Max(settings.MaxShadowDistance, 1f), MathF.Max(frameCtx.Far, frameCtx.Near + 1f));
            float nearDist = MathF.Min(MathF.Max(frameCtx.Near, 0.05f), maxDist * 0.5f);
            Span<float> splits = stackalloc float[5];
            splits[0] = nearDist;
            if (cascadeCount == 1)
            {
                splits[1] = maxDist;
            }
            else if (cascadeCount == 2)
            {
                float s0 = Math.Clamp(settings.CascadeShadowSplit0, 0.01f, 0.98f);
                splits[1] = MathF.Max(nearDist + 0.05f, s0 * maxDist);
                splits[2] = MathF.Max(splits[1] + 0.05f, maxDist);
            }
            else if (cascadeCount == 3)
            {
                float s0 = Math.Clamp(settings.CascadeShadowSplit0, 0.01f, 0.96f);
                float s1 = Math.Clamp(settings.CascadeShadowSplit1, s0 + 0.01f, 0.98f);
                splits[1] = MathF.Max(nearDist + 0.05f, s0 * maxDist);
                splits[2] = MathF.Max(splits[1] + 0.05f, s1 * maxDist);
                splits[3] = MathF.Max(splits[2] + 0.05f, maxDist);
            }
            else
            {
                float s0 = Math.Clamp(settings.CascadeShadowSplit0, 0.01f, 0.94f);
                float s1 = Math.Clamp(settings.CascadeShadowSplit1, s0 + 0.01f, 0.96f);
                float s2 = Math.Clamp(settings.CascadeShadowSplit2, s1 + 0.01f, 0.98f);
                splits[1] = MathF.Max(nearDist + 0.05f, s0 * maxDist);
                splits[2] = MathF.Max(splits[1] + 0.05f, s1 * maxDist);
                splits[3] = MathF.Max(splits[2] + 0.05f, s2 * maxDist);
                splits[4] = MathF.Max(splits[3] + 0.05f, maxDist);
            }

            Span<Vec4> sphereCascades = stackalloc Vec4[4];
            sphereCascades.Clear();

            var absX = Vec3.Abs(xAxis);
            var absY = Vec3.Abs(yAxis);
            var absZ = Vec3.Abs(zAxis);
            var dirToLight = zAxis;
            const float lightNear = 0.5f;

            // 1. Determine per-cascade cache hits and LBVH-cull dirty cascades on CPU.
            int dirtyCount = 0;
            for (int c = 0; c < cascadeCount; c++)
            {
                token.ThrowIfCancellationRequested();
                ComputeHdrpCascadeSphere(frameCtx.View, frameCtx.RenderProjection, splits[c], splits[c + 1], out var centerRWS, out float radius);
                radius = MathF.Max(radius, 0.5f);
                sphereCascades[c] = new Vec4(centerRWS, radius * radius);

                // Pad by 4 texels per side so 7x7 / 5x5 PCF never crosses cascade tile edges in the 2x2 atlas.
                float halfExtent = radius * (tileSize / MathF.Max(1f, tileSize - 8f));
                float worldTexelSize = (2f * halfExtent) / tileSize;

                // Snap ortho XY center in absolute world light-basis space to prevent shadow edge swimming on camera motion.
                var centerWS = centerRWS + frameCtx.Eye;
                float cx = MathF.Round(Vec3.Dot(centerWS, xAxis) / worldTexelSize) * worldTexelSize;
                float cy = MathF.Round(Vec3.Dot(centerWS, yAxis) / worldTexelSize) * worldTexelSize;

                float sphereCenterZ = Vec3.Dot(centerWS, zAxis);
                float sphereMaxZ = sphereCenterZ + radius;
                float sphereMinZ = sphereCenterZ - radius;
                float zPad = MathF.Max(radius * 0.25f, 4f);
                float maxNearPullback = sphereMaxZ + MathF.Max(radius * 4f, 150f);

                _hdrpCascadeCxScratch[c] = cx;
                _hdrpCascadeCyScratch[c] = cy;
                _hdrpCascadeHalfExtentScratch[c] = halfExtent;
                _hdrpCascadeTexelSizeScratch[c] = worldTexelSize;

                ref readonly var cached = ref _hdrpCascadeCache[c];
                bool cascadeHit = !ForceDisableShadowCache
                    && cached.Valid
                    && cached.LightForwardLH == lightForwardLH
                    && cached.TileSize == tileSize
                    && cached.SlopeBias == slopeBias
                    && cached.HalfExtent == halfExtent
                    && cached.Cx == cx
                    && cached.Cy == cy
                    && cached.CastersHash == allCastersHash
                    && cached.CasterCount == casterCount
                    && (!cached.AnyAnimated || cached.LastTime == frameCtx.Time)
                    && sphereMinZ >= cached.FarWorldZ
                    && MathF.Min(MathF.Max(sphereMaxZ, cached.RawCasterMaxZ), maxNearPullback) <= cached.NearWorldZ;

                if (cascadeHit)
                {
                    _hdrpCascadeCacheHitScratch[c] = true;
                    _hdrpCascadeOriginScratch[c] = cached.OriginWS;
                    _hdrpCascadeOrthoRevScratch[c] = cached.OrthoRev;
                    continue;
                }

                _hdrpCascadeCacheHitScratch[c] = false;
                dirtyCount++;

                float farWorldZ = sphereMinZ - zPad;
                var culledIndices = _hdrpCascadeCulledIndices[c];
                culledIndices.Clear();
                float casterMaxZ = sphereMaxZ;
                float rawCasterMaxZ = float.NegativeInfinity;

                if (!ForceBruteForceShadowCulling)
                {
                    // Use a conservative epsilon on the LBVH query so 1-ULP rounding can never drop a boundary caster,
                    // then refine with the exact light-basis test so casterMaxZ and rendered casters match brute-force bit-for-bit.
                    const float lbvhEps = 1e-3f;
                    _hdrpShadowLbvh.QueryOrthoBox(
                        xAxis, yAxis, zAxis,
                        cx - halfExtent - lbvhEps, cx + halfExtent + lbvhEps,
                        cy - halfExtent - lbvhEps, cy + halfExtent + lbvhEps,
                        farWorldZ - lbvhEps, float.PositiveInfinity,
                        culledIndices,
                        out _,
                        shadowCastersOnly: false);

                    int writeIdx = 0;
                    var span = CollectionsMarshal.AsSpan(culledIndices);
                    for (int k = 0; k < span.Length; k++)
                    {
                        int i = span[k];
                        ref readonly var b = ref _hdrpCasterBoundsScratch[i];
                        float px = Vec3.Dot(b.Center, xAxis);
                        float ex = Vec3.Dot(b.Extent, absX);
                        if (px + ex < cx - halfExtent || px - ex > cx + halfExtent) continue;
                        float py = Vec3.Dot(b.Center, yAxis);
                        float ey = Vec3.Dot(b.Extent, absY);
                        if (py + ey < cy - halfExtent || py - ey > cy + halfExtent) continue;
                        float pzMax = Vec3.Dot(b.Center, zAxis) + Vec3.Dot(b.Extent, absZ);
                        if (pzMax > rawCasterMaxZ) rawCasterMaxZ = pzMax;
                        if (pzMax > casterMaxZ) casterMaxZ = pzMax;
                        if (pzMax >= farWorldZ)
                        {
                            span[writeIdx++] = i;
                        }
                    }
                    if (writeIdx < culledIndices.Count)
                    {
                        culledIndices.RemoveRange(writeIdx, culledIndices.Count - writeIdx);
                    }
                    if (culledIndices.Count > 1)
                    {
                        CollectionsMarshal.AsSpan(culledIndices).Sort();
                    }
                }
                else
                {
                    for (int i = 0; i < casterCount; i++)
                    {
                        ref readonly var b = ref _hdrpCasterBoundsScratch[i];
                        float px = Vec3.Dot(b.Center, xAxis);
                        float ex = Vec3.Dot(b.Extent, absX);
                        if (px + ex < cx - halfExtent || px - ex > cx + halfExtent) continue;
                        float py = Vec3.Dot(b.Center, yAxis);
                        float ey = Vec3.Dot(b.Extent, absY);
                        if (py + ey < cy - halfExtent || py - ey > cy + halfExtent) continue;
                        float pzMax = Vec3.Dot(b.Center, zAxis) + Vec3.Dot(b.Extent, absZ);
                        if (pzMax > rawCasterMaxZ) rawCasterMaxZ = pzMax;
                        if (pzMax > casterMaxZ) casterMaxZ = pzMax;
                        if (pzMax >= farWorldZ)
                        {
                            culledIndices.Add(i);
                        }
                    }
                }

                float nearWorldZ = MathF.Min(casterMaxZ + zPad, maxNearPullback);
                float zSpan = MathF.Max(nearWorldZ - farWorldZ, 2f);
                float lightFar = lightNear + zSpan;
                var originWS = xAxis * cx + yAxis * cy + zAxis * (nearWorldZ + lightNear);
                var orthoForward = Mat4.CreateOrthographic(2f * halfExtent, 2f * halfExtent, lightNear, lightFar);
                var orthoRev = ConvertProjectionToReversedZ(orthoForward);

                _hdrpCascadeRawMaxZScratch[c] = rawCasterMaxZ;
                _hdrpCascadeNearZScratch[c] = nearWorldZ;
                _hdrpCascadeFarZScratch[c] = farWorldZ;
                _hdrpCascadeLightFarScratch[c] = lightFar;
                _hdrpCascadeOriginScratch[c] = originWS;
                _hdrpCascadeOrthoRevScratch[c] = orthoRev;
            }

            // 2. Clear only dirty cascade tiles (or whole atlas when all cascades are dirty) and render casters.
            if (dirtyCount > 0)
            {
                _device.ClearBindings();
                bool clearWholeAtlas = dirtyCount == cascadeCount;
                if (clearWholeAtlas)
                {
                    _device.ClearDepth(_hdrpCascadeShadowAtlas, 0f, clearStencil: false);
                }

                for (int c = 0; c < cascadeCount; c++)
                {
                    if (_hdrpCascadeCacheHitScratch[c])
                    {
                        continue;
                    }

                    int col = c & 1;
                    int row = c >> 1;
                    int vpX = col * tileSize;
                    int vpY = row * tileSize;

                    if (!clearWholeAtlas)
                    {
                        ClearHdrpShadowAtlasTile(_hdrpCascadeShadowAtlas, vpX, vpY, tileSize);
                    }

                    RenderHdrpShadowTile(
                        _hdrpCascadeShadowAtlas,
                        vpX,
                        vpY,
                        tileSize,
                        in lightViewPureRot,
                        in _hdrpCascadeOrthoRevScratch[c],
                        _hdrpCascadeOriginScratch[c],
                        lightNear,
                        _hdrpCascadeLightFarScratch[c],
                        dirToLight,
                        slopeBias,
                        frameCtx,
                        _hdrpCascadeCulledIndices[c],
                        token);

                    _hdrpCascadeCache[c] = ForceDisableShadowCache
                        ? default
                        : new HdrpCascadeCacheEntry
                        {
                            Valid = true,
                            LightForwardLH = lightForwardLH,
                            TileSize = tileSize,
                            SlopeBias = slopeBias,
                            HalfExtent = _hdrpCascadeHalfExtentScratch[c],
                            Cx = _hdrpCascadeCxScratch[c],
                            Cy = _hdrpCascadeCyScratch[c],
                            RawCasterMaxZ = _hdrpCascadeRawMaxZScratch[c],
                            NearWorldZ = _hdrpCascadeNearZScratch[c],
                            FarWorldZ = _hdrpCascadeFarZScratch[c],
                            OriginWS = _hdrpCascadeOriginScratch[c],
                            OrthoRev = _hdrpCascadeOrthoRevScratch[c],
                            CastersHash = allCastersHash,
                            CasterCount = casterCount,
                            AnyAnimated = anyAnimatedCaster,
                            LastTime = frameCtx.Time
                        };
                    LastFrameHdrpShadowCascadeRedraws++;
                }

                _device.ClearBindings();
            }

            // 3. Write camera-relative HdShadowData for every cascade (hits and redraws alike).
            for (int c = 0; c < cascadeCount; c++)
            {
                if (_hdrpCascadeCacheHitScratch[c])
                {
                    LastFrameHdrpShadowCascadeCacheHits++;
                }

                int col = c & 1;
                int row = c >> 1;
                int vpX = col * tileSize;
                int vpY = row * tileSize;
                var originWS = _hdrpCascadeOriginScratch[c];
                var orthoRev = _hdrpCascadeOrthoRevScratch[c];
                var relEye = frameCtx.Eye - originWS;
                var orthoPos = new Vec3(Vec3.Dot(xAxis, relEye), Vec3.Dot(yAxis, relEye), Vec3.Dot(zAxis, relEye));
                // proj.y MUST have opposite sign to D3D11 RT M22 because HDRP samples uv.y = ndc.y * 0.5 + 0.5.
                var hdProj = new Vec4(orthoRev.M11, -orthoRev.M22, orthoRev.M33, orthoRev.M43);
                var atlasOffset = new Vec2(vpX / (float)atlasW, vpY / (float)atlasH);

                HdrpRenderPipelineProvider.WriteHdShadowData(
                    _hdrpShadowDatasScratch.AsSpan(c * HdrpRenderPipelineProvider.HdShadowDataStride, HdrpRenderPipelineProvider.HdShadowDataStride),
                    rotRow0: xAxis,
                    rotRow1: yAxis,
                    rotRow2: zAxis,
                    pos: orthoPos,
                    proj: hdProj,
                    atlasOffset: atlasOffset,
                    worldTexelSize: _hdrpCascadeTexelSizeScratch[c],
                    normalBias: normalBias,
                    shadowMapSize: new Vec2(tileSize, tileSize));
            }

            bool inter = settings.InterCascadeBorders;
            var borders = new Vec4(
                inter || cascadeCount == 1 ? Math.Clamp(settings.CascadeShadowBorder0, 0f, 1f) : 0f,
                inter || cascadeCount == 2 ? Math.Clamp(settings.CascadeShadowBorder1, 0f, 1f) : 0f,
                inter || cascadeCount == 3 ? Math.Clamp(settings.CascadeShadowBorder2, 0f, 1f) : 0f,
                Math.Clamp(settings.CascadeShadowBorder3, 0f, 1f));

            float lastBorder = cascadeCount switch
            {
                4 => borders.W,
                3 => borders.Z,
                2 => borders.Y,
                _ => borders.X
            };
            float maxDistSq = maxDist * maxDist;
            float fadeScale, fadeBias;
            if (lastBorder < 0.0001f)
            {
                fadeScale = 1000f;
                fadeBias = -maxDistSq * 1000f;
            }
            else
            {
                float b = 1f - lastBorder;
                float fadeNear = b * b * maxDistSq;
                float denom = MathF.Max(1e-4f, maxDistSq - fadeNear);
                fadeScale = 1f / denom;
                fadeBias = -fadeNear / denom;
            }

            HdrpRenderPipelineProvider.WriteDirectionalShadowData(
                _hdrpDirectionalShadowDataScratch,
                sphereCascades,
                lightForwardLH,
                cascadeCount,
                borders,
                fadeScale,
                fadeBias);
        }

        private void WriteAndRenderPunctualShadow(
            SceneFrameContext frameCtx,
            in HdrpAllocatedPunctualShadow alloc,
            int flatBaseIndex,
            List<int> sphereCasterIndices,
            CancellationToken token)
        {
            var posRWS = alloc.PositionWS - frameCtx.Eye;
            Span<Vec4> planes = stackalloc Vec4[6];

            if (alloc.TileCount == 1)
            {
                BuildHdrpLightBasis(alloc.ForwardLH, out var xAxis, out var yAxis, out var zAxis);
                var lightViewPureRot = new Mat4(
                    xAxis.X, yAxis.X, zAxis.X, 0f,
                    xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                    xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                    0f, 0f, 0f, 1f);
                var perspForward = Mat4.CreatePerspectiveFieldOfView(alloc.FovDeg * (MathF.PI / 180f), 1f, alloc.NearPlane, alloc.FarPlane);
                var perspRev = ConvertProjectionToReversedZ(perspForward);

                int tileIdx = _hdrpPunctualAssignedTile[flatBaseIndex];
                bool renderTile = _hdrpPunctualTileNeedsRender[flatBaseIndex];
                int vpX = (tileIdx % HdrpPunctualGridDim) * HdrpPunctualTileSize;
                int vpY = (tileIdx / HdrpPunctualGridDim) * HdrpPunctualTileSize;

                if (renderTile)
                {
                    ClearHdrpShadowAtlasTile(_hdrpPunctualShadowAtlas, vpX, vpY, HdrpPunctualTileSize);
                    var vp = lightViewPureRot * perspRev;
                    ExtractFrustumPlanes6(in vp, reversedZ: true, planes);
                    _hdrpPunctualFaceIndices.Clear();
                    for (int sIdx = 0; sIdx < sphereCasterIndices.Count; sIdx++)
                    {
                        int c = sphereCasterIndices[sIdx];
                        ref readonly var b = ref _hdrpCasterBoundsScratch[c];
                        if (AabbIntersectsFrustum(b.Min - alloc.PositionWS, b.Max - alloc.PositionWS, planes))
                        {
                            _hdrpPunctualFaceIndices.Add(c);
                        }
                    }

                    RenderHdrpShadowTile(
                        _hdrpPunctualShadowAtlas,
                        vpX,
                        vpY,
                        HdrpPunctualTileSize,
                        in lightViewPureRot,
                        in perspRev,
                        alloc.PositionWS,
                        alloc.NearPlane,
                        alloc.FarPlane,
                        zAxis,
                        alloc.SlopeBias,
                        frameCtx,
                        _hdrpPunctualFaceIndices,
                        token);

                    _hdrpPunctualTileSlots[tileIdx] = new HdrpPunctualTileSlot
                    {
                        Valid = !ForceDisableShadowCache,
                        SourceLightIndex = alloc.SourceIndex,
                        FaceIndex = 0,
                        IsPoint = false,
                        PositionWS = alloc.PositionWS,
                        ForwardLH = alloc.ForwardLH,
                        FovDeg = alloc.FovDeg,
                        NearPlane = alloc.NearPlane,
                        FarPlane = alloc.FarPlane,
                        SlopeBias = alloc.SlopeBias,
                        IntersectingCasterHash = alloc.IntersectingCasterHash,
                        AnyAnimatedCaster = alloc.AnyAnimatedCaster,
                        LastTime = frameCtx.Time,
                        LastUsedFrameId = frameCtx.FrameId
                    };
                }

                float worldTexelSize = MathF.Min(2f / MathF.Max(1e-4f, MathF.Abs(perspRev.M11)), 4f) / HdrpPunctualTileSize;
                var hdProj = new Vec4(perspRev.M11, -perspRev.M22, perspRev.M33, perspRev.M43);
                var atlasOffset = new Vec2(vpX / (float)HdrpPunctualAtlasSize, vpY / (float)HdrpPunctualAtlasSize);
                HdrpRenderPipelineProvider.WriteHdShadowData(
                    _hdrpShadowDatasScratch.AsSpan(alloc.ShadowSlotBase * HdrpRenderPipelineProvider.HdShadowDataStride, HdrpRenderPipelineProvider.HdShadowDataStride),
                    rotRow0: xAxis,
                    rotRow1: yAxis,
                    rotRow2: zAxis,
                    pos: posRWS,
                    proj: hdProj,
                    atlasOffset: atlasOffset,
                    worldTexelSize: worldTexelSize,
                    normalBias: alloc.NormalBias,
                    shadowMapSize: new Vec2(HdrpPunctualTileSize, HdrpPunctualTileSize));
                return;
            }

            // Point light: 6 cubemap faces (+X, -X, +Y, -Y, +Z, -Z) with 2-texel seam guard for 5x5 PCF.
            float paddedPointFov = 2f * MathF.Atan(1f + 4f / HdrpPunctualTileSize);
            var pointForward = Mat4.CreatePerspectiveFieldOfView(paddedPointFov, 1f, alloc.NearPlane, alloc.FarPlane);
            var pointRev = ConvertProjectionToReversedZ(pointForward);
            float pointTexelSize = (2f / MathF.Abs(pointRev.M11)) / HdrpPunctualTileSize;
            var pointProj = new Vec4(pointRev.M11, -pointRev.M22, pointRev.M33, pointRev.M43);

            for (int face = 0; face < 6; face++)
            {
                token.ThrowIfCancellationRequested();
                BuildHdrpLightBasis(HdrpPointFaceForwards[face], out var xAxis, out var yAxis, out var zAxis);
                int tileIdx = _hdrpPunctualAssignedTile[flatBaseIndex + face];
                bool renderTile = _hdrpPunctualTileNeedsRender[flatBaseIndex + face];
                int vpX = (tileIdx % HdrpPunctualGridDim) * HdrpPunctualTileSize;
                int vpY = (tileIdx / HdrpPunctualGridDim) * HdrpPunctualTileSize;

                if (renderTile)
                {
                    ClearHdrpShadowAtlasTile(_hdrpPunctualShadowAtlas, vpX, vpY, HdrpPunctualTileSize);
                    var lightViewPureRot = new Mat4(
                        xAxis.X, yAxis.X, zAxis.X, 0f,
                        xAxis.Y, yAxis.Y, zAxis.Y, 0f,
                        xAxis.Z, yAxis.Z, zAxis.Z, 0f,
                        0f, 0f, 0f, 1f);
                    var vp = lightViewPureRot * pointRev;
                    ExtractFrustumPlanes6(in vp, reversedZ: true, planes);
                    _hdrpPunctualFaceIndices.Clear();
                    for (int sIdx = 0; sIdx < sphereCasterIndices.Count; sIdx++)
                    {
                        int c = sphereCasterIndices[sIdx];
                        ref readonly var b = ref _hdrpCasterBoundsScratch[c];
                        if (AabbIntersectsFrustum(b.Min - alloc.PositionWS, b.Max - alloc.PositionWS, planes))
                        {
                            _hdrpPunctualFaceIndices.Add(c);
                        }
                    }

                    RenderHdrpShadowTile(
                        _hdrpPunctualShadowAtlas,
                        vpX,
                        vpY,
                        HdrpPunctualTileSize,
                        in lightViewPureRot,
                        in pointRev,
                        alloc.PositionWS,
                        alloc.NearPlane,
                        alloc.FarPlane,
                        zAxis,
                        alloc.SlopeBias,
                        frameCtx,
                        _hdrpPunctualFaceIndices,
                        token);

                    _hdrpPunctualTileSlots[tileIdx] = new HdrpPunctualTileSlot
                    {
                        Valid = !ForceDisableShadowCache,
                        SourceLightIndex = alloc.SourceIndex,
                        FaceIndex = face,
                        IsPoint = true,
                        PositionWS = alloc.PositionWS,
                        ForwardLH = alloc.ForwardLH,
                        FovDeg = alloc.FovDeg,
                        NearPlane = alloc.NearPlane,
                        FarPlane = alloc.FarPlane,
                        SlopeBias = alloc.SlopeBias,
                        IntersectingCasterHash = alloc.IntersectingCasterHash,
                        AnyAnimatedCaster = alloc.AnyAnimatedCaster,
                        LastTime = frameCtx.Time,
                        LastUsedFrameId = frameCtx.FrameId
                    };
                }

                var atlasOffset = new Vec2(vpX / (float)HdrpPunctualAtlasSize, vpY / (float)HdrpPunctualAtlasSize);
                HdrpRenderPipelineProvider.WriteHdShadowData(
                    _hdrpShadowDatasScratch.AsSpan((alloc.ShadowSlotBase + face) * HdrpRenderPipelineProvider.HdShadowDataStride, HdrpRenderPipelineProvider.HdShadowDataStride),
                    rotRow0: xAxis,
                    rotRow1: yAxis,
                    rotRow2: zAxis,
                    pos: posRWS,
                    proj: pointProj,
                    atlasOffset: atlasOffset,
                    worldTexelSize: pointTexelSize,
                    normalBias: alloc.NormalBias,
                    shadowMapSize: new Vec2(HdrpPunctualTileSize, HdrpPunctualTileSize));
            }
        }

        private void RenderHdrpShadowTile(
            GpuTextureHandle atlasTarget,
            int viewportX,
            int viewportY,
            int tileSize,
            in Mat4 lightViewPureRot,
            in Mat4 lightProjRev,
            Vec3 shadowOriginWS,
            float tileNear,
            float tileFar,
            Vec3 dirToLightLH,
            float slopeBias,
            SceneFrameContext frameCtx,
            List<int> casterIndices,
            CancellationToken token)
        {
            if (casterIndices.Count == 0)
            {
                return;
            }

            long passFrameId = -(++_hdrpShadowPassSeq);
            var screen = new Vec4(tileSize, tileSize, 1f + 1f / tileSize, 1f + 1f / tileSize);
            _sharedHdrpShadowCasterFrameValues["_ScreenParams"] = screen;
            _sharedHdrpShadowCasterFrameValues["_ScaledScreenParams"] = screen;
            _sharedHdrpShadowCasterFrameValues["_ScreenSize"] = new Vec4(tileSize, tileSize, 1f / tileSize, 1f / tileSize);
            _sharedHdrpShadowCasterFrameValues["_ProjectionParams"] = new Vec4(-1f, tileNear, tileFar, 1f / MathF.Max(tileFar, 1e-4f));
            _sharedHdrpShadowCasterFrameValues["_ShadowBias"] = Vec4.Zero;
            _sharedHdrpShadowCasterFrameValues["_LightDirection"] = new Vec4(dirToLightLH, 0f);

            if (EnsureCbRingBuffer())
            {
                RenderHdrpShadowTileRingBuffered(
                    atlasTarget, viewportX, viewportY, tileSize,
                    in lightViewPureRot, in lightProjRev, shadowOriginWS,
                    slopeBias, frameCtx, passFrameId, casterIndices, token);
                return;
            }

            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            var castersSpan = CollectionsMarshal.AsSpan(_hdrpShadowCastersScratch);
            var indicesSpan = CollectionsMarshal.AsSpan(casterIndices);

            for (int ci = 0; ci < indicesSpan.Length; ci++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref castersSpan[indicesSpan[ci]];
                var mat = GetMaterialByKey(item.MaterialKey);
                var shadowPass = mat.ShadowCasterPass;
                if (shadowPass == null) continue;
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                bool frontCcw = !isMirrored;
                bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                if (allowInstancing && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                {
                    int batchCount = 1;
                    while (ci + batchCount < indicesSpan.Length
                        && batchCount < instShadowPass.MaxBatchInstances
                        && CanBatchRealShadowItems(in item, in castersSpan[indicesSpan[ci + batchCount]], isMirrored, twoSided))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        try
                        {
                            var cull = twoSided ? ShaderPreviewCull.Off : instShadowPass.Operation.Pass.State.Cull;
                            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, instShadowPass.Gpu.CanUseSplitDepth20);
                            var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(instShadowPass.Operation.Pass, instShadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                            if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                            {
                                _device.SetRenderPass(new PreviewRenderPassDesc(
                                    ColorTarget: default,
                                    DepthTarget: atlasTarget,
                                    Pipeline: pipe,
                                    ViewportX: viewportX,
                                    ViewportY: viewportY,
                                    ViewportWidth: tileSize,
                                    ViewportHeight: tileSize));
                                bindState.HasPipeline = true;
                                bindState.LastPipeline = pipe;
                                bindState.LastMaterialPass = null;
                                bindState.InvalidateConstantBuffers();
                            }

                            var topology = instShadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                            BindMeshGeometry(in mesh, layout, topology, ref bindState);

                            var shadowDrawCtx = default(DrawContext);
                            shadowDrawCtx.Draw = item;
                            if (!ReferenceEquals(bindState.LastMaterialPass, instShadowPass))
                            {
                                BindCompiledStageResources(mat, instShadowPass, instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                    instShadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                if (keepFragment)
                                {
                                    BindCompiledStageResources(mat, instShadowPass, instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                        unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                        tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                }
                                if (instShadowPass.Geometry != null)
                                {
                                    BindCompiledStageResources(mat, instShadowPass, instShadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                        null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                        tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                                }
                                bindState.LastMaterialPass = instShadowPass;
                            }

                            PopulateInstancedBatchMatrixCaches(castersSpan, ci, batchCount, isMirrored, indexMap: indicesSpan);
                            long drawSeq = ++_drawSeq;
                            if (instShadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                UpdateInstancedStagePerDrawBuffers(instShadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                    castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                    frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap: indicesSpan);
                            }
                            if (keepFragment && instShadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                UpdateInstancedStagePerDrawBuffers(instShadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                    castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                    frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: true, drawSeq, indexMap: indicesSpan);
                            }
                            if (instShadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                            {
                                UpdateInstancedStagePerDrawBuffers(igs, ShaderPreviewProgramKind.Geometry,
                                    castersSpan, ci, batchCount, isMirrored, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot,
                                    frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, trackBindState: false, drawSeq, indexMap: indicesSpan);
                            }

                            _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            LastFrameInstancedDrawCallCount++;
                            LastFrameInstancedInstanceCount += batchCount;
                            ci += batchCount - 1;
                            continue;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                            {
                                Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                            }
                        }
                    }
                }

                try
                {
                    var cull = twoSided ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, shadowPass.Gpu.CanUseSplitDepth20);
                    var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                    if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: default,
                            DepthTarget: atlasTarget,
                            Pipeline: pipe,
                            ViewportX: viewportX,
                            ViewportY: viewportY,
                            ViewportWidth: tileSize,
                            ViewportHeight: tileSize));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipe;
                        bindState.LastMaterialPass = null;
                        bindState.InvalidateConstantBuffers();
                    }

                    var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                    BindMeshGeometry(in mesh, layout, topology, ref bindState);

                    var shadowDrawCtx = default(DrawContext);
                    shadowDrawCtx.Draw = item;
                    if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                    {
                        BindCompiledStageResources(mat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            shadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                            tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        if (keepFragment)
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (shadowPass.Geometry != null)
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (shadowPass.Hull != null)
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        if (shadowPass.Domain != null)
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in shadowDrawCtx, ref bindState);
                        }
                        bindState.LastMaterialPass = shadowPass;
                    }

                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };
                    long drawSeq = ++_drawSeq;
                    if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                    {
                        UpdateStagePerDrawBuffers(sgs, ShaderPreviewProgramKind.Geometry,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                    {
                        UpdateStagePerDrawBuffers(shs, ShaderPreviewProgramKind.Hull,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                    {
                        UpdateStagePerDrawBuffers(sds, ShaderPreviewProgramKind.Domain,
                            ref matrixCache, lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref shadowDrawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }

                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    LastFrameHdrpShadowDrawCount++;
                    LastFrameDrawCallCount++;
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                    {
                        Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void RenderHdrpShadowTileRingBuffered(
            GpuTextureHandle atlasTarget,
            int viewportX,
            int viewportY,
            int tileSize,
            in Mat4 lightViewPureRot,
            in Mat4 lightProjRev,
            Vec3 shadowOriginWS,
            float slopeBias,
            SceneFrameContext frameCtx,
            long passFrameId,
            List<int> casterIndices,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;
            var castersSpan = CollectionsMarshal.AsSpan(_hdrpShadowCastersScratch);
            var indicesSpan = CollectionsMarshal.AsSpan(casterIndices);
            int totalCount = indicesSpan.Length;
            int cursor = 0;

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();
                int chunkCount = 0;
                int chunkNeededBytes = 0;

                while (cursor < totalCount && chunkCount < CbRingChunkMaxDraws)
                {
                    int casterIdx = indicesSpan[cursor];
                    ref readonly var item = ref castersSpan[casterIdx];
                    var mat = GetMaterialByKey(item.MaterialKey);
                    var shadowPass = mat.ShadowCasterPass;
                    if (shadowPass == null)
                    {
                        cursor++;
                        continue;
                    }

                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    bool frontCcw = !isMirrored;
                    bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                    int batchCount = 1;
                    bool isInstancedBatch = false;
                    if (allowInstancing && shadowPass.InstancedPass is { MaxBatchInstances: >= 2 } instShadowPass)
                    {
                        while (cursor + batchCount < totalCount
                            && batchCount < instShadowPass.MaxBatchInstances
                            && CanBatchRealShadowItems(in item, in castersSpan[indicesSpan[cursor + batchCount]], isMirrored, twoSided))
                        {
                            batchCount++;
                        }
                        isInstancedBatch = batchCount >= 2;
                    }

                    var targetPass = isInstancedBatch ? shadowPass.InstancedPass! : shadowPass;
                    var cull = twoSided ? ShaderPreviewCull.Off : targetPass.Operation.Pass.State.Cull;
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, targetPass.Gpu.CanUseSplitDepth20);

                    bool keepFragment;
                    byte flags = isInstancedBatch ? ChunkFlagInstanced : (byte)0;
                    try
                    {
                        (_, keepFragment) = GetHdrpShadowCasterPipeline(targetPass.Operation.Pass, targetPass.Gpu, cull, frontCcw, slopeBias, layout);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                        {
                            Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                        }
                        cursor += batchCount;
                        continue;
                    }

                    int itemBytes = isInstancedBatch
                        ? MeasureInstancedPassCbRingBytes(targetPass, includeFragment: keepFragment, batchCount)
                        : MeasurePassCbRingBytes(targetPass, includeFragment: keepFragment);
                    if (chunkCount > 0 && chunkNeededBytes + itemBytes > _cbRingCapacity)
                    {
                        break;
                    }

                    if (keepFragment)
                    {
                        flags |= ChunkFlagIncludeFragment;
                    }

                    try
                    {
                        EnsurePassPerDrawBaseDataFresh(mat, targetPass, includeFragment: keepFragment,
                            lightViewPureRot, lightProjRev, shadowOriginWS,
                            tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        flags |= ChunkFlagSkipped;
                        if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                        {
                            Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                        }
                    }

                    _chunkItemIndices[chunkCount] = cursor;
                    _chunkBatchCounts[chunkCount] = batchCount;
                    var drawCtx = default(DrawContext);
                    drawCtx.Draw = item;
                    _chunkDrawContexts[chunkCount] = drawCtx;
                    _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };
                    _chunkDrawFlags[chunkCount] = flags;
                    chunkNeededBytes += (flags & ChunkFlagSkipped) == 0 ? itemBytes : 0;
                    chunkCount++;
                    cursor += batchCount;
                }

                if (chunkCount == 0)
                {
                    break;
                }

                // Pack all per-draw and instanced CB slices for this chunk in ONE Map/Unmap.
                _chunkSliceCount = 0;
                if (chunkNeededBytes > 0)
                {
                    nint mappedBase = BeginCbRingChunkMap(chunkNeededBytes, out int startOffset);
                    int writeOffset = startOffset;
                    try
                    {
                        for (int k = 0; k < chunkCount; k++)
                        {
                            _chunkFirstSlice[k] = _chunkSliceCount;
                            byte flags = _chunkDrawFlags[k];
                            if ((flags & ChunkFlagSkipped) != 0)
                            {
                                continue;
                            }

                            int startCursor = _chunkItemIndices[k];
                            int batchCount = _chunkBatchCounts[k];
                            bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                            bool keepFragment = (flags & ChunkFlagIncludeFragment) != 0;
                            ref readonly var item = ref castersSpan[indicesSpan[startCursor]];
                            var mat = GetMaterialByKey(item.MaterialKey);
                            if (isInstanced)
                            {
                                PackInstancedPassToRing(mappedBase, ref writeOffset, mat.ShadowCasterPass!.InstancedPass!, includeFragment: keepFragment,
                                    castersSpan, startCursor, batchCount, _chunkMatrixCaches[k].IsMirrored, lightViewPureRot, lightProjRev,
                                    frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, indexMap: indicesSpan);
                            }
                            else
                            {
                                var shadowPass = mat.ShadowCasterPass!;
                                int seenShared = 0;
                                PackPassPerDrawToRing(mappedBase, ref writeOffset, shadowPass, includeFragment: keepFragment,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev,
                                    frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref seenShared);
                            }
                        }
                    }
                    finally
                    {
                        _device.UnmapDynamicBuffer(_cbRingBuffer);
                        _cbRingOffset = writeOffset;
                    }
                }
                else
                {
                    for (int k = 0; k < chunkCount; k++)
                    {
                        _chunkFirstSlice[k] = 0;
                    }
                }

                // Issue draws for this chunk.
                for (int k = 0; k < chunkCount; k++)
                {
                    token.ThrowIfCancellationRequested();
                    byte flags = _chunkDrawFlags[k];
                    if ((flags & ChunkFlagSkipped) != 0)
                    {
                        continue;
                    }

                    int startCursor = _chunkItemIndices[k];
                    int batchCount = _chunkBatchCounts[k];
                    bool isInstanced = (flags & ChunkFlagInstanced) != 0;
                    ref readonly var item = ref castersSpan[indicesSpan[startCursor]];
                    var mat = GetMaterialByKey(item.MaterialKey);
                    var shadowPass = isInstanced ? mat.ShadowCasterPass!.InstancedPass! : mat.ShadowCasterPass!;
                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool frontCcw = !_chunkMatrixCaches[k].IsMirrored;
                    bool twoSided = item.CastShadows == Renderer.ShadowCastingModeTwoSided;

                    try
                    {
                        var cull = twoSided ? ShaderPreviewCull.Off : shadowPass.Operation.Pass.State.Cull;
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, shadowPass.Gpu.CanUseSplitDepth20);
                        var (pipe, keepFragment) = GetHdrpShadowCasterPipeline(shadowPass.Operation.Pass, shadowPass.Gpu, cull, frontCcw, slopeBias, layout);
                        if (!bindState.HasPipeline || bindState.LastPipeline != pipe)
                        {
                            _device.SetRenderPass(new PreviewRenderPassDesc(
                                ColorTarget: default,
                                DepthTarget: atlasTarget,
                                Pipeline: pipe,
                                ViewportX: viewportX,
                                ViewportY: viewportY,
                                ViewportWidth: tileSize,
                                ViewportHeight: tileSize));
                            bindState.HasPipeline = true;
                            bindState.LastPipeline = pipe;
                            bindState.LastMaterialPass = null;
                            bindState.InvalidateConstantBuffers();
                        }

                        var topology = shadowPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                        BindMeshGeometry(in mesh, layout, topology, ref bindState);

                        if (!ReferenceEquals(bindState.LastMaterialPass, shadowPass))
                        {
                            BindCompiledStageResources(mat, shadowPass, shadowPass.Vertex, ShaderPreviewProgramKind.Vertex,
                                shadowPass.Gpu.UnusedVertexParameter, lightViewPureRot, lightProjRev, shadowOriginWS,
                                tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            if (keepFragment)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Fragment, ShaderPreviewProgramKind.Pixel,
                                    unusedVertexParameter: null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Geometry != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Geometry, ShaderPreviewProgramKind.Geometry,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Hull != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Hull, ShaderPreviewProgramKind.Hull,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            if (shadowPass.Domain != null)
                            {
                                BindCompiledStageResources(mat, shadowPass, shadowPass.Domain, ShaderPreviewProgramKind.Domain,
                                    null, lightViewPureRot, lightProjRev, shadowOriginWS,
                                    tileSize, tileSize, frameCtx.Time, frameCtx.DeltaTime, passFrameId, frameCtx, in _chunkDrawContexts[k], ref bindState, skipRingPerDrawBind: true);
                            }
                            bindState.LastMaterialPass = shadowPass;
                        }

                        int sliceCursor = _chunkFirstSlice[k];
                        long drawSeq = ++_drawSeq;
                        if (isInstanced)
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } igs)
                            {
                                BindInstancedStagePerDrawBuffersFromRing(igs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexedInstanced(mesh.Count, batchCount, ResolveDrawStartIndex(in mesh), 0, 0);
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;
                            LastFrameInstancedDrawCallCount++;
                            LastFrameInstancedInstanceCount += batchCount;
                        }
                        else
                        {
                            if (shadowPass.Vertex.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Vertex, ShaderPreviewProgramKind.Vertex, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (keepFragment && shadowPass.Fragment.PerDrawBuffers.Length > 0)
                            {
                                BindStagePerDrawBuffersFromRing(shadowPass.Fragment, ShaderPreviewProgramKind.Pixel, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: true, drawSeq);
                            }
                            if (shadowPass.Geometry is { PerDrawBuffers.Length: > 0 } sgs)
                            {
                                BindStagePerDrawBuffersFromRing(sgs, ShaderPreviewProgramKind.Geometry, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Hull is { PerDrawBuffers.Length: > 0 } shs)
                            {
                                BindStagePerDrawBuffersFromRing(shs, ShaderPreviewProgramKind.Hull, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }
                            if (shadowPass.Domain is { PerDrawBuffers.Length: > 0 } sds)
                            {
                                BindStagePerDrawBuffersFromRing(sds, ShaderPreviewProgramKind.Domain, ref sliceCursor,
                                    ref _chunkMatrixCaches[k], lightViewPureRot, lightProjRev, rebindPerDrawCbSlot, frameCtx, ref _chunkDrawContexts[k], mat.IsLinear, ref bindState, trackBindState: false, drawSeq);
                            }

                            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                            LastFrameHdrpShadowDrawCount++;
                            LastFrameDrawCallCount++;
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        if (_warnedPassErrors.Add((item.MaterialKey, "HdrpShadowCaster")))
                        {
                            Logger.Warning($"HDRP shadow caster pass skipped: {ex.Message}");
                        }
                    }
                }
            }
        }

        private static void BuildHdrpLightBasis(Vec3 lightForwardLH, out Vec3 xAxis, out Vec3 yAxis, out Vec3 zAxis)
        {
            var fwd = NormalizeDirectionOrDefault(lightForwardLH, new Vec3(0f, -1f, 0f));
            // Left-handed light view basis (det = -1) matching main camera's X-mirror convention
            // so FrontCounterClockwise = !isMirrored matches 1:1.
            zAxis = -fwd;
            var upRef = MathF.Abs(zAxis.Y) > 0.96f ? Vec3.UnitZ : Vec3.UnitY;
            var xAxisRh = Vec3.Normalize(Vec3.Cross(upRef, zAxis));
            yAxis = Vec3.Cross(zAxis, xAxisRh);
            xAxis = -xAxisRh;
        }

        private static void ComputeHdrpCascadeSphere(
            in Mat4 view,
            in Mat4 projection,
            float sliceNear,
            float sliceFar,
            out Vec3 centerRWS,
            out float radius)
        {
            var camForward = NormalizeDirectionOrDefault(new Vec3(-view.M13, -view.M23, -view.M33), Vec3.UnitZ);
            if (PipelineUniformContext.IsOrthographic(projection))
            {
                float halfW = 1f / MathF.Max(1e-4f, MathF.Abs(projection.M11));
                float halfH = 1f / MathF.Max(1e-4f, MathF.Abs(projection.M22));
                float centerDist = 0.5f * (sliceNear + sliceFar);
                float halfDepth = 0.5f * (sliceFar - sliceNear);
                centerRWS = camForward * centerDist;
                radius = MathF.Sqrt(halfW * halfW + halfH * halfH + halfDepth * halfDepth);
                return;
            }

            float tanHalfX = 1f / MathF.Max(1e-4f, MathF.Abs(projection.M11));
            float tanHalfY = 1f / MathF.Max(1e-4f, MathF.Abs(projection.M22));
            float k2 = tanHalfX * tanHalfX + tanHalfY * tanHalfY;
            float c = 0.5f * (sliceFar + sliceNear) * (1f + k2);
            if (c <= sliceFar)
            {
                float df = sliceFar - c;
                radius = MathF.Sqrt(df * df + k2 * sliceFar * sliceFar);
            }
            else
            {
                c = sliceFar;
                radius = MathF.Sqrt(k2) * sliceFar;
            }
            centerRWS = camForward * c;
        }

        private static void ExtractFrustumPlanes6(in Mat4 vp, bool reversedZ, Span<Vec4> planes)
        {
            var c0 = new Vec4(vp.M11, vp.M21, vp.M31, vp.M41);
            var c1 = new Vec4(vp.M12, vp.M22, vp.M32, vp.M42);
            var c2 = new Vec4(vp.M13, vp.M23, vp.M33, vp.M43);
            var c3 = new Vec4(vp.M14, vp.M24, vp.M34, vp.M44);
            planes[0] = c3 + c0;
            planes[1] = c3 - c0;
            planes[2] = c3 + c1;
            planes[3] = c3 - c1;
            planes[4] = reversedZ ? c3 - c2 : c2;
            planes[5] = reversedZ ? c2 : c3 - c2;
        }

        private static bool AabbIntersectsFrustum(Vec3 min, Vec3 max, ReadOnlySpan<Vec4> planes)
        {
            for (int i = 0; i < 6; i++)
            {
                var p = planes[i];
                float px = p.X >= 0f ? max.X : min.X;
                float py = p.Y >= 0f ? max.Y : min.Y;
                float pz = p.Z >= 0f ? max.Z : min.Z;
                if (p.X * px + p.Y * py + p.Z * pz + p.W < 0f)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool AabbIntersectsSphereSq(Vec3 min, Vec3 max, Vec3 center, float radiusSq)
        {
            var clamped = Vec3.Clamp(center, min, max);
            return Vec3.DistanceSquared(clamped, center) <= radiusSq;
        }

        // --- HDRP 14 DecalProjector Pipeline (_DecalPrepassTexture + DBufferProjector + ForwardEmissive) ---

        private readonly record struct VisibleHdrpProjector(
            int OriginalIndex,
            int MaterialKey,
            Scene3DHdrpDecalProjectorInfo Projector,
            Mat4 NormalToWorld,
            float DrawOrder,
            bool HasEmissive);

        private static readonly Comparison<VisibleHdrpProjector> VisibleHdrpProjectorComparison = static (a, b) =>
        {
            int cmp = a.DrawOrder.CompareTo(b.DrawOrder);
            return cmp != 0 ? cmp : a.OriginalIndex.CompareTo(b.OriginalIndex);
        };

        private Scene3DHdrpDecalProjectorDraw[] _hdrpDecalProjectors = [];
        private readonly List<VisibleHdrpProjector> _visibleHdrpProjectorsScratch = new();
        private bool _anyVisibleHdrpEmissiveProjector;
        private SceneMesh _hdrpDecalCubeMesh;
        private bool _hdrpDecalCubeInitialized;
        private GpuTextureHandle _hdrpDecalPrepassTexture;
        private int _hdrpDecalPrepassWidth;
        private int _hdrpDecalPrepassHeight;

        public void SetHdrpDecalProjectors(IReadOnlyList<Scene3DHdrpDecalProjectorDraw>? projectors)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (projectors == null || projectors.Count == 0)
            {
                _hdrpDecalProjectors = [];
                return;
            }

            var copy = new Scene3DHdrpDecalProjectorDraw[projectors.Count];
            for (int i = 0; i < projectors.Count; i++)
            {
                copy[i] = projectors[i];
            }
            _hdrpDecalProjectors = copy;
        }

        private void EnsureHdrpDecalCubeMesh()
        {
            if (_hdrpDecalCubeInitialized)
            {
                return;
            }

            // Unit cube [-0.5, +0.5]^3 with outward-facing Unity LH winding (so Cull=Front draws backfaces)
            // and COLOR0 = (1, 1, 1, 1) for shader dissolve compatibility.
            const float h = 0.5f;
            Vec3[] corners =
            [
                new(-h, -h, -h), new( h, -h, -h), new( h,  h, -h), new(-h,  h, -h),
                new(-h, -h,  h), new( h, -h,  h), new( h,  h,  h), new(-h,  h,  h)
            ];
            var vertices = new ShaderPreviewRenderer.Vertex[8];
            for (int i = 0; i < 8; i++)
            {
                var p = corners[i];
                vertices[i] = new ShaderPreviewRenderer.Vertex(
                    new Vec4(p, 1f),
                    new Vec4(Vec3.Normalize(p), 0f),
                    new Vec4(1f, 0f, 0f, 1f),
                    Vec4.One,
                    Vec4.Zero,
                    BlendWeights: Vec4.UnitX);
            }
            uint[] indices =
            [
                0, 1, 2, 0, 2, 3,
                4, 6, 5, 4, 7, 6,
                0, 4, 5, 0, 5, 1,
                3, 2, 6, 3, 6, 7,
                0, 3, 7, 0, 7, 4,
                1, 5, 6, 1, 6, 2
            ];

            _hdrpDecalCubeMesh = CreateSceneMesh(vertices, indices, new Vec3(-h), new Vec3(h));
            _hdrpDecalCubeInitialized = true;
        }

        private void EnsureHdrpDecalPrepassTexture(int width, int height)
        {
            if (_hdrpDecalPrepassTexture.IsValid && _hdrpDecalPrepassWidth == width && _hdrpDecalPrepassHeight == height)
            {
                return;
            }

            ReleaseTexture(_hdrpDecalPrepassTexture);
            _hdrpDecalPrepassTexture = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Texture2DArray,
                ArraySize: 1));
            _hdrpDecalPrepassWidth = width;
            _hdrpDecalPrepassHeight = height;
        }

        private void CollectVisibleHdrpDecalProjectors(SceneFrameContext frame, Scene3DHdrpFrameSettings? hdrpSettings)
        {
            _visibleHdrpProjectorsScratch.Clear();
            _anyVisibleHdrpEmissiveProjector = false;
            var projectors = _hdrpDecalProjectors;
            if (projectors.Length == 0)
            {
                return;
            }

            if (hdrpSettings is { Decals: false })
            {
                return;
            }

            float globalDrawDist = hdrpSettings is { DecalDrawDistance: > 0f } s ? s.DecalDrawDistance : 1000f;
            Span<Vec4> frustumPlanes = stackalloc Vec4[6];
            ExtractFrustumPlanes6(in frame.ViewProj, IsReversedZProjection(in frame.RenderProjection), frustumPlanes);

            for (int i = 0; i < projectors.Length; i++)
            {
                var entry = projectors[i];
                if (entry.Projector == null
                    || !TryGetMaterial(entry.MaterialKey, out var mat)
                    || !mat.IsHdrpDecalProjector)
                {
                    continue;
                }

                var proj = entry.Projector;
                if (!AabbIntersectsFrustum(proj.WorldBoundsMinLH, proj.WorldBoundsMaxLH, frustumPlanes))
                {
                    continue;
                }

                float matBlend = mat.Scene.Values.TryGetValue("_DecalBlend", out var dbv) ? dbv.X : 1f;
                if (!HdrpVolumeSettings.ComputeDecalProjectorDrawParams(
                    in proj, frame.Eye, globalDrawDist, matBlend, out var normalToWorld, out _))
                {
                    continue;
                }

                float drawOrder = mat.Scene.Values.TryGetValue("_DrawOrder", out var ov) ? ov.X : 0f;
                bool hasEmissive = mat.HdrpDecalEmissivePass != null;
                _anyVisibleHdrpEmissiveProjector |= hasEmissive;
                _visibleHdrpProjectorsScratch.Add(new VisibleHdrpProjector(
                    i, entry.MaterialKey, proj, normalToWorld, drawOrder, hasEmissive));
            }

            if (_visibleHdrpProjectorsScratch.Count > 1)
            {
                _visibleHdrpProjectorsScratch.Sort(VisibleHdrpProjectorComparison);
            }
        }

        private readonly List<int> _hdrpDecalPrepassIndicesScratch = new();

        private void DrawHdrpDecalBufferPrepass(
            List<Scene3DShaderDraw> items,
            SceneFrameContext frameCtx,
            CancellationToken token,
            bool writeDecalBuffer,
            ReadOnlySpan<Vec4> frustumPlanes,
            bool useRayBoxCull,
            Vec3 unionRayMin,
            Vec3 unionRayMax)
        {
            if (items.Count == 0)
            {
                return;
            }

            var span = CollectionsMarshal.AsSpan(items);
            _hdrpDecalPrepassIndicesScratch.Clear();
            for (int i = 0; i < span.Length; i++)
            {
                ref readonly var item = ref span[i];
                if (item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                bool useWdb = writeDecalBuffer && material.HdrpDecalBufferDepthPass != null;
                var compiledPass = useWdb ? material.HdrpDecalBufferDepthPass : material.HdrpDepthPass;
                if (compiledPass == null) continue;

                ComputeDrawWorldAabb(in item, out var low, out var high);
                if (!AabbIntersectsFrustum(low, high, frustumPlanes))
                {
                    continue;
                }
                if (useRayBoxCull && !material.RequiresHdrpDepthPrepass
                    && (high.X < unionRayMin.X || low.X > unionRayMax.X
                        || high.Y < unionRayMin.Y || low.Y > unionRayMax.Y
                        || high.Z < unionRayMin.Z || low.Z > unionRayMax.Z))
                {
                    continue;
                }
                _hdrpDecalPrepassIndicesScratch.Add(i);
            }

            if (_hdrpDecalPrepassIndicesScratch.Count == 0)
            {
                return;
            }

            var idxSpan = CollectionsMarshal.AsSpan(_hdrpDecalPrepassIndicesScratch);
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;

            for (int ci = 0; ci < idxSpan.Length; ci++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[idxSpan[ci]];
                var material = GetMaterialByKey(item.MaterialKey);
                bool useWdb = writeDecalBuffer && material.HdrpDecalBufferDepthPass != null;
                var compiledPass = (useWdb ? material.HdrpDecalBufferDepthPass : material.HdrpDepthPass)!;
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                long drawSeq = ++_drawSeq;

                if (allowInstancing && compiledPass.InstancedPass is { MaxBatchInstances: >= 2 } instPass)
                {
                    int batchCount = 1;
                    while (ci + batchCount < idxSpan.Length
                        && batchCount < instPass.MaxBatchInstances
                        && CanBatchRealDepthItems(in item, in span[idxSpan[ci + batchCount]], isMirrored, instPass))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        try
                        {
                            int unusedSlice = 0;
                            DrawInstancedRealBatchCore(
                                colorTarget: useWdb ? _hdrpDecalPrepassTexture : default,
                                material,
                                instPass,
                                in mesh,
                                span,
                                ci,
                                batchCount,
                                isMirrored,
                                ref bindState,
                                frameCtx,
                                ref drawCtx,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: default,
                                additionalColorTargets: null,
                                drawSeq: drawSeq,
                                depthOnly: !useWdb,
                                useRingSlices: false,
                                ref unusedSlice,
                                indexMap: idxSpan);
                            ci += batchCount - 1;
                            continue;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, useWdb ? "HdrpDecalBufferDepth" : "HdrpDepthPrepass")))
                            {
                                Logger.Warning($"HDRP decal prepass skipped: {ex.Message}");
                            }
                        }
                    }
                }

                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = isMirrored
                };

                try
                {
                    DrawRealObject(
                        colorTarget: useWdb ? _hdrpDecalPrepassTexture : default,
                        material,
                        compiledPass,
                        in mesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        drawSeq: drawSeq,
                        depthOnly: !useWdb);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((item.MaterialKey, useWdb ? "HdrpDecalBufferDepth" : "HdrpDepthPrepass")))
                    {
                        Logger.Warning($"HDRP decal prepass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void DrawVisibleHdrpDecalProjectors(SceneFrameContext frameCtx, CancellationToken token)
        {
            int count = _visibleHdrpProjectorsScratch.Count;
            if (count == 0)
            {
                return;
            }

            EnsureHdrpDecalCubeMesh();
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var vis = _visibleHdrpProjectorsScratch[i];
                var material = GetMaterialByKey(vis.MaterialKey);
                var compiledPass = material.Passes[0];

                var drawCtx = default(DrawContext);
                drawCtx.HdrpDecalNormalToWorld = vis.NormalToWorld;
                drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                var matrixCache = new DrawMatrixCache
                {
                    World = vis.Projector.DecalToWorldLH,
                    IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                };
                long drawSeq = ++_drawSeq;

                try
                {
                    DrawRealObject(
                        _hdrpDBuffer[0],
                        material,
                        compiledPass,
                        in _hdrpDecalCubeMesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        secondaryColorTarget: _hdrpDBuffer[1],
                        additionalColorTargets: _hdrpDecalExtra,
                        drawSeq: drawSeq,
                        depthOnly: false);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((vis.MaterialKey, "DBufferProjector")))
                    {
                        Logger.Warning($"HDRP DecalProjector pass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void DrawHdrpDecalProjectorEmissive(SceneFrameContext frameCtx, CancellationToken token)
        {
            if (_visibleHdrpProjectorsScratch.Count == 0 || !_anyVisibleHdrpEmissiveProjector)
            {
                return;
            }

            EnsureHdrpDecalCubeMesh();
            _device.ClearBindings();
            CopyCameraDepth(CameraDepthViews.Texture2DArray);
            _device.ClearBindings();

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            for (int i = 0; i < _visibleHdrpProjectorsScratch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var vis = _visibleHdrpProjectorsScratch[i];
                if (!vis.HasEmissive) continue;
                var material = GetMaterialByKey(vis.MaterialKey);
                var emissivePass = material.HdrpDecalEmissivePass;
                if (emissivePass == null) continue;

                var drawCtx = default(DrawContext);
                drawCtx.HdrpDecalNormalToWorld = vis.NormalToWorld;
                drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                var matrixCache = new DrawMatrixCache
                {
                    World = vis.Projector.DecalToWorldLH,
                    IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                };
                long drawSeq = ++_drawSeq;

                try
                {
                    DrawRealObject(
                        _target,
                        material,
                        emissivePass,
                        in _hdrpDecalCubeMesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        drawSeq: drawSeq,
                        depthOnly: false);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((vis.MaterialKey, "DecalProjectorForwardEmissive")))
                    {
                        Logger.Warning($"HDRP DecalProjectorForwardEmissive pass skipped: {ex.Message}");
                    }
                }
            }

            _device.ClearBindings();
        }

        // --- URP DepthNormals Prepass, DBuffer (MRT1/2/3), ForwardEmissive & Screen-Space Decals ---

        private readonly record struct VisibleUrpProjector(
            int SourceIndex,
            int MaterialKey,
            Scene3DHdrpDecalProjectorInfo Projector,
            PackedUrpDecalDrawUniforms Uniforms,
            float DrawOrder,
            bool IsDBuffer,
            bool IsScreenSpace,
            bool HasEmissive,
            bool IsEmissiveOnly);

        private static readonly Comparison<VisibleUrpProjector> VisibleUrpProjectorComparison = static (a, b) =>
        {
            int order = a.DrawOrder.CompareTo(b.DrawOrder);
            return order != 0 ? order : a.SourceIndex.CompareTo(b.SourceIndex);
        };

        private Scene3DHdrpDecalProjectorDraw[] _urpDecalProjectors = [];
        private readonly List<VisibleUrpProjector> _visibleUrpProjectorsScratch = new();
        private readonly List<int> _urpDepthNormalsIndicesScratch = new();
        private bool _anyVisibleUrpDBufferProjector;
        private bool _anyVisibleUrpScreenSpaceProjector;
        private bool _anyVisibleUrpEmissiveProjector;
        private readonly GpuTextureHandle[] _urpDBuffer = new GpuTextureHandle[3];
        private GpuTextureHandle[] _urpDBufferExtra = [];
        private int _urpDBufferWidth;
        private int _urpDBufferHeight;
        private int _urpDBufferCount;
        private bool _urpDBufferDirty;
        private GpuTextureHandle _urpCameraNormalsTexture;
        private int _urpCameraNormalsWidth;
        private int _urpCameraNormalsHeight;
        private GpuTextureHandle _urpRenderingLayersTexture;
        private int _urpRenderingLayersWidth;
        private int _urpRenderingLayersHeight;

        public void SetUrpDecalProjectors(IReadOnlyList<Scene3DHdrpDecalProjectorDraw>? projectors)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (projectors == null || projectors.Count == 0)
            {
                _urpDecalProjectors = [];
                return;
            }

            var copy = new Scene3DHdrpDecalProjectorDraw[projectors.Count];
            for (int i = 0; i < projectors.Count; i++)
            {
                copy[i] = projectors[i];
            }
            _urpDecalProjectors = copy;
        }

        private void EnsureUrpDBuffer(int width, int height, int mrtCount)
        {
            int count = Math.Clamp(mrtCount, 1, 3);
            if (_urpDBuffer[0].IsValid
                && _urpDBufferWidth == width
                && _urpDBufferHeight == height
                && _urpDBufferCount >= count)
            {
                return;
            }

            for (int i = 0; i < _urpDBuffer.Length; i++)
            {
                ReleaseTexture(_urpDBuffer[i]);
                _urpDBuffer[i] = default;
            }

            _device.ClearBindings();
            for (int i = 0; i < count; i++)
            {
                _urpDBuffer[i] = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Srgb: i == 0));
                _device.ClearColor(_urpDBuffer[i], UrpDBufferClear[i]);
            }

            _urpDBufferExtra = count >= 3 ? [_urpDBuffer[2]] : [];
            _urpDBufferWidth = width;
            _urpDBufferHeight = height;
            _urpDBufferCount = count;
            _urpDBufferDirty = false;
        }

        private void EnsureUrpDepthNormalsTargets(int width, int height, bool withRenderingLayers)
        {
            if (!_urpCameraNormalsTexture.IsValid || _urpCameraNormalsWidth != width || _urpCameraNormalsHeight != height)
            {
                ReleaseTexture(_urpCameraNormalsTexture);
                _urpCameraNormalsTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _urpCameraNormalsWidth = width;
                _urpCameraNormalsHeight = height;
            }

            if (withRenderingLayers && (!_urpRenderingLayersTexture.IsValid || _urpRenderingLayersWidth != width || _urpRenderingLayersHeight != height))
            {
                ReleaseTexture(_urpRenderingLayersTexture);
                _urpRenderingLayersTexture = _device.CreateTexture(new PreviewTextureDesc(
                    Width: width,
                    Height: height,
                    Format: PreviewTextureFormat.R8Unorm,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _urpRenderingLayersWidth = width;
                _urpRenderingLayersHeight = height;
            }
        }

        private void CollectVisibleUrpDecalProjectors(SceneFrameContext frame, Scene3DUrpRendererSettings? urpSettings)
        {
            _visibleUrpProjectorsScratch.Clear();
            _anyVisibleUrpDBufferProjector = false;
            _anyVisibleUrpScreenSpaceProjector = false;
            _anyVisibleUrpEmissiveProjector = false;

            var projectors = _urpDecalProjectors;
            if (projectors.Length == 0)
            {
                return;
            }

            float globalDrawDist = urpSettings is { DecalMaxDrawDistance: > 0f } s ? s.DecalMaxDrawDistance : 1000f;
            Span<Vec4> frustumPlanes = stackalloc Vec4[6];
            ExtractFrustumPlanes6(in frame.ViewProj, IsReversedZProjection(in frame.RenderProjection), frustumPlanes);

            for (int i = 0; i < projectors.Length; i++)
            {
                var entry = projectors[i];
                if (entry.Projector == null
                    || !TryGetMaterial(entry.MaterialKey, out var mat)
                    || !mat.IsUrpDecalProjector)
                {
                    continue;
                }

                var proj = entry.Projector;
                if (!AabbIntersectsFrustum(proj.WorldBoundsMinLH, proj.WorldBoundsMaxLH, frustumPlanes))
                {
                    continue;
                }

                float matBlend = mat.Scene.Values.TryGetValue("_DecalBlend", out var dbv) ? dbv.X : 1f;
                if (!UrpRenderPipelineProvider.ComputeDecalProjectorDrawParams(
                    in proj, frame.Eye, globalDrawDist, matBlend, out var uniforms))
                {
                    continue;
                }

                float drawOrder = mat.Scene.Values.TryGetValue("_DrawOrder", out var ov) ? ov.X : 0f;
                bool isDBuffer = mat.IsUrpDBufferDecalProjector;
                bool isScreenSpace = mat.IsUrpScreenSpaceDecalProjector;
                bool isEmissiveOnly = mat.IsUrpEmissiveOnlyDecalProjector;
                bool hasEmissive = isEmissiveOnly || mat.UrpDecalEmissivePass != null;

                _anyVisibleUrpDBufferProjector |= isDBuffer;
                _anyVisibleUrpScreenSpaceProjector |= isScreenSpace;
                _anyVisibleUrpEmissiveProjector |= hasEmissive;

                _visibleUrpProjectorsScratch.Add(new VisibleUrpProjector(
                    i, entry.MaterialKey, proj, uniforms, drawOrder, isDBuffer, isScreenSpace, hasEmissive, isEmissiveOnly));
            }

            if (_visibleUrpProjectorsScratch.Count > 1)
            {
                _visibleUrpProjectorsScratch.Sort(VisibleUrpProjectorComparison);
            }
        }

        private void RenderUrpPrepass(
            List<Scene3DShaderDraw> opaqueLinear,
            List<Scene3DShaderDraw> opaqueDeferred,
            SceneFrameContext frameCtx,
            bool anyUrpDepthNormalsMaterial,
            bool anyUrpSamplesCameraNormals,
            CancellationToken token)
        {
            frameCtx.UrpDepthNormalsReady = false;
            frameCtx.UrpRenderingLayersReady = false;
            frameCtx.UrpSsaoReady = false;
            frameCtx.UrpSsaoDirectLightingStrength = 0f;

            if (frameCtx.IsHdrpScene)
            {
                _visibleUrpProjectorsScratch.Clear();
                _anyVisibleUrpDBufferProjector = false;
                _anyVisibleUrpScreenSpaceProjector = false;
                _anyVisibleUrpEmissiveProjector = false;
                return;
            }

            var urpSettings = frameCtx.SceneLighting?.Environment?.UrpSettings;
            CollectVisibleUrpDecalProjectors(frameCtx, urpSettings);

            int requiredDBufferCount = 0;
            if (urpSettings is { UsesDBufferDecals: true })
            {
                requiredDBufferCount = urpSettings.Value.DBufferSurfaceData switch
                {
                    1 => 2,
                    2 => 3,
                    _ => 1
                };
            }
            if (_decalInputs.Contains(DynamicTextureKind.UrpDBuffer2)) requiredDBufferCount = Math.Max(requiredDBufferCount, 3);
            else if (_decalInputs.Contains(DynamicTextureKind.UrpDBuffer1)) requiredDBufferCount = Math.Max(requiredDBufferCount, 2);
            else if (_decalInputs.Contains(DynamicTextureKind.UrpDBuffer0)) requiredDBufferCount = Math.Max(requiredDBufferCount, 1);

            if (_anyVisibleUrpDBufferProjector)
            {
                requiredDBufferCount = Math.Max(requiredDBufferCount, 1);
                for (int i = 0; i < _visibleUrpProjectorsScratch.Count; i++)
                {
                    var vis = _visibleUrpProjectorsScratch[i];
                    if (!vis.IsDBuffer) continue;
                    var kw = GetMaterialByKey(vis.MaterialKey).Passes[0].Operation.Pass.Keywords;
                    for (int ki = 0; ki < kw.Count; ki++)
                    {
                        if (string.Equals(kw[ki], "_DBUFFER_MRT3", StringComparison.Ordinal)) { requiredDBufferCount = Math.Max(requiredDBufferCount, 3); break; }
                        if (string.Equals(kw[ki], "_DBUFFER_MRT2", StringComparison.Ordinal)) requiredDBufferCount = Math.Max(requiredDBufferCount, 2);
                    }
                }
            }

            if (requiredDBufferCount > 0)
            {
                EnsureUrpDBuffer(frameCtx.Width, frameCtx.Height, requiredDBufferCount);
                if (_urpDBufferDirty)
                {
                    _device.ClearBindings();
                    for (int i = 0; i < _urpDBufferCount; i++)
                    {
                        _device.ClearColor(_urpDBuffer[i], UrpDBufferClear[i]);
                    }
                    _urpDBufferDirty = false;
                }
            }

            bool ssaoEnabled = urpSettings is { SsaoEnabled: true, SsaoIntensity: > 0.001f };
            bool needsDepthNormals = anyUrpDepthNormalsMaterial
                && (ssaoEnabled
                    || _visibleUrpProjectorsScratch.Count > 0
                    || anyUrpSamplesCameraNormals
                    || urpSettings is { RequiresDepthNormalsPrepass: true });

            if (needsDepthNormals)
            {
                bool writeRenderingLayers = urpSettings is { DecalLayers: true };
                EnsureUrpDepthNormalsTargets(frameCtx.Width, frameCtx.Height, writeRenderingLayers);
                _device.ClearBindings();
                _device.ClearColor(_urpCameraNormalsTexture, Vec4.Zero);
                if (writeRenderingLayers)
                {
                    _device.ClearColor(_urpRenderingLayersTexture, Vec4.Zero);
                }

                Span<Vec4> frustumPlanes = stackalloc Vec4[6];
                ExtractFrustumPlanes6(in frameCtx.ViewProj, IsReversedZProjection(in frameCtx.RenderProjection), frustumPlanes);
                DrawUrpDepthNormalsPrepass(opaqueLinear, frameCtx, token, writeRenderingLayers, frustumPlanes);
                DrawUrpDepthNormalsPrepass(opaqueDeferred, frameCtx, token, writeRenderingLayers, frustumPlanes);
                _device.ClearBindings();

                frameCtx.UrpDepthNormalsReady = true;
                frameCtx.UrpRenderingLayersReady = writeRenderingLayers;
            }

            if (ssaoEnabled || _anyVisibleUrpDBufferProjector)
            {
                // Populate depth for opaque URP materials that do not have a DepthNormals pass so
                // both SSAO and DBuffer decals reconstruct depth accurately on every real opaque mesh.
                DrawDepthPrePassForBuiltIn(opaqueLinear, frameCtx, token, skipUrpDepthNormals: needsDepthNormals);
                DrawDepthPrePassForBuiltIn(opaqueDeferred, frameCtx, token, skipUrpDepthNormals: needsDepthNormals);
                _device.ClearBindings();
            }

            if (ssaoEnabled && urpSettings.HasValue)
            {
                RenderUrpSsao(frameCtx, urpSettings.Value);
            }

            if (_anyVisibleUrpDBufferProjector)
            {
                _device.ClearBindings();
                CopyCameraDepth(CameraDepthViews.Texture2D);
                _device.ClearBindings();

                _urpDBufferDirty = true;
                DrawVisibleUrpDBufferDecalProjectors(frameCtx, token, requiredDBufferCount);
                _device.ClearBindings();
            }
        }

        private void DrawUrpDepthNormalsPrepass(
            List<Scene3DShaderDraw> items,
            SceneFrameContext frameCtx,
            CancellationToken token,
            bool writeRenderingLayers,
            ReadOnlySpan<Vec4> frustumPlanes)
        {
            if (items.Count == 0)
            {
                return;
            }

            var span = CollectionsMarshal.AsSpan(items);
            _urpDepthNormalsIndicesScratch.Clear();
            for (int i = 0; i < span.Length; i++)
            {
                ref readonly var item = ref span[i];
                if (item.IsFallbackPbr) continue;
                var material = GetMaterialByKey(item.MaterialKey);
                if (material.UrpDepthNormalsPass == null) continue;

                ComputeDrawWorldAabb(in item, out var low, out var high);
                if (!AabbIntersectsFrustum(low, high, frustumPlanes))
                {
                    continue;
                }
                _urpDepthNormalsIndicesScratch.Add(i);
            }

            if (_urpDepthNormalsIndicesScratch.Count == 0)
            {
                return;
            }

            var idxSpan = CollectionsMarshal.AsSpan(_urpDepthNormalsIndicesScratch);
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;

            for (int ci = 0; ci < idxSpan.Length; ci++)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref span[idxSpan[ci]];
                var material = GetMaterialByKey(item.MaterialKey);
                var compiledPass = material.UrpDepthNormalsPass!;
                GpuTextureHandle secondaryTarget = writeRenderingLayers && material.UrpDepthNormalsWritesRenderingLayers
                    ? _urpRenderingLayersTexture
                    : default;
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                bool isMirrored = IsMirroredTransform(item.WorldUnity);
                var drawCtx = default(DrawContext);
                ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                long drawSeq = ++_drawSeq;

                if (allowInstancing && compiledPass.InstancedPass is { MaxBatchInstances: >= 2 } instPass)
                {
                    int batchCount = 1;
                    while (ci + batchCount < idxSpan.Length
                        && batchCount < instPass.MaxBatchInstances
                        && CanBatchRealDepthItems(in item, in span[idxSpan[ci + batchCount]], isMirrored, instPass))
                    {
                        batchCount++;
                    }
                    if (batchCount >= 2)
                    {
                        try
                        {
                            int unusedSlice = 0;
                            DrawInstancedRealBatchCore(
                                colorTarget: _urpCameraNormalsTexture,
                                material,
                                instPass,
                                in mesh,
                                span,
                                ci,
                                batchCount,
                                isMirrored,
                                ref bindState,
                                frameCtx,
                                ref drawCtx,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: secondaryTarget,
                                additionalColorTargets: null,
                                drawSeq: drawSeq,
                                depthOnly: false,
                                useRingSlices: false,
                                ref unusedSlice,
                                indexMap: idxSpan);
                            ci += batchCount - 1;
                            continue;
                        }
                        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, "UrpDepthNormals")))
                            {
                                Logger.Warning($"URP DepthNormals pass skipped: {ex.Message}");
                            }
                        }
                    }
                }

                var matrixCache = new DrawMatrixCache
                {
                    World = item.WorldUnity,
                    IsMirrored = isMirrored
                };

                try
                {
                    DrawRealObject(
                        colorTarget: _urpCameraNormalsTexture,
                        material,
                        compiledPass,
                        in mesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        secondaryColorTarget: secondaryTarget,
                        additionalColorTargets: null,
                        drawSeq: drawSeq,
                        depthOnly: false);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((item.MaterialKey, "UrpDepthNormals")))
                    {
                        Logger.Warning($"URP DepthNormals pass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void DrawVisibleUrpDBufferDecalProjectors(SceneFrameContext frameCtx, CancellationToken token, int mrtCount)
        {
            int count = _visibleUrpProjectorsScratch.Count;
            if (count == 0)
            {
                return;
            }

            EnsureHdrpDecalCubeMesh();
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            GpuTextureHandle secondary = mrtCount >= 2 ? _urpDBuffer[1] : default;
            IReadOnlyList<GpuTextureHandle>? additional = mrtCount >= 3 ? _urpDBufferExtra : null;

            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var vis = _visibleUrpProjectorsScratch[i];
                if (!vis.IsDBuffer) continue;

                var material = GetMaterialByKey(vis.MaterialKey);
                var compiledPass = material.Passes[0];

                var drawCtx = default(DrawContext);
                drawCtx.HdrpDecalNormalToWorld = vis.Uniforms.NormalToWorld;
                drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                drawCtx.HasUrpLightIndices = true;
                drawCtx.UrpLightData = vis.Uniforms.UnityLightData;

                var matrixCache = new DrawMatrixCache
                {
                    World = vis.Projector.DecalToWorldLH,
                    IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                };
                long drawSeq = ++_drawSeq;

                try
                {
                    DrawRealObject(
                        colorTarget: _urpDBuffer[0],
                        material,
                        compiledPass,
                        in _hdrpDecalCubeMesh,
                        ref matrixCache,
                        ref bindState,
                        frameCtx,
                        ref drawCtx,
                        useOverlayTransparentBlend: false,
                        rebindPerDrawCbSlot,
                        secondaryColorTarget: secondary,
                        additionalColorTargets: additional,
                        drawSeq: drawSeq,
                        depthOnly: false);
                }
                catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                {
                    bindState = default;
                    bindState.LastLightmapIndex = int.MinValue;
                    bindState.LastFallbackMaterialKey = int.MinValue;
                    if (_warnedPassErrors.Add((vis.MaterialKey, "UrpDBufferProjector")))
                    {
                        Logger.Warning($"URP DBuffer DecalProjector pass skipped: {ex.Message}");
                    }
                }
            }
        }

        private void RenderUrpPostOpaqueDecals(SceneFrameContext frameCtx, CancellationToken token)
        {
            if (frameCtx.IsHdrpScene
                || _visibleUrpProjectorsScratch.Count == 0
                || (!_anyVisibleUrpScreenSpaceProjector && !_anyVisibleUrpEmissiveProjector))
            {
                return;
            }

            EnsureHdrpDecalCubeMesh();
            _device.ClearBindings();
            CopyCameraDepth(CameraDepthViews.Texture2D);
            _device.ClearBindings();

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            if (_anyVisibleUrpScreenSpaceProjector)
            {
                for (int i = 0; i < _visibleUrpProjectorsScratch.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var vis = _visibleUrpProjectorsScratch[i];
                    if (!vis.IsScreenSpace) continue;

                    var material = GetMaterialByKey(vis.MaterialKey);
                    var compiledPass = material.Passes[0];

                    var drawCtx = default(DrawContext);
                    drawCtx.HdrpDecalNormalToWorld = vis.Uniforms.NormalToWorld;
                    drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                    drawCtx.HasUrpLightIndices = true;
                    drawCtx.UrpLightData = vis.Uniforms.UnityLightData;

                    var matrixCache = new DrawMatrixCache
                    {
                        World = vis.Projector.DecalToWorldLH,
                        IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                    };
                    long drawSeq = ++_drawSeq;

                    try
                    {
                        DrawRealObject(
                            colorTarget: _target,
                            material,
                            compiledPass,
                            in _hdrpDecalCubeMesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            drawSeq: drawSeq,
                            depthOnly: false);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((vis.MaterialKey, "UrpDecalScreenSpaceProjector")))
                        {
                            Logger.Warning($"URP Screen-Space DecalProjector pass skipped: {ex.Message}");
                        }
                    }
                }
            }

            if (_anyVisibleUrpEmissiveProjector)
            {
                for (int i = 0; i < _visibleUrpProjectorsScratch.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var vis = _visibleUrpProjectorsScratch[i];
                    if (!vis.HasEmissive) continue;

                    var material = GetMaterialByKey(vis.MaterialKey);
                    var emissivePass = vis.IsEmissiveOnly ? material.Passes[0] : material.UrpDecalEmissivePass;
                    if (emissivePass == null) continue;

                    var drawCtx = default(DrawContext);
                    drawCtx.HdrpDecalNormalToWorld = vis.Uniforms.NormalToWorld;
                    drawCtx.HdrpDecalLayerMask = vis.Projector.DecalLayerMask;
                    drawCtx.HasUrpLightIndices = true;
                    drawCtx.UrpLightData = vis.Uniforms.UnityLightData;

                    var matrixCache = new DrawMatrixCache
                    {
                        World = vis.Projector.DecalToWorldLH,
                        IsMirrored = IsMirroredTransform(vis.Projector.DecalToWorldLH)
                    };
                    long drawSeq = ++_drawSeq;

                    try
                    {
                        DrawRealObject(
                            colorTarget: _target,
                            material,
                            emissivePass,
                            in _hdrpDecalCubeMesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            drawSeq: drawSeq,
                            depthOnly: false);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((vis.MaterialKey, "UrpDecalProjectorForwardEmissive")))
                        {
                            Logger.Warning($"URP DecalProjectorForwardEmissive pass skipped: {ex.Message}");
                        }
                    }
                }
            }

            _device.ClearBindings();
        }

        private void ResetHdrpSceneState()
        {
            ClearHdrpPrefilteredProbes();
            _hdrpSkyCubemaps.Clear();
            ReleaseHdrpDirectionalLights();
            ReleaseBuffer(_hdrpLightBuffer);
            ReleaseBuffer(_hdrpTileBuffer);
            _hdrpLightBuffer = default;
            _hdrpLightBufferBytes = 0;
            _hdrpTileBuffer = default;
            _hdrpTileBufferBytes = 0;
            _hdrpTileLights = null;
            _hdrpTileCamera = default;

            ReleaseTexture(_hdrpActiveProbeCubeArray);
            ReleaseBuffer(_hdrpActiveProbesBuffer);
            _hdrpActiveProbeCubeArray = default;
            _hdrpActiveProbesBuffer = default;
            _hdrpActiveProbesBufferBytes = 0;
            _hdrpProbeCandidatesScratch.Clear();

            _hdrpBlackCube = default;
            _hdrpBlackCubeArray = default;
            _hdrpSkyBaked = false;
            _hdrpSkyCacheKey = default;
            _hdrpDpCachedSource = null;
            _hdrpDpInitialized = false;

            _hdrpDirShadowCached = false;
            Array.Clear(_hdrpCascadeCache);
            Array.Clear(_hdrpPunctualTileSlots);
            _hdrpShadowCastersScratch.Clear();
            _hdrpShadowLbvhCount = 0;
            _hdrpShadowLbvhHash = 0;
            for (int i = 0; i < _hdrpCascadeCulledIndices.Length; i++)
            {
                _hdrpCascadeCulledIndices[i].Clear();
            }
            for (int i = 0; i < _hdrpPunctualSphereIndices.Length; i++)
            {
                _hdrpPunctualSphereIndices[i].Clear();
            }
            _hdrpPunctualFaceIndices.Clear();
            _hdrpShadowCasterPipelines.Clear();
            _hdrpDepthPipelines.Clear();
            _sharedHdrpShadowCasterFrameValues.Clear();
            _hdrpPunctualCandidatesScratch.Clear();
            _hdrpAllocatedPunctualScratch.Clear();

            _hdrpDecalProjectors = [];
            _visibleHdrpProjectorsScratch.Clear();
            _anyVisibleHdrpEmissiveProjector = false;

            _urpDecalProjectors = [];
            _visibleUrpProjectorsScratch.Clear();
            _urpDepthNormalsIndicesScratch.Clear();
            _anyVisibleUrpDBufferProjector = false;
            _anyVisibleUrpScreenSpaceProjector = false;
            _anyVisibleUrpEmissiveProjector = false;
            _urpDBufferDirty = false;
        }

        private void DisposeHdrpShadowAndDecalProjectorResources()
        {
            ReleaseSampler(_hdrpShadowComparisonSampler);
            ReleaseTexture(_hdrpShadowDummyDepth);
            ReleaseTexture(_hdrpCascadeShadowAtlas);
            ReleaseTexture(_hdrpPunctualShadowAtlas);
            ReleaseBuffer(_hdrpDirectionalShadowDataBuffer);
            ReleaseBuffer(_hdrpDirectionalShadowDataBuffer104);
            ReleaseBuffer(_hdrpShadowDatasBuffer);
            ReleaseBuffer(_hdrpShadowDatasBuffer240);
            ReleaseTexture(_hdrpDecalPrepassTexture);
            for (int i = 0; i < _urpDBuffer.Length; i++)
            {
                ReleaseTexture(_urpDBuffer[i]);
                _urpDBuffer[i] = default;
            }
            _urpDBufferExtra = [];
            _urpDBufferWidth = 0;
            _urpDBufferHeight = 0;
            _urpDBufferCount = 0;
            _urpDBufferDirty = false;
            ReleaseTexture(_urpCameraNormalsTexture);
            ReleaseTexture(_urpRenderingLayersTexture);
            _urpCameraNormalsTexture = default;
            _urpCameraNormalsWidth = 0;
            _urpCameraNormalsHeight = 0;
            _urpRenderingLayersTexture = default;
            _urpRenderingLayersWidth = 0;
            _urpRenderingLayersHeight = 0;
            _urpDecalProjectors = [];
            _visibleUrpProjectorsScratch.Clear();
            _urpDepthNormalsIndicesScratch.Clear();
            _anyVisibleUrpDBufferProjector = false;
            _anyVisibleUrpScreenSpaceProjector = false;
            _anyVisibleUrpEmissiveProjector = false;
            if (_hdrpDecalCubeInitialized)
            {
                ReleaseSceneMesh(in _hdrpDecalCubeMesh);
                _hdrpDecalCubeMesh = default;
                _hdrpDecalCubeInitialized = false;
            }

            _hdrpShadowComparisonSampler = default;
            _hdrpShadowDummyDepth = default;
            _hdrpShadowTileClearPipeline = default;
            _hdrpCascadeShadowAtlas = default;
            _hdrpCascadeAtlasWidth = 0;
            _hdrpCascadeAtlasHeight = 0;
            _hdrpPunctualShadowAtlas = default;
            _hdrpDirectionalShadowDataBuffer = default;
            _hdrpDirectionalShadowDataBufferBytes = 0;
            _hdrpDirectionalShadowDataBuffer104 = default;
            _hdrpDirectionalShadowDataBuffer104Bytes = 0;
            _hdrpDirShadowData104Version = -1;
            _hdrpShadowDatasBuffer = default;
            _hdrpShadowDatasBufferBytes = 0;
            _hdrpShadowDatasBuffer240 = default;
            _hdrpShadowDatasBuffer240Bytes = 0;
            _hdrpShadowDatasSlotCount = 0;
            _hdrpShadowDatas240Version = -1;
            _hdrpShadowBaseInitialized = false;
            _hdrpDirShadowCached = false;
            Array.Clear(_hdrpCascadeCache);
            Array.Clear(_hdrpPunctualTileSlots);
            _hdrpShadowCastersScratch.Clear();
            _hdrpShadowLbvhCount = 0;
            _hdrpShadowLbvhHash = 0;
            for (int i = 0; i < _hdrpCascadeCulledIndices.Length; i++)
            {
                _hdrpCascadeCulledIndices[i].Clear();
            }
            for (int i = 0; i < _hdrpPunctualSphereIndices.Length; i++)
            {
                _hdrpPunctualSphereIndices[i].Clear();
            }
            _hdrpPunctualFaceIndices.Clear();
            _hdrpShadowCasterPipelines.Clear();
            _hdrpDepthPipelines.Clear();
            _sharedHdrpShadowCasterFrameValues.Clear();
            _hdrpPunctualCandidatesScratch.Clear();
            _hdrpAllocatedPunctualScratch.Clear();
            _hdrpDecalPrepassTexture = default;
            _hdrpDecalPrepassWidth = 0;
            _hdrpDecalPrepassHeight = 0;
            _hdrpDecalProjectors = [];
            _visibleHdrpProjectorsScratch.Clear();
            _anyVisibleHdrpEmissiveProjector = false;
        }
    }
}
