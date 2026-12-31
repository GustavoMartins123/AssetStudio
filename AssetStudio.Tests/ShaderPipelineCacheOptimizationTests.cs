#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("GlobalLoggerMutation")]
public sealed class ShaderPipelineCacheOptimizationTests
{
    private const string FixtureWindows60005RelativePath = "6000.5/fixture/StandaloneWindows64/lz4/fixture";
    private const string FixtureWindows60003RelativePath = "6000.3/fixture/StandaloneWindows64/lz4/fixture";
    private const string FixtureAndroid60005RelativePath = "6000.5/fixture/Android/lz4/fixture";
    private const string FixtureAndroid20223RelativePath = "2022.3/fixture/Android/lz4/fixture";

    [Fact]
    public async Task SingleFlightCache_CoalescesConcurrentRequestsAndRecoversAfterFaultOrCancel()
    {
        var cache = new SingleFlightCache<string, int>();
        const int callerCount = 16;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        int executions = 0;

        var tasks = new Task<int>[callerCount];
        for (int i = 0; i < callerCount; i++)
        {
            tasks[i] = Task.Factory.StartNew(
                () => cache.GetOrAdd("shared-key", _ =>
                {
                    if (Interlocked.Increment(ref executions) == 1)
                    {
                        entered.Set();
                        Assert.True(release.Wait(TimeSpan.FromSeconds(10)));
                    }
                    return 42;
                }),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }

        bool enteredSignaled = false;
        bool allCoalesced = false;
        try
        {
            enteredSignaled = entered.Wait(TimeSpan.FromSeconds(10));
            if (enteredSignaled)
            {
                allCoalesced = SpinWait.SpinUntil(() => cache.InFlightCoalesced >= callerCount - 1, TimeSpan.FromSeconds(10));
            }
        }
        finally
        {
            release.Set();
        }

        int[] results = await Task.WhenAll(tasks);
        Assert.True(enteredSignaled);
        Assert.True(allCoalesced);
        Assert.All(results, static value => Assert.Equal(42, value));
        Assert.Equal(1, executions);
        Assert.True(cache.InFlightCoalesced > 0);
        Assert.Equal(1, cache.Misses);

        int faultAttempts = 0;
        Assert.Throws<InvalidOperationException>(() => cache.GetOrAdd("fault-key", _ =>
        {
            faultAttempts++;
            throw new InvalidOperationException("transient failure");
        }));
        Assert.Equal(1L, cache.Faults);
        Assert.False(cache.TryGet("fault-key", out _));
        int recovered = cache.GetOrAdd("fault-key", _ =>
        {
            faultAttempts++;
            return 99;
        });
        Assert.Equal(99, recovered);
        Assert.Equal(2, faultAttempts);

        int cancelAttempts = 0;
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => cache.GetOrAdd("cancel-key", _ =>
        {
            cancelAttempts++;
            cts.Token.ThrowIfCancellationRequested();
            return 7;
        }));
        Assert.Equal(2L, cache.Faults);
        Assert.False(cache.TryGet("cancel-key", out _));
        int afterCancel = cache.GetOrAdd("cancel-key", _ =>
        {
            cancelAttempts++;
            return 123;
        });
        Assert.Equal(123, afterCancel);
        Assert.Equal(2, cancelAttempts);
    }

