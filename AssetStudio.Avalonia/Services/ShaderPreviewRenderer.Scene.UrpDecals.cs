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
        // --- URP DepthNormals Prepass, DBuffer (MRT1/2/3), ForwardEmissive & Screen-Space Decals ---

        private readonly record struct VisibleUrpProjector(
            int SourceIndex,
            int MaterialKey,
            Scene3DHdrpDecalProjectorInfo Projector,
            PackedUrpDecalDrawUniforms Uniforms,
            float DrawOrder,
            bool IsDBuffer,
            bool IsScreenSpace,
            bool IsGBuffer,
            bool HasEmissive,
            bool IsEmissiveOnly);

        private static readonly Comparison<VisibleUrpProjector> VisibleUrpProjectorComparison = static (a, b) =>
        {
            int order = a.DrawOrder.CompareTo(b.DrawOrder);
            return order != 0 ? order : a.SourceIndex.CompareTo(b.SourceIndex);
        };

        private static readonly List<Scene3DShaderDraw> EmptyDrawList = [];

        private Scene3DHdrpDecalProjectorDraw[] _urpDecalProjectors = [];
        private readonly List<VisibleUrpProjector> _visibleUrpProjectorsScratch = new();
        private readonly List<Scene3DShaderDraw> _urpDBufferMeshDecalsScratch = new();
        private readonly List<Scene3DShaderDraw> _urpGBufferMeshDecalsScratch = new();
        private readonly List<Scene3DShaderDraw> _urpScreenSpaceMeshDecalsScratch = new();
        private readonly List<Scene3DShaderDraw> _urpEmissiveMeshDecalsScratch = new();
        private readonly List<Scene3DRendererFeatureDescriptor> _sortedUrpFeaturesScratch = new();
        private readonly Dictionary<int, SceneMaterial> _urpFeatureMaterials = new();
        private readonly List<int> _urpDepthNormalsIndicesScratch = new();
        private bool _anyVisibleUrpDBufferProjector;
        private bool _anyVisibleUrpScreenSpaceProjector;
        private bool _anyVisibleUrpGBufferProjector;
        private bool _anyVisibleUrpEmissiveProjector;
        private bool _anyVisibleUrpDBufferMeshDecal;
        private bool _anyVisibleUrpGBufferMeshDecal;
        private bool _anyVisibleUrpScreenSpaceMeshDecal;
        private bool _anyVisibleUrpEmissiveMeshDecal;
        private readonly GpuTextureHandle[] _urpDBuffer = new GpuTextureHandle[3];
        private GpuTextureHandle[] _urpDBufferExtra = [];
        private int _urpDBufferWidth;
        private int _urpDBufferHeight;
        private int _urpDBufferCount;
        private bool _urpDBufferDirty;
        private UrpDepthTargets _urpDepthTargets;
        private GpuTextureHandle _urpCameraNormalsTexture => _urpDepthTargets.Normals;
        private GpuTextureHandle _urpRenderingLayersTexture => _urpDepthTargets.Layers;
        private GpuTextureHandle _urpNeutralNormalsFallbackTex;

        internal bool LastUrpDepthPrepassRan { get; private set; }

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

        public void SetUrpFeatureMaterial(int featureOrderKey, ShaderPreviewScene? scene) =>
            SetUrpFeatureMaterial(featureOrderKey, scene, bindBlitToCameraOpaque: false);

        public void SetUrpFeatureMaterial(int featureOrderKey, ShaderPreviewScene? scene, bool bindBlitToCameraOpaque)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_urpFeatureMaterials.Remove(featureOrderKey, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    foreach (var cb in previous.OwnedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                }
            }

            if (scene == null)
            {
                return;
            }

            var compiled = CompileUrpFeatureMaterial(scene, bindBlitToCameraOpaque);
            _urpFeatureMaterials[featureOrderKey] = compiled;
        }

        public void ClearUrpFeatureMaterials()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_urpFeatureMaterials.Count == 0)
            {
                return;
            }
            using (_device.EnterContextScope())
            {
                ReleaseUrpFeatureMaterialsUnlocked();
            }
        }

        private void ReleaseUrpFeatureMaterialsUnlocked()
        {
            if (_urpFeatureMaterials.Count == 0)
            {
                return;
            }
            foreach (var mat in _urpFeatureMaterials.Values)
            {
                foreach (var cb in mat.OwnedConstantBuffers)
                {
                    ReleaseBuffer(cb);
                }
            }
            _urpFeatureMaterials.Clear();
        }

        internal void DisposeUrpFeatureAndForwardPlusResources()
        {
            ReleaseUrpFeatureMaterialsUnlocked();
            if (_dynamicForwardPlusZBinSb4.IsValid)
            {
                _structuredBufferHysteresis.Remove(_dynamicForwardPlusZBinSb4.Id);
            }
            ReleaseBuffer(_dynamicForwardPlusZBinSb4);
            if (_dynamicForwardPlusTileSb4.IsValid)
            {
                _structuredBufferHysteresis.Remove(_dynamicForwardPlusTileSb4.Id);
            }
            ReleaseBuffer(_dynamicForwardPlusTileSb4);
            _dynamicForwardPlusZBinSb4 = default;
            _dynamicForwardPlusTileSb4 = default;
            _dynamicForwardPlusZBinSb4ByteLen = 0;
            _dynamicForwardPlusTileSb4ByteLen = 0;
            ReleaseTexture(_urpNeutralNormalsFallbackTex);
            _urpNeutralNormalsFallbackTex = default;
        }

        private SceneMaterial CompileUrpFeatureMaterial(ShaderPreviewScene scene, bool bindBlitToCameraOpaque)
        {
            var draws = new List<ShaderPreviewDraw>(scene.Operations.Count);
            var grabTextures = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < scene.Operations.Count; i++)
            {
                if (scene.Operations[i] is ShaderPreviewDraw d) draws.Add(d);
                else if (scene.Operations[i] is ShaderPreviewGrab g) grabTextures.Add(g.TextureName);
            }
            if (bindBlitToCameraOpaque)
            {
                grabTextures.Add("_BlitTexture");
            }
            if (draws.Count == 0)
            {
                throw new NotSupportedException("URP renderer feature material has no draw passes.");
            }

            bool isLinear = scene.LinearColorSpace;
            bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            var sharedFrameValues = GetOrCreateSharedFrameValues(isLinear, scene.CameraTextures, grabTextures);
            var ownedConstantBuffers = new List<GpuBufferHandle>();
            var compiledPasses = new CompiledPass[draws.Count];
            var materialTextures = new Dictionary<string, ShaderPreviewRenderer.GpuTexture>(StringComparer.Ordinal);
            _probeFrameValuesScratch.Clear();
            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);

            bool committed = false;
            try
            {
                using (_device.EnterContextScope())
                {
                    for (int i = 0; i < draws.Count; i++)
                    {
                        var draw = draws[i];
                        if (HasUnsupportedScenePassVariant(draw.Pass, out string reason))
                        {
                            throw new NotSupportedException(reason);
                        }
                        var gpu = GetPassDeferred(draw.Pass);
                        Dictionary<string, Vec4>? ownValuesTarget = null;
                        IReadOnlyDictionary<string, Vec4> effectiveFrameValues = sharedFrameValues.Values;
                        IReadOnlyDictionary<string, Vec4> effectiveProbeValues = _probeFrameValuesScratch;
                        if (draw.Values is { Count: > 0 } ownValues)
                        {
                            ownValuesTarget = new Dictionary<string, Vec4>(_probeFrameValuesScratch, StringComparer.Ordinal);
                            foreach (var (k, v) in ownValues) ownValuesTarget[k] = v;
                            effectiveFrameValues = ownValuesTarget;
                            effectiveProbeValues = ownValuesTarget;
                        }
                        var frameDraw = draw with { Values = effectiveFrameValues };
                        var probeDraw = draw with { Values = effectiveProbeValues, Matrices = IdentityObjectMatrices };
                        var vs = CompileStage(scene, draw, probeDraw, draw.Pass.Vertex, gpu.UnusedVertexParameter,
                            gpu.VertexStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase: false,
                            grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Vertex,
                            passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                        var ps = CompileStage(scene, draw, probeDraw, draw.Pass.Fragment, unusedVertexParameter: null,
                            gpu.FragmentStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase: false,
                            grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Pixel,
                            passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                        compiledPasses[i] = new CompiledPass(draw, frameDraw, ownValuesTarget, gpu, vs, ps, null, null, null);
                    }

                    var stripped = StripUploadedTexturePixels(scene);
                    var material = new SceneMaterial(
                        stripped,
                        compiledPasses,
                        shadowCasterPass: null,
                        shadowCasterFrameValues: null,
                        forwardAddPass: null,
                        transparent: false,
                        isLinear: isLinear,
                        isDeferredGBuffer: false,
                        usesScreenSpaceShadow: false,
                        hasAlphaTestShadowFallback: false,
                        alphaTestShadowBaseMap: default,
                        alphaTestShadowUvST: new Vec4(1f, 1f, 0f, 0f),
                        alphaTestShadowCutoff: 0.5f,
                        alphaTestShadowAlphaScale: 1f,
                        grabTextures: grabTextures,
                        sharedFrameValues: sharedFrameValues,
                        ownedConstantBuffers: ownedConstantBuffers);
                    foreach (var kv in materialTextures)
                    {
                        material.Textures.Add(kv.Key, kv.Value);
                    }
                    committed = true;
                    return material;
                }
            }
            catch
            {
                if (!committed)
                {
                    using (_device.EnterContextScope())
                    {
                        foreach (var cb in ownedConstantBuffers) ReleaseBuffer(cb);
                    }
                }
                throw;
            }
        }

        private GpuTextureHandle EnsureUrpNeutralCameraNormalsFallback()
        {
            if (_urpNeutralNormalsFallbackTex.IsValid)
            {
                return _urpNeutralNormalsFallbackTex;
            }

            ReadOnlySpan<byte> neutralPixels = [0, 0, 0x00, 0x3C, 0, 0, 0, 0];
            _urpNeutralNormalsFallbackTex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1),
                neutralPixels,
                [new PreviewTextureSubresource(0, 8, 8, 8)]);
            return _urpNeutralNormalsFallbackTex;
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
                    Srgb: i == 0)
                {
                    OptimizedClearColor = UrpDBufferClear[i]
                });
                _device.ClearColor(_urpDBuffer[i], UrpDBufferClear[i]);
            }

            _urpDBufferExtra = count >= 3 ? [_urpDBuffer[2]] : [];
            _urpDBufferWidth = width;
            _urpDBufferHeight = height;
            _urpDBufferCount = count;
            _urpDBufferDirty = false;
        }

        private void EnsureUrpDepthNormalsTargets(int width, int height, bool withRenderingLayers) =>
            _urpDepthTargets.Ensure(_device, width, height, withRenderingLayers);

        private void CollectVisibleUrpDecalProjectors(SceneFrameContext frame, Scene3DUrpRendererSettings? urpSettings)
        {
            _visibleUrpProjectorsScratch.Clear();
            _anyVisibleUrpDBufferProjector = false;
            _anyVisibleUrpScreenSpaceProjector = false;
            _anyVisibleUrpGBufferProjector = false;
            _anyVisibleUrpEmissiveProjector = false;
            _anyVisibleUrpDBufferMeshDecal = _urpDBufferMeshDecalsScratch.Count > 0;
            _anyVisibleUrpGBufferMeshDecal = _urpGBufferMeshDecalsScratch.Count > 0;
            _anyVisibleUrpScreenSpaceMeshDecal = _urpScreenSpaceMeshDecalsScratch.Count > 0;
            _anyVisibleUrpEmissiveMeshDecal = _urpEmissiveMeshDecalsScratch.Count > 0;

            var projectors = _urpDecalProjectors;
            if (projectors.Length == 0)
            {
                return;
            }

            float globalDrawDist = urpSettings is { DecalMaxDrawDistance: > 0f } s ? s.DecalMaxDrawDistance : 1000f;
            Span<Vec4> frustumPlanes = stackalloc Vec4[6];
            SceneVisibility.ExtractFrustumPlanes6(in frame.ViewProj, IsReversedZProjection(in frame.RenderProjection), frustumPlanes);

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
                if (!SceneVisibility.AabbIntersectsFrustum(proj.WorldBoundsMinLH, proj.WorldBoundsMaxLH, frustumPlanes))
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
                bool isGBuffer = mat.IsUrpGBufferDecalProjector;
                bool isEmissiveOnly = mat.IsUrpEmissiveOnlyDecalProjector;
                bool hasEmissive = isEmissiveOnly || mat.UrpDecalEmissivePass != null;

                _anyVisibleUrpDBufferProjector |= isDBuffer;
                _anyVisibleUrpScreenSpaceProjector |= isScreenSpace;
                _anyVisibleUrpGBufferProjector |= isGBuffer;
                _anyVisibleUrpEmissiveProjector |= hasEmissive;

                _visibleUrpProjectorsScratch.Add(new VisibleUrpProjector(
                    i, entry.MaterialKey, proj, uniforms, drawOrder, isDBuffer, isScreenSpace, isGBuffer, hasEmissive, isEmissiveOnly));
            }

            if (_visibleUrpProjectorsScratch.Count > 1)
            {
                _visibleUrpProjectorsScratch.Sort(VisibleUrpProjectorComparison);
            }
        }

        private static bool HasUrpFeatureKind(IReadOnlyList<Scene3DRendererFeatureDescriptor>? features, Scene3DUrpFeatureKind kind, out bool anyActive, out bool anyInactiveOnly)
        {
            anyActive = false;
            anyInactiveOnly = false;
            if (features == null || features.Count == 0)
            {
                return false;
            }
            bool found = false;
            for (int i = 0; i < features.Count; i++)
            {
                if (features[i].Kind != kind) continue;
                found = true;
                if (features[i].IsActive) anyActive = true;
            }
            anyInactiveOnly = found && !anyActive;
            return found;
        }

        private static bool HasUrpFeatureAtOrAfter(IReadOnlyList<Scene3DRendererFeatureDescriptor>? features, Scene3DUrpFeatureKind kind, int minEvent)
        {
            if (features == null) return false;
            for (int i = 0; i < features.Count; i++)
            {
                var f = features[i];
                if (f.IsActive && f.Kind == kind && f.RenderPassEvent >= minEvent)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasUrpFullScreenRequirement(IReadOnlyList<Scene3DRendererFeatureDescriptor>? features, int flagBit)
        {
            if (features == null) return false;
            for (int i = 0; i < features.Count; i++)
            {
                var f = features[i];
                if (f.IsActive && f.Kind == Scene3DUrpFeatureKind.FullScreenPass && (f.FullScreenRequirements & flagBit) != 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasUrpFullScreenRequirementInWindow(
            IReadOnlyList<Scene3DRendererFeatureDescriptor>? features,
            int flagBit,
            int minEventInclusive,
            int maxEventInclusive)
        {
            if (features == null) return false;
            for (int i = 0; i < features.Count; i++)
            {
                var f = features[i];
                if (f.IsActive
                    && f.Kind == Scene3DUrpFeatureKind.FullScreenPass
                    && f.RenderPassEvent >= minEventInclusive
                    && f.RenderPassEvent <= maxEventInclusive
                    && (f.FullScreenRequirements & flagBit) != 0)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasUrpFeaturesInWindow(
            IReadOnlyList<Scene3DRendererFeatureDescriptor>? features,
            int minEventInclusive,
            int maxEventInclusive)
        {
            if (features == null) return false;
            for (int i = 0; i < features.Count; i++)
            {
                var f = features[i];
                if (f.IsActive && f.RenderPassEvent >= minEventInclusive && f.RenderPassEvent <= maxEventInclusive)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool IsUrpScreenSpaceShadowsActive(
            Scene3DUrpRendererSettings? urpSettings,
            IReadOnlyList<Scene3DRendererFeatureDescriptor>? urpFeatures,
            bool anyUrpScreenSpaceShadow)
        {
            bool hasFeature = HasUrpFeatureKind(urpFeatures, Scene3DUrpFeatureKind.ScreenSpaceShadows, out bool active, out bool inactiveOnly);
            if (hasFeature && active) return true;
            if (anyUrpScreenSpaceShadow) return true;
            if (urpSettings is { ScreenSpaceShadowsEnabled: true } && !inactiveOnly) return true;
            return false;
        }

        private static bool IsUrpSsaoActive(
            Scene3DUrpRendererSettings? urpSettings,
            IReadOnlyList<Scene3DRendererFeatureDescriptor>? urpFeatures)
        {
            if (urpSettings is not { SsaoEnabled: true, SsaoIntensity: > 0.001f })
            {
                return false;
            }
            HasUrpFeatureKind(urpFeatures, Scene3DUrpFeatureKind.ScreenSpaceAmbientOcclusion, out _, out bool inactiveOnly);
            return !inactiveOnly;
        }

        private static bool IsUrpSsaoAfterOpaque(
            Scene3DUrpRendererSettings? urpSettings,
            IReadOnlyList<Scene3DRendererFeatureDescriptor>? urpFeatures) =>
            urpSettings is { SsaoAfterOpaque: true }
            || HasUrpFeatureAtOrAfter(urpFeatures, Scene3DUrpFeatureKind.ScreenSpaceAmbientOcclusion, (int)UrpRenderPassEvent.AfterRenderingOpaques);

        private void RenderUrpPrepass(
            List<Scene3DShaderDraw> opaqueLinear,
            List<Scene3DShaderDraw> opaqueDeferred,
            SceneFrameContext frameCtx,
            bool anyUrpDepthNormalsMaterial,
            bool anyUrpSamplesCameraNormals,
            bool anyUrpScreenSpaceShadow,
            bool anyOpaqueSamplesCamera,
            bool anySrpMaterial,
            bool urpNeedsDepthTexture,
            bool urpNeedsNormalsTexture,
            CameraDepthViews depthViews,
            CancellationToken token,
            List<Scene3DShaderDraw>? opaqueGamma = null,
            bool skipGeometry = false,
            bool anyNonSplittableOpaqueSamplesCamera = false,
            bool anyLinearOpaqueSamplesCamera = false,
            bool anyGammaOpaqueSamplesCamera = false)
        {
            frameCtx.DepthCoverage = default;
            frameCtx.UrpDepthPrepassReady = false;
            frameCtx.UrpSplitCameraTextureOpaques = false;
            frameCtx.UrpRenderingLayersReady = false;
            frameCtx.UrpSsaoReady = false;
            frameCtx.UrpSsaoDirectLightingStrength = 0f;
            LastUrpDepthPrepassRan = false;

            if (frameCtx.IsHdrpScene || skipGeometry)
            {
                _visibleUrpProjectorsScratch.Clear();
                _anyVisibleUrpDBufferProjector = false;
                _anyVisibleUrpScreenSpaceProjector = false;
                _anyVisibleUrpGBufferProjector = false;
                _anyVisibleUrpEmissiveProjector = false;
                _anyVisibleUrpDBufferMeshDecal = false;
                _anyVisibleUrpGBufferMeshDecal = false;
                _anyVisibleUrpScreenSpaceMeshDecal = false;
                _anyVisibleUrpEmissiveMeshDecal = false;
                return;
            }

            var urpSettings = frameCtx.ResolvedUrpSettings;
            var urpFeatures = frameCtx.ResolvedUrpFeatures;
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
                    requiredDBufferCount = Math.Max(requiredDBufferCount, GetMaterialByKey(vis.MaterialKey).UrpDBufferMrtCount);
                }
            }
            if (_anyVisibleUrpDBufferMeshDecal)
            {
                requiredDBufferCount = Math.Max(requiredDBufferCount, 1);
                for (int i = 0; i < _urpDBufferMeshDecalsScratch.Count; i++)
                {
                    requiredDBufferCount = Math.Max(requiredDBufferCount, GetMaterialByKey(_urpDBufferMeshDecalsScratch[i].MaterialKey).UrpDBufferMrtCount);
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

            bool ssaoEnabled = IsUrpSsaoActive(urpSettings, urpFeatures);
            bool ssaoAfterOpaque = IsUrpSsaoAfterOpaque(urpSettings, urpFeatures);
            bool sssActive = frameCtx.ShadowActive && IsUrpScreenSpaceShadowsActive(urpSettings, urpFeatures, anyUrpScreenSpaceShadow);
            bool anyUrpDecals = _visibleUrpProjectorsScratch.Count > 0
                || _anyVisibleUrpDBufferMeshDecal
                || _anyVisibleUrpGBufferMeshDecal
                || _anyVisibleUrpScreenSpaceMeshDecal
                || _anyVisibleUrpEmissiveMeshDecal;
            bool needsDepthNormals = anyUrpDepthNormalsMaterial
                && (ssaoEnabled
                    || anyUrpDecals
                    || anyUrpSamplesCameraNormals
                    || urpNeedsNormalsTexture
                    || urpSettings is { RequiresDepthNormalsPrepass: true });

            if (needsDepthNormals)
            {
                RenderUrpDepthNormals(frameCtx, token, opaqueLinear, opaqueDeferred, opaqueGamma);
            }

            bool preOpaqueFeatureNeedsDepth = HasUrpFullScreenRequirementInWindow(
                urpFeatures,
                flagBit: 1,
                minEventInclusive: (int)UrpRenderPassEvent.BeforeRendering,
                maxEventInclusive: (int)UrpRenderPassEvent.BeforeRenderingOpaques);
            if (!preOpaqueFeatureNeedsDepth && urpFeatures != null)
            {
                for (int i = 0; i < urpFeatures.Count; i++)
                {
                    var f = urpFeatures[i];
                    if (f.IsActive
                        && f.Kind == Scene3DUrpFeatureKind.RenderObjects
                        && f.RenderPassEvent >= (int)UrpRenderPassEvent.BeforeRendering
                        && f.RenderPassEvent <= (int)UrpRenderPassEvent.BeforeRenderingOpaques
                        && _urpFeatureMaterials.TryGetValue(f.OrderIndex, out var roMat)
                        && (roMat.DepthViews != CameraDepthViews.None || roMat.HasCameraTextures))
                    {
                        preOpaqueFeatureNeedsDepth = true;
                        break;
                    }
                }
            }

            // Defer forward opaque draws that sample camera textures until regular opaques finish,
            // avoiding a full-scene CPU depth prepass when no genuine pre-opaque consumer exists.
            bool hasGenuinePreOpaqueDepthConsumer = (anyNonSplittableOpaqueSamplesCamera && anySrpMaterial)
                || _anyVisibleUrpDBufferProjector
                || _anyVisibleUrpDBufferMeshDecal
                || (ssaoEnabled && !ssaoAfterOpaque)
                || sssActive
                || preOpaqueFeatureNeedsDepth;
            bool canSplitCameraTextureOpaques = !hasGenuinePreOpaqueDepthConsumer
                && anySrpMaterial
                && (anyLinearOpaqueSamplesCamera || anyGammaOpaqueSamplesCamera);

            if (hasGenuinePreOpaqueDepthConsumer)
            {
                DrawDepthPrePassForBuiltIn(opaqueLinear, frameCtx, token, skipUrpDepthNormals: needsDepthNormals);
                DrawDepthPrePassForBuiltIn(opaqueDeferred, frameCtx, token, skipUrpDepthNormals: needsDepthNormals);
                if (opaqueGamma is { Count: > 0 })
                {
                    DrawDepthPrePassForBuiltIn(opaqueGamma, frameCtx, token, skipUrpDepthNormals: needsDepthNormals);
                }
                _device.ClearBindings();
                CopyCameraDepth(depthViews | CameraDepthViews.Texture2D);
                _device.ClearBindings();
                frameCtx.UrpDepthPrepassReady = true;
                LastUrpDepthPrepassRan = true;
            }
            else if (canSplitCameraTextureOpaques)
            {
                frameCtx.UrpSplitCameraTextureOpaques = true;
            }

            if (sssActive && !frameCtx.ScreenSpaceShadowReady)
            {
                ExecuteScreenSpaceShadowCollector(frameCtx);
            }

            if (ssaoEnabled && !ssaoAfterOpaque && urpSettings.HasValue)
            {
                RenderUrpSsao(frameCtx, urpSettings.Value);
            }

            if (_anyVisibleUrpDBufferProjector || _anyVisibleUrpDBufferMeshDecal)
            {
                _urpDBufferDirty = true;
                DrawVisibleUrpDBufferDecalProjectors(frameCtx, token, requiredDBufferCount);
                DrawUrpMeshDecalList(_urpDBufferMeshDecalsScratch, _urpDBuffer[0],
                    requiredDBufferCount >= 2 ? _urpDBuffer[1] : default,
                    requiredDBufferCount >= 3 ? _urpDBufferExtra : null,
                    frameCtx, token, "UrpDBufferMesh");
                _device.ClearBindings();
            }
        }

        private void RenderUrpDepthNormals(SceneFrameContext frame, CancellationToken token,
            List<Scene3DShaderDraw> linear, List<Scene3DShaderDraw> deferred, List<Scene3DShaderDraw>? gamma)
        {
            bool writeLayers = frame.ResolvedUrpSettings is { DecalLayers: true } or { LightLayers: true };
            frame.DepthCoverage = default;
            try
            {
                EnsureUrpDepthNormalsTargets(frame.Width, frame.Height, writeLayers);
                _device.ClearBindings();
                _device.ClearColor(_urpCameraNormalsTexture, Vec4.Zero);
                if (writeLayers)
                {
                    frame.UrpRenderingLayersReady = false;
                    _device.ClearColor(_urpRenderingLayersTexture, Vec4.Zero);
                }
                frame.DepthCoverage.Clear();
                Span<Vec4> planes = stackalloc Vec4[6];
                SceneVisibility.ExtractFrustumPlanes6(in frame.ViewProj,
                    IsReversedZProjection(in frame.RenderProjection), planes);
                DrawUrpDepthNormalsPrepass(linear, frame, token, writeLayers, planes);
                DrawUrpDepthNormalsPrepass(deferred, frame, token, writeLayers, planes);
                if (gamma is { Count: > 0 })
                    DrawUrpDepthNormalsPrepass(gamma, frame, token, writeLayers, planes);
                _device.ClearBindings();
                frame.DepthCoverage.Complete();
                if (writeLayers) frame.UrpRenderingLayersReady = frame.DepthCoverage.LayersValid;
            }
            catch (Exception error)
            {
                frame.DepthCoverage.Fail(error);
                throw;
            }
        }

        internal bool LastFrameUrpDepthNormalsUsedCbRing { get; private set; }

        private void DrawUrpDepthNormalsPrepass(
            List<Scene3DShaderDraw> items,
            SceneFrameContext frameCtx,
            CancellationToken token,
            bool writeRenderingLayers,
            ReadOnlySpan<Vec4> frustumPlanes)
        {
            if (items.Count == 0) return;

            var span = CollectionsMarshal.AsSpan(items);
            _urpDepthNormalsIndicesScratch.Clear();
            using (BeginTimingPhase(FrameTimingPhase.CullAndPack))
            {
                for (int i = 0; i < span.Length; i++)
                {
                    ref readonly var item = ref span[i];
                    if (item.IsFallbackPbr) continue;
                    var material = GetMaterialByKey(item.MaterialKey);
                    if (material.UrpDepthNormalsPass == null) continue;

                    ComputeDrawWorldAabb(in item, out var low, out var high);
                    if (!SceneVisibility.AabbIntersectsFrustum(low, high, frustumPlanes))
                    {
                        continue;
                    }
                    _urpDepthNormalsIndicesScratch.Add(i);
                }
            }

            if (_urpDepthNormalsIndicesScratch.Count == 0) return;
            frameCtx.DepthCoverage.Include(_urpDepthNormalsIndicesScratch.Count);

            var idxSpan = CollectionsMarshal.AsSpan(_urpDepthNormalsIndicesScratch);
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            bool allowInstancing = UsesInstancedDrawing;

            if (EnsureCbRingBuffer())
            {
                LastFrameUrpDepthNormalsUsedCbRing = true;
                int frameCbHeadroomBytes = AlignCbRingSize(System.Runtime.CompilerServices.Unsafe.SizeOf<SceneFrameCb>()) * 4;
                int chunkRingBudget = Math.Max(CbRingMaxSliceBytes, _cbRingCapacity - frameCbHeadroomBytes);
                int cursor = 0;
                int totalCount = idxSpan.Length;

                while (cursor < totalCount)
                {
                    token.ThrowIfCancellationRequested();
                    int chunkCount = 0;
                    int chunkNeededBytes = 0;

                    using (BeginTimingPhase(FrameTimingPhase.CullAndPack))
                    {
                        while (cursor < totalCount)
                        {
                            EnsureChunkCapacity(chunkCount + 1);
                            ref readonly var item = ref span[idxSpan[cursor]];
                            var material = GetMaterialByKey(item.MaterialKey);
                            var compiledPass = material.UrpDepthNormalsPass!;
                            bool isMirrored = IsMirroredTransform(item.WorldUnity);
                            int batchCount = 1;
                            bool isInstancedBatch = false;

                            if (allowInstancing && compiledPass.InstancedPass is { MaxBatchInstances: >= 2 } instPass)
                            {
                                while (cursor + batchCount < totalCount
                                    && batchCount < instPass.MaxBatchInstances
                                    && CanBatchRealDepthItems(in item, in span[idxSpan[cursor + batchCount]], isMirrored, instPass))
                                {
                                    batchCount++;
                                }
                                isInstancedBatch = batchCount >= 2;
                            }

                            var targetPass = isInstancedBatch ? compiledPass.InstancedPass! : compiledPass;
                            int itemBytes = isInstancedBatch
                                ? MeasureInstancedPassCbRingBytes(targetPass, includeFragment: true, batchCount)
                                : MeasurePassCbRingBytes(targetPass, includeFragment: true);

                            if (chunkCount > 0 && chunkNeededBytes + itemBytes > chunkRingBudget)
                            {
                                break;
                            }

                            _chunkItemIndices[chunkCount] = cursor;
                            _chunkBatchCounts[chunkCount] = batchCount;
                            var drawCtx = default(DrawContext);
                            ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                            _chunkDrawContexts[chunkCount] = drawCtx;
                            _chunkMatrixCaches[chunkCount] = new DrawMatrixCache
                            {
                                World = item.WorldUnity,
                                IsMirrored = isMirrored
                            };
                            _chunkDrawFlags[chunkCount] = isInstancedBatch ? ChunkFlagInstanced : (byte)0;

                            EnsureMaterialFrameValues(material, frameCtx);
                            EnsurePassPerDrawBaseDataFresh(material, targetPass, includeFragment: true,
                                frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx);

                            chunkNeededBytes += itemBytes;
                            chunkCount++;
                            cursor += batchCount;
                        }

                        if (chunkCount == 0)
                        {
                            break;
                        }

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
                                    int firstCi = _chunkItemIndices[k];
                                    int batchCount = _chunkBatchCounts[k];
                                    bool isInstanced = (_chunkDrawFlags[k] & ChunkFlagInstanced) != 0;
                                    ref readonly var item = ref span[idxSpan[firstCi]];
                                    var material = GetMaterialByKey(item.MaterialKey);
                                    var compiledPass = material.UrpDepthNormalsPass!;
                                    if (isInstanced)
                                    {
                                        PackInstancedPassToRing(mappedBase, ref writeOffset, compiledPass.InstancedPass!, includeFragment: true,
                                            span, firstCi, batchCount, _chunkMatrixCaches[k].IsMirrored, frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref _chunkDrawContexts[k], material.IsLinear, indexMap: idxSpan);
                                    }
                                    else
                                    {
                                        int seenShared = 0;
                                        PackPassPerDrawToRing(mappedBase, ref writeOffset, compiledPass, includeFragment: true,
                                            ref _chunkMatrixCaches[k], frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref _chunkDrawContexts[k], material.IsLinear, ref seenShared);
                                    }
                                }
                            }
                            finally
                            {
                                EndCbRingChunkMap(startOffset, writeOffset);
                            }
                        }
                        else
                        {
                            for (int k = 0; k < chunkCount; k++)
                            {
                                _chunkFirstSlice[k] = 0;
                            }
                        }
                    }

                    for (int k = 0; k < chunkCount; k++)
                    {
                        token.ThrowIfCancellationRequested();
                        int firstCi = _chunkItemIndices[k];
                        int batchCount = _chunkBatchCounts[k];
                        bool isInstanced = (_chunkDrawFlags[k] & ChunkFlagInstanced) != 0;
                        ref readonly var item = ref span[idxSpan[firstCi]];
                        var material = GetMaterialByKey(item.MaterialKey);
                        var compiledPass = material.UrpDepthNormalsPass!;
                        GpuTextureHandle secondaryTarget = writeRenderingLayers && material.UrpDepthNormalsWritesRenderingLayers
                            ? _urpRenderingLayersTexture
                            : default;
                        ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                        int sliceCursor = _chunkFirstSlice[k];
                        long drawSeq = ++_drawSeq;

                        if (isInstanced)
                        {
                            try
                            {
                                DrawInstancedRealBatchCore(
                                    colorTarget: _urpCameraNormalsTexture,
                                    material,
                                    compiledPass.InstancedPass!,
                                    in mesh,
                                    span,
                                    firstCi,
                                    batchCount,
                                    _chunkMatrixCaches[k].IsMirrored,
                                    ref bindState,
                                    frameCtx,
                                    ref _chunkDrawContexts[k],
                                    rebindPerDrawCbSlot,
                                    secondaryColorTarget: secondaryTarget,
                                    additionalColorTargets: null,
                                    drawSeq: drawSeq,
                                    depthOnly: false,
                                    useRingSlices: true,
                                    ref sliceCursor,
                                    indexMap: idxSpan);
                                frameCtx.DepthCoverage.Record(batchCount, secondaryTarget.IsValid);
                            }
                            catch (Exception error)
                            {
                                AnnotateDepthFailure(error, in item, batchCount, drawSeq);
                                throw;
                            }
                            continue;
                        }

                        try
                        {
                            DrawRealObjectCore(
                                colorTarget: _urpCameraNormalsTexture,
                                material,
                                compiledPass,
                                in mesh,
                                ref _chunkMatrixCaches[k],
                                ref bindState,
                                frameCtx,
                                ref _chunkDrawContexts[k],
                                useOverlayTransparentBlend: false,
                                rebindPerDrawCbSlot,
                                secondaryColorTarget: secondaryTarget,
                                additionalColorTargets: null,
                                drawSeq: drawSeq,
                                depthOnly: false,
                                useRingSlices: true,
                                ref sliceCursor);
                            frameCtx.DepthCoverage.Record(1, secondaryTarget.IsValid);
                        }
                        catch (Exception error)
                        {
                            AnnotateDepthFailure(error, in item, 1, drawSeq);
                            throw;
                        }
                    }
                }
                return;
            }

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
                            frameCtx.DepthCoverage.Record(batchCount, secondaryTarget.IsValid);
                            ci += batchCount - 1;
                            continue;
                        }
                        catch (Exception error)
                        {
                            AnnotateDepthFailure(error, in item, batchCount, drawSeq);
                            throw;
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
                    frameCtx.DepthCoverage.Record(1, secondaryTarget.IsValid);
                }
                catch (Exception error)
                {
                    AnnotateDepthFailure(error, in item, 1, drawSeq);
                    throw;
                }
            }
        }

        internal static void AnnotateDepthFailure(Exception error, in Scene3DShaderDraw item, int count, long sequence)
        {
            error.Data["DepthNormals.Draw"] = sequence;
            error.Data["DepthNormals.Item"] = item.ItemIndex;
            error.Data["DepthNormals.Material"] = item.MaterialKey;
            error.Data["DepthNormals.Mesh"] = item.MeshKey;
            error.Data["DepthNormals.Instances"] = count;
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
                catch (Exception ex) when (UrpDepthCoverage.IsContentFailure(ex))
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

        private void DrawUrpMeshDecalList(
            List<Scene3DShaderDraw> decals,
            GpuTextureHandle colorTarget,
            GpuTextureHandle secondary,
            IReadOnlyList<GpuTextureHandle>? additional,
            SceneFrameContext frameCtx,
            CancellationToken token,
            string warningTag)
        {
            if (decals.Count == 0)
            {
                return;
            }

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            for (int i = 0; i < decals.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = decals[i];
                if (!TryGetMaterial(item.MaterialKey, out var material) || material.Passes.Length == 0)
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
                long drawSeq = ++_drawSeq;
                for (int p = 0; p < material.Passes.Length; p++)
                {
                    try
                    {
                        DrawRealObject(
                            colorTarget: colorTarget,
                            material,
                            material.Passes[p],
                            in mesh,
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
                    catch (Exception ex) when (UrpDepthCoverage.IsContentFailure(ex))
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, warningTag)))
                        {
                            Logger.Warning($"URP mesh decal pass ({warningTag}) skipped: {ex.Message}");
                        }
                    }
                }
            }
        }

        private void DrawUrpGBufferDecals(SceneFrameContext frameCtx, CancellationToken token, bool includeMeshDecals = true)
        {
            bool drawMesh = includeMeshDecals && _anyVisibleUrpGBufferMeshDecal;
            if (frameCtx.IsHdrpScene || (!_anyVisibleUrpGBufferProjector && !drawMesh))
            {
                return;
            }

            if (_anyVisibleUrpGBufferProjector)
            {
                EnsureHdrpDecalCubeMesh();
                var bindState = default(PassBindState);
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
                for (int i = 0; i < _visibleUrpProjectorsScratch.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var vis = _visibleUrpProjectorsScratch[i];
                    if (!vis.IsGBuffer) continue;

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
                    try
                    {
                        DrawRealObject(
                            colorTarget: _gbuffer0,
                            material,
                            compiledPass,
                            in _hdrpDecalCubeMesh,
                            ref matrixCache,
                            ref bindState,
                            frameCtx,
                            ref drawCtx,
                            useOverlayTransparentBlend: false,
                            rebindPerDrawCbSlot,
                            secondaryColorTarget: _gbuffer1,
                            additionalColorTargets: _gbufferExtraTargets,
                            drawSeq: ++_drawSeq,
                            depthOnly: false);
                    }
                    catch (Exception ex) when (UrpDepthCoverage.IsContentFailure(ex))
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((vis.MaterialKey, "UrpDecalGBufferProjector")))
                        {
                            Logger.Warning($"URP GBuffer DecalProjector pass skipped: {ex.Message}");
                        }
                    }
                }
            }

            if (drawMesh)
            {
                DrawUrpMeshDecalList(_urpGBufferMeshDecalsScratch, _gbuffer0, _gbuffer1, _gbufferExtraTargets,
                    frameCtx, token, "UrpDecalGBufferMesh");
            }
            _device.ClearBindings();
        }

        private void DrawUrpPostDeferredAddPasses(SceneFrameContext frameCtx, BitsetReadOnlySet rendered, CancellationToken token)
        {
            if (_urpPostDeferredAddScratch.Count == 0)
            {
                return;
            }

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            for (int i = 0; i < _urpPostDeferredAddScratch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = _urpPostDeferredAddScratch[i];
                if (!TryGetMaterial(item.MaterialKey, out var mat) || mat.PostDeferredAddPasses is not { Length: > 0 } addPasses)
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
                long drawSeq = ++_drawSeq;
                bool drawn = false;
                for (int p = 0; p < addPasses.Length; p++)
                {
                    try
                    {
                        DrawRealObject(_target, mat, addPasses[p], in mesh, ref matrixCache, ref bindState,
                            frameCtx, ref drawCtx, useOverlayTransparentBlend: false, rebindPerDrawCbSlot,
                            drawSeq: drawSeq, depthOnly: false);
                        drawn = true;
                    }
                    catch (Exception ex) when (UrpDepthCoverage.IsContentFailure(ex))
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, addPasses[p].Operation.Pass.PassName)))
                        {
                            Logger.Warning($"URP post-deferred add pass '{addPasses[p].Operation.Pass.PassName}' skipped: {ex.Message}");
                        }
                    }
                }
                if (drawn)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void RenderUrpPostOpaqueDecals(SceneFrameContext frameCtx, CancellationToken token)
        {
            if (frameCtx.IsHdrpScene
                || (!_anyVisibleUrpScreenSpaceProjector
                    && !_anyVisibleUrpEmissiveProjector
                    && !_anyVisibleUrpScreenSpaceMeshDecal
                    && !_anyVisibleUrpEmissiveMeshDecal))
            {
                return;
            }

            _device.ClearBindings();
            CopyCameraDepth(CameraDepthViews.Texture2D);
            _device.ClearBindings();

            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;

            if (_anyVisibleUrpScreenSpaceProjector)
            {
                EnsureHdrpDecalCubeMesh();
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
                    catch (Exception ex) when (UrpDepthCoverage.IsContentFailure(ex))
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

            if (_anyVisibleUrpScreenSpaceMeshDecal)
            {
                DrawUrpMeshDecalList(_urpScreenSpaceMeshDecalsScratch, _target, default, null, frameCtx, token, "UrpDecalScreenSpaceMesh");
            }

            if (_anyVisibleUrpEmissiveProjector)
            {
                EnsureHdrpDecalCubeMesh();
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
                    catch (Exception ex) when (UrpDepthCoverage.IsContentFailure(ex))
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

            if (_anyVisibleUrpEmissiveMeshDecal)
            {
                DrawUrpMeshDecalList(_urpEmissiveMeshDecalsScratch, _target, default, null, frameCtx, token, "UrpDecalMeshForwardEmissive");
            }

            _device.ClearBindings();
        }

        private static ShaderPreviewDepth MapUnityCompareFunction(int compareFunc) => compareFunc switch
        {
            0 => ShaderPreviewDepth.Off,
            1 => ShaderPreviewDepth.Never,
            2 => ShaderPreviewDepth.Less,
            3 => ShaderPreviewDepth.Equal,
            4 => ShaderPreviewDepth.LEqual,
            5 => ShaderPreviewDepth.Greater,
            6 => ShaderPreviewDepth.NotEqual,
            7 => ShaderPreviewDepth.GEqual,
            8 => ShaderPreviewDepth.Always,
            _ => ShaderPreviewDepth.LEqual
        };

        private static ShaderPreviewStencilOp MapUnityStencilOp(int stencilOp) => stencilOp switch
        {
            0 => ShaderPreviewStencilOp.Keep,
            1 => ShaderPreviewStencilOp.Zero,
            2 => ShaderPreviewStencilOp.Replace,
            3 => ShaderPreviewStencilOp.IncrSat,
            4 => ShaderPreviewStencilOp.DecrSat,
            5 => ShaderPreviewStencilOp.Invert,
            6 => ShaderPreviewStencilOp.IncrWrap,
            7 => ShaderPreviewStencilOp.DecrWrap,
            _ => ShaderPreviewStencilOp.Keep
        };

        private static ShaderPreviewState ApplyRenderObjectsStateOverrides(ShaderPreviewState baseState, Scene3DRendererFeatureDescriptor feature) =>
            ApplyRenderObjectsStateOverrides(
                baseState,
                feature,
                feature.StencilCompareFunction,
                feature.StencilPassOp,
                feature.StencilFailOp,
                feature.StencilZFailOp,
                feature.StencilReadMask,
                feature.StencilWriteMask);

        private static ShaderPreviewState ApplyRenderObjectsStateOverrides(
            ShaderPreviewState baseState,
            Scene3DRendererFeatureDescriptor feature,
            int stencilCompareFunction,
            int stencilPassOp,
            int stencilFailOp,
            int stencilZFailOp,
            byte stencilReadMask,
            byte stencilWriteMask)
        {
            var state = baseState;
            if (feature.OverrideDepthState)
            {
                state = state with
                {
                    ZWrite = feature.WriteDepth,
                    ZTest = MapUnityCompareFunction(feature.DepthCompareFunction)
                };
            }
            if (feature.OverrideStencil)
            {
                byte stencilRef = (byte)Math.Clamp(feature.StencilRef, 0, 255);
                var compare = MapUnityCompareFunction(stencilCompareFunction);
                if (compare == ShaderPreviewDepth.Off)
                {
                    compare = ShaderPreviewDepth.Always;
                }
                var face = new ShaderPreviewStencilFace(
                    compare,
                    MapUnityStencilOp(stencilPassOp),
                    MapUnityStencilOp(stencilFailOp),
                    MapUnityStencilOp(stencilZFailOp));
                state = state with
                {
                    Stencil = new ShaderPreviewStencil(stencilRef, stencilReadMask, stencilWriteMask, face, face)
                };
            }
            return state;
        }

        private void ExecuteUrpRendererFeaturesForWindow(
            int minEventInclusive,
            int maxEventInclusive,
            SceneFrameContext frameCtx,
            bool anyUrpDepthNormalsMaterial,
            bool skipGeometryDraws,
            CancellationToken token)
        {
            var urpSettings = frameCtx.ResolvedUrpSettings;
            var features = frameCtx.ResolvedUrpFeatures;
            if (frameCtx.IsHdrpScene || features == null || features.Count == 0)
            {
                return;
            }

            _sortedUrpFeaturesScratch.Clear();
            for (int i = 0; i < features.Count; i++)
            {
                var f = features[i];
                bool previewHighlight = f.Kind == Scene3DUrpFeatureKind.HighlightPlus
                    && frameCtx.Options.PreviewAllEffects && frameCtx.Options.Highlights is { Count: > 0 };
                if ((f.IsActive || previewHighlight) && f.RenderPassEvent >= minEventInclusive && f.RenderPassEvent <= maxEventInclusive)
                {
                    _sortedUrpFeaturesScratch.Add(f);
                }
            }
            if (_sortedUrpFeaturesScratch.Count == 0)
            {
                return;
            }
            if (_sortedUrpFeaturesScratch.Count > 1)
            {
                _sortedUrpFeaturesScratch.Sort(static (a, b) =>
                {
                    int cmp = a.RenderPassEvent.CompareTo(b.RenderPassEvent);
                    return cmp != 0 ? cmp : a.OrderIndex.CompareTo(b.OrderIndex);
                });
            }

            for (int i = 0; i < _sortedUrpFeaturesScratch.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var feature = _sortedUrpFeaturesScratch[i];
                switch (feature.Kind)
                {
                    case Scene3DUrpFeatureKind.HighlightPlus:
                        if (!skipGeometryDraws && frameCtx.Options.Highlights is { Count: > 0 } highlights)
                            RenderHighlightPlus(frameCtx, highlights, token);
                        break;
                    case Scene3DUrpFeatureKind.ScreenSpaceShadows:
                        if (frameCtx.ShadowActive && !frameCtx.ScreenSpaceShadowReady && _depthTexture.IsValid)
                        {
                            ExecuteScreenSpaceShadowCollector(frameCtx);
                        }
                        break;
                    case Scene3DUrpFeatureKind.ScreenSpaceAmbientOcclusion:
                        if (urpSettings is { SsaoEnabled: true, SsaoIntensity: > 0.001f } settings && !frameCtx.UrpSsaoReady)
                        {
                            RenderUrpSsao(frameCtx, settings);
                        }
                        break;
                    case Scene3DUrpFeatureKind.RenderObjects:
                        if (!skipGeometryDraws)
                        {
                            ExecuteUrpRenderObjectsFeature(feature, frameCtx, token);
                        }
                        break;
                    case Scene3DUrpFeatureKind.FullScreenPass:
                        ExecuteUrpFullScreenFeature(feature, frameCtx, anyUrpDepthNormalsMaterial, token);
                        break;
                }
            }
        }

        private void ExecuteUrpRenderObjectsFeature(
            Scene3DRendererFeatureDescriptor feature,
            SceneFrameContext frameCtx,
            CancellationToken token)
        {
            if (feature.LayerMask == 0)
            {
                return;
            }
            bool hasOverrideMat = _urpFeatureMaterials.TryGetValue(feature.OrderIndex, out var overrideMat)
                && overrideMat.Passes.Length > 0;
            if (!hasOverrideMat && !feature.OverrideDepthState && !feature.OverrideStencil)
            {
                return;
            }

            bool rebindPerDrawCbSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
            byte overrideStencilRef = (byte)Math.Clamp(feature.StencilRef, 0, 255);

            if (feature.RenderQueueType == 1)
            {
                DrawList(_transparentScratch);
            }
            else
            {
                DrawList(_opaqueLinearScratch);
                DrawList(_opaqueDeferredScratch);
                DrawList(_opaqueGammaScratch);
            }

            void DrawList(List<Scene3DShaderDraw> list)
            {
                if (list.Count == 0) return;
                var bindState = default(PassBindState);
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastFallbackMaterialKey = int.MinValue;
                for (int i = 0; i < list.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var item = list[i];
                    if (feature.LayerMask != uint.MaxValue && ((1u << Math.Clamp(item.Layer, 0, 31)) & feature.LayerMask) == 0)
                    {
                        continue;
                    }
                    if (item.IsFallbackPbr && !hasOverrideMat) continue;
                    SceneMaterial mat;
                    CompiledPass compiledPass;
                    if (hasOverrideMat)
                    {
                        mat = overrideMat!;
                        int passIdx = Math.Clamp(feature.FullScreenPassIndex, 0, mat.Passes.Length - 1);
                        compiledPass = mat.Passes[passIdx];
                    }
                    else if (TryGetMaterial(item.MaterialKey, out var itemMat) && itemMat.Passes.Length > 0)
                    {
                        if (itemMat.IsDeferredGBuffer)
                        {
                            continue;
                        }
                        mat = itemMat;
                        compiledPass = mat.Passes[0];
                    }
                    else
                    {
                        continue;
                    }

                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, compiledPass.Gpu.CanUseSplitDepth20);
                    var state = ApplyRenderObjectsStateOverrides(
                        compiledPass.Operation.Pass.State,
                        feature,
                        feature.StencilCompareFunction,
                        feature.StencilPassOp,
                        feature.StencilFailOp,
                        feature.StencilZFailOp,
                        feature.StencilReadMask,
                        feature.StencilWriteMask);
                    var pipeline = GetOrCreateGraphicsPipeline(
                        compiledPass.Operation.Pass.Vertex,
                        compiledPass.Operation.Pass.Fragment,
                        state,
                        compiledPass.Gpu.VertexAttributes,
                        depthOnly: false,
                        frontCounterClockwise: !isMirrored,
                        geometry: compiledPass.Operation.Pass.Geometry,
                        hull: compiledPass.Operation.Pass.Hull,
                        domain: compiledPass.Operation.Pass.Domain,
                        targetFormats: null,
                        vertexLayout: layout);

                    byte stencilRef = feature.OverrideStencil ? overrideStencilRef : (state.Stencil?.Reference ?? 0);
                    if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(
                            ColorTarget: _target,
                            DepthTarget: _depthTexture,
                            Pipeline: pipeline,
                            ViewportX: vpX,
                            ViewportY: vpY,
                            ViewportWidth: vpW,
                            ViewportHeight: vpH,
                            StencilReference: stencilRef));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipeline;
                        bindState.LastStencilRef = stencilRef;
                    }

                    var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
                    BindMeshGeometry(in mesh, layout, topology, ref bindState);

                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                    var matrixCache = new DrawMatrixCache { World = item.WorldUnity, IsMirrored = isMirrored };
                    EnsureMaterialFrameValues(mat, frameCtx);
                    BindCompiledStageResources(mat, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                        compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                    BindCompiledStageResources(mat, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
                    long drawSeq = ++_drawSeq;
                    if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, ref matrixCache,
                            frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    if (compiledPass.Fragment.PerDrawBuffers.Length > 0)
                    {
                        UpdateStagePerDrawBuffers(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, ref matrixCache,
                            frameCtx.View, frameCtx.RenderProjection, rebindPerDrawCbSlot, frameCtx, ref drawCtx, mat.IsLinear, ref bindState, drawSeq);
                    }
                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    LastFrameDrawCallCount++;
                }
            }
        }

        private void ExecuteUrpFullScreenFeature(
            Scene3DRendererFeatureDescriptor feature,
            SceneFrameContext frameCtx,
            bool anyUrpDepthNormalsMaterial,
            CancellationToken token)
        {
            if (!_urpFeatureMaterials.TryGetValue(feature.OrderIndex, out var fsMat) || fsMat.Passes.Length == 0)
            {
                return;
            }

            int req = feature.FullScreenRequirements;
            if ((req & 1) != 0)
            {
                _device.ClearBindings();
                CopyCameraDepth(CameraDepthViews.Texture2D);
            }
            if ((req & 2) != 0 && !frameCtx.UrpDepthNormalsReady && anyUrpDepthNormalsMaterial)
            {
                RenderUrpDepthNormals(frameCtx, token, _opaqueLinearScratch, _opaqueDeferredScratch, _opaqueGammaScratch);
            }
            int passIdx = Math.Clamp(feature.FullScreenPassIndex, 0, fsMat.Passes.Length - 1);
            var compiledPass = fsMat.Passes[passIdx];
            if ((req & 4) != 0 || PassUsesCameraOpaque(compiledPass))
            {
                _device.ClearBindings();
                CopyTargetToOpaqueCopy();
            }
            var basePass = compiledPass.Operation.Pass;
            var fsState = basePass.State with
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false
            };
            bool useBuiltinFsVs = compiledPass.Gpu.VertexAttributes.Length > 0;
            var vertexStage = useBuiltinFsVs
                ? SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs)
                : basePass.Vertex;
            var attrs = useBuiltinFsVs
                ? SceneRendererBuiltinShaders.FullscreenVertexAttributes
                : compiledPass.Gpu.VertexAttributes;

            var pipeline = GetOrCreateGraphicsPipeline(
                vertexStage,
                basePass.Fragment,
                fsState,
                attrs,
                depthOnly: false,
                frontCounterClockwise: true,
                targetFormats: null);

            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: pipeline,
                ViewportX: vpX,
                ViewportY: vpY,
                ViewportWidth: vpW,
                ViewportHeight: vpH));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            var drawCtx = default(DrawContext);
            var bindState = default(PassBindState);
            EnsureMaterialFrameValues(fsMat, frameCtx);
            if (!useBuiltinFsVs)
            {
                BindCompiledStageResources(fsMat, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
            }
            BindCompiledStageResources(fsMat, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState);
            _device.DrawVertices(3);
            LastFrameDrawCallCount++;
            _device.ClearBindings();
        }

        private static bool PassUsesCameraOpaque(CompiledPass pass)
        {
            var vsTex = pass.Vertex.Textures;
            for (int i = 0; i < vsTex.Length; i++)
            {
                if (vsTex[i].DynamicKind == DynamicTextureKind.CameraOpaque) return true;
            }
            var psTex = pass.Fragment.Textures;
            for (int i = 0; i < psTex.Length; i++)
            {
                if (psTex[i].DynamicKind == DynamicTextureKind.CameraOpaque) return true;
            }
            return false;
        }

        private static bool MaterialUsesCameraOpaque(SceneMaterial mat)
        {
            if (mat.GrabTextures.Count > 0)
            {
                return true;
            }
            for (int p = 0; p < mat.Passes.Length; p++)
            {
                var pass = mat.Passes[p];
                if (PassUsesCameraOpaque(pass))
                {
                    return true;
                }
                if (pass.Hull != null)
                {
                    var hsTex = pass.Hull.Textures;
                    for (int i = 0; i < hsTex.Length; i++)
                    {
                        if (hsTex[i].DynamicKind == DynamicTextureKind.CameraOpaque) return true;
                    }
                }
                if (pass.Domain != null)
                {
                    var dsTex = pass.Domain.Textures;
                    for (int i = 0; i < dsTex.Length; i++)
                    {
                        if (dsTex[i].DynamicKind == DynamicTextureKind.CameraOpaque) return true;
                    }
                }
                if (pass.Geometry != null)
                {
                    var gsTex = pass.Geometry.Textures;
                    for (int i = 0; i < gsTex.Length; i++)
                    {
                        if (gsTex[i].DynamicKind == DynamicTextureKind.CameraOpaque) return true;
                    }
                }
            }
            return false;
        }
    }
}
