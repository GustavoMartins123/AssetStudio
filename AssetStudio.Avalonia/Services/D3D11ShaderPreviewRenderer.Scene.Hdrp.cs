using System;
using System.Collections.Generic;
using BitOperations = System.Numerics.BitOperations;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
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
        private bool _hasHdrpDepthEqual;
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

        private void RenderHdrpPrepass(List<Scene3DShaderDraw> forward, SceneFrameContext frame, HashSet<int> rendered, CancellationToken token)
        {
            if (_hdrpDecalSettings is { } hdrp)
            {
                EnsureHdrpDBuffer(frame.Width, frame.Height, DecalFormats(hdrp));
                if (_decalBufferDirty)
                {
                    _device.ClearBindings();
                    for (int i = 0; i < _decalFormats.Length; i++) _device.ClearColor(_hdrpDBuffer[i], HdrpDecalClear[i]);
                    _decalBufferDirty = false;
                }
            }
            if (_hdrpDecals.Count == 0 && !_hasHdrpDepthEqual) return;
            PrepareHdrpDecalCuller(frame);
            if (_hasHdrpDepthEqual || _hdrpDecalFullPrepass || _hdrpDecalBounds.Count > 0)
            {
                if (_hdrpDeferredScratch.Count > 1) _hdrpDeferredScratch.Sort(_opaqueSortComparison);
                DrawGeometryList(forward, frame, rendered, token, default, depthOnly: true);
                DrawGeometryList(_hdrpDeferredScratch, frame, rendered, token, default, depthOnly: true);
            }
            if (_hdrpDecals.Count == 0) return;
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
                var mat = _materials[draw.MaterialKey];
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

                var mesh = _meshes[draw.MeshKey];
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
            float orderA = _materials[a.MaterialKey].Scene.Values.GetValueOrDefault("_DrawOrder").X;
            float orderB = _materials[b.MaterialKey].Scene.Values.GetValueOrDefault("_DrawOrder").X;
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

        private readonly record struct HdrpGpuLight(Vec4 PositionRange, Vec4 ColorLayers, Vec4 ForwardAngle, Vec4 Attenuation);
        private readonly record struct PreparedHdrpLight(
            int SourceIndex,
            Vec3 PositionOrNegForward,
            Vec3 LinearColorIntensity,
            Vec4 ForwardAngleScale,
            Vec4 Attenuation,
            float Range,
            float Scale,
            float FadeDistance,
            float FadeDistanceSq,
            float InnerFadeSq,
            float InvFadeBand,
            float LayersBits,
            bool IsDirectional,
            bool HasFade,
            bool UnsupportedSpotShape);
        private HdrpGpuLight[] _hdrpLights = [];
        private PreparedHdrpLight[] _hdrpPreparedLights = [];
        private int _hdrpPreparedLightCount;
        private uint[] _hdrpTileMasks = [];
        private GpuBufferHandle _hdrpLightBuffer, _hdrpTileBuffer;
        private int _hdrpLightBufferBytes, _hdrpTileBufferBytes;
        private (System.Numerics.Matrix4x4 ViewProjection, Vec3 Eye, int Width, int Height) _hdrpTileCamera;
        private Scene3DLightInfo[]? _hdrpTileLights;
        private uint _hdrpTileWords;
        private GpuBufferHandle _hdrpDirectionalLightsBuffer;
        private int _hdrpDirectionalLightsBufferBytes;
        private byte[] _hdrpDirectionalLightsScratch = [];
        private uint _hdrpDirectionalLightCount;
        private bool _hdrpDirectionalLightsInitialized;
        private bool _hdrpDirectionalCachedUseSceneLights;
        private Scene3DLightInfo? _hdrpDirectionalCachedMainLight;
        private Scene3DLightInfo[]? _hdrpDirectionalCachedAdditionalLights;
        private Vec3 _hdrpDirectionalCachedFallbackDirLH;
        private Vec3 _hdrpDirectionalCachedFallbackColorLinear;

        private void PrepareHdrpDirectionalLights(SceneFrameContext frame)
        {
            var lighting = frame.SceneLighting;
            bool useSceneLights = lighting is { UseSceneLights: true };
            var mainLight = useSceneLights ? lighting!.MainLightInfo : null;
            var additionalLights = useSceneLights ? lighting!.AdditionalLights : null;
            int additionalCount = additionalLights?.Count ?? 0;
            var fallbackDirLH = useSceneLights ? default : frame.MainLightDirLH;
            var fallbackColor = useSceneLights ? default : frame.MainLightColorLinear;

            if (_hdrpDirectionalLightsInitialized
                && _hdrpDirectionalLightsBuffer.IsValid
                && _hdrpDirectionalCachedUseSceneLights == useSceneLights
                && Equals(_hdrpDirectionalCachedMainLight, mainLight)
                && AdditionalLightsEqual(_hdrpDirectionalCachedAdditionalLights, additionalLights, additionalCount)
                && _hdrpDirectionalCachedFallbackDirLH == fallbackDirLH
                && _hdrpDirectionalCachedFallbackColorLinear == fallbackColor)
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
                    WriteSceneDirectionalLight(_hdrpDirectionalLightsScratch.AsSpan(slot++ * stride, stride), mainLight);
                }
                for (int i = 0; i < additionalCount; i++)
                {
                    var l = additionalLights![i];
                    if (l.Kind == LightType.Directional && l.IsRealtimeContributor)
                    {
                        WriteSceneDirectionalLight(_hdrpDirectionalLightsScratch.AsSpan(slot++ * stride, stride), l);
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
                    affectSpecular: true);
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
            _hdrpDirectionalLightCount = (uint)count;
            _hdrpDirectionalLightsInitialized = true;
            frame.HdrpDirectionalLightCount = _hdrpDirectionalLightCount;

            static void WriteSceneDirectionalLight(Span<byte> dest, Scene3DLightInfo light)
            {
                var forward = light.EffectiveDirectionRH;
                forward.X = -forward.X;
                var linearColor = SrgbVectorToLinear(light.EffectiveColorRgb) * light.Intensity;
                HdrpRenderPipelineProvider.WriteDirectionalLightData(
                    dest,
                    forwardLH: forward,
                    linearColorIntensity: linearColor,
                    lightLayers: light.RenderingLayerMask,
                    affectDiffuse: light.Hdrp?.AffectDiffuse ?? true,
                    affectSpecular: light.Hdrp?.AffectSpecular ?? true);
            }
        }

        private void ReleaseHdrpDirectionalLights()
        {
            ReleaseBuffer(_hdrpDirectionalLightsBuffer);
            _hdrpDirectionalLightsBuffer = default;
            _hdrpDirectionalLightsBufferBytes = 0;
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
                var linearColorIntensity = SrgbVectorToLinear(light.EffectiveColorRgb) * light.Intensity;
                float layersBits = Bits(light.RenderingLayerMask & 255u);
                float lobesBits = Bits(HdrpLobes(light.Hdrp));
                float radius = light.Hdrp?.Radius ?? 0f;
                float radiusSq = radius * radius;

                if (light.Kind == LightType.Directional)
                {
                    _hdrpPreparedLights[preparedCount++] = new(
                        SourceIndex: i,
                        PositionOrNegForward: -forward,
                        LinearColorIntensity: linearColorIntensity,
                        ForwardAngleScale: new(forward, 0f),
                        Attenuation: new(1f, 1f, radiusSq, lobesBits),
                        Range: 0f,
                        Scale: -1f,
                        FadeDistance: 0f,
                        FadeDistanceSq: 0f,
                        InnerFadeSq: 0f,
                        InvFadeBand: 0f,
                        LayersBits: layersBits,
                        IsDirectional: true,
                        HasFade: false,
                        UnsupportedSpotShape: false);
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
                    if (!(fadeDist > 0f)) continue;
                    if (float.IsFinite(fadeDist))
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

                float scale = MathF.Sqrt(bias) / (light.Range * light.Range);
                float angleScale = 0f, angleOffset = 1f;
                bool unsupportedSpotShape = false;
                if (light.Kind == LightType.Spot)
                {
                    if (light.Hdrp is { SpotShape: not 0 })
                    {
                        unsupportedSpotShape = true;
                    }
                    else
                    {
                        float outer = MathF.Cos(light.SpotAngle * (MathF.PI / 360f));
                        float inner = MathF.Cos(light.InnerSpotAngle * (MathF.PI / 360f));
                        angleScale = 1f / MathF.Max(0.0001f, inner - outer);
                        angleOffset = -outer * angleScale;
                    }
                }

                _hdrpPreparedLights[preparedCount++] = new(
                    SourceIndex: i,
                    PositionOrNegForward: position,
                    LinearColorIntensity: linearColorIntensity,
                    ForwardAngleScale: new(forward, angleScale),
                    Attenuation: new(angleOffset, bias, radiusSq, lobesBits),
                    Range: light.Range,
                    Scale: scale,
                    FadeDistance: fadeDist,
                    FadeDistanceSq: fadeDistSq,
                    InnerFadeSq: innerFadeSq,
                    InvFadeBand: invFadeBand,
                    LayersBits: layersBits,
                    IsDirectional: false,
                    HasFade: hasFade,
                    UnsupportedSpotShape: unsupportedSpotShape);
            }
            _hdrpPreparedLightCount = preparedCount;
        }

        private uint PrepareHdrpLightTiles(SceneFrameContext frame)
        {
            if (frame.SceneLighting is not { UseSceneLights: true, AdditionalLights.Count: > 0 } lighting) return 0;
            var source = lighting.AdditionalLights;
            var camera = (frame.ViewProj, frame.Eye, frame.Width, frame.Height);
            bool lightsSame = AdditionalLightsEqual(_hdrpTileLights, source, source.Count);
            if (_hdrpTileCamera == camera && lightsSame)
                return _hdrpTileWords;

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
                    if (!grid.TryProject(position, light.Range, out bounds)) continue;
                    if (light.UnsupportedSpotShape)
                        throw new NotSupportedException($"HDRP spot projector '{source[light.SourceIndex].Name}' requires a projector light volume.");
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
                _hdrpLights[count++] = new(
                    new(position, light.Scale),
                    new(fade == 1f ? light.LinearColorIntensity : light.LinearColorIntensity * fade, light.LayersBits),
                    light.ForwardAngleScale,
                    light.Attenuation);
            }

            int wordCount = (count + 31) / 32;
            if (count != 0)
            {
                UploadOrResizeMutableStructuredBuffer(ref _hdrpLightBuffer, ref _hdrpLightBufferBytes,
                    MemoryMarshal.AsBytes(_hdrpLights.AsSpan(0, count)), Marshal.SizeOf<HdrpGpuLight>());
                UploadOrResizeMutableStructuredBuffer(ref _hdrpTileBuffer, ref _hdrpTileBufferBytes,
                    MemoryMarshal.AsBytes(_hdrpTileMasks.AsSpan(0, checked(wordCount * tileCount))), sizeof(uint));
            }
            _hdrpTileCamera = camera;
            return _hdrpTileWords = (uint)wordCount;

            static void EnsureCapacity<T>(ref T[] storage, int length)
            {
                if (length > storage.Length)
                    Array.Resize(ref storage, checked((int)BitOperations.RoundUpToPowerOf2((uint)length)));
            }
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

        private GpuGraphicsPipelineHandle GetHdrpDepthPipeline(CompiledPass compiled, bool frontCounterClockwise)
        {
            ref var cached = ref (frontCounterClockwise ? ref compiled.DepthPipeline : ref compiled.MirroredDepthPipeline);
            if (cached.IsValid) return cached;
            var pass = compiled.Operation.Pass;
            compiled.DepthNeedsFragment = pass.State.AlphaToMask || ShaderPreviewRenderer.NeedsFragmentInDepthPass(pass.Fragment.Bytecode);
            cached = GetOrCreateGraphicsPipeline(pass.Vertex, pass.Fragment, pass.State,
                compiled.Gpu.VertexAttributes, depthOnly: true, frontCounterClockwise: frontCounterClockwise,
                keepFragmentForDepthOnly: compiled.DepthNeedsFragment, geometry: pass.Geometry, hull: pass.Hull, domain: pass.Domain);
            return cached;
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
        private Half[]? _hdrpSkyCpuFaceScratch;
        private readonly Dictionary<GpuTextureHandle, GpuTextureHandle> _hdrpPrefilteredProbes = new();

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
                    Usage: PreviewTextureUsage.ShaderResource,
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

            UpdateHdrpExposureTexture(frameCtx.HdrpExposureMultiplier, frameCtx.HdrpInverseExposureMultiplier);

            frameCtx.HasHdrpSky = false;
            frameCtx.HdrpSkyCube = default;
            frameCtx.HdrpSkyCubeArray = default;
            frameCtx.HdrpDeferredIblCube = default;
            frameCtx.HdrpDeferredIblMaxMip = 0f;
            frameCtx.HdrpDeferredIblIntensity = 0f;
            frameCtx.HdrpDeferredIblLayers = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLayers
                : 255u;

            if (frameCtx.HasHdrpVolumeState && frameCtx.HdrpVolumeState.SkyType != Scene3DHdrpSkyType.None)
            {
                EnsureHdrpSkyBaked(frameCtx, token);
                if (_hdrpSkyBaked)
                {
                    frameCtx.HasHdrpSky = true;
                    frameCtx.HdrpSkyCube = _hdrpSkyCube;
                    frameCtx.HdrpSkyCubeArray = _hdrpSkyCubeArray;
                    frameCtx.AmbientSh = _hdrpSkySh;
                }
                else
                {
                    frameCtx.AmbientSh = default;
                }
            }
            else if (frameCtx.HasHdrpVolumeState)
            {
                frameCtx.AmbientSh = default;
            }

            // Select best active HDRP Reflection Probe at camera position, falling back smoothly to the active HDRP Sky cubemap.
            float reflectionMult = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLightingMultiplier
                : 1f;
            float probeMult = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionProbeIntensityMultiplier
                : 1f;
            uint probeLayerMask = frameCtx.SceneLighting?.Camera?.Hdrp?.ProbeLayerMask ?? uint.MaxValue;

            if (_hdrpProbeInfos.Length > 0
                && HdrpVolumeSettings.TrySelectBestReflectionProbe(_hdrpProbeInfos, frameCtx.Eye, out var bestProbe, probeLayerMask)
                && (uint)bestProbe.ProbeIndex < (uint)_reflectionProbes.Count)
            {
                var compiled = _reflectionProbes[bestProbe.ProbeIndex];
                var (probeCube, maxMip) = GetOrPrefilterHdrpReflectionProbe(compiled, token);
                float probeIntensity = float.IsFinite(bestProbe.Probe.Intensity) ? MathF.Max(0f, bestProbe.Probe.Intensity) : 1f;
                frameCtx.HdrpDeferredIblCube = probeCube;
                frameCtx.HdrpDeferredIblMaxMip = maxMip;
                frameCtx.HdrpDeferredIblIntensity = reflectionMult * probeIntensity * probeMult;
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(probeCube, _cubemapLinearClampSampler);
                frameCtx.DefaultSpecCubeHdrLinear = new Vec4(frameCtx.HdrpDeferredIblIntensity, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                frameCtx.DefaultSpecCubeHdrFallback = new Vec4(frameCtx.HdrpDeferredIblIntensity, 0f, 0f, 0f);
            }
            else if (frameCtx.HasHdrpSky)
            {
                frameCtx.HdrpDeferredIblCube = frameCtx.HdrpSkyCube;
                frameCtx.HdrpDeferredIblMaxMip = SkyboxCubemapMips - 1;
                frameCtx.HdrpDeferredIblIntensity = reflectionMult;
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(frameCtx.HdrpSkyCube, _cubemapLinearClampSampler);
                frameCtx.DefaultSpecCubeHdrLinear = new Vec4(reflectionMult, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                frameCtx.DefaultSpecCubeHdrFallback = new Vec4(reflectionMult, 0f, 0f, 0f);
            }
        }

        private (GpuTextureHandle Cube, float MaxMip) GetOrPrefilterHdrpReflectionProbe(
            CompiledReflectionProbe probe,
            CancellationToken token)
        {
            if (probe.MipCount > 1)
            {
                EnsureCubemapBakeResources();
                return (probe.Cubemap.Image, MathF.Max(0f, probe.MipCount - 1));
            }

            if (_hdrpPrefilteredProbes.TryGetValue(probe.Cubemap.Image, out var cached))
            {
                return (cached, SkyboxCubemapMips - 1);
            }

            EnsureCubemapBakeResources();
            int targetSize = Math.Clamp(probe.FaceSize > 0 ? probe.FaceSize : SkyboxCubemapSize, 32, SkyboxCubemapSize);
            var prefiltered = _device.CreateTexture(new PreviewTextureDesc(
                Width: targetSize,
                Height: targetSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: SkyboxCubemapMips,
                ArraySize: 6));

            PrefilterCubemapToTarget(probe.Cubemap.Image, probe.FaceSize > 0 ? probe.FaceSize : targetSize, prefiltered, targetSize, token);
            _device.ClearBindings();
            _hdrpPrefilteredProbes[probe.Cubemap.Image] = prefiltered;
            return (prefiltered, SkyboxCubemapMips - 1);
        }

        private void ClearHdrpPrefilteredProbes()
        {
            foreach (var tex in _hdrpPrefilteredProbes.Values)
            {
                ReleaseTexture(tex);
            }
            _hdrpPrefilteredProbes.Clear();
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
            if (!frameCtx.Options.EnableSkybox || !frameCtx.HasHdrpVolumeState)
            {
                return false;
            }

            var camHdrp = frameCtx.SceneLighting?.Camera?.Hdrp;
            var clearMode = camHdrp?.ClearColorMode ?? Scene3DHdrpClearColorMode.Sky;
            if (clearMode == Scene3DHdrpClearColorMode.None)
            {
                return false;
            }

            bool solidColor = clearMode == Scene3DHdrpClearColorMode.Color;
            if (!solidColor && !frameCtx.HasHdrpSky)
            {
                return false;
            }

            EnsureHdrpSkyResources();
            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!System.Numerics.Matrix4x4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                invVp = System.Numerics.Matrix4x4.Identity;
            }

            var viewForward = HdrpDeferredLighting.ViewForward(frameCtx.View, frameCtx.RenderProjection);
            var cb = new HdrpSkyBackdropCb
            {
                InvViewProj = invVp,
                SkyParams = new Vec4(frameCtx.HdrpExposureMultiplier, solidColor ? 1f : 0f, viewForward.W, 0f),
                BackgroundColorHdr = camHdrp?.BackgroundColorHdr ?? Vec4.Zero,
                OrthoForward = new Vec4(-viewForward.X, -viewForward.Y, -viewForward.Z, 0f)
            };
            _device.UpdateBuffer<HdrpSkyBackdropCb>(_hdrpSkyBackdropCb, [cb]);

            var skyCube = frameCtx.HdrpSkyCube.IsValid ? frameCtx.HdrpSkyCube : EnsureHdrpBlackCube();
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
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            return true;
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

        private byte[] ExecuteGpuHdrpTonemapAndPresent(
            GpuTextureHandle hdrTarget,
            int width,
            int height,
            long frameId,
            Scene3DShaderRenderOptions options,
            in EvaluatedHdrpVolumeState state,
            out nint sharedHandle,
            out int presentSlotIndex)
        {
            EnsureHdrpTonemapPipeline();

            var cameraColor = state.ToCameraColor(hdrGrading: true);
            var filter = state.ColorAdjustments.ColorFilter;
            float hue = float.IsFinite(state.ColorAdjustments.HueShift) ? state.ColorAdjustments.HueShift / 360f : 0f;
            var cb = new HdrpCameraColorCb
            {
                CameraColor = cameraColor.ShaderParameters,
                ColorFilterAndHue = new Vec4(
                    float.IsFinite(filter.X) ? MathF.Max(0f, filter.X) : 1f,
                    float.IsFinite(filter.Y) ? MathF.Max(0f, filter.Y) : 1f,
                    float.IsFinite(filter.Z) ? MathF.Max(0f, filter.Z) : 1f,
                    hue)
            };

            if (cb.CameraColor != _hdrpCameraColorLast.CameraColor || cb.ColorFilterAndHue != _hdrpCameraColorLast.ColorFilterAndHue)
            {
                _device.UpdateBuffer<HdrpCameraColorCb>(_hdrpCameraColorBuffer, [cb]);
                _hdrpCameraColorLast = cb;
            }

            bool requestShared = options.UseSharedPresent && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
            EnsureUnifiedPresentTargets(width, height, requestShared, frameId);

            sharedHandle = 0;
            presentSlotIndex = -1;

            if (_presentIsShared)
            {
                int slot = _nextPresentSlot;
                GpuTextureHandle targetSlot = _presentSlots[slot];
                bool acquired = _device.AcquireSharedTexture(targetSlot, timeoutMs: 0);
                if (!acquired)
                {
                    slot ^= 1;
                    targetSlot = _presentSlots[slot];
                    acquired = _device.AcquireSharedTexture(targetSlot, timeoutMs: 0);
                }
                if (!acquired)
                {
                    acquired = _device.AcquireSharedTexture(targetSlot, timeoutMs: 16);
                }

                if (acquired)
                {
                    _nextPresentSlot = slot ^ 1;
                    try
                    {
                        RunHdrpTonemapPass(hdrTarget, targetSlot, width, height);
                        sharedHandle = _presentSlotHandles[slot];
                        presentSlotIndex = slot;

                        if (options.RequireCpuReadback)
                        {
                            byte[] bgra = _device.ReadPixels(targetSlot, width, height, PreviewTextureFormat.Bgra8Unorm);
                            SwizzleBgraToRgbaInPlace(bgra);
                            return bgra;
                        }

                        return Array.Empty<byte>();
                    }
                    finally
                    {
                        _device.ReleaseSharedTexture(targetSlot);
                        _device.Flush();
                    }
                }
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

            RunHdrpTonemapPass(hdrTarget, _presentReadbackTarget, width, height);
            return (options.RequireCpuReadback || options.UseSharedPresent)
                ? _device.ReadPixels(_presentReadbackTarget, width, height, PreviewTextureFormat.Rgba8Unorm)
                : Array.Empty<byte>();
        }

        private void RunHdrpTonemapPass(GpuTextureHandle hdrSource, GpuTextureHandle presentDestination, int width, int height)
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
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpCameraColorCb.Slot, _hdrpCameraColorBuffer);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ResolveLinearSamplerSlot, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private void DisposeHdrpSkyAndPostResources()
        {
            ClearHdrpPrefilteredProbes();
            _hdrpSkyCubemaps.Clear();
            ReleaseTexture(_hdrpExposureTexture);
            ReleaseSampler(_hdrpPointClampSampler);
            ReleaseTexture(_hdrpSkyProcRawCube);
            ReleaseTexture(_hdrpSkyHdriRawCube);
            ReleaseTexture(_hdrpSkyCube);
            ReleaseTexture(_hdrpSkyCubeArray);
            ReleaseTexture(_hdrpSkyStripTarget);
            ReleaseBuffer(_hdrpSkyCopyCb);
            ReleaseBuffer(_hdrpSkyStripCb);
            ReleaseBuffer(_hdrpSkyBackdropCb);
            ReleaseBuffer(_hdrpCameraColorBuffer);

            _hdrpExposureTexture = default;
            _hdrpPointClampSampler = default;
            _hdrpExposureLastValue = float.NaN;
            _hdrpBlackCube = default;
            _hdrpSkyProcRawCube = default;
            _hdrpSkyHdriRawCube = default;
            _hdrpSkyCube = default;
            _hdrpSkyCubeArray = default;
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
    }
}
