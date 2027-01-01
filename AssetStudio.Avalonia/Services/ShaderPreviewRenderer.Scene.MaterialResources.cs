#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private sealed class SceneMaterial
        {
            public SceneMaterial(
                ShaderPreviewScene scene,
                CompiledPass[] passes,
                CompiledPass? shadowCasterPass,
                Dictionary<string, NumericsVector4>? shadowCasterFrameValues,
                CompiledPass? forwardAddPass,
                bool transparent,
                bool isLinear,
                bool isDeferredGBuffer,
                bool usesScreenSpaceShadow,
                bool hasAlphaTestShadowFallback,
                ShaderPreviewRenderer.GpuTexture alphaTestShadowBaseMap,
                NumericsVector4 alphaTestShadowUvST,
                float alphaTestShadowCutoff,
                float alphaTestShadowAlphaScale,
                IReadOnlySet<string> grabTextures,
                SharedFrameValuesEntry sharedFrameValues,
                List<GpuBufferHandle> ownedConstantBuffers)
            {
                Scene = scene;
                Passes = passes;
                ShadowCasterPass = shadowCasterPass;
                ShadowCasterFrameValues = shadowCasterFrameValues;
                ForwardAddPass = forwardAddPass;
                Transparent = transparent;
                IsLinear = isLinear;
                IsDeferredGBuffer = isDeferredGBuffer;
                IsHdrpMeshDecal = scene.PipelineKind == RenderPipelineKind.Hdrp && passes[0].Operation.Pass.LightMode == "DBufferMesh";
                IsHdrpDecalProjector = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes[0].Operation.Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase);
                string primaryLightMode = passes[0].Operation.Pass.LightMode;
                IsUrpDBufferDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalDBufferProjector", StringComparison.OrdinalIgnoreCase));
                IsUrpScreenSpaceDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DecalScreenSpaceProjector", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalScreenSpaceProjector", StringComparison.OrdinalIgnoreCase));
                IsUrpGBufferDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DecalGBufferProjector", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalGBufferProjector", StringComparison.OrdinalIgnoreCase));
                IsUrpEmissiveOnlyDecalProjector = scene.PipelineKind == RenderPipelineKind.Urp
                    && primaryLightMode.Equals("DecalProjectorForwardEmissive", StringComparison.OrdinalIgnoreCase);
                IsUrpDBufferMeshDecal = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalDBufferMesh", StringComparison.OrdinalIgnoreCase));
                IsUrpScreenSpaceMeshDecal = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DecalScreenSpaceMesh", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalScreenSpaceMesh", StringComparison.OrdinalIgnoreCase));
                IsUrpGBufferMeshDecal = scene.PipelineKind == RenderPipelineKind.Urp
                    && (primaryLightMode.Equals("DecalGBufferMesh", StringComparison.OrdinalIgnoreCase)
                        || primaryLightMode.Equals("UniversalDecalGBufferMesh", StringComparison.OrdinalIgnoreCase));
                IsUrpEmissiveOnlyMeshDecal = scene.PipelineKind == RenderPipelineKind.Urp
                    && primaryLightMode.Equals("DecalMeshForwardEmissive", StringComparison.OrdinalIgnoreCase);
                IsUrpDecalProjector = IsUrpDBufferDecalProjector
                    || IsUrpScreenSpaceDecalProjector
                    || IsUrpGBufferDecalProjector
                    || IsUrpEmissiveOnlyDecalProjector;
                IsUrpMeshDecal = IsUrpDBufferMeshDecal
                    || IsUrpScreenSpaceMeshDecal
                    || IsUrpGBufferMeshDecal
                    || IsUrpEmissiveOnlyMeshDecal;
                UrpDBufferMrtCount = ComputeUrpDBufferMrtCount(passes, scene.UrpSettings);
                UsesUrpCameraNormals = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpCameraNormals));
                UsesUrpScreenSpaceOcclusion = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpScreenSpaceOcclusion));
                UsesUrpDBuffer = scene.PipelineKind == RenderPipelineKind.Urp
                    && passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.UrpDBuffer0, DynamicTextureKind.UrpDBuffer2));
                IsHdrpDistortionOnly = scene.PipelineKind == RenderPipelineKind.Hdrp && scene.IsHdrpDistortionOnly;
                UsesHdrpAmbientOcclusion = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.HdrpAmbientOcclusion, DynamicTextureKind.HdrpAmbientOcclusion));
                if (scene.HdrpSettings is { Decals: true } settings && (IsHdrpMeshDecal || IsHdrpDecalProjector ||
                    passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.HdrpDBuffer0, DynamicTextureKind.HdrpDBuffer3))))
                    HdrpDBufferSettings = settings;
                RequiresHdrpDepthPrepass = scene.PipelineKind == RenderPipelineKind.Hdrp &&
                    passes.Any(static p => p.Operation.Pass.State.ZTest == ShaderPreviewDepth.Equal);
                UsesScreenSpaceShadow = usesScreenSpaceShadow;
                HasAlphaTestShadowFallback = hasAlphaTestShadowFallback;
                AlphaTestShadowBaseMap = alphaTestShadowBaseMap;
                AlphaTestShadowUvST = alphaTestShadowUvST;
                AlphaTestShadowCutoff = alphaTestShadowCutoff;
                AlphaTestShadowAlphaScale = alphaTestShadowAlphaScale;
                GrabTextures = grabTextures;
                SharedFrameValues = sharedFrameValues;
                HasOwnPassValues = passes.Any(static p => p.OwnValuesTarget != null);
                OwnedConstantBuffers = ownedConstantBuffers;
                HasCameraTextures = scene.CameraTextures.Count > 0 || grabTextures.Count > 0;
                if (scene.CameraTextures.Count > 0)
                {
                    if (passes.Any(p => p.AnyTextureHasKind(DynamicTextureKind.CameraDepth))) DepthViews |= CameraDepthViews.Texture2D;
                    if (passes.Any(p => p.AnyTextureHasKind(DynamicTextureKind.CameraDepthArray))) DepthViews |= CameraDepthViews.Texture2DArray;
                }
                UsesDynamicPerDrawTextures = passes.Any(static p => p.UsesDynamicPerDrawTextures);
                UsesPerDrawSpecCube = passes.Any(static p => p.UsesPerDrawSpecCube);
                UsesPerDrawLightmap = passes.Any(static p => p.UsesPerDrawLightmap);
                UsesForwardPlusBuffers = passes.Any(static p => p.UsesForwardPlusBuffers);
                UsesProbeRotation = passes.Any(static p => p.Operation.Pass.Keywords.Contains("REFLECTION_PROBE_ROTATION", StringComparer.Ordinal));
                UsesProbeAtlas = passes.Any(static p => p.AnyTextureHasKind(DynamicTextureKind.ReflectionProbeAtlas));
                PrimaryPipelineSortId = passes.Length > 0 ? passes[0].Gpu.PipelineSortId : 0;
                PrimaryCull = passes.Length > 0 ? passes[0].Operation.Pass.State.Cull : ShaderPreviewCull.Back;
                PrimaryTwoSided = PrimaryCull == ShaderPreviewCull.Off;
                IsDepthPrepassAlphaTested = passes.Length > 0 && (
                    passes[0].Operation.Pass.State.AlphaToMask
                    || passes[0].Operation.Pass.Keywords.Contains("_ALPHATEST_ON", StringComparer.Ordinal)
                    || passes[0].NeedsFragmentInDepth);
                HasColorBlend = passes.Any(static p => HasColorBlending(p.Operation.Pass.State));
                HasDestinationDependentBlend = passes.Any(static p => RequiresDestinationColorBlend(p.Operation.Pass.State));
                UsesStencil = passes.Any(static p => p.Operation.Pass.State.Stencil != null)
                    || (forwardAddPass?.Operation.Pass.State.Stencil != null);
                SmoothnessEstimate = ResolveMaterialSmoothnessEstimate(scene);
                DecalMeshDepthBias = scene.Values.GetValueOrDefault("_DecalMeshDepthBias").X;
                DecalMeshViewBias = scene.Values.GetValueOrDefault("_DecalMeshViewBias").X;
                DrawOrder = scene.Values.GetValueOrDefault("_DrawOrder").X;
                RequiresHeightFogController = DetectRequiresHeightFogController(scene, passes);
                IsUnconfiguredVolumetricFogProxy = DetectUnconfiguredVolumetricFogProxy(scene, passes, transparent, PrimaryCull);
                HasTimeAnimatedShadowCaster = scene.IsAnimated || PassUsesActiveTimeUniform(shadowCasterPass);
            }

            private static bool PassUsesActiveTimeUniform(CompiledPass? pass)
            {
                if (pass == null)
                {
                    return false;
                }
                foreach (var stage in pass.Operation.Pass.Stages)
                {
                    if (ShaderPreviewService.HasActiveTimeUniform(stage))
                    {
                        return true;
                    }
                }
                return false;
            }

            internal static bool ComputeHasTimeAnimatedShadowCaster(
                bool sceneIsAnimated,
                CompiledPass? shadowCasterPass,
                List<CompiledPass>? additionalShadowCasterPasses)
            {
                if (sceneIsAnimated || PassUsesActiveTimeUniform(shadowCasterPass))
                {
                    return true;
                }
                if (additionalShadowCasterPasses != null)
                {
                    for (int i = 0; i < additionalShadowCasterPasses.Count; i++)
                    {
                        if (PassUsesActiveTimeUniform(additionalShadowCasterPasses[i]))
                        {
                            return true;
                        }
                    }
                }
                return false;
            }

            private static float ResolveMaterialSmoothnessEstimate(ShaderPreviewScene scene)
            {
                if (scene.Values == null)
                {
                    return float.NaN;
                }
                if (scene.Values.TryGetValue("_Smoothness", out var smVal) && float.IsFinite(smVal.X))
                {
                    return Math.Clamp(smVal.X, 0f, 1f);
                }
                if (scene.Values.TryGetValue("_Glossiness", out var glVal) && float.IsFinite(glVal.X))
                {
                    return Math.Clamp(glVal.X, 0f, 1f);
                }
                if (scene.Values.TryGetValue("_Roughness", out var rgVal) && float.IsFinite(rgVal.X))
                {
                    return Math.Clamp(1f - rgVal.X, 0f, 1f);
                }
                return float.NaN;
            }

            private static bool DetectRequiresHeightFogController(ShaderPreviewScene scene, CompiledPass[] passes)
            {
                if (scene.Values.ContainsKey("AHF_FogIntensity") || scene.Values.ContainsKey("AHF_FogColorStart"))
                {
                    return false;
                }
                if (scene.ShaderName.Contains("BOXOPHOBIC/Atmospherics/Height Fog", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return FragmentDeclaresParameter(passes, "AHF_FogColorStart")
                    && FragmentDeclaresParameter(passes, "AHF_FogIntensity");
            }

            private static bool DetectUnconfiguredVolumetricFogProxy(
                ShaderPreviewScene scene,
                CompiledPass[] passes,
                bool transparent,
                ShaderPreviewCull primaryCull)
            {
                if (scene.Values.ContainsKey("_VFRTSize"))
                {
                    return false;
                }
                if (scene.ShaderName.StartsWith("VolumetricFog2/", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return transparent
                    && primaryCull == ShaderPreviewCull.Front
                    && FragmentDeclaresParameter(passes, "_VFRTSize")
                    && FragmentDeclaresParameter(passes, "_RayMarchSettings");
            }

            private static bool FragmentDeclaresParameter(CompiledPass[] passes, string parameterName)
            {
                for (int i = 0; i < passes.Length; i++)
                {
                    var buffers = passes[i].Operation.Pass.Fragment.Buffers;
                    for (int b = 0; b < buffers.Length; b++)
                    {
                        var parameters = buffers[b].Parameters;
                        for (int p = 0; p < parameters.Length; p++)
                        {
                            if (string.Equals(parameters[p].Name, parameterName, StringComparison.Ordinal))
                            {
                                return true;
                            }
                        }
                    }
                }
                return false;
            }

            public ShaderPreviewScene Scene { get; }
            public int Key { get; set; }
            public int DenseSlot { get; set; }
            public ulong ShadowRevision { get; set; }
            public int PrimaryPipelineSortId { get; }
            public ShaderPreviewCull PrimaryCull { get; }
            public bool PrimaryTwoSided { get; }
            public bool IsDepthPrepassAlphaTested { get; }
            public bool HasColorBlend { get; }
            public bool HasDestinationDependentBlend { get; }
            public bool UsesStencil { get; init; }
            public float SmoothnessEstimate { get; }
            public float DecalMeshDepthBias { get; }
            public float DecalMeshViewBias { get; }
            public float DrawOrder { get; }
            public CompiledPass[] Passes { get; }
            public CompiledPass? ShadowCasterPass { get; }
            public bool HasTimeAnimatedShadowCaster { get; init; }
            public Dictionary<string, NumericsVector4>? ShadowCasterFrameValues { get; }
            public CompiledPass? ForwardAddPass { get; }
            public CompiledPass? ForwardAddSpotPass { get; init; }
            public CompiledPass? ForwardAddDirectionalPass { get; init; }
            public CompiledPass[]? AdditionalForwardAddPasses { get; init; }
            public (LightType Kind, CompiledPass Pass)[]? TypedAdditionalForwardAddPasses { get; init; }
            public CompiledPass[]? AdditionalShadowCasterPasses { get; init; }
            public CompiledPass? DepthNormalsPass { get; init; }
            public CompiledPass? DepthOnlyPass { get; init; }
            public bool HasAnyForwardAddPass =>
                ForwardAddPass != null
                || ForwardAddSpotPass != null
                || ForwardAddDirectionalPass != null
                || AdditionalForwardAddPasses is { Length: > 0 };
            public CompiledPass? HdrpDepthPass { get; init; }
            public CompiledPass? HdrpDecalBufferDepthPass { get; init; }
            public CompiledPass? HdrpDecalEmissivePass { get; init; }
            public CompiledPass? HdrpTransparentBackfacePass { get; init; }
            public CompiledPass? HdrpTransparentDepthPrepassPass { get; init; }
            public CompiledPass? HdrpTransparentDepthPostpassPass { get; init; }
            public CompiledPass? HdrpMotionVectorsPass { get; init; }
            public CompiledPass? HdrpDistortionPass { get; init; }
            public CompiledPass? UrpDepthNormalsPass { get; init; }
            public bool UrpDepthNormalsWritesRenderingLayers { get; init; }
            public CompiledPass? UrpDecalEmissivePass { get; init; }
            public CompiledPass[]? PostDeferredAddPasses { get; init; }
            public bool UrpDeferredHasShadowmask { get; init; }
            public bool UrpDeferredWritesRenderingLayers { get; init; }
            public bool Transparent { get; }
            public bool IsLinear { get; }
            public bool IsDeferredGBuffer { get; }
            public bool IsHdrpMeshDecal { get; }
            public bool IsHdrpDecalProjector { get; }
            public bool IsUrpDecalProjector { get; }
            public bool IsUrpDBufferDecalProjector { get; }
            public bool IsUrpScreenSpaceDecalProjector { get; }
            public bool IsUrpGBufferDecalProjector { get; }
            public bool IsUrpEmissiveOnlyDecalProjector { get; }
            public bool IsUrpMeshDecal { get; }
            public bool IsUrpDBufferMeshDecal { get; }
            public bool IsUrpScreenSpaceMeshDecal { get; }
            public bool IsUrpGBufferMeshDecal { get; }
            public bool IsUrpEmissiveOnlyMeshDecal { get; }
            public int UrpDBufferMrtCount { get; }
            public bool UsesUrpCameraNormals { get; }
            public bool UsesUrpScreenSpaceOcclusion { get; }
            public bool UsesUrpDBuffer { get; }
            public bool IsHdrpDistortionOnly { get; }
            public bool RequiresHeightFogController { get; }
            public bool IsUnconfiguredVolumetricFogProxy { get; }
            public bool UsesHdrpAmbientOcclusion { get; }
            public HdrpAuxiliaryTextureMask HdrpAuxiliaryTextures { get; init; }
            public HdrpShadowBufferVariants HdrpShadowVariants { get; init; }
            public Scene3DHdrpFrameSettings? HdrpDBufferSettings { get; }
            public bool RequiresHdrpDepthPrepass { get; }
            public bool CanUseSinglePassHdrpGBuffer { get; init; }
            public bool HasCameraTextures { get; }
            public CameraDepthViews DepthViews { get; }
            public bool UsesScreenSpaceShadow { get; }
            public bool UsesProbeAtlas { get; }
            public bool UsesProbeRotation { get; }
            public bool UsesDynamicPerDrawTextures { get; }
            public bool UsesPerDrawSpecCube { get; }
            public bool UsesPerDrawLightmap { get; }
            public bool UsesForwardPlusBuffers { get; }
            public bool HasAlphaTestShadowFallback { get; }
            public bool AlphaTestShadowMapEvicted { get; set; }
            public string? AlphaTestShadowTextureName { get; init; }
            public ShaderPreviewRenderer.GpuTexture AlphaTestShadowBaseMap { get; set; }
            public NumericsVector4 AlphaTestShadowUvST { get; }
            public float AlphaTestShadowCutoff { get; }
            public float AlphaTestShadowAlphaScale { get; }
            public IReadOnlySet<string> GrabTextures { get; }
            public SharedFrameValuesEntry SharedFrameValues { get; }
            public Dictionary<string, NumericsVector4> FrameValues => SharedFrameValues.Values;
            public bool HasOwnPassValues { get; }
            public List<GpuBufferHandle> OwnedConstantBuffers { get; }
            public Dictionary<string, ShaderPreviewRenderer.GpuTexture> Textures { get; } = new(StringComparer.Ordinal);
            public long LastFrameValuesId;
            public long LastShadowFrameValuesId;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMaterialSlot(int key, out int slot)
        {
            if ((uint)key < DirectTableLimit)
            {
                slot = _materialDirectSlots[key];
                return slot >= 0;
            }
            return _materialOverflowSlots.TryGetValue(key, out slot);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool TryGetMaterial(int key, out SceneMaterial material)
        {
            if (TryGetMaterialSlot(key, out int slot))
            {
                material = _denseMaterials[slot]!;
                return true;
            }
            material = null!;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private SceneMaterial GetMaterialByKey(int key)
        {
            if ((uint)key < DirectTableLimit)
            {
                int slot = _materialDirectSlots[key];
                if (slot >= 0)
                {
                    return _denseMaterials[slot]!;
                }
            }
            else if (_materialOverflowSlots.TryGetValue(key, out int slot))
            {
                return _denseMaterials[slot]!;
            }
            throw new KeyNotFoundException($"Material key {key} was not found.");
        }

        private void SetMaterialEntry(int key, SceneMaterial material)
        {
            material.Key = key;
            material.ShadowRevision = ++_shadowResourceRevision;
            if (TryGetMaterialSlot(key, out int existingSlot))
            {
                if (_denseMaterials[existingSlot] is { UsesStencil: true })
                {
                    _stencilMaterialCount = Math.Max(0, _stencilMaterialCount - 1);
                }
                if (material.UsesStencil)
                {
                    _stencilMaterialCount++;
                }
                material.DenseSlot = existingSlot;
                _denseMaterials[existingSlot] = material;
                return;
            }

            int slot = _freeMaterialSlots.Count > 0 ? _freeMaterialSlots.Pop() : _materialSlotHighWater++;
            if (slot >= _denseMaterials.Length)
            {
                Array.Resize(ref _denseMaterials, _denseMaterials.Length * 2);
            }
            material.DenseSlot = slot;
            _denseMaterials[slot] = material;
            if (material.UsesStencil)
            {
                _stencilMaterialCount++;
            }
            if ((uint)key < DirectTableLimit)
            {
                _materialDirectSlots[key] = slot;
            }
            else
            {
                _materialOverflowSlots[key] = slot;
            }
            _materialCount++;
        }

        private bool RemoveMaterialEntry(int key, out SceneMaterial previous)
        {
            int slot;
            if ((uint)key < DirectTableLimit)
            {
                slot = _materialDirectSlots[key];
                if (slot < 0)
                {
                    previous = null!;
                    return false;
                }
                _materialDirectSlots[key] = -1;
            }
            else if (!_materialOverflowSlots.Remove(key, out slot))
            {
                previous = null!;
                return false;
            }

            previous = _denseMaterials[slot]!;
            if (previous.UsesStencil)
            {
                _stencilMaterialCount = Math.Max(0, _stencilMaterialCount - 1);
            }
            _denseMaterials[slot] = null;
            _freeMaterialSlots.Push(slot);
            _materialCount--;
            _shadowResourceRevision++;
            return true;
        }

        public bool HasMaterial(int key) => TryGetMaterialSlot(key, out _);

        public bool HasMesh(int key) => TryGetMeshSlot(key, out _);

        internal bool UsesProbeRotation(int key) => TryGetMaterial(key, out var mat) && mat.UsesProbeRotation;

        internal bool IsMaterialTransparent(int key) => TryGetMaterial(key, out var mat) && mat.Transparent;

        private int GetDrawRenderQueue(in Scene3DShaderDraw draw)
        {
            if (draw.HeightFog != null) return draw.HeightFog.RenderQueue;
            if (draw.IsFallbackPbr)
            {
                return TryGetFallbackMaterial(draw.MaterialKey, out var fb) ? fb.RenderQueue : 3000;
            }
            return TryGetMaterial(draw.MaterialKey, out var mat) ? mat.Scene.RenderQueue : 3000;
        }

        public void AddMaterial(int key, ShaderPreviewScene scene) =>
            AddMaterialCore(key, scene, allowScreenQuad: false);

        private void AddMaterialCore(int key, ShaderPreviewScene scene, bool allowScreenQuad)
        {
            ArgumentNullException.ThrowIfNull(scene);
            ObjectDisposedException.ThrowIf(_disposed, this);

            bool isSrp = scene.UniversalPipeline || scene.PipelineKind != RenderPipelineKind.BuiltIn;
            if (scene.ImageEffect != null || scene.StereoLayout != null
                || scene.DepthBlitSamples != 0 || scene.NoiseSettings != null
                || scene.LightingPass != BuiltInLightingPass.None)
            {
                throw new NotSupportedException("the shader needs camera or post-processing inputs");
            }

            if (scene.Geometry is not (ShaderPreviewGeometry.Sphere or ShaderPreviewGeometry.Plane
                or ShaderPreviewGeometry.Terrain or ShaderPreviewGeometry.Particles
                or ShaderPreviewGeometry.Skybox)
                && !(allowScreenQuad && scene.Geometry == ShaderPreviewGeometry.ScreenQuad))
            {
                throw new NotSupportedException($"the shader draws {scene.Geometry} geometry");
            }

            if (!TryExtractSceneDraws(scene, out var draws, out var grabTextures, out bool isDeferredGBuffer, out var deferredAddDraws, out string extractReason))
            {
                throw new NotSupportedException(extractReason);
            }

            bool isLinear = scene.LinearColorSpace;
            // Terrain paints extra layers additively over a surface that already wrote depth.
            bool isTerrainAddOnly = draws.All(static d => d.IsTerrainLayerAddPass);
            bool blendedSurface = draws.Any(static d => !d.IsTerrainLayerAddPass && HasColorBlending(d.Pass.State));
            bool transparent = !isDeferredGBuffer && !isTerrainAddOnly && (blendedSurface || scene.RenderQueue > 2500 || grabTextures.Count > 0);
            var sharedFrameValues = GetOrCreateSharedFrameValues(isLinear, scene.CameraTextures, grabTextures);
            var frameValues = sharedFrameValues.Values;
            _probeFrameValuesScratch.Clear();
            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
            var ownedConstantBuffers = new List<GpuBufferHandle>();
            var compiledPasses = new CompiledPass[draws.Count];
            var materialTextures = new Dictionary<string, ShaderPreviewRenderer.GpuTexture>(StringComparer.Ordinal);
            bool usesScreenSpaceShadow = false;
            CompiledPass? hdrpDepthPass = null;
            CompiledPass? hdrpDecalBufferDepthPass = null;
            CompiledPass? hdrpDecalEmissivePass = null;
            CompiledPass? hdrpTransparentBackfacePass = null;
            CompiledPass? hdrpTransparentDepthPrepassPass = null;
            CompiledPass? hdrpTransparentDepthPostpassPass = null;
            CompiledPass? hdrpMotionVectorsPass = null;
            CompiledPass? hdrpDistortionPass = null;
            CompiledPass? urpDepthNormalsPass = null;
            bool urpDepthNormalsWritesRenderingLayers = false;
            CompiledPass? urpDecalEmissivePass = null;
            List<CompiledPass>? postDeferredAddPasses = null;
            bool urpDeferredHasShadowmask = false;
            bool urpDeferredWritesRenderingLayers = false;
            CompiledPass? shadowCasterPass = null;
            Dictionary<string, NumericsVector4>? shadowCasterFrameValues = null;
            CompiledPass? forwardAddPass = null;
            CompiledPass? forwardAddSpotPass = null;
            CompiledPass? forwardAddDirectionalPass = null;
            List<CompiledPass>? additionalForwardAddPasses = null;
            List<(LightType Kind, CompiledPass Pass)>? typedAdditionalForwardAddPasses = null;
            List<CompiledPass>? additionalShadowCasterPasses = null;
            CompiledPass? depthNormalsPass = null;
            CompiledPass? depthOnlyPass = null;
            PreviewTextureFormat[]? targetFormats;
            if (isDeferredGBuffer)
            {
                if (scene.HdrpSettings is { LightLayers: true })
                {
                    targetFormats = HdrpLightLayerFormats;
                }
                else if (scene.PipelineKind == RenderPipelineKind.Urp)
                {
                    ResolveUrpGBufferTargets(draws, out urpDeferredHasShadowmask, out urpDeferredWritesRenderingLayers, out targetFormats);
                }
                else
                {
                    targetFormats = SceneGBufferFormats;
                }
            }
            else if (scene.IsHdrpDistortionOnly)
            {
                targetFormats = HdrpDistortionFormats;
            }
            else if (scene.PipelineKind == RenderPipelineKind.Urp
                && (draws[0].Pass.LightMode.Equals("DecalGBufferProjector", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("UniversalDecalGBufferProjector", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("DecalGBufferMesh", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("UniversalDecalGBufferMesh", StringComparison.OrdinalIgnoreCase)))
            {
                targetFormats = SceneGBufferFormats;
            }
            else if (scene.PipelineKind == RenderPipelineKind.Urp
                && (draws[0].Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("UniversalDecalDBufferProjector", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                    || draws[0].Pass.LightMode.Equals("UniversalDecalDBufferMesh", StringComparison.OrdinalIgnoreCase)))
            {
                int surfaceData = ComputeUrpDBufferSurfaceDataFromDraws(draws, scene.UrpSettings);
                targetFormats = surfaceData switch
                {
                    2 => UrpDBuffer3Formats,
                    1 => UrpDBuffer2Formats,
                    _ => UrpDBuffer1Formats
                };
            }
            else if (draws[0].Pass.LightMode.Equals("DBufferMesh", StringComparison.OrdinalIgnoreCase)
                || draws[0].Pass.LightMode.Equals("DBufferProjector", StringComparison.OrdinalIgnoreCase))
            {
                targetFormats = scene.HdrpSettings is { DecalBufferCount: 3 or 4 } hdrp
                    ? DecalFormats(hdrp)
                    : draws[0].Pass.State.ColorTargetBlends?.Count == 3 ? Decal3 : Decal4;
            }
            else
            {
                targetFormats = null;
            }

            bool materialCommitted = false;
            _inAddMaterialDepth++;
            try
            {
                using (_device.EnterContextScope())
                {
                    for (int drawIndex = 0; drawIndex < draws.Count; drawIndex++)
                        compiledPasses[drawIndex] = CompileCameraPass(draws[drawIndex], depthOnly: false);
                    if (scene.IsHdrpDistortionOnly)
                    {
                        hdrpDistortionPass = compiledPasses[0];
                    }
                    else if (scene.HdrpDistortionDraw is { } distortionDraw)
                    {
                        try
                        {
                            hdrpDistortionPass = CompileCameraPass(distortionDraw, depthOnly: false, targetFormatsOverride: HdrpDistortionFormats, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            hdrpDistortionPass = null;
                        }
                    }
                    if (scene.HdrpDepthDraw is { } depthDraw)
                        hdrpDepthPass = CompileCameraPass(depthDraw, depthOnly: true);
                    if (scene.HdrpDecalBufferDepthDraw is { } decalDepthDraw)
                    {
                        try
                        {
                            hdrpDecalBufferDepthPass = CompileCameraPass(decalDepthDraw, depthOnly: false, targetFormatsOverride: HdrpDecalPrepassFormats, forceColorWriteMask: true, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            hdrpDecalBufferDepthPass = null;
                        }
                    }
                    if (scene.HdrpDecalEmissiveDraw is { } decalEmissiveDraw)
                    {
                        try
                        {
                            hdrpDecalEmissivePass = CompileCameraPass(decalEmissiveDraw, depthOnly: false, targetFormatsOverride: null, clearTargetFormats: true, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            hdrpDecalEmissivePass = null;
                        }
                    }
                    if (scene.HdrpTransparentBackfaceDraw is { } transBackDraw)
                    {
                        try
                        {
                            hdrpTransparentBackfacePass = CompileCameraPass(transBackDraw, depthOnly: false, targetFormatsOverride: null, clearTargetFormats: true, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            hdrpTransparentBackfacePass = null;
                        }
                    }
                    if (scene.HdrpTransparentDepthPrepassDraw is { } transDepthPreDraw)
                    {
                        try
                        {
                            hdrpTransparentDepthPrepassPass = CompileCameraPass(transDepthPreDraw, depthOnly: true, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            hdrpTransparentDepthPrepassPass = null;
                        }
                    }
                    if (scene.HdrpTransparentDepthPostpassDraw is { } transDepthPostDraw)
                    {
                        try
                        {
                            hdrpTransparentDepthPostpassPass = CompileCameraPass(transDepthPostDraw, depthOnly: true, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            hdrpTransparentDepthPostpassPass = null;
                        }
                    }
                    if (scene.HdrpMotionVectorsDraw is { } motionVecDraw)
                    {
                        try
                        {
                            hdrpMotionVectorsPass = CompileCameraPass(motionVecDraw, depthOnly: false, targetFormatsOverride: HdrpMotionVectorsFormats, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            hdrpMotionVectorsPass = null;
                        }
                    }
                    if (scene.UrpDepthNormalsDraw is { } urpDepthNormalsDraw)
                    {
                        try
                        {
                            urpDepthNormalsWritesRenderingLayers =
                                urpDepthNormalsDraw.Pass.Keywords.Contains("_WRITE_RENDERING_LAYERS", StringComparer.Ordinal)
                                && (!TryCountDxbcColorTargets(urpDepthNormalsDraw.Pass.Fragment?.Bytecode, out int dnTargets) || dnTargets >= 2);
                            var dnFormats = urpDepthNormalsWritesRenderingLayers
                                ? UrpDepthNormalsWithLayersFormats
                                : UrpDepthNormalsFormats;
                            urpDepthNormalsPass = CompileCameraPass(urpDepthNormalsDraw, depthOnly: false, targetFormatsOverride: dnFormats, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            urpDepthNormalsPass = null;
                            urpDepthNormalsWritesRenderingLayers = false;
                        }
                    }
                    if (deferredAddDraws is { Count: > 0 })
                    {
                        for (int dai = 0; dai < deferredAddDraws.Count; dai++)
                        {
                            try
                            {
                                var compiledAdd = CompileCameraPass(deferredAddDraws[dai], depthOnly: false, clearTargetFormats: true, deferPipelineCreation: true);
                                (postDeferredAddPasses ??= []).Add(compiledAdd);
                            }
                            catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                            {
                                Logger.Warning($"URP deferred add pass '{deferredAddDraws[dai].Pass.PassName}' skipped: {ex.Message}");
                            }
                        }
                    }
                    if (scene.UrpDecalEmissiveDraw is { } urpDecalEmissiveDraw)
                    {
                        try
                        {
                            urpDecalEmissivePass = CompileCameraPass(urpDecalEmissiveDraw, depthOnly: false, targetFormatsOverride: null, clearTargetFormats: true, deferPipelineCreation: true);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            urpDecalEmissivePass = null;
                        }
                    }

                    CompiledPass CompileCameraPass(ShaderPreviewDraw draw, bool depthOnly, PreviewTextureFormat[]? targetFormatsOverride = null, bool forceColorWriteMask = false, bool clearTargetFormats = false, bool deferPipelineCreation = false, bool trackScreenSpaceShadow = true)
                    {
                        if ((!isDeferredGBuffer && draw.Output != null) || draw.Inputs?.Count > 0 || draw.ComputeBuffers?.Count > 0
                            || (draw.Geometry != null && !(allowScreenQuad && draw.Geometry == ShaderPreviewGeometry.ScreenQuad))
                            || draw.Viewport != null
                            || (draw.ProceduralVertexCount != 0 && !allowScreenQuad)
                            || draw.Billboard != null
                            || draw.PointPass != ShaderPreviewPointPass.None || draw.SkyboxSide >= 0)
                        {
                            throw new NotSupportedException($"pass '{draw.Pass.PassName}' needs a special preview setup");
                        }

                        if (HasUnsupportedScenePassVariant(draw.Pass, out string variantReason))
                        {
                            throw new NotSupportedException(variantReason);
                        }

                        if (trackScreenSpaceShadow)
                        {
                            if (!isSrp && draw.Pass.Keywords.Contains("SHADOWS_SCREEN", StringComparer.Ordinal))
                            {
                                usesScreenSpaceShadow = true;
                            }
                            else if (isSrp && draw.Pass.Keywords.Contains("_MAIN_LIGHT_SHADOWS_SCREEN", StringComparer.Ordinal))
                            {
                                usesScreenSpaceShadow = true;
                            }
                        }

                        bool isForwardBase = draw.Pass.LightMode.Equals("ForwardBase", StringComparison.OrdinalIgnoreCase);
                        var effectiveFormats = clearTargetFormats ? null : (targetFormatsOverride != null || forceColorWriteMask ? targetFormatsOverride : targetFormats);
                        if (forceColorWriteMask && draw.Pass.State.ColorMask == 0)
                        {
                            draw = draw with { Pass = draw.Pass with { State = draw.Pass.State with { ColorMask = 15, Blend = false } } };
                        }
                        if (!depthOnly && _device is OpenGlPreviewDevice gl &&
                            draw.Pass.ShaderName == HdrpTerrainLit.ShaderName)
                            draw = PrepareTerrainLayerTextures(gl, scene, draw, grabTextures, materialTextures);
                        var gpu = depthOnly
                            ? GetDepthPassMeta(draw.Pass)
                            : deferPipelineCreation
                                ? GetPassDeferred(draw.Pass, effectiveFormats)
                                : GetPass(draw.Pass, effectiveFormats);
                        Dictionary<string, NumericsVector4>? ownValuesTarget = null;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveFrameValues = frameValues;
                        IReadOnlyDictionary<string, NumericsVector4> effectiveProbeValues = _probeFrameValuesScratch;
                        if (draw.Values is { Count: > 0 } ownValues)
                        {
                            ownValuesTarget = new Dictionary<string, NumericsVector4>(_probeFrameValuesScratch, StringComparer.Ordinal);
                            foreach (var (vName, vVal) in ownValues)
                            {
                                ownValuesTarget[vName] = vVal;
                            }
                            effectiveFrameValues = ownValuesTarget;
                            effectiveProbeValues = ownValuesTarget;
                        }

                        var frameDraw = draw with { Values = effectiveFrameValues };
                        var probeDraw = draw with { Values = effectiveProbeValues, Matrices = IdentityObjectMatrices };

                        var compiledVertex = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Vertex,
                            gpu.UnusedVertexParameter,
                            gpu.VertexStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase,
                            grabTextures: grabTextures,
                            stageKind: ShaderPreviewProgramKind.Vertex,
                            passDomain: PerFramePassDomain.MainCamera,
                            isLinear: isLinear);
                        var compiledFragment = CompileStage(
                            scene,
                            draw,
                            probeDraw,
                            draw.Pass.Fragment,
                            unusedVertexParameter: null,
                            gpu.FragmentStructuredDecls,
                            isSrp,
                            materialTextures,
                            ownedConstantBuffers,
                            isForwardBase,
                            grabTextures: grabTextures,
                            stageKind: ShaderPreviewProgramKind.Pixel,
                            passDomain: PerFramePassDomain.MainCamera,
                            isLinear: isLinear);
                        var compiledGeometry = draw.Pass.Geometry != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Geometry, null, gpu.GeometryStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;
                        var compiledHull = draw.Pass.Hull != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Hull, null, gpu.HullStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;
                        var compiledDomain = draw.Pass.Domain != null
                            ? CompileStage(scene, draw, probeDraw, draw.Pass.Domain, null, gpu.DomainStructuredDecls, isSrp, materialTextures, ownedConstantBuffers, isForwardBase, grabTextures: grabTextures, stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                            : null;

                        var mainPass = new CompiledPass(
                            draw,
                            frameDraw,
                            ownValuesTarget,
                            gpu,
                            compiledVertex,
                            compiledFragment,
                            compiledGeometry,
                            compiledHull,
                            compiledDomain);

                        if (!transparent
                            && !scene.IsHdrpDistortionOnly
                            && targetFormatsOverride != HdrpDistortionFormats)
                        {
                            CompiledPass? compiledInst = null;
                            if (draw.InstancedPass is { } rawInstPass
                                && !HasUnsupportedScenePassVariant(rawInstPass, out _))
                            {
                                var instPassToCompile = forceColorWriteMask && rawInstPass.State.ColorMask == 0
                                    ? rawInstPass with { State = rawInstPass.State with { ColorMask = 15, Blend = false } }
                                    : rawInstPass;
                                compiledInst = TryCompileInstancedCompanionPass(
                                    scene,
                                    draw,
                                    instPassToCompile,
                                    ownValuesTarget,
                                    effectiveFrameValues,
                                    effectiveProbeValues,
                                    materialTextures,
                                    ownedConstantBuffers,
                                    isSrp,
                                    isForwardBase,
                                    isForwardAdd: false,
                                    isLinear,
                                    depthOnly,
                                    effectiveFormats,
                                    grabTextures,
                                    PerFramePassDomain.MainCamera);
                            }

                            if (compiledInst == null
                                && !draw.Pass.LightMode.Equals("MotionVectors", StringComparison.OrdinalIgnoreCase)
                                && TrySynthesizeInstancedPass(
                                    draw.Pass,
                                    isSrp,
                                    isForwardBase,
                                    isForwardAdd: false,
                                    allowSoft: scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline,
                                    out var synthInstPass))
                            {
                                compiledInst = TryCompileInstancedCompanionPass(
                                    scene,
                                    draw,
                                    synthInstPass,
                                    ownValuesTarget,
                                    effectiveFrameValues,
                                    effectiveProbeValues,
                                    materialTextures,
                                    ownedConstantBuffers,
                                    isSrp,
                                    isForwardBase,
                                    isForwardAdd: false,
                                    isLinear,
                                    depthOnly,
                                    effectiveFormats,
                                    grabTextures,
                                    PerFramePassDomain.MainCamera);
                            }

                            mainPass.InstancedPass = compiledInst;
                        }

                        return mainPass;
                    }

                    // Optional real ShadowCasterDraw pass compilation (best-effort; falls back to built-in ShadowCaster if unsupported).
                    if (scene.ShadowCasterDraw is { } rawShadowDraw
                        && !HasUnsupportedScenePassVariant(rawShadowDraw.Pass, out _))
                    {
                        var shadowCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, Array.Empty<string>(), isLinear, ShadowMapSize, ShadowMapSize, 0.5f, 1000f, sceneLighting: null);
                            var scFrameValues = scene.PipelineKind == RenderPipelineKind.Hdrp
                                ? _sharedHdrpShadowCasterFrameValues
                                : _sharedShadowCasterFrameValues;
                            var shadowFrameDraw = rawShadowDraw with { Values = scFrameValues };
                            var shadowProbeDraw = rawShadowDraw with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var shadowGpu = GetDepthPassMeta(rawShadowDraw.Pass);
                            var sv = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Vertex,
                                shadowGpu.UnusedVertexParameter, shadowGpu.VertexStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sf = CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Fragment,
                                null, shadowGpu.FragmentStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sg = rawShadowDraw.Pass.Geometry != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Geometry, null, shadowGpu.GeometryStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sh = rawShadowDraw.Pass.Hull != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Hull, null, shadowGpu.HullStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sd = rawShadowDraw.Pass.Domain != null
                                ? CompileStage(scene, rawShadowDraw, shadowProbeDraw, rawShadowDraw.Pass.Domain, null, shadowGpu.DomainStructuredDecls, isSrp, materialTextures, shadowCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            shadowCasterPass = new CompiledPass(rawShadowDraw, shadowFrameDraw, null, shadowGpu, sv, sf, sg, sh, sd);
                            CompiledPass? compiledInstShadow = null;
                            if (rawShadowDraw.InstancedPass is { } rawInstShadow
                                && !HasUnsupportedScenePassVariant(rawInstShadow, out _))
                            {
                                compiledInstShadow = TryCompileInstancedCompanionPass(
                                    scene,
                                    rawShadowDraw,
                                    rawInstShadow,
                                    ownValuesTarget: null,
                                    scFrameValues,
                                    _probeFrameValuesScratch,
                                    materialTextures,
                                    shadowCbs,
                                    isSrp,
                                    isForwardBase: false,
                                    isForwardAdd: false,
                                    isLinear,
                                    depthOnly: true,
                                    effectiveFormats: null,
                                    grabTextures: null,
                                    PerFramePassDomain.ShadowCaster);
                            }
                            if (compiledInstShadow == null
                                && TrySynthesizeInstancedPass(
                                    rawShadowDraw.Pass,
                                    isSrp,
                                    isForwardBase: false,
                                    isForwardAdd: false,
                                    allowSoft: scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline,
                                    out var synthShadowPass))
                            {
                                compiledInstShadow = TryCompileInstancedCompanionPass(
                                    scene,
                                    rawShadowDraw,
                                    synthShadowPass,
                                    ownValuesTarget: null,
                                    scFrameValues,
                                    _probeFrameValuesScratch,
                                    materialTextures,
                                    shadowCbs,
                                    isSrp,
                                    isForwardBase: false,
                                    isForwardAdd: false,
                                    isLinear,
                                    depthOnly: true,
                                    effectiveFormats: null,
                                    grabTextures: null,
                                    PerFramePassDomain.ShadowCaster);
                            }
                            shadowCasterPass.InstancedPass = compiledInstShadow;
                            shadowCasterFrameValues = scFrameValues;
                            ownedConstantBuffers.AddRange(shadowCbs);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            foreach (var cb in shadowCbs) ReleaseBuffer(cb);
                            shadowCasterPass = null;
                            shadowCasterFrameValues = null;
                        }
                    }

                    CompiledPass? TryCompileBuiltInForwardAdd(ShaderPreviewDraw? rawAdd)
                    {
                        if (isSrp || rawAdd is not { } addDraw || HasUnsupportedScenePassVariant(addDraw.Pass, out _))
                        {
                            return null;
                        }
                        var addCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, sharedFrameValues.CameraAndGrabTextures, isLinear,
                                ProbeTargetSize, ProbeTargetSize, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far, sceneLighting: null);
                            var addFrameDraw = addDraw with { Values = frameValues };
                            var addProbeDraw = addDraw with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var addGpu = GetPassDeferred(addDraw.Pass);
                            var av = CompileStage(scene, addDraw, addProbeDraw, addDraw.Pass.Vertex,
                                addGpu.UnusedVertexParameter, addGpu.VertexStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                            var af = CompileStage(scene, addDraw, addProbeDraw, addDraw.Pass.Fragment,
                                null, addGpu.FragmentStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear);
                            var ag = addDraw.Pass.Geometry != null
                                ? CompileStage(scene, addDraw, addProbeDraw, addDraw.Pass.Geometry, null, addGpu.GeometryStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var ah = addDraw.Pass.Hull != null
                                ? CompileStage(scene, addDraw, addProbeDraw, addDraw.Pass.Hull, null, addGpu.HullStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var ad = addDraw.Pass.Domain != null
                                ? CompileStage(scene, addDraw, addProbeDraw, addDraw.Pass.Domain, null, addGpu.DomainStructuredDecls, isSrp: false, materialTextures, addCbs, isForwardBase: false, isForwardAdd: true, grabTextures: grabTextures,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.MainCamera, isLinear: isLinear)
                                : null;
                            var compiledAdd = new CompiledPass(addDraw, addFrameDraw, null, addGpu, av, af, ag, ah, ad);
                            CompiledPass? compiledInstAdd = null;
                            if (addDraw.InstancedPass is { } rawInstAdd
                                && !HasUnsupportedScenePassVariant(rawInstAdd, out _))
                            {
                                compiledInstAdd = TryCompileInstancedCompanionPass(
                                    scene,
                                    addDraw,
                                    rawInstAdd,
                                    ownValuesTarget: null,
                                    frameValues,
                                    _probeFrameValuesScratch,
                                    materialTextures,
                                    addCbs,
                                    isSrp: false,
                                    isForwardBase: false,
                                    isForwardAdd: true,
                                    isLinear,
                                    depthOnly: false,
                                    effectiveFormats: null,
                                    grabTextures: grabTextures,
                                    PerFramePassDomain.MainCamera);
                            }
                            if (compiledInstAdd == null
                                && TrySynthesizeInstancedPass(
                                    addDraw.Pass,
                                    isSrp: false,
                                    isForwardBase: false,
                                    isForwardAdd: true,
                                    allowSoft: scene.PipelineProvider?.AllowSoftUniformFallbacks == true || scene.UniversalPipeline,
                                    out var synthAddPass))
                            {
                                compiledInstAdd = TryCompileInstancedCompanionPass(
                                    scene,
                                    addDraw,
                                    synthAddPass,
                                    ownValuesTarget: null,
                                    frameValues,
                                    _probeFrameValuesScratch,
                                    materialTextures,
                                    addCbs,
                                    isSrp: false,
                                    isForwardBase: false,
                                    isForwardAdd: true,
                                    isLinear,
                                    depthOnly: false,
                                    effectiveFormats: null,
                                    grabTextures: grabTextures,
                                    PerFramePassDomain.MainCamera);
                            }
                            compiledAdd.InstancedPass = compiledInstAdd;
                            ownedConstantBuffers.AddRange(addCbs);
                            return compiledAdd;
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            foreach (var cb in addCbs) ReleaseBuffer(cb);
                            return null;
                        }
                    }

                    CompiledPass? TryCompileAuxiliaryShadowCaster(ShaderPreviewDraw rawExtraShadow)
                    {
                        if (HasUnsupportedScenePassVariant(rawExtraShadow.Pass, out _))
                        {
                            return null;
                        }
                        var scCbs = new List<GpuBufferHandle>();
                        try
                        {
                            _probeFrameValuesScratch.Clear();
                            PopulateLegacyFrameValuesFromNames(_probeFrameValuesScratch, Array.Empty<string>(), isLinear, ShadowMapSize, ShadowMapSize, 0.5f, 1000f, sceneLighting: null);
                            var scValues = scene.PipelineKind == RenderPipelineKind.Hdrp
                                ? _sharedHdrpShadowCasterFrameValues
                                : _sharedShadowCasterFrameValues;
                            var scFrameDraw = rawExtraShadow with { Values = scValues };
                            var scProbeDraw = rawExtraShadow with { Values = _probeFrameValuesScratch, Matrices = IdentityObjectMatrices };
                            var scGpu = GetDepthPassMeta(rawExtraShadow.Pass);
                            var sv = CompileStage(scene, rawExtraShadow, scProbeDraw, rawExtraShadow.Pass.Vertex,
                                scGpu.UnusedVertexParameter, scGpu.VertexStructuredDecls, isSrp, materialTextures, scCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Vertex, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sf = CompileStage(scene, rawExtraShadow, scProbeDraw, rawExtraShadow.Pass.Fragment,
                                null, scGpu.FragmentStructuredDecls, isSrp, materialTextures, scCbs, isForwardBase: false,
                                stageKind: ShaderPreviewProgramKind.Pixel, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear);
                            var sg = rawExtraShadow.Pass.Geometry != null
                                ? CompileStage(scene, rawExtraShadow, scProbeDraw, rawExtraShadow.Pass.Geometry, null, scGpu.GeometryStructuredDecls, isSrp, materialTextures, scCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Geometry, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sh = rawExtraShadow.Pass.Hull != null
                                ? CompileStage(scene, rawExtraShadow, scProbeDraw, rawExtraShadow.Pass.Hull, null, scGpu.HullStructuredDecls, isSrp, materialTextures, scCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Hull, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var sd = rawExtraShadow.Pass.Domain != null
                                ? CompileStage(scene, rawExtraShadow, scProbeDraw, rawExtraShadow.Pass.Domain, null, scGpu.DomainStructuredDecls, isSrp, materialTextures, scCbs, isForwardBase: false,
                                    stageKind: ShaderPreviewProgramKind.Domain, passDomain: PerFramePassDomain.ShadowCaster, isLinear: isLinear)
                                : null;
                            var compiled = new CompiledPass(rawExtraShadow, scFrameDraw, null, scGpu, sv, sf, sg, sh, sd);
                            ownedConstantBuffers.AddRange(scCbs);
                            return compiled;
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            foreach (var cb in scCbs) ReleaseBuffer(cb);
                            return null;
                        }
                    }

                    forwardAddPass = TryCompileBuiltInForwardAdd(scene.ForwardAddDraw);
                    forwardAddSpotPass = TryCompileBuiltInForwardAdd(scene.ForwardAddSpotDraw);
                    forwardAddDirectionalPass = TryCompileBuiltInForwardAdd(scene.ForwardAddDirectionalDraw);
                    if (!isSrp && scene.TypedAdditionalForwardAddDraws is { Count: > 0 } typedExtraAddDraws)
                    {
                        for (int ai = 0; ai < typedExtraAddDraws.Count; ai++)
                        {
                            var entry = typedExtraAddDraws[ai];
                            if (TryCompileBuiltInForwardAdd(entry.Draw) is { } compiledExtraAdd)
                            {
                                (additionalForwardAddPasses ??= []).Add(compiledExtraAdd);
                                (typedAdditionalForwardAddPasses ??= []).Add((entry.Kind, compiledExtraAdd));
                            }
                        }
                    }
                    else if (!isSrp && scene.AdditionalForwardAddDraws is { Count: > 0 } extraAddDraws)
                    {
                        for (int ai = 0; ai < extraAddDraws.Count; ai++)
                        {
                            if (TryCompileBuiltInForwardAdd(extraAddDraws[ai]) is { } compiledExtraAdd)
                            {
                                (additionalForwardAddPasses ??= []).Add(compiledExtraAdd);
                            }
                        }
                    }
                    if (scene.AdditionalShadowCasterDraws is { Count: > 0 } extraShadowDraws)
                    {
                        for (int si = 0; si < extraShadowDraws.Count; si++)
                        {
                            if (TryCompileAuxiliaryShadowCaster(extraShadowDraws[si]) is { } compiledExtraShadow)
                            {
                                (additionalShadowCasterPasses ??= []).Add(compiledExtraShadow);
                            }
                        }
                    }
                    if (scene.DepthOnlyDraw is { } rawDepthOnlyDraw)
                    {
                        try
                        {
                            depthOnlyPass = CompileCameraPass(rawDepthOnlyDraw, depthOnly: true, trackScreenSpaceShadow: false);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            depthOnlyPass = null;
                        }
                    }
                    if (scene.DepthNormalsDraw is { } rawDepthNormalsDraw)
                    {
                        try
                        {
                            depthNormalsPass = CompileCameraPass(rawDepthNormalsDraw, depthOnly: false, targetFormatsOverride: UrpDepthNormalsFormats, deferPipelineCreation: true, trackScreenSpaceShadow: false);
                        }
                        catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                        {
                            depthNormalsPass = null;
                        }
                    }

                    bool hadPreviousMaterial = TryGetMaterial(key, out var previousMaterial);
                    // Detect cutout fallback metadata for built-in/URP/HDRP shadow casters if ShadowCasterPass is unavailable.
                    bool hdrpAlphaTest = scene.Values.TryGetValue("_AlphaCutoffEnable", out var acEnVal) && acEnVal.X > 0.5f;
                    bool hasAlphaTest = draws.Any(static d =>
                        d.Pass.Keywords.Contains("_ALPHATEST_ON", StringComparer.Ordinal))
                        || scene.RenderQueue is >= 2450 and < 2500
                        || (scene.Values.TryGetValue("_Mode", out var modeVal) && MathF.Abs(modeVal.X - 1f) < 0.01f)
                        || hdrpAlphaTest;
                    ShaderPreviewRenderer.GpuTexture alphaTestTex = default;
                    string? alphaTestTexName = null;
                    var alphaTestUvSt = new NumericsVector4(1f, 1f, 0f, 0f);
                    float alphaTestCutoff = 0.5f;
                    float alphaTestAlphaScale = 1f;
                    if (hasAlphaTest)
                    {
                        if (scene.PipelineKind == RenderPipelineKind.Hdrp && materialTextures.TryGetValue("_BaseColorMap", out var baseColorMapTex))
                        {
                            alphaTestTex = baseColorMapTex;
                            alphaTestTexName = "_BaseColorMap";
                            if (scene.Values.TryGetValue("_BaseColorMap_ST", out var st)) alphaTestUvSt = st;
                        }
                        else if (materialTextures.TryGetValue("_BaseMap", out var baseMapTex))
                        {
                            alphaTestTex = baseMapTex;
                            alphaTestTexName = "_BaseMap";
                            if (scene.Values.TryGetValue("_BaseMap_ST", out var st)) alphaTestUvSt = st;
                        }
                        else if (materialTextures.TryGetValue("_BaseColorMap", out var fallbackBaseColorMapTex))
                        {
                            alphaTestTex = fallbackBaseColorMapTex;
                            alphaTestTexName = "_BaseColorMap";
                            if (scene.Values.TryGetValue("_BaseColorMap_ST", out var st)) alphaTestUvSt = st;
                        }
                        else if (materialTextures.TryGetValue("_MainTex", out var mainTex))
                        {
                            alphaTestTex = mainTex;
                            alphaTestTexName = "_MainTex";
                            if (scene.Values.TryGetValue("_MainTex_ST", out var st)) alphaTestUvSt = st;
                        }

                        bool useHdrpCutoff = scene.PipelineKind == RenderPipelineKind.Hdrp || hdrpAlphaTest;
                        if (useHdrpCutoff
                            && scene.Values.TryGetValue("_UseShadowThreshold", out var useShCut) && useShCut.X > 0.5f
                            && scene.Values.TryGetValue("_AlphaCutoffShadow", out var shCut))
                        {
                            alphaTestCutoff = Math.Clamp(shCut.X, 0f, 1f);
                        }
                        else if (useHdrpCutoff && scene.Values.TryGetValue("_AlphaCutoff", out var hdrpCut))
                        {
                            alphaTestCutoff = Math.Clamp(hdrpCut.X, 0f, 1f);
                        }
                        else if (scene.Values.TryGetValue("_Cutoff", out var cut))
                        {
                            alphaTestCutoff = Math.Clamp(cut.X, 0f, 1f);
                        }
                        else if (scene.Values.TryGetValue("_AlphaCutoff", out var fallbackCut))
                        {
                            alphaTestCutoff = Math.Clamp(fallbackCut.X, 0f, 1f);
                        }

                        if (scene.Values.TryGetValue("_BaseColor", out var bc) && bc.W > 0f) alphaTestAlphaScale = bc.W;
                        else if (scene.Values.TryGetValue("_Color", out var c) && c.W > 0f) alphaTestAlphaScale = c.W;
                    }

                    var strippedScene = StripUploadedTexturePixels(scene);
                    bool requiresHdrpDepthPrepass = strippedScene.PipelineKind == RenderPipelineKind.Hdrp
                        && compiledPasses.Any(static p => p.Operation.Pass.State.ZTest == ShaderPreviewDepth.Equal);
                    var material = new SceneMaterial(
                        strippedScene,
                        compiledPasses,
                        shadowCasterPass,
                        shadowCasterFrameValues,
                        forwardAddPass,
                        transparent,
                        isLinear,
                        isDeferredGBuffer,
                        usesScreenSpaceShadow,
                        hasAlphaTest,
                        alphaTestTex,
                        alphaTestUvSt,
                        alphaTestCutoff,
                        alphaTestAlphaScale,
                        grabTextures,
                        sharedFrameValues,
                        ownedConstantBuffers)
                    {
                        ForwardAddSpotPass = forwardAddSpotPass,
                        ForwardAddDirectionalPass = forwardAddDirectionalPass,
                        AdditionalForwardAddPasses = additionalForwardAddPasses?.ToArray(),
                        TypedAdditionalForwardAddPasses = typedAdditionalForwardAddPasses?.ToArray(),
                        AdditionalShadowCasterPasses = additionalShadowCasterPasses?.ToArray(),
                        HasTimeAnimatedShadowCaster = SceneMaterial.ComputeHasTimeAnimatedShadowCaster(
                            strippedScene.IsAnimated,
                            shadowCasterPass,
                            additionalShadowCasterPasses),
                        AlphaTestShadowTextureName = alphaTestTexName,
                        DepthNormalsPass = depthNormalsPass,
                        DepthOnlyPass = depthOnlyPass,
                        HdrpDepthPass = hdrpDepthPass,
                        HdrpDecalBufferDepthPass = hdrpDecalBufferDepthPass,
                        HdrpDecalEmissivePass = hdrpDecalEmissivePass,
                        HdrpTransparentBackfacePass = hdrpTransparentBackfacePass,
                        HdrpTransparentDepthPrepassPass = hdrpTransparentDepthPrepassPass,
                        HdrpTransparentDepthPostpassPass = hdrpTransparentDepthPostpassPass,
                        HdrpMotionVectorsPass = hdrpMotionVectorsPass,
                        HdrpDistortionPass = hdrpDistortionPass,
                        UrpDepthNormalsPass = urpDepthNormalsPass,
                        UrpDepthNormalsWritesRenderingLayers = urpDepthNormalsWritesRenderingLayers,
                        UrpDecalEmissivePass = urpDecalEmissivePass,
                        PostDeferredAddPasses = postDeferredAddPasses?.ToArray(),
                        UrpDeferredHasShadowmask = urpDeferredHasShadowmask,
                        UrpDeferredWritesRenderingLayers = urpDeferredWritesRenderingLayers,
                        UsesStencil = ComputeMaterialUsesStencil(
                            compiledPasses,
                            forwardAddPass,
                            forwardAddSpotPass,
                            forwardAddDirectionalPass,
                            additionalForwardAddPasses,
                            depthOnlyPass,
                            depthNormalsPass,
                            hdrpDepthPass,
                            hdrpDecalBufferDepthPass,
                            hdrpDecalEmissivePass,
                            hdrpTransparentBackfacePass,
                            hdrpTransparentDepthPrepassPass,
                            hdrpTransparentDepthPostpassPass,
                            hdrpMotionVectorsPass,
                            urpDepthNormalsPass,
                            urpDecalEmissivePass,
                            postDeferredAddPasses,
                            hdrpDistortionPass),
                        CanUseSinglePassHdrpGBuffer = ComputeCanUseSinglePassHdrpGBuffer(
                            isDeferredGBuffer,
                            requiresHdrpDepthPrepass,
                            compiledPasses,
                            hdrpDepthPass),
                        HdrpAuxiliaryTextures = ComputeMaterialHdrpAuxiliaryTextures(
                            strippedScene.PipelineKind,
                            compiledPasses,
                            forwardAddPass,
                            forwardAddSpotPass,
                            forwardAddDirectionalPass,
                            additionalForwardAddPasses,
                            hdrpDecalEmissivePass,
                            hdrpTransparentBackfacePass,
                            hdrpTransparentDepthPrepassPass,
                            hdrpTransparentDepthPostpassPass,
                            hdrpMotionVectorsPass,
                            hdrpDistortionPass),
                        HdrpShadowVariants = ComputeMaterialHdrpShadowVariants(
                            strippedScene.PipelineKind,
                            compiledPasses,
                            forwardAddPass,
                            forwardAddSpotPass,
                            forwardAddDirectionalPass,
                            additionalForwardAddPasses,
                            hdrpDecalEmissivePass,
                            hdrpTransparentBackfacePass,
                            hdrpMotionVectorsPass,
                            hdrpDistortionPass)
                    };
                    foreach (var kv in materialTextures)
                    {
                        material.Textures.Add(kv.Key, kv.Value);
                    }

                    SetMaterialEntry(key, material);
                    materialCommitted = true;
                    _linearMaterials |= isLinear;

                    if (hadPreviousMaterial)
                    {
                        foreach (var oldCb in previousMaterial.OwnedConstantBuffers)
                        {
                            ReleaseBuffer(oldCb);
                        }
                    }
                }
            }
            catch
            {
                if (!materialCommitted)
                {
                    using (_device.EnterContextScope())
                    {
                        foreach (var cb in ownedConstantBuffers)
                        {
                            ReleaseBuffer(cb);
                        }
                    }
                }
                throw;
            }
            finally
            {
                if (--_inAddMaterialDepth == 0 && !_disposed)
                {
                    using (_device.EnterContextScope())
                    {
                        DrainPendingTextureUpgrades();
                        FlushDeferredTextureAndBindlessCleanup();
                    }
                }
            }
        }

        private static readonly PreviewTextureFormat[] UrpGBufferShadowmaskFormats =
        [
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.Rgba8Unorm
        ];
        private static readonly PreviewTextureFormat[] UrpGBufferLayersFormats =
        [
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.R8Unorm
        ];
        private static readonly PreviewTextureFormat[] UrpGBufferShadowmaskLayersFormats =
        [
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.R8Unorm
        ];

        private static bool TryCountDxbcColorTargets(byte[]? bytecode, out int colorTargetCount)
        {
            colorTargetCount = 0;
            if (bytecode == null || bytecode.Length < 36
                || bytecode[0] != (byte)'D' || bytecode[1] != (byte)'X'
                || bytecode[2] != (byte)'B' || bytecode[3] != (byte)'C')
            {
                return false;
            }

            int chunkCount = BinaryPrimitives.ReadInt32LittleEndian(bytecode.AsSpan(28, 4));
            if (chunkCount <= 0 || chunkCount > (bytecode.Length - 32) / 4)
            {
                return false;
            }

            for (int c = 0; c < chunkCount; c++)
            {
                uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(32 + c * 4, 4));
                if ((ulong)offset + 8UL > (ulong)bytecode.Length) continue;
                int off = (int)offset;
                bool isOsgn = bytecode[off] == (byte)'O' && bytecode[off + 1] == (byte)'S'
                    && bytecode[off + 2] == (byte)'G' && bytecode[off + 3] == (byte)'N';
                bool isOsg5 = bytecode[off] == (byte)'O' && bytecode[off + 1] == (byte)'S'
                    && bytecode[off + 2] == (byte)'G' && bytecode[off + 3] == (byte)'5';
                bool isOsg1 = bytecode[off] == (byte)'O' && bytecode[off + 1] == (byte)'S'
                    && bytecode[off + 2] == (byte)'G' && bytecode[off + 3] == (byte)'1';
                if (!isOsgn && !isOsg5 && !isOsg1) continue;

                uint chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan(off + 4, 4));
                ulong dataStart = (ulong)offset + 8UL;
                if (chunkSize < 8u || dataStart + chunkSize > (ulong)bytecode.Length) return false;
                ulong chunkEnd = dataStart + chunkSize;
                uint paramCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)dataStart, 4));
                uint stride = isOsg1 ? 32u : (isOsg5 ? 28u : 24u);
                uint nameFieldOffset = (isOsg5 || isOsg1) ? 4u : 0u;
                int maxIndex = -1;
                ulong elemBase = dataStart + 8UL;
                for (uint p = 0; p < paramCount; p++)
                {
                    ulong elemStart = elemBase + (ulong)p * stride;
                    if (elemStart + stride > chunkEnd) break;
                    ulong entryOffset = elemStart + nameFieldOffset;
                    uint nameRelOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)entryOffset, 4));
                    uint semanticIndex = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.AsSpan((int)(entryOffset + 4UL), 4));
                    ulong nameAbs = dataStart + nameRelOffset;
                    if (nameAbs >= dataStart && nameAbs + 9UL <= chunkEnd
                        && bytecode.AsSpan((int)nameAbs, 9).SequenceEqual("SV_Target"u8)
                        && (nameAbs + 9UL == chunkEnd || bytecode[(int)(nameAbs + 9UL)] == 0)
                        && semanticIndex < int.MaxValue)
                    {
                        if ((int)semanticIndex > maxIndex) maxIndex = (int)semanticIndex;
                    }
                }
                colorTargetCount = maxIndex >= 0 ? maxIndex + 1 : 0;
                return true;
            }

            return false;
        }

        private static void ResolveUrpGBufferTargets(
            IReadOnlyList<ShaderPreviewDraw> draws,
            out bool hasShadowmask,
            out bool hasRenderingLayers,
            out PreviewTextureFormat[] formats)
        {
            bool smKw = false;
            bool rlKw = false;
            int maxTargetCount = 0;
            bool anyDxbc = false;
            for (int i = 0; i < draws.Count; i++)
            {
                var kw = draws[i].Pass.Keywords;
                for (int ki = 0; ki < kw.Count; ki++)
                {
                    if (string.Equals(kw[ki], "SHADOWS_SHADOWMASK", StringComparison.Ordinal)) smKw = true;
                    else if (string.Equals(kw[ki], "_WRITE_RENDERING_LAYERS", StringComparison.Ordinal)) rlKw = true;
                }
                if (TryCountDxbcColorTargets(draws[i].Pass.Fragment?.Bytecode, out int targetCount))
                {
                    anyDxbc = true;
                    if (targetCount > maxTargetCount) maxTargetCount = targetCount;
                }
            }

            if (anyDxbc)
            {
                if (maxTargetCount >= 6)
                {
                    hasShadowmask = true;
                    hasRenderingLayers = true;
                }
                else if (maxTargetCount == 5)
                {
                    if (rlKw && !smKw)
                    {
                        hasShadowmask = false;
                        hasRenderingLayers = true;
                    }
                    else
                    {
                        hasShadowmask = true;
                        hasRenderingLayers = false;
                    }
                }
                else
                {
                    hasShadowmask = false;
                    hasRenderingLayers = false;
                }
            }
            else
            {
                hasShadowmask = smKw;
                hasRenderingLayers = rlKw;
            }

            formats = (hasShadowmask, hasRenderingLayers) switch
            {
                (true, true) => UrpGBufferShadowmaskLayersFormats,
                (true, false) => UrpGBufferShadowmaskFormats,
                (false, true) => UrpGBufferLayersFormats,
                _ => SceneGBufferFormats
            };
        }

        private static int ComputeUrpDBufferSurfaceDataFromDraws(IReadOnlyList<ShaderPreviewDraw> draws, Scene3DUrpRendererSettings? urpSettings)
        {
            int surfaceData = urpSettings?.DBufferSurfaceData ?? -1;
            if (surfaceData >= 0)
            {
                return Math.Clamp(surfaceData, 0, 2);
            }
            int detected = 0;
            for (int i = 0; i < draws.Count; i++)
            {
                var pass = draws[i].Pass;
                if (pass.Keywords.Contains("_DBUFFER_MRT3", StringComparer.Ordinal)) return 2;
                if (pass.Keywords.Contains("_DBUFFER_MRT2", StringComparer.Ordinal)) detected = Math.Max(detected, 1);
                if (pass.State.ColorTargetBlends is { Count: >= 3 }) return 2;
                if (pass.State.ColorTargetBlends is { Count: 2 }) detected = Math.Max(detected, 1);
            }
            return detected;
        }

        private static int ComputeUrpDBufferMrtCount(CompiledPass[] passes, Scene3DUrpRendererSettings? urpSettings)
        {
            if (urpSettings is { DBufferSurfaceData: >= 0 and <= 2 } s)
            {
                return s.DBufferSurfaceData + 1;
            }
            int detected = 1;
            for (int i = 0; i < passes.Length; i++)
            {
                var pass = passes[i].Operation.Pass;
                for (int ki = 0; ki < pass.Keywords.Count; ki++)
                {
                    if (string.Equals(pass.Keywords[ki], "_DBUFFER_MRT3", StringComparison.Ordinal)) return 3;
                    if (string.Equals(pass.Keywords[ki], "_DBUFFER_MRT2", StringComparison.Ordinal)) detected = Math.Max(detected, 2);
                }
                if (pass.State.ColorTargetBlends is { Count: >= 3 }) return 3;
                if (pass.State.ColorTargetBlends is { Count: 2 }) detected = Math.Max(detected, 2);
            }
            return detected;
        }

        private static bool ComputeMaterialUsesStencil(
            CompiledPass[] passes,
            CompiledPass? forwardAddPass,
            CompiledPass? forwardAddSpotPass,
            CompiledPass? forwardAddDirectionalPass,
            List<CompiledPass>? additionalForwardAddPasses,
            CompiledPass? depthOnlyPass,
            CompiledPass? depthNormalsPass,
            CompiledPass? hdrpDepthPass,
            CompiledPass? hdrpDecalBufferDepthPass,
            CompiledPass? hdrpDecalEmissivePass,
            CompiledPass? hdrpTransparentBackfacePass,
            CompiledPass? hdrpTransparentDepthPrepassPass,
            CompiledPass? hdrpTransparentDepthPostpassPass,
            CompiledPass? hdrpMotionVectorsPass,
            CompiledPass? urpDepthNormalsPass,
            CompiledPass? urpDecalEmissivePass,
            List<CompiledPass>? postDeferredAddPasses,
            CompiledPass? hdrpDistortionPass) =>
            passes.Any(static p => p.Operation.Pass.State.Stencil != null)
            || forwardAddPass?.Operation.Pass.State.Stencil != null
            || forwardAddSpotPass?.Operation.Pass.State.Stencil != null
            || forwardAddDirectionalPass?.Operation.Pass.State.Stencil != null
            || (additionalForwardAddPasses != null && additionalForwardAddPasses.Any(static p => p.Operation.Pass.State.Stencil != null))
            || depthOnlyPass?.Operation.Pass.State.Stencil != null
            || depthNormalsPass?.Operation.Pass.State.Stencil != null
            || hdrpDepthPass?.Operation.Pass.State.Stencil != null
            || hdrpDecalBufferDepthPass?.Operation.Pass.State.Stencil != null
            || hdrpDecalEmissivePass?.Operation.Pass.State.Stencil != null
            || hdrpTransparentBackfacePass?.Operation.Pass.State.Stencil != null
            || hdrpTransparentDepthPrepassPass?.Operation.Pass.State.Stencil != null
            || hdrpTransparentDepthPostpassPass?.Operation.Pass.State.Stencil != null
            || hdrpMotionVectorsPass?.Operation.Pass.State.Stencil != null
            || urpDepthNormalsPass?.Operation.Pass.State.Stencil != null
            || urpDecalEmissivePass?.Operation.Pass.State.Stencil != null
            || (postDeferredAddPasses != null && postDeferredAddPasses.Any(static p => p.Operation.Pass.State.Stencil != null))
            || hdrpDistortionPass?.Operation.Pass.State.Stencil != null;

        private static HdrpAuxiliaryTextureMask ComputeMaterialHdrpAuxiliaryTextures(
            RenderPipelineKind pipelineKind,
            CompiledPass[] passes,
            CompiledPass? forwardAddPass,
            CompiledPass? forwardAddSpotPass,
            CompiledPass? forwardAddDirectionalPass,
            List<CompiledPass>? additionalForwardAddPasses,
            CompiledPass? hdrpDecalEmissivePass,
            CompiledPass? hdrpTransparentBackfacePass,
            CompiledPass? hdrpTransparentDepthPrepassPass,
            CompiledPass? hdrpTransparentDepthPostpassPass,
            CompiledPass? hdrpMotionVectorsPass,
            CompiledPass? hdrpDistortionPass)
        {
            if (pipelineKind != RenderPipelineKind.Hdrp)
            {
                return HdrpAuxiliaryTextureMask.None;
            }

            var mask = HdrpAuxiliaryTextureMask.None;
            for (int i = 0; i < passes.Length; i++)
            {
                mask |= passes[i].CollectHdrpAuxiliaryTextures();
            }
            if (forwardAddPass != null) mask |= forwardAddPass.CollectHdrpAuxiliaryTextures();
            if (forwardAddSpotPass != null) mask |= forwardAddSpotPass.CollectHdrpAuxiliaryTextures();
            if (forwardAddDirectionalPass != null) mask |= forwardAddDirectionalPass.CollectHdrpAuxiliaryTextures();
            if (additionalForwardAddPasses != null)
            {
                for (int i = 0; i < additionalForwardAddPasses.Count; i++)
                {
                    mask |= additionalForwardAddPasses[i].CollectHdrpAuxiliaryTextures();
                }
            }
            if (hdrpDecalEmissivePass != null) mask |= hdrpDecalEmissivePass.CollectHdrpAuxiliaryTextures();
            if (hdrpTransparentBackfacePass != null) mask |= hdrpTransparentBackfacePass.CollectHdrpAuxiliaryTextures();
            if (hdrpTransparentDepthPrepassPass != null) mask |= hdrpTransparentDepthPrepassPass.CollectHdrpAuxiliaryTextures();
            if (hdrpTransparentDepthPostpassPass != null) mask |= hdrpTransparentDepthPostpassPass.CollectHdrpAuxiliaryTextures();
            if (hdrpMotionVectorsPass != null) mask |= hdrpMotionVectorsPass.CollectHdrpAuxiliaryTextures();
            if (hdrpDistortionPass != null) mask |= hdrpDistortionPass.CollectHdrpAuxiliaryTextures();
            return mask;
        }

        private static HdrpShadowBufferVariants ComputeMaterialHdrpShadowVariants(
            RenderPipelineKind pipelineKind,
            CompiledPass[] passes,
            CompiledPass? forwardAddPass,
            CompiledPass? forwardAddSpotPass,
            CompiledPass? forwardAddDirectionalPass,
            List<CompiledPass>? additionalForwardAddPasses,
            CompiledPass? hdrpDecalEmissivePass,
            CompiledPass? hdrpTransparentBackfacePass,
            CompiledPass? hdrpMotionVectorsPass,
            CompiledPass? hdrpDistortionPass)
        {
            if (pipelineKind != RenderPipelineKind.Hdrp)
            {
                return HdrpShadowBufferVariants.None;
            }

            var mask = HdrpShadowBufferVariants.None;
            for (int i = 0; i < passes.Length; i++)
            {
                mask |= passes[i].CollectHdrpShadowBufferVariants();
            }
            if (forwardAddPass != null) mask |= forwardAddPass.CollectHdrpShadowBufferVariants();
            if (forwardAddSpotPass != null) mask |= forwardAddSpotPass.CollectHdrpShadowBufferVariants();
            if (forwardAddDirectionalPass != null) mask |= forwardAddDirectionalPass.CollectHdrpShadowBufferVariants();
            if (additionalForwardAddPasses != null)
            {
                for (int i = 0; i < additionalForwardAddPasses.Count; i++)
                {
                    mask |= additionalForwardAddPasses[i].CollectHdrpShadowBufferVariants();
                }
            }
            if (hdrpDecalEmissivePass != null) mask |= hdrpDecalEmissivePass.CollectHdrpShadowBufferVariants();
            if (hdrpTransparentBackfacePass != null) mask |= hdrpTransparentBackfacePass.CollectHdrpShadowBufferVariants();
            if (hdrpMotionVectorsPass != null) mask |= hdrpMotionVectorsPass.CollectHdrpShadowBufferVariants();
            if (hdrpDistortionPass != null) mask |= hdrpDistortionPass.CollectHdrpShadowBufferVariants();
            return mask;
        }

        private static bool ComputeCanUseSinglePassHdrpGBuffer(
            bool isDeferredGBuffer,
            bool requiresHdrpDepthPrepass,
            CompiledPass[] passes,
            CompiledPass? hdrpDepthPass)
        {
            if (!isDeferredGBuffer || !requiresHdrpDepthPrepass || hdrpDepthPass == null || passes.Length != 1)
            {
                return false;
            }

            var gbufPass = passes[0].Operation.Pass;
            var depthPass = hdrpDepthPass.Operation.Pass;
            var gbufState = gbufPass.State;
            var depthState = depthPass.State;

            if (!gbufState.ZWrite
                || !depthState.ZWrite
                || depthState.ZTest is not (ShaderPreviewDepth.LEqual or ShaderPreviewDepth.Less)
                || gbufState.Cull != depthState.Cull
                || gbufState.ZClip != depthState.ZClip
                || gbufState.OffsetFactor != depthState.OffsetFactor
                || gbufState.OffsetUnits != depthState.OffsetUnits
                || gbufState.AlphaToMask != depthState.AlphaToMask)
            {
                return false;
            }

            // If DepthOnly performs fragment discard, custom depth output, or UAV writes,
            // GBuffer must also perform fragment discard/depth logic to match the authored depth mask.
            if (hdrpDepthPass.NeedsFragmentInDepth && !passes[0].NeedsFragmentInDepth)
            {
                return false;
            }

            if (passes[0].InstancedPass is { } instGbuf && hdrpDepthPass.InstancedPass is { } instDepth
                && instDepth.NeedsFragmentInDepth && !instGbuf.NeedsFragmentInDepth)
            {
                return false;
            }

            return true;
        }

        internal void PrecompileMaterialAuxiliaryPipelines(int key) =>
            _ = PrecompileMaterialAuxiliaryPipelines(key, startStep: 0, shouldYield: null);

        internal int PrecompileMaterialAuxiliaryPipelines(int key, int startStep, Func<bool>? shouldYield)
        {
            if (_disposed || !TryGetMaterial(key, out var material))
            {
                return -1;
            }

            var defaultLayout = UsesSplitVertexStreams
                ? PreviewVertexLayoutKind.SplitCompact64
                : PreviewVertexLayoutKind.Monolithic240;

            int step = 0;
            _inBackgroundPrecompile++;
            try
            {
                using (_device.EnterContextScope())
                {
                    var passes = material.Passes;
                    for (int i = 0; i < passes.Length; i++)
                    {
                        if (passes[i].InstancedPass is { } instPass)
                        {
                            if (!RunStep(() => TryPrecompileColorPass(instPass, material.Transparent, defaultLayout), out int yieldAt))
                            {
                                return yieldAt;
                            }
                        }
                    }

                    if (material.ForwardAddPass is { } addPass)
                    {
                        if (!RunStep(() => TryPrecompileForwardAddPass(addPass, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                        if (addPass.InstancedPass is { } instAdd)
                        {
                            if (!RunStep(() => TryPrecompileForwardAddPass(instAdd, defaultLayout), out int yieldAtInst))
                            {
                                return yieldAtInst;
                            }
                        }
                    }
                    if (material.ForwardAddSpotPass is { } addSpotPass)
                    {
                        if (!RunStep(() => TryPrecompileForwardAddPass(addSpotPass, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.ForwardAddDirectionalPass is { } addDirPass)
                    {
                        if (!RunStep(() => TryPrecompileForwardAddPass(addDirPass, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }

                    if (material.ShadowCasterPass is { } shadowPass)
                    {
                        if (!RunStep(() => TryPrecompileDepthOnlyPass(shadowPass, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                        if (shadowPass.InstancedPass is { } instShadow)
                        {
                            if (!RunStep(() => TryPrecompileDepthOnlyPass(instShadow, defaultLayout), out int yieldAtInst))
                            {
                                return yieldAtInst;
                            }
                        }
                    }

                    if (material.HdrpDepthPass is { } hdrpDepth)
                    {
                        if (!RunStep(() => TryPrecompileDepthOnlyPass(hdrpDepth, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                        if (hdrpDepth.InstancedPass is { } instDepth)
                        {
                            if (!RunStep(() => TryPrecompileDepthOnlyPass(instDepth, defaultLayout), out int yieldAtInst))
                            {
                                return yieldAtInst;
                            }
                        }
                    }

                    if (material.HdrpDecalBufferDepthPass is { } decalDepth)
                    {
                        if (!RunStep(() => TryPrecompileColorPass(decalDepth, transparent: false, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.HdrpDecalEmissivePass is { } decalEmissive)
                    {
                        // Draw site passes useOverlayTransparentBlend: false.
                        if (!RunStep(() => TryPrecompileColorPass(decalEmissive, transparent: false, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.HdrpTransparentBackfacePass is { } transBack)
                    {
                        if (!RunStep(() => TryPrecompileColorPass(transBack, transparent: true, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.HdrpTransparentDepthPrepassPass is { } transDepthPre)
                    {
                        if (!RunStep(() => TryPrecompileDepthOnlyPass(transDepthPre, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.HdrpTransparentDepthPostpassPass is { } transDepthPost)
                    {
                        if (!RunStep(() => TryPrecompileDepthOnlyPass(transDepthPost, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.HdrpMotionVectorsPass is { } motionVec)
                    {
                        if (!RunStep(() => TryPrecompileColorPass(motionVec, transparent: false, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.HdrpDistortionPass is { } distortion)
                    {
                        // Draw site passes useOverlayTransparentBlend: false.
                        if (!RunStep(() => TryPrecompileColorPass(distortion, transparent: false, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.UrpDepthNormalsPass is { } urpDepthNormals)
                    {
                        if (!RunStep(() => TryPrecompileColorPass(urpDepthNormals, transparent: false, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                    if (material.UrpDecalEmissivePass is { } urpDecalEmissive)
                    {
                        // Draw site passes useOverlayTransparentBlend: false.
                        if (!RunStep(() => TryPrecompileColorPass(urpDecalEmissive, transparent: false, defaultLayout), out int yieldAt))
                        {
                            return yieldAt;
                        }
                    }
                }
            }
            finally
            {
                _inBackgroundPrecompile--;
            }

            return -1;

            bool RunStep(Action action, out int yieldStep)
            {
                int current = step++;
                if (current < startStep)
                {
                    yieldStep = -1;
                    return true;
                }
                if (shouldYield != null && shouldYield())
                {
                    yieldStep = current;
                    return false;
                }
                action();
                yieldStep = -1;
                return true;
            }

            void TryPrecompileColorPass(CompiledPass pass, bool transparent, PreviewVertexLayoutKind layout)
            {
                try
                {
                    if (transparent)
                    {
                        _ = GetTransparentPipeline(pass.Operation.Pass, pass.Gpu, frontCounterClockwise: true, layout);
                    }
                    else
                    {
                        _ = GetOpaquePipeline(pass.Operation.Pass, pass.Gpu, frontCounterClockwise: true, layout);
                    }
                }
                catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                {
                }
            }

            void TryPrecompileForwardAddPass(CompiledPass pass, PreviewVertexLayoutKind layout)
            {
                try
                {
                    _ = GetForwardAddPipeline(pass.Operation.Pass, pass.Gpu, frontCounterClockwise: true, layout);
                }
                catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                {
                }
            }

            void TryPrecompileDepthOnlyPass(CompiledPass pass, PreviewVertexLayoutKind layout)
            {
                try
                {
                    _ = GetDepthOnlyPipeline(pass.Operation.Pass, pass.Gpu, frontCounterClockwise: true, layout);
                }
                catch (Exception ex) when (SceneRenderFailure.IsPassError(ex))
                {
                }
            }
        }

        public void RemoveMaterial(int key)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (RemoveMaterialEntry(key, out var previous))
            {
                using (_device.EnterContextScope())
                {
                    foreach (var cb in previous.OwnedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                }
                InvalidateGpuOcclusionHistory();
            }
        }
    }
}
