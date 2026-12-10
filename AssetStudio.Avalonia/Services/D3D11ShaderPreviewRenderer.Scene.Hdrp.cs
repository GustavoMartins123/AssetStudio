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
    }
}