    [Fact]
    public async Task SingleFlightCache_ConcurrentByteBudgetEvictionStaysConsistent()
    {
        const long budgetBytes = 4096;
        var cache = new SingleFlightCache<int, byte[]>(maxApproximateBytes: budgetBytes);
        const int workerCount = 8;
        const int keysPerWorker = 64;

        var workers = Enumerable.Range(0, workerCount).Select(workerId => Task.Run(() =>
        {
            for (int i = 0; i < keysPerWorker; i++)
            {
                int key = (workerId * 37 + i) % 128;
                byte[] payload = cache.GetOrAdd(
                    key,
                    static k =>
                    {
                        var bytes = new byte[256];
                        bytes[0] = (byte)(k & 0xFF);
                        return bytes;
                    },
                    static bytes => bytes.LongLength);
                Assert.Equal(256, payload.Length);
                Assert.Equal((byte)(key & 0xFF), payload[0]);
            }
        })).ToArray();

        await Task.WhenAll(workers);
        Assert.True(cache.Evictions > 0);
        Assert.InRange(cache.ApproximateBytes, 0L, budgetBytes);
        Assert.Equal(cache.Count * 256L, cache.ApproximateBytes);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0L, cache.ApproximateBytes);
    }

    [Fact]
    public void CacheKeysAndPreviewState_RespondToEveryDimensionAndCanonicalizeUnorderedSets()
    {
        ShaderContentDigest d1 = ShaderContentDigest.ComputeUtf8("shader-a");
        ShaderContentDigest d2 = ShaderContentDigest.ComputeUtf8("shader-b");
        ShaderContentDigest kwOrdered = ShaderContentDigest.ComputeStringsCanonical(["ALPHA_TEST", "FOG_LINEAR", "LIGHTMAP_ON"]);
        ShaderContentDigest kwPermuted = ShaderContentDigest.ComputeStringsCanonical(["LIGHTMAP_ON", "ALPHA_TEST", "FOG_LINEAR"]);
        ShaderContentDigest kwDifferent = ShaderContentDigest.ComputeStringsCanonical(["ALPHA_TEST", "FOG_EXP"]);
        ShaderContentDigest defOrdered = ShaderContentDigest.ComputeStringsCanonical(["USE_A=1", "USE_B=2"]);
        ShaderContentDigest defPermuted = ShaderContentDigest.ComputeStringsCanonical(["USE_B=2", "USE_A=1"]);
        ShaderContentDigest defDifferent = ShaderContentDigest.ComputeStringsCanonical(["USE_A=2", "USE_B=2"]);

        Assert.Equal(kwOrdered, kwPermuted);
        Assert.NotEqual(kwOrdered, kwDifferent);
        Assert.Equal(defOrdered, defPermuted);
        Assert.NotEqual(defOrdered, defDifferent);

        var texLimitsBase = ShaderCacheCapabilityFingerprint.ComputeTextureLimitsDigest(16, 16, 16, 16, 16, 80, bindless: false);
        var texLimitsOther = ShaderCacheCapabilityFingerprint.ComputeTextureLimitsDigest(32, 16, 16, 16, 16, 96, bindless: true);
        var capBase = new ShaderCacheCapabilityFingerprint(
            TargetApiVersion: VulkanApi.VK_API_VERSION_1_1,
            MaxSpirVVersion: SpirVConstants.Version13,
            GlslVersion: 430,
            SupportsBindlessTextures: false,
            SupportsClipControlZeroToOne: true,
            FlipClipY: false,
            SupportsGeometryShader: false,
            SupportsTessellationShader: false,
            SupportsFragmentStoresAndAtomics: false,
            SupportsImageCubeArray: true,
            SupportsShaderOutputLayer: false,
            SupportsShaderStorageBuffers: true,
            SupportsComputeShaders: true,
            SupportsVertexLayerOutput: true,
            SupportsTextureQueryLevels: true,
            TextureLimitsDigest: texLimitsBase,
            EnableDynamicDescriptorIndexing: false,
            EnableTypedBuffers: false,
            AllowNonRasterStages: false);

        var hwBase = new ShaderCacheHardwareFingerprint(
            VendorId: 0x1002u,
            DeviceId: 0x7480u,
            DriverVersion: 1u,
            DriverInfo: "driver-1",
            PipelineCacheUuid: "00112233445566778899aabbccddeeff",
            DeviceName: "GpuA");

        var variantBase = new ShaderVariantCacheKey(
            ShaderContentDigest: d1,
            BackendKind: ShaderCacheBackendKind.Vulkan,
            TranslatorVersion: "v1",
            ShaderModel: "5.0",
            EntryPoint: "main",
            KeywordsDigest: kwOrdered,
            DefinesDigest: defOrdered,
            RenderPipeline: "BuiltIn",
            PassName: "ForwardBase",
            PassIndex: 0,
            RenderStateDigest: d1,
            CapabilityFingerprint: capBase,
            HardwareFingerprint: hwBase);
        ShaderContentDigest variantBaseDigest = variantBase.ComputeDigest();

        Assert.Equal(variantBaseDigest, (variantBase with { KeywordsDigest = kwPermuted, DefinesDigest = defPermuted }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { ShaderContentDigest = d2 }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { BackendKind = ShaderCacheBackendKind.OpenGl }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { TranslatorVersion = "v2" }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { ShaderModel = "6.0" }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { EntryPoint = "VSMain" }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { KeywordsDigest = kwDifferent }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { DefinesDigest = defDifferent }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { RenderPipeline = "Urp" }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { PassName = "ForwardAdd" }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { PassIndex = 1 }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { RenderStateDigest = d2 }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { CapabilityFingerprint = capBase with { TextureLimitsDigest = texLimitsOther } }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { CapabilityFingerprint = capBase with { SupportsBindlessTextures = true } }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { HardwareFingerprint = hwBase with { DeviceId = 0x7481u } }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { HardwareFingerprint = hwBase with { DriverVersion = 2u } }).ComputeDigest());
        Assert.NotEqual(variantBaseDigest, (variantBase with { HardwareFingerprint = hwBase with { PipelineCacheUuid = "ffeeddccbbaa99887766554433221100" } }).ComputeDigest());

        var translationBase = new ShaderTranslationCacheKey(
            SourceDigest: d1,
            SourceFormat: (int)PreviewShaderIrFormat.Dxbc,
            Stage: (int)ShaderPreviewProgramKind.Vertex,
            EntryPoint: "main",
            SpecializationMode: ShaderTranslationSpecializationMode.Standard,
            Bindless: false,
            EnableDynamicDescriptorIndexing: false,
            EnableTypedBuffers: false,
            EffectiveCapabilityDigest: capBase.ComputeDigest(),
            TranslatorVersion: "dxbc-spirv-v1",
            ExternalToolFingerprint: "tool-1",
            CodeFingerprint: "code-1");
        ShaderContentDigest translationBaseDigest = translationBase.ComputeDigest();

        Assert.NotEqual(translationBaseDigest, (translationBase with { SourceDigest = d2 }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { SourceFormat = (int)PreviewShaderIrFormat.Dxil }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { Stage = (int)ShaderPreviewProgramKind.Pixel }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { EntryPoint = "other" }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { SpecializationMode = ShaderTranslationSpecializationMode.FallbackMdi }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { Bindless = true }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { EnableDynamicDescriptorIndexing = true }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { EnableTypedBuffers = true }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { EffectiveCapabilityDigest = d2 }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { TranslatorVersion = "dxbc-spirv-v2" }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { ExternalToolFingerprint = "tool-2" }).ComputeDigest());
        Assert.NotEqual(translationBaseDigest, (translationBase with { CodeFingerprint = "code-2" }).ComputeDigest());

        var glslSlotsA = GlslGraphicsTranslationCacheKey.ComputeSharedTextureSlotsDigest([(1, 0, -1), (3, 2, 1)]);
        var glslSlotsB = GlslGraphicsTranslationCacheKey.ComputeSharedTextureSlotsDigest([(3, 2, 1), (1, 0, -1)]);
        Assert.Equal(glslSlotsA, glslSlotsB);

        var glslGfxBase = new GlslGraphicsTranslationCacheKey(
            VertexDigest: d1,
            HullDigest: ShaderContentDigest.Zero,
            DomainDigest: ShaderContentDigest.Zero,
            GeometryDigest: ShaderContentDigest.Zero,
            FragmentDigest: d2,
            ProfileDigest: capBase.ComputeDigest(),
            ForceLayerArrayOutput: false,
            HasAppendBuffer: false,
            SharedFragmentTexturesDigest: glslSlotsA,
            TranslatorVersion: "dxbc-glsl-v1",
            CodeFingerprint: "code-1");
        ShaderContentDigest glslGfxDigest = glslGfxBase.ComputeDigest();

        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { VertexDigest = d2 }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { HullDigest = d1 }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { DomainDigest = d1 }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { GeometryDigest = d1 }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { FragmentDigest = d1 }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { ProfileDigest = d2 }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { ForceLayerArrayOutput = true }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { HasAppendBuffer = true }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { SharedFragmentTexturesDigest = ShaderContentDigest.Zero }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { TranslatorVersion = "dxbc-glsl-v2" }).ComputeDigest());
        Assert.NotEqual(glslGfxDigest, (glslGfxBase with { CodeFingerprint = "code-2" }).ComputeDigest());

        var uavA = GlslComputeTranslationCacheKey.ComputeUavTextureFormatsDigest([(0, 1), (2, 4)]);
        var uavB = GlslComputeTranslationCacheKey.ComputeUavTextureFormatsDigest([(2, 4), (0, 1)]);
        Assert.Equal(uavA, uavB);

        var glslCsBase = new GlslComputeTranslationCacheKey(
            ComputeSourceDigest: d1,
            ProfileDigest: capBase.ComputeDigest(),
            UavTextureFormatsDigest: uavA,
            TranslatorVersion: "dxbc-glsl-v1",
            CodeFingerprint: "code-1");
        ShaderContentDigest glslCsDigest = glslCsBase.ComputeDigest();

        Assert.NotEqual(glslCsDigest, (glslCsBase with { ComputeSourceDigest = d2 }).ComputeDigest());
        Assert.NotEqual(glslCsDigest, (glslCsBase with { ProfileDigest = d2 }).ComputeDigest());
        Assert.NotEqual(glslCsDigest, (glslCsBase with { UavTextureFormatsDigest = ShaderContentDigest.Zero }).ComputeDigest());
        Assert.NotEqual(glslCsDigest, (glslCsBase with { TranslatorVersion = "dxbc-glsl-v2" }).ComputeDigest());
        Assert.NotEqual(glslCsDigest, (glslCsBase with { CodeFingerprint = "code-2" }).ComputeDigest());

        var reflBase = new SpirVReflectionCacheKey(
            SpirVDigest: d1,
            ProgramKind: ShaderPreviewProgramKind.Pixel,
            MaxSpirVVersion: SpirVConstants.Version13,
            SupportsBindlessTextures: false,
            UpdateAfterBind: false,
            RuntimeTextureCount: 4,
            ReflectorVersion: "refl-v1",
            LimitsDigest: SpirVReflectionCacheKey.ComputeSpirVLimitsDigest(16, 16, 32, 0));
        ShaderContentDigest reflDigest = reflBase.ComputeDigest();

        Assert.NotEqual(reflDigest, (reflBase with { SpirVDigest = d2 }).ComputeDigest());
        Assert.NotEqual(reflDigest, (reflBase with { ProgramKind = ShaderPreviewProgramKind.Vertex }).ComputeDigest());
        Assert.NotEqual(reflDigest, (reflBase with { MaxSpirVVersion = SpirVConstants.Version15 }).ComputeDigest());
        Assert.NotEqual(reflDigest, (reflBase with { SupportsBindlessTextures = true }).ComputeDigest());
        Assert.NotEqual(reflDigest, (reflBase with { UpdateAfterBind = true }).ComputeDigest());
        Assert.NotEqual(reflDigest, (reflBase with { RuntimeTextureCount = 8 }).ComputeDigest());
        Assert.NotEqual(reflDigest, (reflBase with { ReflectorVersion = "refl-v2" }).ComputeDigest());
        Assert.NotEqual(reflDigest, (reflBase with { LimitsDigest = SpirVReflectionCacheKey.ComputeSpirVLimitsDigest(32, 16, 32, 0) }).ComputeDigest());

        var stampBase = ShaderCacheInvalidationStamp.Create(
            translatorVersion: "t-v1",
            backendKind: ShaderCacheBackendKind.Vulkan,
            configurationFingerprint: d1,
            capabilityFingerprint: capBase.ComputeDigest(),
            hardwareFingerprint: hwBase.ComputeDigest(),
            externalToolFingerprint: "ext-1",
            codeFingerprintOverride: "code-1");
        ShaderContentDigest stampDigest = stampBase.ComputeDigest();

        Assert.NotEqual(stampDigest, (stampBase with { CodeFingerprint = "code-2" }).ComputeDigest());
        Assert.NotEqual(stampDigest, (stampBase with { TranslatorVersion = "t-v2" }).ComputeDigest());
        Assert.NotEqual(stampDigest, (stampBase with { BackendKind = ShaderCacheBackendKind.OpenGl }).ComputeDigest());
        Assert.NotEqual(stampDigest, (stampBase with { ConfigurationFingerprint = d2 }).ComputeDigest());
        Assert.NotEqual(stampDigest, (stampBase with { CapabilityFingerprint = d2 }).ComputeDigest());
        Assert.NotEqual(stampDigest, (stampBase with { HardwareFingerprint = (hwBase with { DriverVersion = 9u }).ComputeDigest() }).ComputeDigest());
        Assert.NotEqual(stampDigest, (stampBase with { ExternalToolFingerprint = "ext-2" }).ComputeDigest());

        var stateNull = new ShaderPreviewState { ColorTargetBlends = null };
        var stateEmpty = new ShaderPreviewState { ColorTargetBlends = [] };
        var blendA = new PreviewRenderTargetBlendDesc(true, ShaderPreviewBlend.SrcAlpha, ShaderPreviewBlend.OneMinusSrcAlpha);
        var blendB = new PreviewRenderTargetBlendDesc(true, ShaderPreviewBlend.One, ShaderPreviewBlend.One);
        var stateOne = new ShaderPreviewState { ColorTargetBlends = [blendA] };
        var stateOneCopy = new ShaderPreviewState { ColorTargetBlends = [blendA] };
        var stateDifferent = new ShaderPreviewState { ColorTargetBlends = [blendB] };
        var stateOrderAB = new ShaderPreviewState { ColorTargetBlends = [blendA, blendB] };
        var stateOrderBA = new ShaderPreviewState { ColorTargetBlends = [blendB, blendA] };

        Assert.NotEqual(stateNull, stateEmpty);
        Assert.Equal(stateOne, stateOneCopy);
        Assert.Equal(stateOne.GetHashCode(), stateOneCopy.GetHashCode());
        Assert.NotEqual(stateOne, stateDifferent);
        Assert.NotEqual(stateOrderAB, stateOrderBA);
    }

    [Fact]
    public void PersistentDiskCache_RoundtripsDxbcDxilAndGlslAcrossFreshHubsAndValidatesSpirV()
    {
        using var temp = new TempCacheDirectory("disk_roundtrip");
        byte[] vsDxbc = LocalDxbc.BuildFullscreenQuadVs();
        byte[] psDxbc = LocalDxbc.BuildConstantColorPs(0.3f, 0.6f, 0.9f, 1.0f);

        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string dxilPath = Path.Combine(repoRoot, "tools", "AssetStudio.Fuzzing", "Corpus", "dxil-sm6", "ps_6_0_samples_deriv_discard.bin");
        byte[] psDxil = File.ReadAllBytes(dxilPath);

        var vkProfile = VulkanShaderTargetProfile.DefaultVulkan11;
        var glProfile = GlslTargetProfile.OpenGl45Core;

        byte[] dxbcSpirVFirst;
        byte[] dxilSpirVFirst;
        string glslVsFirst;
        string glslPsFirst;

        var dxbcKey = new ShaderTranslationCacheKey(
            SourceDigest: ShaderContentDigest.Compute(vsDxbc),
            SourceFormat: (int)PreviewShaderIrFormat.Dxbc,
            Stage: (int)ShaderPreviewProgramKind.Vertex,
            EntryPoint: "main",
            SpecializationMode: ShaderTranslationSpecializationMode.Standard,
            Bindless: false,
            EnableDynamicDescriptorIndexing: false,
            EnableTypedBuffers: false,
            EffectiveCapabilityDigest: VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(vkProfile),
            TranslatorVersion: VulkanDxbcToSpirVTranslator.TranslatorVersion,
            ExternalToolFingerprint: string.Empty,
            CodeFingerprint: "roundtrip-code-v1");
        var dxbcStamp = ShaderCacheInvalidationStamp.Create(
            VulkanDxbcToSpirVTranslator.TranslatorVersion,
            ShaderCacheBackendKind.Vulkan,
            ShaderContentDigest.Zero,
            dxbcKey.EffectiveCapabilityDigest,
            ShaderContentDigest.Zero,
            codeFingerprintOverride: "roundtrip-code-v1");

        var dxilOptions = DxilToSpirVTranslator.DefaultOptionsForProfile(vkProfile);
        var dxilKey = new ShaderTranslationCacheKey(
            SourceDigest: ShaderContentDigest.Compute(psDxil),
            SourceFormat: (int)PreviewShaderIrFormat.Dxil,
            Stage: (int)ShaderPreviewProgramKind.Pixel,
            EntryPoint: "main",
            SpecializationMode: ShaderTranslationSpecializationMode.Standard,
            Bindless: vkProfile.SupportsBindlessTextures,
            EnableDynamicDescriptorIndexing: dxilOptions.EnableDynamicDescriptorIndexing,
            EnableTypedBuffers: dxilOptions.EnableTypedBuffers,
            EffectiveCapabilityDigest: VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(
                vkProfile,
                dxilOptions.EnableDynamicDescriptorIndexing,
                dxilOptions.EnableTypedBuffers),
            TranslatorVersion: DxilToSpirVTranslator.TranslatorVersion,
            ExternalToolFingerprint: string.Empty,
            CodeFingerprint: "roundtrip-code-v1");
        var dxilStamp = ShaderCacheInvalidationStamp.Create(
            DxilToSpirVTranslator.TranslatorVersion,
            ShaderCacheBackendKind.Vulkan,
            ShaderContentDigest.Zero,
            dxilKey.EffectiveCapabilityDigest,
            ShaderContentDigest.Zero,
            codeFingerprintOverride: "roundtrip-code-v1");

        using (var hub1 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(temp.Root, CodeFingerprintOverride: "roundtrip-code-v1")))
        {
            var dxbcImmutable = hub1.GetOrTranslateSpirV(
                dxbcKey,
                dxbcStamp,
                ShaderPipelineStage.DxbcToSpirV,
                () => VulkanDxbcToSpirVTranslator.Translate(DxbcProgramCache.GetOrParse(hub1, vsDxbc), vkProfile),
                bytes => VulkanShaderTranslator.TryValidateSpirVForCache(bytes, ShaderPreviewProgramKind.Vertex, "main", vkProfile.MaxSpirVVersion),
                out bool memHit1,
                out bool diskHit1,
                out _);
            Assert.False(memHit1);
            Assert.False(diskHit1);
            dxbcSpirVFirst = dxbcImmutable.AsSpan().ToArray();

            var dxilImmutable = hub1.GetOrTranslateSpirV(
                dxilKey,
                dxilStamp,
                ShaderPipelineStage.DxilToSpirV,
                () => DxilToSpirVTranslator.Translate(DxilProgramParser.Parse(psDxil), vkProfile),
                bytes => VulkanShaderTranslator.TryValidateSpirVForCache(bytes, ShaderPreviewProgramKind.Pixel, "main", vkProfile.MaxSpirVVersion),
                out bool dxilMemHit1,
                out bool dxilDiskHit1,
                out _);
            Assert.False(dxilMemHit1);
            Assert.False(dxilDiskHit1);
            dxilSpirVFirst = dxilImmutable.AsSpan().ToArray();

            var glsl1 = DxbcToGlslTranslator.TranslateGraphics(
                new DxbcGraphicsTranslationRequest(vsDxbc, psDxbc, glProfile),
                hub1,
                out bool glMem1,
                out bool glDisk1,
                out _);
            Assert.False(glMem1);
            Assert.False(glDisk1);
            glslVsFirst = glsl1.Vertex.GlslSource;
            glslPsFirst = glsl1.Fragment!.GlslSource;

            hub1.FlushDiskCache();
        }

        ValidateSpirVStrict(dxbcSpirVFirst, vkProfile.MaxSpirVVersion, "dxbc-vs");
        ValidateSpirVStrict(dxilSpirVFirst, vkProfile.MaxSpirVVersion, "dxil-ps");

        using (var hub2 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(temp.Root, CodeFingerprintOverride: "roundtrip-code-v1")))
        {
            int redundantTranslations = 0;

            var dxbcReloaded = hub2.GetOrTranslateSpirV(
                dxbcKey,
                dxbcStamp,
                ShaderPipelineStage.DxbcToSpirV,
                () =>
                {
                    redundantTranslations++;
                    throw new InvalidOperationException("Expected DXBC SPIR-V disk cache hit.");
                },
                bytes => VulkanShaderTranslator.TryValidateSpirVForCache(bytes, ShaderPreviewProgramKind.Vertex, "main", vkProfile.MaxSpirVVersion),
                out bool dxbcMem2,
                out bool dxbcDisk2,
                out _);
            Assert.False(dxbcMem2);
            Assert.True(dxbcDisk2);
            Assert.True(dxbcReloaded.AsSpan().SequenceEqual(dxbcSpirVFirst));

            var dxilReloaded = hub2.GetOrTranslateSpirV(
                dxilKey,
                dxilStamp,
                ShaderPipelineStage.DxilToSpirV,
                () =>
                {
                    redundantTranslations++;
                    throw new InvalidOperationException("Expected DXIL SPIR-V disk cache hit.");
                },
                bytes => VulkanShaderTranslator.TryValidateSpirVForCache(bytes, ShaderPreviewProgramKind.Pixel, "main", vkProfile.MaxSpirVVersion),
                out bool dxilMem2,
                out bool dxilDisk2,
                out _);
            Assert.False(dxilMem2);
            Assert.True(dxilDisk2);
            Assert.True(dxilReloaded.AsSpan().SequenceEqual(dxilSpirVFirst));

            var glsl2 = DxbcToGlslTranslator.TranslateGraphics(
                new DxbcGraphicsTranslationRequest(vsDxbc, psDxbc, glProfile),
                hub2,
                out bool glMem2,
                out bool glDisk2,
                out _);
            Assert.False(glMem2);
            Assert.True(glDisk2);
            Assert.Equal(glslVsFirst, glsl2.Vertex.GlslSource);
            Assert.Equal(glslPsFirst, glsl2.Fragment!.GlslSource);

            Assert.Equal(0, redundantTranslations);
            Assert.Equal(3L, hub2.DiskHits);
        }
    }

    [Fact]
    public void PersistentDiskCache_InvalidatesAllSevenDimensionsAndRecoversFromCorruption()
    {
        using var temp = new TempCacheDirectory("disk_invalidation");
        byte[] vsDxbc = LocalDxbc.BuildFullscreenQuadVs();
        var payload = Encoding.UTF8.GetBytes("validated-artifact-payload");
        var keyDigest = ShaderContentDigest.ComputeUtf8("invalidation-entry");

        var hwBase = new ShaderCacheHardwareFingerprint(
            VendorId: 0x1002u,
            DeviceId: 0x7480u,
            DriverVersion: 100u,
            DriverInfo: "drv-a",
            PipelineCacheUuid: "0123456789abcdef0123456789abcdef",
            DeviceName: "AdapterA");
        var capBase = ShaderCacheCapabilityFingerprint.Empty with { MaxSpirVVersion = SpirVConstants.Version13 };
        var baseStamp = ShaderCacheInvalidationStamp.Create(
            translatorVersion: "trans-v1",
            backendKind: ShaderCacheBackendKind.Vulkan,
            configurationFingerprint: ShaderContentDigest.ComputeUtf8("cfg-1"),
            capabilityFingerprint: capBase.ComputeDigest(),
            hardwareFingerprint: hwBase.ComputeDigest(),
            externalToolFingerprint: string.Empty,
            codeFingerprintOverride: "code-v1");

        var mutatedStamps = new (string Label, ShaderCacheInvalidationStamp Stamp)[]
        {
            ("code", baseStamp with { CodeFingerprint = "code-v2" }),
            ("translator-version", baseStamp with { TranslatorVersion = "trans-v2" }),
            ("backend-kind", baseStamp with { BackendKind = ShaderCacheBackendKind.OpenGl }),
            ("configuration", baseStamp with { ConfigurationFingerprint = ShaderContentDigest.ComputeUtf8("cfg-2") }),
            ("capability", baseStamp with { CapabilityFingerprint = (capBase with { MaxSpirVVersion = SpirVConstants.Version15 }).ComputeDigest() }),
            ("hardware", baseStamp with { HardwareFingerprint = (hwBase with { DeviceId = 0x7481u }).ComputeDigest() }),
            ("driver-version", baseStamp with { HardwareFingerprint = (hwBase with { DriverVersion = 101u }).ComputeDigest() }),
            ("driver-uuid", baseStamp with { HardwareFingerprint = (hwBase with { PipelineCacheUuid = "fedcba9876543210fedcba9876543210" }).ComputeDigest() })
        };

        using (var cache = new PersistentShaderDiskCache(new ShaderDiskCacheOptions(temp.Root, CodeFingerprintOverride: "code-v1")))
        {
            ShaderContentDigest baseDigest = baseStamp.ComputeDigest();
            string artifactPath = cache.GetArtifactPath(ShaderDiskArtifactKind.SpirVTranslation, keyDigest);

            long expectedInvalidations = 0;
            foreach (var (label, mutated) in mutatedStamps)
            {
                Assert.True(cache.WriteSynchronous(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, baseDigest, payload), label);
                Assert.False(cache.TryRead(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, mutated.ComputeDigest(), out _), label);
                expectedInvalidations++;
                Assert.Equal(expectedInvalidations, cache.DiskInvalidations);
                Assert.False(File.Exists(artifactPath), $"Stale entry should be deleted after invalidation ({label}).");
            }

            Assert.True(cache.WriteSynchronous(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, baseDigest, payload));
            byte[] fileBytes = File.ReadAllBytes(artifactPath);
            fileBytes[^1] ^= 0xFF;
            File.WriteAllBytes(artifactPath, fileBytes);

            Assert.False(cache.TryRead(ShaderDiskArtifactKind.SpirVTranslation, keyDigest, baseDigest, out _));
            Assert.Equal(1L, cache.DiskCorruptions);
            Assert.False(File.Exists(artifactPath));
        }

        var profile = VulkanShaderTargetProfile.DefaultVulkan11;
        var translationKey = new ShaderTranslationCacheKey(
            SourceDigest: ShaderContentDigest.Compute(vsDxbc),
            SourceFormat: (int)PreviewShaderIrFormat.Dxbc,
            Stage: (int)ShaderPreviewProgramKind.Vertex,
            EntryPoint: "main",
            SpecializationMode: ShaderTranslationSpecializationMode.Standard,
            Bindless: false,
            EnableDynamicDescriptorIndexing: false,
            EnableTypedBuffers: false,
            EffectiveCapabilityDigest: VulkanShaderArtifactCache.ComputeVulkanCapabilityDigest(profile),
            TranslatorVersion: VulkanDxbcToSpirVTranslator.TranslatorVersion,
            ExternalToolFingerprint: string.Empty,
            CodeFingerprint: "code-v1");
        var translationStamp = ShaderCacheInvalidationStamp.Create(
            VulkanDxbcToSpirVTranslator.TranslatorVersion,
            ShaderCacheBackendKind.Vulkan,
            ShaderContentDigest.Zero,
            translationKey.EffectiveCapabilityDigest,
            ShaderContentDigest.Zero,
            codeFingerprintOverride: "code-v1");

        byte[] expectedSpirV;
        string spirVArtifactPath;
        using (var hub1 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(temp.Root, CodeFingerprintOverride: "code-v1")))
        {
            expectedSpirV = hub1.GetOrTranslateSpirV(
                translationKey,
                translationStamp,
                ShaderPipelineStage.DxbcToSpirV,
                () => VulkanDxbcToSpirVTranslator.Translate(DxbcProgramCache.GetOrParse(hub1, vsDxbc), profile)).AsSpan().ToArray();
            hub1.FlushDiskCache();
            spirVArtifactPath = hub1.DiskCache.GetArtifactPath(ShaderDiskArtifactKind.SpirVTranslation, translationKey.ComputeDigest());
        }

        Assert.True(File.Exists(spirVArtifactPath));
        File.WriteAllBytes(spirVArtifactPath, [0x41, 0x53, 0x53, 0x43, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08]);

        using (var hub2 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(temp.Root, CodeFingerprintOverride: "code-v1")))
        {
            var recomputed = hub2.GetOrTranslateSpirV(
                translationKey,
                translationStamp,
                ShaderPipelineStage.DxbcToSpirV,
                () => VulkanDxbcToSpirVTranslator.Translate(DxbcProgramCache.GetOrParse(hub2, vsDxbc), profile),
                bytes => VulkanShaderTranslator.TryValidateSpirVForCache(bytes, ShaderPreviewProgramKind.Vertex, "main", profile.MaxSpirVVersion),
                out bool memHit,
                out bool diskHit,
                out _);
            Assert.False(memHit);
            Assert.False(diskHit);
            Assert.Equal(1L, hub2.DiskCorruptions);
            Assert.True(recomputed.AsSpan().SequenceEqual(expectedSpirV));
            hub2.FlushDiskCache();
        }

        using (var hub3 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(temp.Root, CodeFingerprintOverride: "code-v1")))
        {
            var reloaded = hub3.GetOrTranslateSpirV(
                translationKey,
                translationStamp,
                ShaderPipelineStage.DxbcToSpirV,
                () => throw new InvalidOperationException("Expected healed cache entry to hit on disk."),
                bytes => VulkanShaderTranslator.TryValidateSpirVForCache(bytes, ShaderPreviewProgramKind.Vertex, "main", profile.MaxSpirVVersion),
                out _,
                out bool diskHit,
                out _);
            Assert.True(diskHit);
            Assert.True(reloaded.AsSpan().SequenceEqual(expectedSpirV));
        }
    }

    [Theory]
    [InlineData(FixtureAndroid60005RelativePath)]
    [InlineData(FixtureAndroid20223RelativePath)]
    public void SceneCacheIsolationAndLazyVulkanReader_PreserveBackendAndDimensionSeparationAndMemoizePasses(string androidFixturePath)
    {
        using var androidManager = new AssetsManager { LazyLoading = true };
        androidManager.LoadFiles(UnityFixtureCorpus.File(androidFixturePath));
        var androidShader = androidManager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(androidManager.ResolveHandle(h)))
            .First(static s => string.Equals(s.m_ParsedForm?.m_Name, "Fixture/Unlit", StringComparison.Ordinal));

        using var windowsManager = new AssetsManager { LazyLoading = true };
        windowsManager.LoadFiles(UnityFixtureCorpus.File(FixtureWindows60005RelativePath));
        var windowsShader = windowsManager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(windowsManager.ResolveHandle(h)))
            .First(static s => string.Equals(s.m_ParsedForm?.m_Name, "Fixture/Unlit", StringComparison.Ordinal));

        var sceneCache = new ShaderPreviewSceneCache();
        var d3dKey = new ShaderPreviewSceneCache.ReaderCacheKey("shared.assets#100", 77L, ShaderPreviewBackendKind.Direct3D11);
        var vkKey = new ShaderPreviewSceneCache.ReaderCacheKey("shared.assets#100", 77L, ShaderPreviewBackendKind.Vulkan);
        Assert.NotEqual(d3dKey, vkKey);

        ShaderPreviewReader d3dReader = ShaderPreviewReader.Read(windowsShader);
        ShaderPreviewReader vkReader = ShaderPreviewReader.ReadVulkan(androidShader);

        Assert.Same(d3dReader, sceneCache.GetOrAddReader(d3dKey, () => d3dReader));
        Assert.Same(vkReader, sceneCache.GetOrAddReader(vkKey, () => vkReader));
        Assert.True(sceneCache.TryGetReader(d3dKey, out var gotD3d));
        Assert.True(sceneCache.TryGetReader(vkKey, out var gotVk));
        Assert.Same(d3dReader, gotD3d);
        Assert.Same(vkReader, gotVk);
        Assert.NotSame(gotD3d, gotVk);

        var tex2D = new ShaderPreviewSceneCache.TextureCacheKey("shared.assets#100", 88L, LinearColorSpace: true, ShaderPreviewTextureDimension.Texture2D);
        var texCube = new ShaderPreviewSceneCache.TextureCacheKey("shared.assets#100", 88L, LinearColorSpace: true, ShaderPreviewTextureDimension.Cube);
        var texArray = new ShaderPreviewSceneCache.TextureCacheKey("shared.assets#100", 88L, LinearColorSpace: true, ShaderPreviewTextureDimension.Texture2DArray);
        var tex3D = new ShaderPreviewSceneCache.TextureCacheKey("shared.assets#100", 88L, LinearColorSpace: true, ShaderPreviewTextureDimension.Texture3D);
        Assert.Equal(4, new HashSet<ShaderPreviewSceneCache.TextureCacheKey> { tex2D, texCube, texArray, tex3D }.Count);

        byte[] px2D = [255, 0, 0, 255];
        byte[] pxCube = [0, 255, 0, 255];
        sceneCache.GetOrAddTexture(tex2D, () => new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, px2D, 1, 1, 1, 0, Dimension: ShaderPreviewTextureDimension.Texture2D));
        sceneCache.GetOrAddTexture(texCube, () => new ShaderPreviewTexture(1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pxCube, 1, 1, 1, 0, Dimension: ShaderPreviewTextureDimension.Cube));
        Assert.True(sceneCache.TryGetTexture(tex2D, out var got2D));
        Assert.True(sceneCache.TryGetTexture(texCube, out var gotCube));
        Assert.Equal(ShaderPreviewTextureDimension.Texture2D, got2D!.Dimension);
        Assert.Equal(ShaderPreviewTextureDimension.Cube, gotCube!.Dimension);
        Assert.Equal(255, got2D.Pixels[0]);
        Assert.Equal(255, gotCube.Pixels[1]);

        Assert.NotEmpty(vkReader.SubShaders);
        var subShader = vkReader.SubShaders[0];
        var passDef = subShader.Passes.First(static p => p.Type == PassType.Normal);
        var keywords = new HashSet<string>(vkReader.DefaultKeywords, StringComparer.Ordinal);
        var first = vkReader.PreparePass(subShader, passDef, keywords, vkReader.Values);
        var second = vkReader.PreparePass(subShader, passDef, keywords, vkReader.Values);

        Assert.Same(first.Vertex, second.Vertex);
        Assert.Same(first.Fragment, second.Fragment);
        Assert.Equal(first.State, second.State);
        Assert.Equal(first.Keywords, second.Keywords);
        Assert.True(first.Vertex.Bytecode.AsSpan().SequenceEqual(second.Vertex.Bytecode));
        Assert.True(first.Fragment.Bytecode.AsSpan().SequenceEqual(second.Fragment.Bytecode));
    }

    [Fact]
    public void MaterialBatchExecutor_DeduplicatesDistinctLightmapIndicesWithIdenticalFlags()
    {
        string fixturePath = UnityFixtureCorpus.File(FixtureWindows60003RelativePath);
        string materialFileName;
        long materialPathId;
        using (var probe = new AssetsManager { LazyLoading = true })
        {
            probe.LoadFiles(fixturePath);
            var handle = probe.ProjectIndex.GetHandles()
                .First(static h => h.Type == ClassIDType.Material && string.Equals(h.Name, "fixture_mat", StringComparison.Ordinal));
            materialFileName = handle.SerializedFileName;
            materialPathId = handle.PathID;
        }

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "LightmapDedupScene",
            Environment = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition
            },
            Lightmaps =
            [
                new Scene3DLightmapEntry(0, new Scene3DAssetRef("lm0.assets", 10L), Scene3DAssetRef.Empty, Scene3DAssetRef.Empty),
                new Scene3DLightmapEntry(1, new Scene3DAssetRef("lm1.assets", 11L), Scene3DAssetRef.Empty, Scene3DAssetRef.Empty),
                new Scene3DLightmapEntry(2, new Scene3DAssetRef("lm2.assets", 12L), new Scene3DAssetRef("dir2.assets", 13L), Scene3DAssetRef.Empty)
            ]
        };

        var itemLm0 = new Scene3DRenderItem { Index = 0, MeshIndex = -1, Name = "lm0_item", MaterialName = "fixture_mat", MaterialSourceFileName = materialFileName, MaterialPathId = materialPathId, LightmapIndex = 0 };
        var itemLm1 = new Scene3DRenderItem { Index = 1, MeshIndex = -1, Name = "lm1_item", MaterialName = "fixture_mat", MaterialSourceFileName = materialFileName, MaterialPathId = materialPathId, LightmapIndex = 1 };
        var itemLm2 = new Scene3DRenderItem { Index = 2, MeshIndex = -1, Name = "lm2_item", MaterialName = "fixture_mat", MaterialSourceFileName = materialFileName, MaterialPathId = materialPathId, LightmapIndex = 2 };

        var lightmapLookup = Scene3DMaterialPreparer.BuildSceneLightmapLookup(snapshot, out bool hasShadowmask);
        var opt0 = Scene3DMaterialPreparer.ResolveEffectiveOptions(snapshot, itemLm0, null, hasShadowmask, lightmapLookup);
        var opt1 = Scene3DMaterialPreparer.ResolveEffectiveOptions(snapshot, itemLm1, null, hasShadowmask, lightmapLookup);
        var opt2 = Scene3DMaterialPreparer.ResolveEffectiveOptions(snapshot, itemLm2, null, hasShadowmask, lightmapLookup);
        Assert.Equal(opt0, opt1);
        Assert.NotEqual(opt0, opt2);

        using var mainManager = new AssetsManager { LazyLoading = true };
        var cache = new ShaderPreviewSceneCache();
        using var session = new Scene3DShaderAssetSession(
            mainManager,
            name => string.Equals(name, materialFileName, StringComparison.OrdinalIgnoreCase) ? fixturePath : null);

        var prepared = new PreparedScene3DShaderMaterial?[3];
        var errors = new Exception?[3];
        var callbackOrder = new List<int>(3);

        var requests = new Scene3DShaderMaterialBatchRequest[]
        {
            new(RequestIndex: 0, Item: itemLm0, PrepareOptions: null),
            new(RequestIndex: 2, Item: itemLm2, PrepareOptions: null),
            new(RequestIndex: 1, Item: itemLm1, PrepareOptions: null)
        };

        session.TryPrepareMaterialBatch(
            snapshot,
            requests,
            cache,
            (reqIndex, mat, err) =>
            {
                callbackOrder.Add(reqIndex);
                prepared[reqIndex] = mat;
                errors[reqIndex] = err;
            },
            CancellationToken.None,
            maxDegreeOfParallelism: 1);

        Assert.Equal([0, 1, 2], callbackOrder);
        Assert.Null(errors[0]);
        Assert.Null(errors[1]);
        Assert.Null(errors[2]);
        Assert.NotNull(prepared[0]);
        Assert.Same(prepared[0], prepared[1]);
        Assert.NotSame(prepared[0], prepared[2]);
    }

    [Fact]
    public void PreparationPlanner_PreservesActiveSceneOrderAndScalesConcurrencyWithoutCap()
    {
        Assert.Equal(16, Scene3DShaderWavePlanner.ResolvePrepConcurrency(isAssetStreamingActive: false, processorCount: 16));
        Assert.Equal(32, Scene3DShaderWavePlanner.ResolvePrepConcurrency(isAssetStreamingActive: false, processorCount: 32));
        Assert.Equal(8, Scene3DShaderWavePlanner.ResolvePrepConcurrency(isAssetStreamingActive: true, processorCount: 16));
        Assert.Equal(12, Scene3DShaderWavePlanner.ResolvePrepConcurrency(isAssetStreamingActive: true, processorCount: 24));
        Assert.Equal(1, Scene3DShaderWavePlanner.ResolvePrepConcurrency(isAssetStreamingActive: true, processorCount: 1));

        var offscreenActive = new Scene3DRenderItem { Index = 0, Name = "offscreen_active", IsActive = true };
        var visibleInactive = new Scene3DRenderItem { Index = 1, Name = "visible_inactive", IsActive = false };
        var visibleActiveFar = new Scene3DRenderItem { Index = 2, Name = "visible_active_far", IsActive = true };
        var visibleActiveNear = new Scene3DRenderItem { Index = 3, Name = "visible_active_near", IsActive = true };
        var offscreenInactive = new Scene3DRenderItem { Index = 4, Name = "offscreen_inactive", IsActive = false };

        var snapshot = new Scene3DPreviewSnapshot
        {
            Items = [offscreenActive, visibleInactive, visibleActiveFar, visibleActiveNear, offscreenInactive]
        };

        var orderedWithInactive = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, includeInactive: true);
        Assert.Equal([0, 2, 3, 1, 4], orderedWithInactive.Select(static i => i.Index).ToArray());

        var orderedActiveOnly = Scene3DShaderWavePlanner.BuildPreparationOrder(snapshot, includeInactive: false);
        Assert.Equal([0, 2, 3], orderedActiveOnly.Select(static i => i.Index).ToArray());

        var directionalOnly = new Scene3DLightInfo[]
        {
            new("Sun", LightType.Directional, new(0f, -1f, 0f), new(1f, 1f, 1f), 1f, 0f, IsEnabled: true)
        };
        Assert.Equal(0, Scene3DShaderWavePlanner.CountSceneAdditionalLights(directionalOnly));
        Assert.Equal(0, Scene3DShaderWavePlanner.CountSceneAdditionalLights(Array.Empty<Scene3DLightInfo>()));

        var directionalPlusPoints = new Scene3DLightInfo[]
        {
            new("Sun", LightType.Directional, new(0f, -1f, 0f), new(1f, 1f, 1f), 1f, 0f, IsEnabled: true),
            new("PointA", LightType.Point, new(1f, 2f, 3f), new(1f, 0.8f, 0.6f), 2f, 10f, IsEnabled: true),
            new("PointB", LightType.Point, new(-1f, 2f, 3f), new(0.6f, 0.8f, 1f), 2f, 10f, IsEnabled: true),
            new("Disabled", LightType.Point, new(0f, 2f, 0f), new(1f, 1f, 1f), 2f, 10f, IsEnabled: false)
        };
        Assert.Equal(2, Scene3DShaderWavePlanner.CountSceneAdditionalLights(directionalPlusPoints));
    }

    [Fact]
    public void NonInstancedMaterialsAndSingleLightScenes_SkipUnusedInstancingAndForwardAddPasses()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File(FixtureWindows60005RelativePath));
        var shader = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .First(static s => string.Equals(s.m_ParsedForm?.m_Name, "Standard", StringComparison.Ordinal));
        var material = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Material)
            .Select(h => Assert.IsType<Material>(manager.ResolveHandle(h)))
            .First(static m => string.Equals(m.m_Name, "fixture_standard", StringComparison.Ordinal));

        material.m_EnableInstancingVariants = false;
        var emptyKeywords = new HashSet<string>(StringComparer.Ordinal);
        var emptyValues = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal);
        Assert.False(VariantSelectionStage.MaterialAllowsInstancing(material, emptyKeywords, emptyValues));
        Assert.True(VariantSelectionStage.MaterialAllowsInstancing(material, new HashSet<string>(StringComparer.Ordinal) { "INSTANCING_ON" }, emptyValues));
        Assert.True(VariantSelectionStage.MaterialAllowsInstancing(material, emptyKeywords, new Dictionary<string, NumericsVector4>(StringComparer.Ordinal) { ["_EnableInstancing"] = new(1f, 0f, 0f, 0f) }));

        material.m_EnableInstancingVariants = true;
        Assert.True(VariantSelectionStage.MaterialAllowsInstancing(material, emptyKeywords, emptyValues));
        material.m_EnableInstancingVariants = false;

        var scene = ShaderPreviewService.PrepareForScene3D(
            shader,
            material,
            static (_, _) => { },
            manager.ResolveHandle,
            CancellationToken.None,
            cache: new ShaderPreviewSceneCache(),
            sceneOptions: new Scene3DShaderPrepareOptions(EnableAdditionalLights: false));

        Assert.Null(scene.ForwardAddDraw);
        var draws = scene.Operations.OfType<ShaderPreviewDraw>().ToArray();
        Assert.NotEmpty(draws);
        Assert.All(draws, static draw => Assert.Null(draw.InstancedPass));
    }

    [Fact]
    public void D3D11PreviewDevice_DeduplicatesShadersInputLayoutsAndStatesWithoutLeaks()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(D3D11PreviewDevice.IsSupportedOnCurrentHost());
            Assert.Throws<PlatformNotSupportedException>(() => new D3D11PreviewDevice());
            return;
        }
        Assert.True(D3D11PreviewDevice.IsSupportedOnCurrentHost(), "D3D11 device must be available on this Windows host.");

        using var device = new D3D11PreviewDevice();
        byte[] vsCode = SceneRendererBuiltinShaders.FallbackPbrVs;
        byte[] psCode = SceneRendererBuiltinShaders.FallbackPbrPs;
        var attrs = ShaderPreviewRenderer.ExtractVertexAttributes(vsCode, usesSecondaryUv: false, uiElements: false);
        Assert.NotEmpty(attrs);

        var vsStage = new ShaderPreviewStage(vsCode, [], []);
        var psStage = new ShaderPreviewStage(psCode, [], []);
        var stateBack = new ShaderPreviewState { Cull = ShaderPreviewCull.Back, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual, Blend = false };
        var stateOff = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = true, ZTest = ShaderPreviewDepth.LEqual, Blend = false };

        var pipe1 = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(vsStage, psStage, stateBack, attrs, ShaderPreviewRenderer.VertexStride));
        var pipe2 = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(vsStage, psStage, stateBack, attrs, ShaderPreviewRenderer.VertexStride));
        var pipe3 = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(vsStage, psStage, stateOff, attrs, ShaderPreviewRenderer.VertexStride));
        var sampler1 = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
        var sampler2 = device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));

        Assert.Equal(2L, device.ShadersCreated);
        Assert.Equal(4L, device.ShaderCacheHits);
        Assert.Equal(1L, device.InputLayoutsCreated);
        Assert.Equal(2L, device.InputLayoutCacheHits);
        Assert.True(device.StateObjectsCreated > 0);
        Assert.True(device.StateObjectCacheHits > 0);

        device.DestroyGraphicsPipeline(pipe1);
        device.DestroyGraphicsPipeline(pipe2);
        device.DestroyGraphicsPipeline(pipe3);
        device.DestroySampler(sampler1);
        device.DestroySampler(sampler2);

        Assert.Equal(0, device.CachedShaderCount);
        Assert.Equal(0, device.CachedInputLayoutCount);
        Assert.Equal(0, device.CachedBlendStateCount);
        Assert.Equal(0, device.CachedDepthStateCount);
        Assert.Equal(0, device.CachedRasterizerStateCount);
        Assert.Equal(0, device.CachedSamplerStateCount);
    }

    [Fact]
    public void VulkanPreviewDevice_DeduplicatesShaderModulesAndReopensFromDiskCacheWithoutWarnings()
    {
        bool available = VulkanPreviewDevice.IsAvailable(out string? unavailableReason, forceSoftware: false);
        Assert.True(available, $"Vulkan device must be available on this host: {unavailableReason}");

        using var temp = new TempCacheDirectory("vulkan_reopen");
        using var loggerScope = new WarningCaptureScope();

        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File(FixtureWindows60005RelativePath));
        var fixtureShader = manager.ProjectIndex.GetHandles()
            .Where(static h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .First(static s => string.Equals(s.m_ParsedForm?.m_Name, "Fixture/Unlit", StringComparison.Ordinal));
        var fixtureScene = ShaderPreviewService.Prepare(fixtureShader, null, static (_, _) => { }, manager.ResolveHandle, CancellationToken.None);
        var fixtureDraw = fixtureScene.Operations.OfType<ShaderPreviewDraw>().First();
        var fixtureAttrs = ShaderPreviewRenderer.ExtractVertexAttributes(fixtureDraw.Pass.Vertex.Bytecode, usesSecondaryUv: false, uiElements: false);

        byte[] quadVs = LocalDxbc.BuildFullscreenQuadVs();
        byte[] quadPs = LocalDxbc.BuildConstantColorPs(0.2f, 0.8f, 0.4f, 1.0f);
        var quadAttrs = QuadVertexAttributes;

        var baseState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always, Blend = false };
        var fixturePipeCw = new PreviewGraphicsPipelineDesc(fixtureDraw.Pass.Vertex, fixtureDraw.Pass.Fragment, baseState, fixtureAttrs, ShaderPreviewRenderer.VertexStride, FrontCounterClockwise: false);
        var fixturePipeCcw = fixturePipeCw with { FrontCounterClockwise = true };
        var quadPipeDesc = new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(quadVs, [], []),
            new ShaderPreviewStage(quadPs, [], []),
            baseState,
            quadAttrs,
            QuadVertexStride);

        using (var hub1 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(temp.Root)))
        using (var device1 = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false, PipelineCacheDirectory: temp.Root, ArtifactShareHub: hub1)))
        {
            using (device1.EnterContextScope())
            {
                var p1 = device1.CreateGraphicsPipeline(fixturePipeCw);
                var p2 = device1.CreateGraphicsPipeline(fixturePipeCcw);
                var pq = device1.CreateGraphicsPipeline(quadPipeDesc);
                Assert.True(p1.IsValid && p2.IsValid && pq.IsValid);

                Assert.Equal(4L, device1.Stats.ShaderModulesCreated);
                Assert.Equal(2L, device1.Stats.ShaderModuleCacheHits);
                Assert.Equal(0L, device1.Stats.ShaderTranslationDiskHits);

                byte[] pixels = RenderSolidQuad(device1, pq, size: 32);
                AssertCenterColor(pixels, size: 32, expectedR: 51, expectedG: 204, expectedB: 102, expectedA: 255);
            }
        }

        Assert.True(Directory.EnumerateFiles(temp.Root, "*.ascache", SearchOption.AllDirectories).Any());

        using (var hub2 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(temp.Root)))
        using (var device2 = new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false, PipelineCacheDirectory: temp.Root, ArtifactShareHub: hub2)))
        {
            using (device2.EnterContextScope())
            {
                var p1 = device2.CreateGraphicsPipeline(fixturePipeCw);
                var p2 = device2.CreateGraphicsPipeline(fixturePipeCcw);
                var pq = device2.CreateGraphicsPipeline(quadPipeDesc);
                Assert.True(p1.IsValid && p2.IsValid && pq.IsValid);

                byte[] pixels = RenderSolidQuad(device2, pq, size: 32);
                AssertCenterColor(pixels, size: 32, expectedR: 51, expectedG: 204, expectedB: 102, expectedA: 255);

                Assert.Equal(4L, device2.Stats.ShaderTranslationDiskHits);
                Assert.Equal(4L, device2.Stats.ShaderModulesCreated);
                Assert.Equal(2L, device2.Stats.ShaderModuleCacheHits);
                Assert.True(hub2.DiskHits >= 4L);
                Assert.Equal(4L, hub2.Telemetry.Snapshot().GetStage(ShaderPipelineStage.DxbcToSpirV).DiskHits);
            }
        }

        Assert.Empty(loggerScope.Warnings);
    }

    [Fact]
    public void OpenGlPreviewDevice_DeduplicatesProgramsAndReopensFromDiskCacheWithoutWarnings()
    {
        bool available = OpenGlOffscreenContext.IsAvailable(out string? unavailableReason);
        Assert.True(available, $"OpenGL offscreen context must be available on this host: {unavailableReason}");

        Assert.False(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("NVIDIA Corporation", explicitOverride: false));
        Assert.True(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("ATI Technologies Inc.", explicitOverride: true));
        Assert.True(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("AMD", explicitOverride: true));
        if (OperatingSystem.IsWindows())
        {
            Assert.False(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("ATI Technologies Inc."));
            Assert.False(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("AMD"));
            Assert.False(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("Advanced Micro Devices, Inc."));
            Assert.True(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("NVIDIA Corporation"));
            Assert.True(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("Microsoft Corporation"));
            Assert.True(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("Imagination Technologies"));
            Assert.True(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache(null));
        }
        else
        {
            Assert.True(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("ATI Technologies Inc."));
            Assert.True(OpenGlPipelineCompiler.ShouldUseProgramBinaryDiskCache("AMD"));
        }

        using var temp = new TempCacheDirectory("opengl_reopen");
        using var loggerScope = new WarningCaptureScope();

        byte[] quadVs = LocalDxbc.BuildFullscreenQuadVs();
        byte[] quadPs = LocalDxbc.BuildConstantColorPs(0.25f, 0.75f, 0.5f, 1.0f);
        var stateOpaque = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always, Blend = false };
        var stateBlend = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always, Blend = true };
        var pipeDescA = new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(quadVs, [], []),
            new ShaderPreviewStage(quadPs, [], []),
            stateOpaque,
            QuadVertexAttributes,
            QuadVertexStride,
            FrontCounterClockwise: false);
        var pipeDescB = pipeDescA with { State = stateBlend, FrontCounterClockwise = true };

        bool supportsProgramBinary;
        bool defaultUsesProgramBinary;
        string defaultCacheDir = Path.Combine(temp.Root, "default");
        using (var hub1 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(defaultCacheDir)))
        {
            hub1.Telemetry.RegisterUiThread(Environment.CurrentManagedThreadId);
            try
            {
                using (var device1 = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false, shareHub: hub1))
                {
                    supportsProgramBinary = device1.SupportsProgramBinary;
                    defaultUsesProgramBinary = device1.UsesProgramBinaryDiskCache;
                    using (device1.EnterContextScope())
                    {
                        var p1 = device1.CreateGraphicsPipeline(pipeDescA);
                        var p2 = device1.CreateGraphicsPipeline(pipeDescB);
                        Assert.True(p1.IsValid && p2.IsValid);
                        Assert.Equal(1L, device1.ProgramsCompiled);
                        Assert.Equal(1L, device1.ProgramCacheHits);
                        Assert.Equal(0L, device1.GlslDiskHits);
                        Assert.Equal(0L, device1.ProgramBinaryDiskHits);
                        if (!defaultUsesProgramBinary)
                        {
                            Assert.Equal(0L, device1.ProgramBinaryDiskMisses);
                        }

                        byte[] pixels = RenderSolidQuad(device1, p1, size: 32);
                        AssertCenterColor(pixels, size: 32, expectedR: 64, expectedG: 191, expectedB: 128, expectedA: 255);
                    }
                }
                Assert.Equal(1L, hub1.Telemetry.Snapshot().UiThreadSyncCompiles);
                hub1.FlushDiskCache();
            }
            finally
            {
                hub1.Telemetry.ClearUiThread();
            }
        }

        using (var hub2 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(defaultCacheDir)))
        {
            using (var device2 = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false, shareHub: hub2))
            {
                Assert.Equal(defaultUsesProgramBinary, device2.UsesProgramBinaryDiskCache);
                using (device2.EnterContextScope())
                {
                    var p1 = device2.CreateGraphicsPipeline(pipeDescA);
                    var p2 = device2.CreateGraphicsPipeline(pipeDescB);
                    Assert.True(p1.IsValid && p2.IsValid);
                    Assert.True(device2.GlslDiskHits > 0);
                    Assert.Equal(1L, device2.ProgramCacheHits);
                    if (!defaultUsesProgramBinary)
                    {
                        Assert.Equal(0L, device2.ProgramBinaryDiskHits);
                        Assert.Equal(0L, device2.ProgramBinaryDiskMisses);
                        Assert.Equal(1L, device2.ProgramsCompiled);
                    }
                    else
                    {
                        Assert.Equal(1L, device2.ProgramBinaryDiskHits);
                        Assert.Equal(0L, device2.ProgramBinaryDiskMisses);
                        Assert.Equal(0L, device2.ProgramsCompiled);
                    }

                    byte[] pixels = RenderSolidQuad(device2, p1, size: 32);
                    AssertCenterColor(pixels, size: 32, expectedR: 64, expectedG: 191, expectedB: 128, expectedA: 255);
                }
            }
            hub2.FlushDiskCache();
        }

        string glslOnlyDir = Path.Combine(temp.Root, "glsl-only");
        using (var glslHub1 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(glslOnlyDir)))
        {
            using (var glslDevice1 = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false, shareHub: glslHub1, enableProgramBinaryDiskCache: false))
            {
                Assert.False(glslDevice1.UsesProgramBinaryDiskCache);
                using (glslDevice1.EnterContextScope())
                {
                    var p1 = glslDevice1.CreateGraphicsPipeline(pipeDescA);
                    var p2 = glslDevice1.CreateGraphicsPipeline(pipeDescB);
                    Assert.True(p1.IsValid && p2.IsValid);
                    Assert.Equal(1L, glslDevice1.ProgramsCompiled);
                    Assert.Equal(1L, glslDevice1.ProgramCacheHits);
                    Assert.Equal(0L, glslDevice1.ProgramBinaryDiskMisses);

                    byte[] pixels = RenderSolidQuad(glslDevice1, p1, size: 32);
                    AssertCenterColor(pixels, size: 32, expectedR: 64, expectedG: 191, expectedB: 128, expectedA: 255);
                }
            }
            glslHub1.FlushDiskCache();
        }

        string glslOnlyBinaryDir = Path.Combine(glslOnlyDir, nameof(ShaderDiskArtifactKind.OpenGlProgramBinary));
        Assert.False(Directory.Exists(glslOnlyBinaryDir));

        using (var glslHub2 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(glslOnlyDir)))
        {
            using (var glslDevice2 = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false, shareHub: glslHub2, enableProgramBinaryDiskCache: false))
            {
                Assert.False(glslDevice2.UsesProgramBinaryDiskCache);
                using (glslDevice2.EnterContextScope())
                {
                    var p1 = glslDevice2.CreateGraphicsPipeline(pipeDescA);
                    var p2 = glslDevice2.CreateGraphicsPipeline(pipeDescB);
                    Assert.True(p1.IsValid && p2.IsValid);
                    Assert.Equal(1L, glslDevice2.GlslDiskHits);
                    Assert.Equal(1L, glslDevice2.ProgramCacheHits);
                    Assert.Equal(0L, glslDevice2.ProgramBinaryDiskHits);
                    Assert.Equal(0L, glslDevice2.ProgramBinaryDiskMisses);
                    Assert.Equal(1L, glslDevice2.ProgramsCompiled);

                    byte[] pixels = RenderSolidQuad(glslDevice2, p1, size: 32);
                    AssertCenterColor(pixels, size: 32, expectedR: 64, expectedG: 191, expectedB: 128, expectedA: 255);
                }
            }
        }

        if (supportsProgramBinary)
        {
            string binaryDir = Path.Combine(temp.Root, "binary-roundtrip");
            using (var binaryHub1 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(binaryDir)))
            {
                using (var binaryDevice1 = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false, shareHub: binaryHub1, enableProgramBinaryDiskCache: true))
                {
                    Assert.True(binaryDevice1.UsesProgramBinaryDiskCache);
                    using (binaryDevice1.EnterContextScope())
                    {
                        var p1 = binaryDevice1.CreateGraphicsPipeline(pipeDescA);
                        var p2 = binaryDevice1.CreateGraphicsPipeline(pipeDescB);
                        Assert.True(p1.IsValid && p2.IsValid);
                        Assert.Equal(1L, binaryDevice1.ProgramsCompiled);
                        Assert.Equal(1L, binaryDevice1.ProgramCacheHits);
                        Assert.Equal(0L, binaryDevice1.ProgramBinaryDiskHits);
                        Assert.Equal(1L, binaryDevice1.ProgramBinaryDiskMisses);

                        byte[] pixels = RenderSolidQuad(binaryDevice1, p1, size: 32);
                        AssertCenterColor(pixels, size: 32, expectedR: 64, expectedG: 191, expectedB: 128, expectedA: 255);
                    }
                }
                binaryHub1.FlushDiskCache();
            }

            string binaryArtifactDir = Path.Combine(binaryDir, nameof(ShaderDiskArtifactKind.OpenGlProgramBinary));
            Assert.True(Directory.Exists(binaryArtifactDir));
            string[] binaryFiles = Directory.EnumerateFiles(binaryArtifactDir, "*.ascache", SearchOption.AllDirectories).ToArray();
            Assert.Single(binaryFiles);

            using (var binaryHub2 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(binaryDir)))
            {
                binaryHub2.Telemetry.RegisterUiThread(Environment.CurrentManagedThreadId);
                try
                {
                    using (var binaryDevice2 = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false, shareHub: binaryHub2, enableProgramBinaryDiskCache: true))
                    {
                        Assert.True(binaryDevice2.UsesProgramBinaryDiskCache);
                        using (binaryDevice2.EnterContextScope())
                        {
                            var p1 = binaryDevice2.CreateGraphicsPipeline(pipeDescA);
                            var p2 = binaryDevice2.CreateGraphicsPipeline(pipeDescB);
                            Assert.True(p1.IsValid && p2.IsValid);
                            Assert.Equal(1L, binaryDevice2.GlslDiskHits);
                            Assert.Equal(1L, binaryDevice2.ProgramBinaryDiskHits);
                            Assert.Equal(0L, binaryDevice2.ProgramBinaryDiskMisses);
                            Assert.Equal(0L, binaryDevice2.ProgramsCompiled);
                            Assert.Equal(1L, binaryDevice2.ProgramCacheHits);

                            byte[] pixels = RenderSolidQuad(binaryDevice2, p1, size: 32);
                            AssertCenterColor(pixels, size: 32, expectedR: 64, expectedG: 191, expectedB: 128, expectedA: 255);
                        }
                    }
                    Assert.Equal(0L, binaryHub2.Telemetry.Snapshot().UiThreadSyncCompiles);
                }
                finally
                {
                    binaryHub2.Telemetry.ClearUiThread();
                }
            }

            byte[] corruptPayload = File.ReadAllBytes(binaryFiles[0]);
            corruptPayload[^1] ^= 0xFF;
            File.WriteAllBytes(binaryFiles[0], corruptPayload);

            using (var binaryHub3 = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(binaryDir)))
            {
                using (var binaryDevice3 = new OpenGlPreviewDevice(forceSoftware: null, forceGl41Profile: false, shareHub: binaryHub3, enableProgramBinaryDiskCache: true))
                {
                    Assert.True(binaryDevice3.UsesProgramBinaryDiskCache);
                    using (binaryDevice3.EnterContextScope())
                    {
                        var p1 = binaryDevice3.CreateGraphicsPipeline(pipeDescA);
                        Assert.True(p1.IsValid);
                        Assert.Equal(1L, binaryDevice3.GlslDiskHits);
                        Assert.Equal(0L, binaryDevice3.ProgramBinaryDiskHits);
                        Assert.Equal(1L, binaryDevice3.ProgramBinaryDiskMisses);
                        Assert.Equal(1L, binaryDevice3.ProgramsCompiled);
                        Assert.Equal(1L, binaryHub3.DiskCorruptions);

                        byte[] pixels = RenderSolidQuad(binaryDevice3, p1, size: 32);
                        AssertCenterColor(pixels, size: 32, expectedR: 64, expectedG: 191, expectedB: 128, expectedA: 255);
                    }
                }
                binaryHub3.FlushDiskCache();
            }
        }

        Assert.Empty(loggerScope.Warnings);
    }

    [Fact]
    public async Task BackgroundTranslation_RecordsZeroUiThreadSyncCompilesAndFailsClosedOnInvalidPayloads()
    {
        using var temp = new TempCacheDirectory("fail_closed");
        using var hub = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(temp.Root));
        int uiThreadId = Environment.CurrentManagedThreadId;
        hub.Telemetry.RegisterUiThread(uiThreadId);
        try
        {
            byte[] validVs = LocalDxbc.BuildFullscreenQuadVs();
            byte[] validPs = LocalDxbc.BuildConstantColorPs(1f, 0f, 0f, 1f);
            var vkProfile = VulkanShaderTargetProfile.DefaultVulkan11;
            var glProfile = GlslTargetProfile.OpenGl45Core;
            var translator = new VulkanShaderTranslator(vkProfile, hub);

            int workerThreadId = await Task.Factory.StartNew(() =>
            {
                hub.Telemetry.RecordUiThreadCheck();
                var spv = translator.ResolveStage(validVs, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main");
                Assert.True(spv.SpirV.Length >= 20);
                var glsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(validVs, validPs, glProfile), hub);
                Assert.False(string.IsNullOrWhiteSpace(glsl.Vertex.GlslSource));
                return Environment.CurrentManagedThreadId;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Assert.NotEqual(uiThreadId, workerThreadId);
            Assert.Equal(0L, hub.Telemetry.Snapshot().UiThreadSyncCompiles);

            using var failHub = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(Path.Combine(temp.Root, "fail-only")));
            var failTranslator = new VulkanShaderTranslator(vkProfile, failHub);

            byte[] corruptDxbc = Encoding.ASCII.GetBytes("DXBCcorrupt_payload_bytes");
            Assert.ThrowsAny<Exception>(() => failTranslator.ResolveStage(corruptDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main"));
            Assert.ThrowsAny<Exception>(() => failTranslator.ResolveStage(corruptDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main"));
            Assert.ThrowsAny<Exception>(() => DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(corruptDxbc, null, glProfile), failHub));

            Assert.Throws<InvalidDataException>(() => failTranslator.ResolveStage(validPs, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main"));
            Assert.Throws<InvalidDataException>(() => failTranslator.ResolveStage(validPs, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main"));
            Assert.Throws<InvalidDataException>(() => DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(validPs, null, glProfile), failHub));

            string corpusDir = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "tools", "AssetStudio.Fuzzing", "Corpus", "dxil-sm6");
            byte[] truncatedDxil = File.ReadAllBytes(Path.Combine(corpusDir, "dxil_truncated_container.bin"));
            byte[] invalidOpcodeDxil = File.ReadAllBytes(Path.Combine(corpusDir, "dxil_synthetic_invalid_opcodes.bin"));
            Assert.ThrowsAny<Exception>(() => failTranslator.ResolveStage(truncatedDxil, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Pixel, "main"));
            Assert.ThrowsAny<Exception>(() => failTranslator.ResolveStage(invalidOpcodeDxil, PreviewShaderIrFormat.Dxil, ShaderPreviewProgramKind.Pixel, "main"));

            byte[] validVsSpirV = VulkanDxbcToSpirVTranslator.Translate(DxbcProgramCache.GetOrParse(failHub, validVs), vkProfile);
            Assert.Throws<InvalidDataException>(() => failTranslator.ResolveStage(validVsSpirV, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Pixel, "main"));
            Assert.Throws<InvalidDataException>(() => failTranslator.ResolveStage(validVsSpirV, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "missing_entry"));

            byte[] corruptSpirV = new byte[24];
            BinaryPrimitives.WriteUInt32LittleEndian(corruptSpirV.AsSpan(0, 4), SpirVConstants.MagicNumber);
            BinaryPrimitives.WriteUInt32LittleEndian(corruptSpirV.AsSpan(4, 4), SpirVConstants.Version13);
            Assert.ThrowsAny<Exception>(() => failTranslator.ResolveStage(corruptSpirV, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "main"));

            Assert.Equal(0, failTranslator.CacheEntryCount);
            Assert.Equal(0L, failHub.DiskHits);
        }
        finally
        {
            hub.Telemetry.ClearUiThread();
        }
    }

    private static void ValidateSpirVStrict(byte[] spirv, uint maxSpirVVersion, string label)
    {
        var validation = SpirVBinaryValidator.Validate(spirv, new SpirVValidationOptions(MaxSpirVVersion: maxSpirVVersion, RequireStrictStringTermination: true));
        string targetEnv = validation.Version >= SpirVConstants.Version15 ? "vulkan1.2" : "vulkan1.1";
        bool ok = SpirVExternalValidator.TryValidateWithSpirVVal(spirv, targetEnv, out string? diagnostics, out bool toolAvailable);
        Assert.True(toolAvailable, "spirv-val must be installed and available on PATH.");
        Assert.True(ok, $"spirv-val ({targetEnv}) failed for {label}: {diagnostics}");
    }

    private static byte[] RenderSolidQuad(IShaderPreviewDevice device, GpuGraphicsPipelineHandle pipeline, int size)
    {
        QuadVertex[] vertices =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f)),
            new(new( 1f, -1f, 0f, 1f), new(1f, 0f)),
            new(new( 1f,  1f, 0f, 1f), new(1f, 1f)),
            new(new(-1f,  1f, 0f, 1f), new(0f, 1f))
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];

        var rt = device.CreateTexture(new PreviewTextureDesc(
            size,
            size,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var vb = device.CreateBuffer<QuadVertex>(vertices, PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer<uint>(indices, PreviewBufferKind.Index);
        try
        {
            device.ClearColor(rt, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(rt, default, pipeline, 0, 0, size, size));
            device.SetGeometry(vb, ib, QuadVertexStride, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(6);
            return device.ReadPixels(rt, size, size, PreviewTextureFormat.Rgba8Unorm);
        }
        finally
        {
            device.DestroyBuffer(ib);
            device.DestroyBuffer(vb);
            device.DestroyTexture(rt);
        }
    }

    private static void AssertCenterColor(byte[] pixels, int size, byte expectedR, byte expectedG, byte expectedB, byte expectedA)
    {
        Assert.Equal(size * size * 4, pixels.Length);
        int center = ((size / 2) * size + (size / 2)) * 4;
        Assert.InRange(pixels[center + 0], (byte)Math.Max(0, expectedR - 2), (byte)Math.Min(255, expectedR + 2));
        Assert.InRange(pixels[center + 1], (byte)Math.Max(0, expectedG - 2), (byte)Math.Min(255, expectedG + 2));
        Assert.InRange(pixels[center + 2], (byte)Math.Max(0, expectedB - 2), (byte)Math.Min(255, expectedB + 2));
        Assert.InRange(pixels[center + 3], (byte)Math.Max(0, expectedA - 2), (byte)Math.Min(255, expectedA + 2));
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct QuadVertex(NumericsVector4 Position, NumericsVector2 Uv);

    private static readonly int QuadVertexStride = Marshal.SizeOf<QuadVertex>();

    private static readonly PreviewVertexAttribute[] QuadVertexAttributes =
    [
        new("POSITION", 0, 0, 4),
        new("TEXCOORD", 0, 16, 2)
    ];

    private sealed class TempCacheDirectory : IDisposable
    {
        public string Root { get; }

        public TempCacheDirectory(string prefix)
        {
            Root = Path.Combine(Path.GetTempPath(), $"assetstudio_cache_opt_{prefix}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Root))
                {
                    Directory.Delete(Root, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private sealed class WarningCaptureScope : IDisposable
    {
        private readonly ILogger _previous;
        private readonly List<string> _warnings = new();

        public WarningCaptureScope()
        {
            _previous = Logger.Default;
            Logger.Default = new CapturingLogger(_warnings);
        }

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                {
                    return _warnings.ToArray();
                }
            }
        }

        public void Dispose() => Logger.Default = _previous;

        private sealed class CapturingLogger(List<string> warnings) : ILogger
        {
            public void Log(LoggerEvent loggerEvent, string message)
            {
                if (loggerEvent == LoggerEvent.Warning)
                {
                    lock (warnings)
                    {
                        warnings.Add(message);
                    }
                }
            }
        }
    }

    private static class LocalDxbc
    {
        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint FloatBits(float value) => BitConverter.SingleToUInt32Bits(value);

        public static byte[] BuildFullscreenQuadVs()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildConstantColorPs(float r, float g, float b, float a)
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(FloatBits(r), FloatBits(g), FloatBits(b), FloatBits(a))]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

        private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
        {
            var words = new List<uint> { 0u };
            foreach (var part in parts)
            {
                if (part is uint u) words.Add(u);
                else if (part is uint[] arr) words.AddRange(arr);
            }
            words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
            body.AddRange(words);
        }

        private static byte[] Assemble(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body)
        {
            var chunks = new List<(string FourCc, byte[] Payload)>();
            if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
            if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));

            var shex = new byte[(2 + body.Count) * 4];
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
            for (int i = 0; i < body.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            }
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(static c => 8 + c.Payload.Length);
            var result = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
                cursor += 8 + chunks[i].Payload.Length;
            }
            return result;
        }

        private static byte[] BuildSigChunk(List<SigSpec> specs)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                data[pos + 21] = specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }
    }
}
