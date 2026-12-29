#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.SpirV;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;

namespace AssetStudio.Tests;

public sealed class DxbcToSpirVEquivalenceAndValidationTests
{
    [Fact]
    public void RealDxbcCorpus_AllPipelinesBuiltinsFallbackMdiAndCompactIndirect_AreDeterministicValidAndReflectable()
    {
        string repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        string pipelinesDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Pipelines");
        string[] dxbcFiles = Directory.GetFiles(pipelinesDir, "*.dxbc")
            .OrderBy(static p => Path.GetFileName(p), StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(53, dxbcFiles.Length);
        string[] manifestResources = typeof(SceneRendererBuiltinShaders).Assembly.GetManifestResourceNames();
        Assert.Contains("SceneReflectionSurface.dxbc", manifestResources);
        Assert.Contains("SceneVolumetricFogDensity.dxbc", manifestResources);
        Assert.Contains(Path.Combine(pipelinesDir, "HighlightPlusComposite.dxbc"), dxbcFiles);
        Assert.Contains("HighlightPlusComposite.dxbc", manifestResources);
        foreach (string requiredDxbc in new[] { "SceneParticleVs.dxbc", "SceneParticlePs.dxbc", "SceneUiVs.dxbc", "SceneUiPs.dxbc" })
        {
            Assert.Contains(Path.Combine(pipelinesDir, requiredDxbc), dxbcFiles);
            Assert.Contains(requiredDxbc, manifestResources);
        }

        var reflector = CreatePermissiveReflector();
        var defaultProfile = VulkanShaderTargetProfile.DefaultVulkan11;
        var bindlessProfile = defaultProfile with { SupportsBindlessTextures = true };

        // Every embedded Services/Pipelines/*.dxbc file.
        foreach (string file in dxbcFiles)
        {
            byte[] dxbcBytes = File.ReadAllBytes(file);
            var prog = DxbcParser.Parse(dxbcBytes);
            byte[] spv1 = VulkanDxbcToSpirVTranslator.Translate(prog, defaultProfile);
            byte[] spv2 = VulkanDxbcToSpirVTranslator.Translate(prog, defaultProfile);

            Assert.True(spv1.AsSpan().SequenceEqual(spv2), $"Non-deterministic SPIR-V output for {Path.GetFileName(file)}.");
            ValidateAndReflectSpirV(spv1, prog.Stage, defaultProfile.MaxSpirVVersion, reflector, Path.GetFileName(file));
        }

        // All 32 SceneRendererBuiltinShaders byte[] blobs.
        var builtinProps = typeof(SceneRendererBuiltinShaders)
            .GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(static p => p.PropertyType == typeof(byte[]))
            .OrderBy(static p => p.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.True(builtinProps.Length >= 32, $"Expected at least 32 SceneRendererBuiltinShaders blobs, found {builtinProps.Length}.");

        foreach (var prop in builtinProps)
        {
            byte[] dxbcBytes = Assert.IsType<byte[]>(prop.GetValue(null));
            var prog = DxbcParser.Parse(dxbcBytes);
            byte[] spv1 = VulkanDxbcToSpirVTranslator.Translate(prog, defaultProfile);
            byte[] spv2 = VulkanDxbcToSpirVTranslator.Translate(prog, defaultProfile);

            Assert.True(spv1.AsSpan().SequenceEqual(spv2), $"Non-deterministic SPIR-V output for builtin {prop.Name}.");
            ValidateAndReflectSpirV(spv1, prog.Stage, defaultProfile.MaxSpirVVersion, reflector, prop.Name);
        }

        // FallbackPbrMdi (bindless: false and bindless: true) for both VS and PS.
        var fbVs = DxbcParser.Parse(SceneRendererBuiltinShaders.FallbackPbrVs);
        var fbPs = DxbcParser.Parse(SceneRendererBuiltinShaders.FallbackPbrPs);

        foreach (bool bindless in new[] { false, true })
        {
            var profile = bindless ? bindlessProfile : defaultProfile;
            byte[] vsMdi1 = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(fbVs, profile, bindless);
            byte[] vsMdi2 = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(fbVs, profile, bindless);
            Assert.True(vsMdi1.AsSpan().SequenceEqual(vsMdi2));
            var vsRefl = ValidateAndReflectSpirV(vsMdi1, DxbcShaderStage.Vertex, profile.MaxSpirVVersion, reflector, $"FallbackPbrVs_Mdi_{bindless}");
            Assert.Contains(vsRefl.DescriptorBindings, static b => b.Name == "t10_mdi_draws");

            byte[] psMdi1 = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(fbPs, profile, bindless);
            byte[] psMdi2 = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(fbPs, profile, bindless);
            Assert.True(psMdi1.AsSpan().SequenceEqual(psMdi2));
            var psRefl = ValidateAndReflectSpirV(psMdi1, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, $"FallbackPbrPs_Mdi_{bindless}");
            Assert.Contains(psRefl.DescriptorBindings, static b => b.Name == "t10_mdi_draws");
            if (bindless)
            {
                Assert.Contains(psRefl.DescriptorBindings, static b => b.Set == 1 && b.Binding == 0 && b.IsRuntimeArray);
            }
        }

        // Hand-built BuildCompactVisibleIndirectDrawsSpirV compute shader.
        byte[] compact1 = VulkanDxbcToSpirVTranslator.BuildCompactVisibleIndirectDrawsSpirV();
        byte[] compact2 = VulkanDxbcToSpirVTranslator.BuildCompactVisibleIndirectDrawsSpirV();
        Assert.True(compact1.AsSpan().SequenceEqual(compact2));
        ValidateAndReflectSpirV(compact1, DxbcShaderStage.Compute, defaultProfile.MaxSpirVVersion, reflector, "BuildCompactVisibleIndirectDrawsSpirV");

        // All 11 precompiled SM5 DXBC blobs from SceneRendererVulkanMdiAndTranslatorTests.
        var precompiledProfile11 = defaultProfile with
        {
            SupportsGeometryShader = true,
            SupportsTessellationShader = true,
            SupportsFragmentStoresAndAtomics = true,
            SupportsShaderOutputLayer = true
        };
        var precompiledProfile12 = precompiledProfile11 with
        {
            TargetApiVersion = VulkanApi.VK_API_VERSION_1_2,
            MaxSpirVVersion = SpirVConstants.Version15
        };
        var precompiledFields = typeof(SceneRendererVulkanMdiAndTranslatorTests)
            .GetFields(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(static f => f.FieldType == typeof(byte[]) && f.Name.EndsWith("Dxbc", StringComparison.Ordinal))
            .OrderBy(static f => f.Name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(11, precompiledFields.Length);

        foreach (var field in precompiledFields)
        {
            byte[] dxbcBytes = Assert.IsType<byte[]>(field.GetValue(null));
            var prog = DxbcParser.Parse(dxbcBytes);
            byte[] spv11 = VulkanDxbcToSpirVTranslator.Translate(prog, precompiledProfile11);
            var refl11 = ValidateAndReflectSpirV(spv11, prog.Stage, precompiledProfile11.MaxSpirVVersion, reflector, $"Precompiled/{field.Name}/v11");
            if (field.Name is "GsTriangleDxbc" or "HsTriangleDxbc")
            {
                Assert.Equal(3, refl11.OutputVertices);
            }

            byte[] spv12 = VulkanDxbcToSpirVTranslator.Translate(prog, precompiledProfile12);
            ValidateAndReflectSpirV(spv12, prog.Stage, precompiledProfile12.MaxSpirVVersion, reflector, $"Precompiled/{field.Name}/v12");
        }

        // All additional embedded production DXBC shaders (WalkAvatar, AdvancedPostFx, HdrpDeferredLighting, UrpDeferredLighting).
        Type[] additionalShaderHolders =
        [
            typeof(WalkAvatarBuiltinShaders),
            typeof(AdvancedPostFxShaders),
            typeof(HdrpDeferredLighting),
            typeof(UrpDeferredLighting)
        ];
        int additionalValidated = 0;
        foreach (var holder in additionalShaderHolders)
        {
            var byteFields = holder
                .GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Where(static f => f.FieldType == typeof(byte[]))
                .OrderBy(static f => f.Name, StringComparer.Ordinal);
            foreach (var field in byteFields)
            {
                byte[] dxbcBytes = Assert.IsType<byte[]>(field.GetValue(null));
                if (dxbcBytes.Length < 4 || dxbcBytes[0] != (byte)'D' || dxbcBytes[1] != (byte)'X' || dxbcBytes[2] != (byte)'B' || dxbcBytes[3] != (byte)'C')
                {
                    continue;
                }
                var prog = DxbcParser.Parse(dxbcBytes);
                byte[] spv = VulkanDxbcToSpirVTranslator.Translate(prog, defaultProfile);
                ValidateAndReflectSpirV(spv, prog.Stage, defaultProfile.MaxSpirVVersion, reflector, $"{holder.Name}/{field.Name}");
                additionalValidated++;
            }
        }
        Assert.Equal(27, additionalValidated);
    }

    [Fact]
    public void CrossComponent_VulkanTranslatorCacheBindingFormulaAndSpecializationReflectionPacking()
    {
        var profileV11 = VulkanShaderTargetProfile.DefaultVulkan11;
        var profileV12 = profileV11 with { TargetApiVersion = VulkanApi.VK_API_VERSION_1_2, MaxSpirVVersion = SpirVConstants.Version15 };
        var translator = new VulkanShaderTranslator(profileV11);

        byte[] vsDxbc = SceneRendererBuiltinShaders.FallbackPbrVs;
        byte[] psDxbc = SceneRendererBuiltinShaders.FallbackPbrPs;

        // First resolve translates and caches.
        var res1 = translator.ResolveStage(vsDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main");
        Assert.Equal(PreviewShaderIrFormat.Dxbc, res1.SourceFormat);
        Assert.True(res1.WasTranslated);
        Assert.False(res1.FromCache);
        Assert.Equal(1L, translator.TranslationCount);
        Assert.Equal(0L, translator.CacheHitCount);
        Assert.Equal(1, translator.CacheEntryCount);

        // Second resolve hits cache.
        var res2 = translator.ResolveStage(vsDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main");
        Assert.True(res2.FromCache);
        Assert.Same(res1.SpirV, res2.SpirV);
        Assert.Equal(1L, translator.CacheHitCount);

        // Distinct target profile keys a separate cache entry.
        var resV12 = translator.ResolveStage(vsDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main", profileV12);
        Assert.False(resV12.FromCache);
        Assert.Equal(2L, translator.TranslationCount);
        Assert.Equal(2, translator.CacheEntryCount);

        // Native SPIR-V passes through without translation or caching.
        var nativeRes = translator.ResolveStage(res1.SpirV, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "main");
        Assert.False(nativeRes.WasTranslated);
        Assert.False(nativeRes.FromCache);
        Assert.Same(res1.SpirV, nativeRes.SpirV);
        Assert.Equal(1L, translator.NativeSpirVCount);

        // Fail-closed stage mismatch, declared format mismatch, and non-"main" entry point.
        Assert.Throws<InvalidDataException>(() =>
            translator.ResolveStage(psDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "main"));
        Assert.Throws<InvalidDataException>(() =>
            translator.ResolveStage(vsDxbc, PreviewShaderIrFormat.SpirV, ShaderPreviewProgramKind.Vertex, "main"));
        Assert.Throws<NotSupportedException>(() =>
            translator.ResolveStage(vsDxbc, PreviewShaderIrFormat.Dxbc, ShaderPreviewProgramKind.Vertex, "VSMain"));

        // ComputeDxbcBinding <-> SpirVDescriptorBindings inverse round-trip across all stages, banks, and boundary slots.
        foreach (var stage in new[] { DxbcShaderStage.Pixel, DxbcShaderStage.Vertex, DxbcShaderStage.Geometry, DxbcShaderStage.Hull, DxbcShaderStage.Domain, DxbcShaderStage.Compute })
        {
            for (int bank = 0; bank < 4; bank++)
            {
                foreach (int slot in new[] { 0, 1, 15, 127, 128, 255 })
                {
                    int binding = VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(stage, bank, slot);
                    Assert.Equal(SpirVDescriptorBindings.ComputeD3DRegisterBinding((int)stage, bank, slot), binding);
                    Assert.Equal(slot, SpirVDescriptorBindings.DecodeD3DSlot(binding));
                    Assert.Equal(bank, SpirVDescriptorBindings.DecodeD3DBank(binding));
                    Assert.Equal((int)stage, SpirVDescriptorBindings.DecodeD3DStageIndex(binding));
                    Assert.Equal(bank == 3, SpirVDescriptorBindings.IsD3DUavBank(binding));
                    Assert.Equal(bank == 3 && slot >= 128, SpirVDescriptorBindings.IsD3DUavCounterSlot(binding));
                }
            }
        }
        Assert.Throws<NotSupportedException>(() => VulkanDxbcToSpirVTranslator.ComputeDxbcBinding(DxbcShaderStage.Compute, 0, 256));

        // Specialization constant reflection (all 7 types) via both standalone and VulkanSpirVReflector single-pass paths + packing + fail-closed checks.
        byte[] specSpirV = BuildSpirVModuleWithAllSevenSpecConstants(duplicateSpecId: false);
        var reflectedSpecs = VulkanShaderTranslator.ReflectSpecializationConstants(specSpirV);
        Assert.Equal(7, reflectedSpecs.Count);
        Assert.Equal(PreviewSpecializationConstantType.Bool, reflectedSpecs[0].Type);
        Assert.Equal(PreviewSpecializationConstantType.Int32, reflectedSpecs[1].Type);
        Assert.Equal(PreviewSpecializationConstantType.UInt32, reflectedSpecs[2].Type);
        Assert.Equal(PreviewSpecializationConstantType.Float32, reflectedSpecs[3].Type);
        Assert.Equal(PreviewSpecializationConstantType.Int64, reflectedSpecs[4].Type);
        Assert.Equal(PreviewSpecializationConstantType.UInt64, reflectedSpecs[5].Type);
        Assert.Equal(PreviewSpecializationConstantType.Float64, reflectedSpecs[6].Type);

        var specReflector = CreatePermissiveReflector();
        var fullSpecReflection = specReflector.ReflectSpirV(specSpirV, ShaderPreviewProgramKind.Compute, runtimeTextureCount: 1);
        Assert.Equal(reflectedSpecs.Count, fullSpecReflection.SpecializationConstants.Count);
        for (int i = 0; i < reflectedSpecs.Count; i++)
        {
            Assert.Equal(reflectedSpecs[i], fullSpecReflection.SpecializationConstants[i]);
        }

        var packed = VulkanShaderTranslator.ResolveSpecialization(
            reflectedSpecs,
            [
                PreviewSpecializationConstantOverride.FromBool(0u, false),
                PreviewSpecializationConstantOverride.FromInt32(1u, -77),
                PreviewSpecializationConstantOverride.FromUInt32(2u, 0x12345678u),
                PreviewSpecializationConstantOverride.FromFloat(3u, 1.5f),
                PreviewSpecializationConstantOverride.FromInt64(4u, -1234567890123L),
                PreviewSpecializationConstantOverride.FromUInt64(5u, 0xFEDCBA9876543210UL),
                PreviewSpecializationConstantOverride.FromDouble(6u, 3.25)
            ],
            ShaderPreviewProgramKind.Compute);
        Assert.True(packed.HasEntries);
        Assert.Equal(7, packed.MapEntries.Length);
        Assert.Equal(40, packed.Data.Length);

        // Fail-closed: duplicate SpecId in SPIR-V (both standalone and VulkanSpirVReflector single-pass), duplicate override, unknown SpecId, type mismatch, uninitialized override.
        byte[] dupSpecSpirV = BuildSpirVModuleWithAllSevenSpecConstants(duplicateSpecId: true);
        Assert.Throws<InvalidDataException>(() => VulkanShaderTranslator.ReflectSpecializationConstants(dupSpecSpirV));
        Assert.Throws<InvalidDataException>(() => specReflector.ReflectSpirV(dupSpecSpirV, ShaderPreviewProgramKind.Compute, runtimeTextureCount: 1));
        Assert.Throws<InvalidDataException>(() => VulkanShaderTranslator.ResolveSpecialization(
            reflectedSpecs,
            [PreviewSpecializationConstantOverride.FromBool(0u, true), PreviewSpecializationConstantOverride.FromBool(0u, false)],
            ShaderPreviewProgramKind.Compute));
        Assert.Throws<InvalidDataException>(() => VulkanShaderTranslator.ResolveSpecialization(
            reflectedSpecs,
            [PreviewSpecializationConstantOverride.FromInt32(99u, 1)],
            ShaderPreviewProgramKind.Compute));
        Assert.Throws<InvalidDataException>(() => VulkanShaderTranslator.ResolveSpecialization(
            reflectedSpecs,
            [PreviewSpecializationConstantOverride.FromFloat(1u, 1.0f)], // SpecId 1 is Int32!
            ShaderPreviewProgramKind.Compute));
        Assert.Throws<InvalidDataException>(() => VulkanShaderTranslator.ResolveSpecialization(
            reflectedSpecs,
            [default],
            ShaderPreviewProgramKind.Compute));
    }

    [Fact]
    public void SyntheticDxbc_AllSixStagesControlFlowAluTexturesBuffersComputeAndNoContraction_ValidateCleanly()
    {
        var reflector = CreatePermissiveReflector();
        var profile = VulkanShaderTargetProfile.DefaultVulkan11 with
        {
            TargetApiVersion = VulkanApi.VK_API_VERSION_1_2,
            MaxSpirVVersion = SpirVConstants.Version15,
            SupportsGeometryShader = true,
            SupportsTessellationShader = true,
            SupportsFragmentStoresAndAtomics = true,
            SupportsImageCubeArray = true,
            SupportsShaderOutputLayer = true
        };

        // Pixel shader: Control flow (If/Else/EndIf, Loop/BreakC/ContinueC/EndLoop, Switch w/ fallthrough + Default, RetC, Discard, subroutine Call/CallC) + Div+Discard NoContraction + SwapC alias safety + FirstBitHi/SHi + UBfe/IBfe/Bfi + F16<->F32.
        byte[] psAluCfDxbc = BuildComprehensiveControlFlowAndAluPixelDxbc(includeDiscard: true);
        byte[] psAluCfSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(psAluCfDxbc), profile);
        var psAluCfSummary = ValidateAndReflectSpirV(psAluCfSpv, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, "SyntheticPsAluCf");
        var psOps = DecodeSpirVInstructions(psAluCfSpv);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.SelectionMerge);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.LoopMerge);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.Switch);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.Kill);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.FunctionCall);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.BitFieldUExtract);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.BitFieldSExtract);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.BitFieldInsert);
        Assert.Contains(psOps, static i => i.Opcode == SpirVOp.Decorate && i.Words.Length >= 3 && i.Words[2] == SpirVDecoration.NoContraction);
        Assert.True(psAluCfSummary.EntryPoints.Count == 1);

        // Confirm Div WITHOUT Discard does NOT emit NoContraction decoration.
        byte[] psNoDiscardDxbc = BuildComprehensiveControlFlowAndAluPixelDxbc(includeDiscard: false);
        byte[] psNoDiscardSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(psNoDiscardDxbc), profile);
        ValidateAndReflectSpirV(psNoDiscardSpv, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, "SyntheticPsAluCfNoDiscard");
        Assert.DoesNotContain(DecodeSpirVInstructions(psNoDiscardSpv), static i => i.Opcode == SpirVOp.Decorate && i.Words.Length >= 3 && i.Words[2] == SpirVDecoration.NoContraction);

        // Pixel shader: Texture ops (Sample, SampleL, SampleB, SampleD, SampleC, SampleCLz, Gather4, Gather4C, Gather4Po, Gather4PoC, Ld, LdMs, ResInfo, SampleInfo, SamplePos, EvalCentroid, EvalSampleIndex, EvalSnapped, Lod).
        byte[] psTexDxbc = BuildComprehensiveTextureOpsPixelDxbc();
        byte[] psTexSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(psTexDxbc), profile);
        ValidateAndReflectSpirV(psTexSpv, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, "SyntheticPsTextureOps");
        var texOps = DecodeSpirVInstructions(psTexSpv);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.Capability && i.Words.Length >= 2 && i.Words[1] == SpirVCapability.ImageGatherExtended);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageSampleImplicitLod);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageSampleExplicitLod);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageSampleDrefImplicitLod);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageSampleDrefExplicitLod);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageGather);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageDrefGather);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageFetch);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageQuerySizeLod);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageQuerySamples);
        Assert.Contains(texOps, static i => i.Opcode == SpirVOp.ImageQueryLod);

        // Compute shader: Buffer ops (LdRaw/StoreRaw/LdStructured/StoreStructured/LdUavTyped/StoreUavTyped/BufInfo) + Sync + Atomics + TGSM + Append/Consume counters.
        byte[] csAllDxbc = BuildComprehensiveBuffersAtomicsTgsmComputeDxbc();
        byte[] csAllSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(csAllDxbc), profile);
        var csRefl = ValidateAndReflectSpirV(csAllSpv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "SyntheticCsBuffersAtomics");
        var csOps = DecodeSpirVInstructions(csAllSpv);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.ArrayLength);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.ImageTexelPointer);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.ImageRead);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.ImageWrite);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.ControlBarrier);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.MemoryBarrier);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.AtomicIAdd);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.AtomicISub);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.AtomicAnd);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.AtomicOr);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.AtomicXor);
        Assert.Contains(csOps, static i => i.Opcode == SpirVOp.AtomicCompareExchange);
        Assert.Contains(csRefl.DescriptorBindings, static b => b.Name == "u2_counter");

        // Vertex, Geometry, Hull, and Domain stages.
        byte[] vsDxbc = BuildVertexStageWithLayerAndViewportDxbc();
        byte[] vsSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(vsDxbc), profile);
        ValidateAndReflectSpirV(vsSpv, DxbcShaderStage.Vertex, profile.MaxSpirVVersion, reflector, "SyntheticVsLayerViewport");

        byte[] gsDxbc = BuildGeometryTriangleDxbc();
        byte[] gsSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(gsDxbc), profile);
        var gsRefl = ValidateAndReflectSpirV(gsSpv, DxbcShaderStage.Geometry, profile.MaxSpirVVersion, reflector, "SyntheticGsTriangle");
        Assert.Equal(3, gsRefl.OutputVertices);
        var gsOps = DecodeSpirVInstructions(gsSpv);
        Assert.Contains(gsOps, static i => i.Opcode == SpirVOp.ExecutionMode && i.Words.Length >= 4 && i.Words[2] == SpirVExecutionMode.OutputVertices && i.Words[3] == 3u);
        Assert.Contains(gsOps, static i => i.Opcode == SpirVOp.EmitVertex);
        Assert.Contains(gsOps, static i => i.Opcode == SpirVOp.EndPrimitive);

        byte[] hsDxbc = BuildHullTriangleDxbc();
        byte[] hsSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(hsDxbc), profile);
        var hsRefl = ValidateAndReflectSpirV(hsSpv, DxbcShaderStage.Hull, profile.MaxSpirVVersion, reflector, "SyntheticHsTriangle");
        Assert.Equal(3, hsRefl.OutputVertices);
        var hsOps = DecodeSpirVInstructions(hsSpv);
        Assert.Contains(hsOps, static i => i.Opcode == SpirVOp.ExecutionMode && i.Words.Length >= 4 && i.Words[2] == SpirVExecutionMode.OutputVertices && i.Words[3] == 3u);

        byte[] dsDxbc = BuildDomainTriangleDxbc();
        byte[] dsSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(dsDxbc), profile);
        ValidateAndReflectSpirV(dsSpv, DxbcShaderStage.Domain, profile.MaxSpirVVersion, reflector, "SyntheticDsTriangle");
    }

    [Fact]
    public void DxbcSpecFixes_AllAtomicOpcodesArrayLengthAndTypedImageTexelPointer_PassRealSpirVVal()
    {
        var reflector = CreatePermissiveReflector();
        var profile = VulkanShaderTargetProfile.DefaultVulkan11;

        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclTemps, 0, 4u);
        EmitInst(body, DxbcOpcode.DclThreadGroup, 0, 8u, 1u, 1u);
        EmitInst(body, DxbcOpcode.DclResourceStructured, 0, OpSimple(DxbcOperandType.Resource, 0), 16u);
        EmitInst(body, DxbcOpcode.DclUavRaw, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0));
        EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.UnorderedAccessView, 1), 0x4444u); // uint -> R32ui
        EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.UnorderedAccessView, 2), 0x3333u); // sint -> R32i
        EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.UnorderedAccessView, 3), 0x5555u); // float -> Unknown
        EmitInst(body, DxbcOpcode.DclTgsmRaw, 0, OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), 64u);

        // OpArrayLength (68) via both BufInfo and SSBO ResInfo.
        EmitInst(body, DxbcOpcode.BufInfo, 0, OpReg(DxbcOperandType.Temp, 0, 0x1), OpSrc(DxbcOperandType.Resource, 0));
        EmitInst(body, DxbcOpcode.ResInfo, 2u, OpReg(DxbcOperandType.Temp, 0, 0x2), OpImm1(0u), OpSrc(DxbcOperandType.UnorderedAccessView, 0));

        // All 7 corrected atomic opcodes + IAdd + Exch + CmpExch across SSBO, TGSM, R32ui, and R32i.
        EmitInst(body, DxbcOpcode.AtomicIAdd, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(0, 0, 0, 0), OpImm1(1u));
        EmitInst(body, DxbcOpcode.AtomicIMin, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(4, 0, 0, 0), OpImm1(2u));
        EmitInst(body, DxbcOpcode.AtomicUMin, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(8, 0, 0, 0), OpImm1(3u));
        EmitInst(body, DxbcOpcode.AtomicIMax, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(12, 0, 0, 0), OpImm1(4u));
        EmitInst(body, DxbcOpcode.AtomicUMax, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(16, 0, 0, 0), OpImm1(5u));
        EmitInst(body, DxbcOpcode.AtomicAnd, 0, OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), OpImm4(0, 0, 0, 0), OpImm1(0xFFu));
        EmitInst(body, DxbcOpcode.AtomicOr, 0, OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), OpImm4(4, 0, 0, 0), OpImm1(0x10u));
        EmitInst(body, DxbcOpcode.AtomicXor, 0, OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), OpImm4(8, 0, 0, 0), OpImm1(0x0Fu));
        EmitInst(body, DxbcOpcode.ImmAtomicIMin, 0, OpReg(DxbcOperandType.Temp, 1, 0x1), OpSimple(DxbcOperandType.UnorderedAccessView, 2), OpImm4(0, 0, 0, 0), OpImm1(unchecked((uint)-5)));
        EmitInst(body, DxbcOpcode.ImmAtomicIMax, 0, OpReg(DxbcOperandType.Temp, 1, 0x2), OpSimple(DxbcOperandType.UnorderedAccessView, 2), OpImm4(1, 0, 0, 0), OpImm1(7u));
        EmitInst(body, DxbcOpcode.ImmAtomicUMin, 0, OpReg(DxbcOperandType.Temp, 1, 0x4), OpSimple(DxbcOperandType.UnorderedAccessView, 1), OpImm4(0, 0, 0, 0), OpImm1(9u));
        EmitInst(body, DxbcOpcode.ImmAtomicUMax, 0, OpReg(DxbcOperandType.Temp, 1, 0x8), OpSimple(DxbcOperandType.UnorderedAccessView, 1), OpImm4(1, 0, 0, 0), OpImm1(11u));
        EmitInst(body, DxbcOpcode.ImmAtomicAnd, 0, OpReg(DxbcOperandType.Temp, 2, 0x1), OpSimple(DxbcOperandType.UnorderedAccessView, 1), OpImm4(2, 0, 0, 0), OpImm1(0xFFu));
        EmitInst(body, DxbcOpcode.ImmAtomicOr, 0, OpReg(DxbcOperandType.Temp, 2, 0x2), OpSimple(DxbcOperandType.UnorderedAccessView, 1), OpImm4(3, 0, 0, 0), OpImm1(1u));
        EmitInst(body, DxbcOpcode.ImmAtomicXor, 0, OpReg(DxbcOperandType.Temp, 2, 0x4), OpSimple(DxbcOperandType.UnorderedAccessView, 1), OpImm4(4, 0, 0, 0), OpImm1(2u));
        EmitInst(body, DxbcOpcode.ImmAtomicExch, 0, OpReg(DxbcOperandType.Temp, 2, 0x8), OpSimple(DxbcOperandType.UnorderedAccessView, 1), OpImm4(5, 0, 0, 0), OpImm1(3u));
        EmitInst(body, DxbcOpcode.ImmAtomicCmpExch, 0, OpReg(DxbcOperandType.Temp, 3, 0x1), OpSimple(DxbcOperandType.UnorderedAccessView, 1), OpImm4(6, 0, 0, 0), OpImm1(0u), OpImm1(1u));

        // Non-atomic storage image u3 read + write keeps Unknown format with WithoutFormat capabilities.
        EmitInst(body, DxbcOpcode.LdUavTyped, 0, OpReg(DxbcOperandType.Temp, 3, 0xF), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.UnorderedAccessView, 3));
        EmitInst(body, DxbcOpcode.StoreUavTyped, 0, OpReg(DxbcOperandType.UnorderedAccessView, 3, 0xF), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.Temp, 3));

        // Exercise all DXBC sync control combinations (t, g, g_t, ugroup, uglobal, uglobal_t, g_t_uglobal).
        foreach (uint syncFlags in new uint[] { 1u, 2u, 3u, 4u, 8u, 9u, 11u })
        {
            EmitInst(body, DxbcOpcode.Sync, syncFlags);
        }
        EmitInst(body, DxbcOpcode.Ret, 0);

        byte[] dxbc = Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        byte[] spv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(dxbc), profile);
        ValidateAndReflectSpirV(spv, DxbcShaderStage.Compute, profile.MaxSpirVVersion, reflector, "AllAtomicsAndTypedImagesCs");

        var ops = DecodeSpirVInstructions(spv);
        Assert.Equal(2, ops.Count(static i => i.Opcode == SpirVOp.ArrayLength));
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.ImageTexelPointer);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicSMin);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicUMin);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicSMax);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicUMax);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicAnd);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicOr);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicXor);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicExchange);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.AtomicCompareExchange);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.TypeImage && i.Words.Length >= 9 && i.Words[7] == 2u && i.Words[8] == SpirVImageFormat.R32ui);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.TypeImage && i.Words.Length >= 9 && i.Words[7] == 2u && i.Words[8] == SpirVImageFormat.R32i);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.TypeImage && i.Words.Length >= 9 && i.Words[7] == 2u && i.Words[8] == SpirVImageFormat.Unknown);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.Capability && i.Words[1] == SpirVCapability.StorageImageReadWithoutFormat);
        Assert.Contains(ops, static i => i.Opcode == SpirVOp.Capability && i.Words[1] == SpirVCapability.StorageImageWriteWithoutFormat);
        Assert.DoesNotContain(ops, static i => i.Opcode == SpirVOp.Capability && i.Words[1] == SpirVCapability.StorageImageExtendedFormats);
    }

    [Fact]
    public void DxbcSpecFixes_HullSvPositionWriteFlushPassthroughAndReflectorOutputVertices_PassRealSpirVVal()
    {
        var reflector = CreatePermissiveReflector();
        var profile = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsTessellationShader = true };

        // 1) Passthrough Hull shader (no HsControlPointPhase): verifies SV_Position is actually copied and stored to HsOutPerVertexArrayVar.
        byte[] passthroughHs = BuildHullTriangleDxbc();
        byte[] passthroughSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(passthroughHs), profile);
        var ptRefl = ValidateAndReflectSpirV(passthroughSpv, DxbcShaderStage.Hull, profile.MaxSpirVVersion, reflector, "HullPassthroughSvPosition");
        Assert.Equal(3, ptRefl.OutputVertices);
        AssertStoresToOutputPositionPerVertexArray(passthroughSpv);

        // 2) Explicit HsControlPointPhase writing SV_Position + TEXCOORD0, plus HsForkPhase reading vocp and emitting tess factors + patch constant.
        var inputs = new List<SigSpec>
        {
            new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
            new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
        };
        var outputs = new List<SigSpec>
        {
            new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
            new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
        };
        var patchConstants = new List<SigSpec>
        {
            new("SV_TessFactor", 0, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 0, 0x1),
            new("SV_TessFactor", 1, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 1, 0x1),
            new("SV_TessFactor", 2, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 2, 0x1),
            new("SV_InsideTessFactor", 0, DxbcSystemValue.FinalTriInsideTessFactor, DxbcComponentType.Float32, 3, 0x1),
            new("TEXCOORD", 1, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 4, 0xF)
        };
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.HsDecls, 0);
        EmitInst(body, DxbcOpcode.DclInputControlPointCount, 3u);
        EmitInst(body, DxbcOpcode.DclOutputControlPointCount, 3u);
        EmitInst(body, DxbcOpcode.DclTessDomain, (uint)DxbcTessellatorDomain.Triangle);
        EmitInst(body, DxbcOpcode.DclTessPartitioning, (uint)DxbcTessellatorPartitioning.Integer);
        EmitInst(body, DxbcOpcode.DclTessOutputPrimitive, (uint)DxbcTessellatorOutputPrimitive.TriangleCw);
        EmitInst(body, DxbcOpcode.HsControlPointPhase, 0);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
        EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 1, 0xF));
        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpInputCp(0, 0), OpImm4(0, 0, 0, BitConverter.SingleToUInt32Bits(1.0f)));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0xF), OpInputCp(0, 1));
        EmitInst(body, DxbcOpcode.Ret, 0);
        EmitInst(body, DxbcOpcode.HsForkPhase, 0);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0x1), (uint)DxbcSystemValue.FinalTriEdgeTessFactor);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 1, 0x1), (uint)DxbcSystemValue.FinalTriEdgeTessFactor);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 2, 0x1), (uint)DxbcSystemValue.FinalTriEdgeTessFactor);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 3, 0x1), (uint)DxbcSystemValue.FinalTriInsideTessFactor);
        EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 4, 0xF));
        uint twoF = BitConverter.SingleToUInt32Bits(2.0f);
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x1), OpImm1(twoF));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0x1), OpImm1(twoF));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 2, 0x1), OpImm1(twoF));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 3, 0x1), OpImm1(twoF));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 4, 0xF), OpOutputCp(0, 0));
        EmitInst(body, DxbcOpcode.Ret, 0);

        byte[] explicitHs = Assemble(DxbcShaderStage.Hull, 5, 0, inputs, outputs, body, patchConstants);
        byte[] explicitSpv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(explicitHs), profile);
        var expRefl = ValidateAndReflectSpirV(explicitSpv, DxbcShaderStage.Hull, profile.MaxSpirVVersion, reflector, "HullExplicitCpSvPosition");
        Assert.Equal(3, expRefl.OutputVertices);
        AssertStoresToOutputPositionPerVertexArray(explicitSpv);
    }

    [Fact]
    public void DxbcSpecFixes_Gather4PoCDepthTextureAndSampleRateShadingCapabilities_PassRealSpirVVal()
    {
        var reflector = CreatePermissiveReflector();
        var profile = VulkanShaderTargetProfile.DefaultVulkan11 with { SupportsGeometryShader = true };

        // 1) Pixel shader using ONLY Gather4PoC on t0 (must inspect inst.Operands[3], mark t0 as depth=2, and emit ImageGatherExtended).
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
            EmitInst(body, DxbcOpcode.DclSampler, 1u, OpSimple(DxbcOperandType.Sampler, 0));
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, OpReg(DxbcOperandType.Input, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.Gather4PoC, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 1), OpImm4(1u, unchecked((uint)-1), 0u, 0u), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(BitConverter.SingleToUInt32Bits(0.5f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            byte[] spv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body)), profile);
            ValidateAndReflectSpirV(spv, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, "Gather4PoCOnlyPs");
            var ops = DecodeSpirVInstructions(spv);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.Capability && i.Words[1] == SpirVCapability.ImageGatherExtended);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.TypeImage && i.Words.Length >= 9 && i.Words[4] == 2u);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.ImageDrefGather);
        }

        // 2) Pixel shader reading SV_SampleIndex (BuiltIn SampleId -> SampleRateShading capability).
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("SV_SampleIndex", 0, DxbcSystemValue.SampleIndex, DxbcComponentType.UInt32, 1, 0x1)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, 1u);
            EmitInst(body, DxbcOpcode.DclInputPsSgv, 0, OpReg(DxbcOperandType.Input, 1, 0x1), (uint)DxbcSystemValue.SampleIndex);
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.UtoF, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 1, 0));
            EmitInst(body, DxbcOpcode.Ret, 0);

            byte[] spv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body)), profile);
            ValidateAndReflectSpirV(spv, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, "SampleIdPs");
            var ops = DecodeSpirVInstructions(spv);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.Capability && i.Words[1] == SpirVCapability.SampleRateShading);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.Decorate && i.Words.Length >= 4 && i.Words[2] == SpirVDecoration.BuiltIn && i.Words[3] == SpirVBuiltIn.SampleId);
        }

        // 3) Pixel shader with LinearSample interpolation (Decoration Sample -> SampleRateShading capability).
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
            };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.LinearSample, OpReg(DxbcOperandType.Input, 1, 0xF));
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 1));
            EmitInst(body, DxbcOpcode.Ret, 0);

            byte[] spv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body)), profile);
            ValidateAndReflectSpirV(spv, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, "LinearSampleInterpPs");
            var ops = DecodeSpirVInstructions(spv);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.Capability && i.Words[1] == SpirVCapability.SampleRateShading);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.Decorate && i.Words.Length >= 3 && i.Words[2] == SpirVDecoration.Sample);
        }

        // 4) Pixel shader reading SV_PrimitiveID (BuiltIn PrimitiveId -> Flat + Geometry capability), SV_IsFrontFace, and writing SV_Depth.
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("SV_PrimitiveID", 0, DxbcSystemValue.PrimitiveId, DxbcComponentType.UInt32, 1, 0x1),
                new("SV_IsFrontFace", 0, DxbcSystemValue.IsFrontFace, DxbcComponentType.UInt32, 2, 0x1)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                new("SV_Depth", 0, DxbcSystemValue.Depth, DxbcComponentType.Float32, 1, 0x1)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
            EmitInst(body, DxbcOpcode.DclInputPsSgv, 0, OpReg(DxbcOperandType.Input, 1, 0x1), (uint)DxbcSystemValue.PrimitiveId);
            EmitInst(body, DxbcOpcode.DclInputPsSgv, 0, OpReg(DxbcOperandType.Input, 2, 0x1), (uint)DxbcSystemValue.IsFrontFace);
            EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));
            uint[] outDepthOp = [0u | ((uint)DxbcOperandType.OutputDepth << 12)];
            EmitInst(body, DxbcOpcode.DclOutput, 0, outDepthOp);
            EmitInst(body, DxbcOpcode.UtoF, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 1, 0));
            EmitInst(body, DxbcOpcode.MovC, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrcSelect(DxbcOperandType.Input, 2, 0), OpSrc(DxbcOperandType.Temp, 0), OpImm4(0u, 0u, 0u, 0u));
            EmitInst(body, DxbcOpcode.Mov, 0, outDepthOp, OpImm1(BitConverter.SingleToUInt32Bits(0.5f)));
            EmitInst(body, DxbcOpcode.Ret, 0);

            byte[] spv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body)), profile);
            ValidateAndReflectSpirV(spv, DxbcShaderStage.Pixel, profile.MaxSpirVVersion, reflector, "PrimitiveIdFrontFaceDepthPs");
            var ops = DecodeSpirVInstructions(spv);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.Capability && i.Words[1] == SpirVCapability.Geometry);
            Assert.Contains(ops, static i => i.Opcode == SpirVOp.ExecutionMode && i.Words.Length >= 3 && i.Words[2] == SpirVExecutionMode.DepthReplacing);
        }
    }

    [Fact]
    public void DxbcSpecFixes_SpirV15EntryPointIncludesAllStaticallyUsedGlobalVariables_PassesRealSpirVVal()
    {
        var reflector = CreatePermissiveReflector();
        var profile12 = VulkanShaderTargetProfile.DefaultVulkan11 with
        {
            TargetApiVersion = VulkanApi.VK_API_VERSION_1_2,
            MaxSpirVVersion = SpirVConstants.Version15,
            SupportsShaderOutputLayer = true
        };

        var inputs = new List<SigSpec>
        {
            new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
            new("SV_InstanceID", 0, DxbcSystemValue.InstanceId, DxbcComponentType.UInt32, 1, 0x1)
        };
        var outputs = new List<SigSpec>
        {
            new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
            new("SV_RenderTargetArrayIndex", 0, DxbcSystemValue.RenderTargetArrayIndex, DxbcComponentType.UInt32, 1, 0x1),
            new("SV_ViewportArrayIndex", 0, DxbcSystemValue.ViewportArrayIndex, DxbcComponentType.UInt32, 2, 0x1)
        };

        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclTemps, 0, 2u);
        EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, OpCbSrc(0, 1));
        EmitInst(body, DxbcOpcode.DclResourceRaw, 0, OpSimple(DxbcOperandType.Resource, 0));
        EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 1), 0x5555u);
        EmitInst(body, DxbcOpcode.DclSampler, 0u, OpSimple(DxbcOperandType.Sampler, 0));
        EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
        EmitInst(body, DxbcOpcode.DclInputSgv, 0, OpReg(DxbcOperandType.Input, 1, 0x1), (uint)DxbcSystemValue.InstanceId);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 1, 0x1), (uint)DxbcSystemValue.RenderTargetArrayIndex);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 2, 0x1), (uint)DxbcSystemValue.ViewportArrayIndex);

        // Read CB (Uniform), SRV raw buffer (Uniform), SRV texture + sampler (UniformConstant), and call subroutine (Private temps).
        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 0), OpCbSrc(0, 0));
        EmitInst(body, DxbcOpcode.LdRaw, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 0));
        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1));
        EmitInst(body, DxbcOpcode.SampleL, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(0u));
        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1));
        EmitInst(body, DxbcOpcode.Call, 0, OpSimple(DxbcOperandType.Label, 0));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0x1), OpSrcSelect(DxbcOperandType.Input, 1, 0));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 2, 0x1), OpSrcSelect(DxbcOperandType.Input, 1, 0));
        EmitInst(body, DxbcOpcode.Ret, 0);

        EmitInst(body, DxbcOpcode.Label, 0, OpSimple(DxbcOperandType.Label, 0));
        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpImm4(BitConverter.SingleToUInt32Bits(1.0f), 0, 0, 0));
        EmitInst(body, DxbcOpcode.Ret, 0);

        byte[] spv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body)), profile12);
        ValidateAndReflectSpirV(spv, DxbcShaderStage.Vertex, profile12.MaxSpirVVersion, reflector, "SpirV15GlobalInterfacesVs");

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(spv.AsSpan(4, 4));
        Assert.Equal(SpirVConstants.Version15, version);

        var ops = DecodeSpirVInstructions(spv);
        var varStorageClass = ops
            .Where(static i => i.Opcode == SpirVOp.Variable && i.Words.Length >= 4)
            .ToDictionary(static i => i.Words[2], static i => i.Words[3]);
        var ep = ops.Single(static i => i.Opcode == SpirVOp.EntryPoint);
        SpirVBinaryValidator.TryDecodeSpirVString(ep.Words.AsSpan(3), requireNulTermination: true, out _, out int nameWords);
        uint[] epInterfaceIds = ep.Words.AsSpan(3 + nameWords).ToArray();
        Assert.Equal(epInterfaceIds.Length, epInterfaceIds.Distinct().Count());

        var epClasses = epInterfaceIds.Select(id => varStorageClass[id]).ToHashSet();
        Assert.Contains(SpirVStorageClass.Input, epClasses);
        Assert.Contains(SpirVStorageClass.Output, epClasses);
        Assert.Contains(SpirVStorageClass.Uniform, epClasses);
        Assert.Contains(SpirVStorageClass.StorageBuffer, epClasses);
        Assert.Contains(SpirVStorageClass.UniformConstant, epClasses);
        Assert.Contains(SpirVStorageClass.Private, epClasses);
    }

    [Fact]
    public void DxbcTranslator_AllThirteenUnsupportedOpcodesUndeclaredRegistersUnmatchedCfCapabilitiesAndMalformedContainers_FailClosed()
    {
        var profile = VulkanShaderTargetProfile.DefaultVulkan11;

        // All 13 explicitly fail-closed opcodes: InterfaceCall + 12 FP64 opcodes (DAdd..FtoD).
        uint[] failClosedOpcodes =
        [
            DxbcOpcode.InterfaceCall,
            DxbcOpcode.DAdd,
            DxbcOpcode.DMax,
            DxbcOpcode.DMin,
            DxbcOpcode.DMul,
            DxbcOpcode.DEq,
            DxbcOpcode.DGe,
            DxbcOpcode.DLt,
            DxbcOpcode.DNe,
            DxbcOpcode.DMov,
            DxbcOpcode.DMovC,
            DxbcOpcode.DtoF,
            DxbcOpcode.FtoD
        ];
        Assert.Equal(13, failClosedOpcodes.Length);

        foreach (uint op in failClosedOpcodes)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [1u, 1u, 1u]);
            EmitInst(body, op, 0);
            EmitInst(body, DxbcOpcode.Ret, 0);
            byte[] dxbc = Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
            var prog = DxbcParser.Parse(dxbc);
            Assert.Throws<NotSupportedException>(() => VulkanDxbcToSpirVTranslator.Translate(prog, profile));
        }

        // Undeclared registers (cb99, t99, s99, u99, g99, l99) fail closed with InvalidDataException.
        var undeclaredCb = BuildSingleInstructionCompute(DxbcOpcode.Mov, OpReg(DxbcOperandType.Temp, 0, 0xF), OpCbSrc(99, 0));
        Assert.Throws<InvalidDataException>(() => VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(undeclaredCb), profile));

        var undeclaredSrv = BuildSingleInstructionCompute(DxbcOpcode.Ld, OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.Resource, 99));
        Assert.Throws<InvalidDataException>(() => VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(undeclaredSrv), profile));

        var undeclaredUav = BuildSingleInstructionCompute(DxbcOpcode.LdRaw, OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm1(0), OpSrc(DxbcOperandType.UnorderedAccessView, 99));
        Assert.Throws<InvalidDataException>(() => VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(undeclaredUav), profile));

        var undeclaredTgsm = BuildSingleInstructionCompute(DxbcOpcode.LdRaw, OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm1(0), OpSrc(DxbcOperandType.ThreadGroupSharedMemory, 99));
        Assert.Throws<InvalidDataException>(() => VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(undeclaredTgsm), profile));

        var undeclaredLabel = BuildSingleInstructionCompute(DxbcOpcode.Call, OpSimple(DxbcOperandType.Label, 99));
        Assert.Throws<InvalidDataException>(() => VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(undeclaredLabel), profile));

        // Unmatched control flow fails closed with InvalidDataException.
        foreach (uint orphanCf in new[] { DxbcOpcode.Else, DxbcOpcode.EndIf, DxbcOpcode.EndLoop, DxbcOpcode.Break, DxbcOpcode.Continue, DxbcOpcode.Default, DxbcOpcode.EndSwitch })
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [1u, 1u, 1u]);
            EmitInst(body, orphanCf, 0);
            EmitInst(body, DxbcOpcode.Ret, 0);
            var prog = DxbcParser.Parse(Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body));
            Assert.Throws<InvalidDataException>(() => VulkanDxbcToSpirVTranslator.Translate(prog, profile));
        }

        // Capability gating: SupportsImageCubeArray=false, SupportsShaderOutputLayer=false, SupportsBindlessTextures=false.
        var cubeArrayBody = new List<uint>();
        EmitInst(cubeArrayBody, DxbcOpcode.DclThreadGroup, 0, [1u, 1u, 1u]);
        EmitInst(cubeArrayBody, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.TextureCubeArray, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
        EmitInst(cubeArrayBody, DxbcOpcode.Ret, 0);
        var cubeArrayProg = DxbcParser.Parse(Assemble(DxbcShaderStage.Compute, 5, 0, [], [], cubeArrayBody));
        Assert.Throws<NotSupportedException>(() =>
            VulkanDxbcToSpirVTranslator.Translate(cubeArrayProg, profile with { SupportsImageCubeArray = false }));

        var layerVsProg = DxbcParser.Parse(BuildVertexStageWithLayerAndViewportDxbc());
        Assert.Throws<NotSupportedException>(() =>
            VulkanDxbcToSpirVTranslator.Translate(layerVsProg, profile with { SupportsShaderOutputLayer = false }));

        var fbPsProg = DxbcParser.Parse(SceneRendererBuiltinShaders.FallbackPbrPs);
        Assert.Throws<NotSupportedException>(() =>
            VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(fbPsProg, profile with { SupportsBindlessTextures = false }, bindless: true));

        // Malformed DXBC containers fail closed in DxbcParser.
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(new byte[16])); // truncated header
        byte[] badMagic = new byte[40];
        Encoding.ASCII.GetBytes("NOPE", badMagic.AsSpan(0, 4));
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(badMagic));
        byte[] badSize = Assemble(DxbcShaderStage.Compute, 5, 0, [], [], [DxbcOpcode.Ret | (1u << 24)]);
        BinaryPrimitives.WriteUInt32LittleEndian(badSize.AsSpan(24, 4), (uint)badSize.Length + 128u);
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(badSize));
        byte[] badSm = Assemble(DxbcShaderStage.Compute, 3, 0, [], [], [DxbcOpcode.Ret | (1u << 24)]);
        Assert.Throws<NotSupportedException>(() => DxbcParser.Parse(badSm));
    }

    [Fact]
    public void ArchitectureHygiene_ShaderAndTranslatorServicesMaintainStrictUiAndGraphicsBackendIsolation()
    {
        string servicesRoot = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Avalonia", "Services");

        string[] noAvaloniaDirs = ["SpirV", "Dxbc", "Dxil", "Vulkan", "Shaders", "Scene3DLoading"];
        foreach (string dir in noAvaloniaDirs)
        {
            string fullDir = Path.Combine(servicesRoot, dir);
            string[] files = Directory.GetFiles(fullDir, "*.cs", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            foreach (string file in files)
            {
                string src = File.ReadAllText(file);
                Assert.DoesNotContain("using Avalonia", src, StringComparison.Ordinal);
            }
        }

        string[] noOpenTkDirs = ["SpirV", "Dxil", "Vulkan"];
        foreach (string dir in noOpenTkDirs)
        {
            string fullDir = Path.Combine(servicesRoot, dir);
            string[] files = Directory.GetFiles(fullDir, "*.cs", SearchOption.AllDirectories);
            Assert.NotEmpty(files);
            foreach (string file in files)
            {
                string src = File.ReadAllText(file);
                Assert.DoesNotContain("using OpenTK", src, StringComparison.Ordinal);
            }
        }
    }

    private static SpirVReflection ValidateAndReflectSpirV(
        byte[] spirv,
        DxbcShaderStage stage,
        uint maxSpirVVersion,
        VulkanSpirVReflector reflector,
        string label)
    {
        uint execModel = stage switch
        {
            DxbcShaderStage.Vertex => SpirVExecutionModel.Vertex,
            DxbcShaderStage.Hull => SpirVExecutionModel.TessellationControl,
            DxbcShaderStage.Domain => SpirVExecutionModel.TessellationEvaluation,
            DxbcShaderStage.Geometry => SpirVExecutionModel.Geometry,
            DxbcShaderStage.Pixel => SpirVExecutionModel.Fragment,
            DxbcShaderStage.Compute => SpirVExecutionModel.GLCompute,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };

        var validation = SpirVBinaryValidator.Validate(
            spirv,
            new SpirVValidationOptions(
                MaxSpirVVersion: maxSpirVVersion,
                ExpectedExecutionModel: execModel,
                ExpectedEntryPoint: "main",
                RequireStrictStringTermination: true));
        Assert.True(validation.InstructionCount > 0, $"{label}: expected instructions.");
        Assert.Contains(execModel, validation.ExecutionModels);

        var programKind = (ShaderPreviewProgramKind)stage;
        var refl = reflector.ReflectSpirV(spirv, programKind, runtimeTextureCount: 1024);
        Assert.Contains(refl.EntryPoints, ep => ep.Name == "main" && ep.ExecutionModel == execModel);

        // Verify emitted SPIR-V never contains legacy corrupt opcodes (268u, 67u, 243u) or unguarded gather offsets.
        var emittedOps = DecodeSpirVInstructions(spirv);
        bool hasImageGatherExtended = validation.Capabilities.Contains(SpirVCapability.ImageGatherExtended);
        foreach (var (op, words) in emittedOps)
        {
            Assert.True(
                op != 268u && op != SpirVOp.PtrAccessChain && op != 243u,
                $"{label}: DXBC shader unexpectedly emitted invalid opcode {op}.");
            if (!hasImageGatherExtended && (op == SpirVOp.ImageGather || op == SpirVOp.ImageDrefGather) && words.Length >= 7)
            {
                Assert.True(
                    (words[6] & SpirVImageOperands.Offset) == 0u,
                    $"{label}: DXBC shader emitted ImageGather/ImageDrefGather with Offset without ImageGatherExtended.");
            }
        }

        string targetEnv = validation.Version >= SpirVConstants.Version15 ? "vulkan1.2" : "vulkan1.1";
        bool extOk = SpirVExternalValidator.TryValidateWithSpirVVal(spirv, targetEnv, out string? diag, out bool toolAvailable);
        Assert.True(toolAvailable, "spirv-val must be installed and available on PATH.");
        Assert.True(extOk, $"spirv-val ({targetEnv}) failed for {label}: {diag}");

        return refl;
    }

    private static VulkanSpirVReflector CreatePermissiveReflector()
    {
        var limits = new VulkanApi.VkPhysicalDeviceLimits
        {
            MaxPerStageDescriptorSampledImages = 1_000_000u,
            MaxPerStageDescriptorSamplers = 1_000_000u,
            MaxPerStageResources = 1_000_000u
        };
        var caps = new PreviewDeviceCapabilities(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 8,
            IsSoftwareRenderer: false,
            SupportsNativeSpirV: true,
            SupportsSeparateSamplers: true,
            MaxBindlessTextures: 16384,
            SupportsPartiallyBoundDescriptors: true,
            SupportsUpdateAfterBindDescriptors: true,
            SupportsVariableDescriptorCount: true);
        return new VulkanSpirVReflector(SpirVConstants.Version15, limits, updateAfterBind: true, caps);
    }

    private static List<(uint Opcode, uint[] Words)> DecodeSpirVInstructions(byte[] spirvBytes)
    {
        var words = MemoryMarshal.Cast<byte, uint>(spirvBytes.AsSpan());
        var list = new List<(uint Opcode, uint[] Words)>();
        int cursor = SpirVConstants.HeaderWordCount;
        while (cursor < words.Length)
        {
            uint hdr = words[cursor];
            int len = (int)(hdr >> 16);
            uint op = hdr & 0xFFFFu;
            list.Add((op, words.Slice(cursor, len).ToArray()));
            cursor += len;
        }
        return list;
    }

    private static byte[] BuildSpirVModuleWithAllSevenSpecConstants(bool duplicateSpecId)
    {
        var builder = new SpirVModuleBuilder();
        builder.AddCapability(SpirVCapability.Shader);
        builder.AddCapability(SpirVCapability.Int64);
        builder.AddCapability(SpirVCapability.Float64);
        builder.EmitMemoryModel();

        uint tVoid = builder.AllocId();
        uint tBool = builder.AllocId();
        uint tS32 = builder.AllocId();
        uint tU32 = builder.AllocId();
        uint tF32 = builder.AllocId();
        uint tS64 = builder.AllocId();
        uint tU64 = builder.AllocId();
        uint tF64 = builder.AllocId();
        uint tFn = builder.AllocId();

        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeVoid, tVoid);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeBool, tBool);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeInt, tS32, 32u, 1u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeInt, tU32, 32u, 0u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeFloat, tF32, 32u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeInt, tS64, 64u, 1u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeInt, tU64, 64u, 0u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeFloat, tF64, 64u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.TypeFunction, tFn, tVoid);

        uint s0 = builder.AllocId();
        uint s1 = builder.AllocId();
        uint s2 = builder.AllocId();
        uint s3 = builder.AllocId();
        uint s4 = builder.AllocId();
        uint s5 = builder.AllocId();
        uint s6 = builder.AllocId();

        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.SpecConstantTrue, tBool, s0);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.SpecConstant, tS32, s1, 10u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.SpecConstant, tU32, s2, 20u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.SpecConstant, tF32, s3, BitConverter.SingleToUInt32Bits(2.5f));
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.SpecConstant, tS64, s4, 30u, 0u);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.SpecConstant, tU64, s5, 40u, 0u);
        ulong f64Bits = BitConverter.DoubleToUInt64Bits(4.5);
        SpirVModuleBuilder.Emit(builder.Types, SpirVOp.SpecConstant, tF64, s6, (uint)(f64Bits & 0xFFFFFFFFUL), (uint)(f64Bits >> 32));

        builder.Decorate(s0, SpirVDecoration.SpecId, 0u);
        builder.Decorate(s1, SpirVDecoration.SpecId, duplicateSpecId ? 0u : 1u);
        builder.Decorate(s2, SpirVDecoration.SpecId, 2u);
        builder.Decorate(s3, SpirVDecoration.SpecId, 3u);
        builder.Decorate(s4, SpirVDecoration.SpecId, 4u);
        builder.Decorate(s5, SpirVDecoration.SpecId, 5u);
        builder.Decorate(s6, SpirVDecoration.SpecId, 6u);

        builder.EmitName(s0, "SpecBool");
        builder.EmitName(s1, "SpecInt32");
        builder.EmitName(s2, "SpecUInt32");
        builder.EmitName(s3, "SpecFloat32");
        builder.EmitName(s4, "SpecInt64");
        builder.EmitName(s5, "SpecUInt64");
        builder.EmitName(s6, "SpecFloat64");

        uint mainFn = builder.AllocId();
        builder.EmitEntryPoint(SpirVExecutionModel.GLCompute, mainFn, "main", ReadOnlySpan<uint>.Empty);
        builder.EmitExecutionMode(mainFn, SpirVExecutionMode.LocalSize, 1u, 1u, 1u);
        SpirVModuleBuilder.Emit(builder.FunctionBody, SpirVOp.Return);
        return builder.BuildBytes(tVoid, mainFn, tFn);
    }

    private static byte[] BuildComprehensiveControlFlowAndAluPixelDxbc(bool includeDiscard)
    {
        var inputs = new List<SigSpec>
        {
            new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
            new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
        };
        var outputs = new List<SigSpec>
        {
            new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
        };

        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclTemps, 0, 4u);
        EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, OpReg(DxbcOperandType.Input, 1, 0xF));
        EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));

        // Load v1 -> r0, r1
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 1));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpImm4(BitConverter.SingleToUInt32Bits(2.0f), BitConverter.SingleToUInt32Bits(3.0f), 1u, 1u));

        // Div (receives NoContraction when includeDiscard is true)
        EmitInst(body, DxbcOpcode.Div, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1));

        // Alias-safe SwapC (r0 <-> r1 with r0 as condition)
        EmitInst(body, DxbcOpcode.SwapC, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1));

        // Bitfield & FP16 ops: FirstBitHi, FirstBitSHi, UBfe, IBfe, Bfi, F32toF16, F16toF32
        EmitInst(body, DxbcOpcode.FirstBitHi, 0, OpReg(DxbcOperandType.Temp, 3, 0x1), OpImm4(0x0010u, 0, 0, 0));
        EmitInst(body, DxbcOpcode.FirstBitSHi, 0, OpReg(DxbcOperandType.Temp, 3, 0x2), OpImm4(0xFFFFFFF0u, 0, 0, 0));
        EmitInst(body, DxbcOpcode.UBfe, 0, OpReg(DxbcOperandType.Temp, 3, 0x4), OpImm4(8u, 0, 0, 0), OpImm4(4u, 0, 0, 0), OpImm4(0xABCDu, 0, 0, 0));
        EmitInst(body, DxbcOpcode.IBfe, 0, OpReg(DxbcOperandType.Temp, 3, 0x8), OpImm4(8u, 0, 0, 0), OpImm4(4u, 0, 0, 0), OpImm4(0xFFFFu, 0, 0, 0));
        EmitInst(body, DxbcOpcode.Bfi, 0, OpReg(DxbcOperandType.Temp, 3, 0x1), OpImm4(4u, 0, 0, 0), OpImm4(2u, 0, 0, 0), OpImm4(0xFu, 0, 0, 0), OpSrc(DxbcOperandType.Temp, 3));
        EmitInst(body, DxbcOpcode.F32toF16, 0, OpReg(DxbcOperandType.Temp, 3, 0xF), OpSrc(DxbcOperandType.Temp, 2));
        EmitInst(body, DxbcOpcode.F16toF32, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 3));

        // If / Else / EndIf
        EmitInst(body, DxbcOpcode.If, 0x80u, OpSrcSelect(DxbcOperandType.Temp, 3, 0));
        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 2), OpSrc(DxbcOperandType.Temp, 0));
        EmitInst(body, DxbcOpcode.Else, 0);
        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 2), OpSrc(DxbcOperandType.Temp, 1));
        EmitInst(body, DxbcOpcode.EndIf, 0);

        // Loop / ContinueC / BreakC / EndLoop
        EmitInst(body, DxbcOpcode.Loop, 0);
        EmitInst(body, DxbcOpcode.ContinueC, 0x0u, OpImm1(1u));
        EmitInst(body, DxbcOpcode.BreakC, 0x80u, OpImm1(1u));
        EmitInst(body, DxbcOpcode.EndLoop, 0);

        // Switch / Case (with fallthrough) / Default / EndSwitch
        EmitInst(body, DxbcOpcode.Switch, 0, OpSrcSelect(DxbcOperandType.Temp, 3, 0));
        EmitInst(body, DxbcOpcode.Case, 0, OpImm1(0u));
        EmitInst(body, DxbcOpcode.Case, 0, OpImm1(1u));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 2, 0x1), OpImm4(BitConverter.SingleToUInt32Bits(0.5f), 0, 0, 0));
        EmitInst(body, DxbcOpcode.Break, 0);
        EmitInst(body, DxbcOpcode.Default, 0);
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Temp, 2, 0x1), OpImm4(BitConverter.SingleToUInt32Bits(0.25f), 0, 0, 0));
        EmitInst(body, DxbcOpcode.Break, 0);
        EmitInst(body, DxbcOpcode.EndSwitch, 0);

        // Subroutine Call & CallC
        EmitInst(body, DxbcOpcode.Call, 0, OpSimple(DxbcOperandType.Label, 0));
        EmitInst(body, DxbcOpcode.CallC, 0x80u, OpImm1(1u), OpSimple(DxbcOperandType.Label, 0));

        if (includeDiscard)
        {
            EmitInst(body, DxbcOpcode.Discard, 0x0u, OpImm1(1u));
        }

        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 2));
        EmitInst(body, DxbcOpcode.RetC, 0x80u, OpImm1(1u));
        EmitInst(body, DxbcOpcode.Ret, 0);

        // Subroutine l0
        EmitInst(body, DxbcOpcode.Label, 0, OpSimple(DxbcOperandType.Label, 0));
        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Temp, 2), OpImm4(0, 0, 0, 0));
        EmitInst(body, DxbcOpcode.Ret, 0);

        return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
    }

    private static byte[] BuildComprehensiveTextureOpsPixelDxbc()
    {
        var inputs = new List<SigSpec>
        {
            new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
            new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0xF)
        };
        var outputs = new List<SigSpec>
        {
            new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
        };

        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclTemps, 0, 4u);
        EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 0), 0x5555u);
        EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.Resource, 1), 0x5555u); // cmp
        EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2DMultisample | (4u << 5), OpSimple(DxbcOperandType.Resource, 2), 0x5555u);
        EmitInst(body, DxbcOpcode.DclSampler, 0u, OpSimple(DxbcOperandType.Sampler, 0));
        EmitInst(body, DxbcOpcode.DclSampler, 1u, OpSimple(DxbcOperandType.Sampler, 1)); // comparison sampler
        EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, OpReg(DxbcOperandType.Input, 1, 0xF));
        EmitInst(body, DxbcOpcode.DclOutput, 0, OpReg(DxbcOperandType.Output, 0, 0xF));

        // Sample, SampleL, SampleB, SampleD, SampleC, SampleCLz
        EmitInst(body, DxbcOpcode.Sample, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
        EmitInst(body, DxbcOpcode.SampleL, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(0u));
        EmitInst(body, DxbcOpcode.SampleB, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(0u));
        EmitInst(body, DxbcOpcode.SampleD, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm4(0, 0, 0, 0), OpImm4(0, 0, 0, 0));
        EmitInst(body, DxbcOpcode.SampleC, 0, OpReg(DxbcOperandType.Temp, 1, 0x1), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 1), OpImm1(BitConverter.SingleToUInt32Bits(0.5f)));
        EmitInst(body, DxbcOpcode.SampleCLz, 0, OpReg(DxbcOperandType.Temp, 1, 0x2), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 1), OpImm1(BitConverter.SingleToUInt32Bits(0.5f)));

        // Gather4, Gather4C, Gather4Po, Gather4PoC
        EmitInst(body, DxbcOpcode.Gather4, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
        EmitInst(body, DxbcOpcode.Gather4C, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 1), OpImm1(BitConverter.SingleToUInt32Bits(0.5f)));
        EmitInst(body, DxbcOpcode.Gather4Po, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Input, 1), OpImm4(1, 1, 0, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));
        EmitInst(body, DxbcOpcode.Gather4PoC, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpSrc(DxbcOperandType.Input, 1), OpImm4(1, 1, 0, 0), OpSrc(DxbcOperandType.Resource, 1), OpSimple(DxbcOperandType.Sampler, 1), OpImm1(BitConverter.SingleToUInt32Bits(0.5f)));

        // Ld, LdMs, ResInfo, SampleInfo, SamplePos, EvalCentroid, EvalSampleIndex, EvalSnapped, Lod
        EmitInst(body, DxbcOpcode.Ld, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.Resource, 0));
        EmitInst(body, DxbcOpcode.LdMs, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.Resource, 2), OpImm1(0u));
        EmitInst(body, DxbcOpcode.ResInfo, 0, OpReg(DxbcOperandType.Temp, 3, 0xF), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 0));
        EmitInst(body, DxbcOpcode.SampleInfo, 0, OpReg(DxbcOperandType.Temp, 3, 0x1), OpSrc(DxbcOperandType.Resource, 2));
        EmitInst(body, DxbcOpcode.SamplePos, 0, OpReg(DxbcOperandType.Temp, 3, 0x3), OpSrc(DxbcOperandType.Resource, 2), OpImm1(0u));
        EmitInst(body, DxbcOpcode.EvalCentroid, 0, OpReg(DxbcOperandType.Temp, 3, 0xF), OpSrc(DxbcOperandType.Input, 1));
        EmitInst(body, DxbcOpcode.EvalSampleIndex, 0, OpReg(DxbcOperandType.Temp, 3, 0xF), OpSrc(DxbcOperandType.Input, 1), OpImm1(0u));
        EmitInst(body, DxbcOpcode.EvalSnapped, 0, OpReg(DxbcOperandType.Temp, 3, 0xF), OpSrc(DxbcOperandType.Input, 1), OpImm4(1, 1, 0, 0));
        EmitInst(body, DxbcOpcode.Lod, 0, OpReg(DxbcOperandType.Temp, 3, 0x3), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0));

        EmitInst(body, DxbcOpcode.Add, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 3));
        EmitInst(body, DxbcOpcode.Ret, 0);
        return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
    }

    private static byte[] BuildComprehensiveBuffersAtomicsTgsmComputeDxbc()
    {
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclTemps, 0, 4u);
        EmitInst(body, DxbcOpcode.DclThreadGroup, 0, 8u, 1u, 1u);
        EmitInst(body, DxbcOpcode.DclResourceRaw, 0, OpSimple(DxbcOperandType.Resource, 0));
        EmitInst(body, DxbcOpcode.DclResourceStructured, 0, OpSimple(DxbcOperandType.Resource, 1), 16u);
        EmitInst(body, DxbcOpcode.DclUavRaw, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0));
        EmitInst(body, DxbcOpcode.DclUavStructured, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 1), 16u);
        EmitInst(body, DxbcOpcode.DclUavStructured, 1u << 6, OpSimple(DxbcOperandType.UnorderedAccessView, 2), 4u); // counter UAV
        EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2D, OpSimple(DxbcOperandType.UnorderedAccessView, 3), 0x4444u); // uint RWTexture2D
        EmitInst(body, DxbcOpcode.DclTgsmRaw, 0, OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), 64u);
        EmitInst(body, DxbcOpcode.DclTgsmStructured, 0, OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 1), 16u, 8u);

        // Buffer ops: BufInfo, LdRaw, StoreRaw, LdStructured, StoreStructured, LdUavTyped, StoreUavTyped
        EmitInst(body, DxbcOpcode.BufInfo, 0, OpReg(DxbcOperandType.Temp, 0, 0x1), OpSrc(DxbcOperandType.Resource, 1));
        EmitInst(body, DxbcOpcode.LdRaw, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 0));
        EmitInst(body, DxbcOpcode.StoreRaw, 0, OpReg(DxbcOperandType.UnorderedAccessView, 0, 0xF), OpImm1(0u), OpSrc(DxbcOperandType.Temp, 0));
        EmitInst(body, DxbcOpcode.LdStructured, 0, OpReg(DxbcOperandType.Temp, 1, 0xF), OpImm1(0u), OpImm1(0u), OpSrc(DxbcOperandType.Resource, 1));
        EmitInst(body, DxbcOpcode.StoreStructured, 0, OpReg(DxbcOperandType.UnorderedAccessView, 1, 0xF), OpImm1(0u), OpImm1(0u), OpSrc(DxbcOperandType.Temp, 1));
        EmitInst(body, DxbcOpcode.LdUavTyped, 0, OpReg(DxbcOperandType.Temp, 2, 0xF), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.UnorderedAccessView, 3));
        EmitInst(body, DxbcOpcode.StoreUavTyped, 0, OpReg(DxbcOperandType.UnorderedAccessView, 3, 0xF), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.Temp, 2));

        // TGSM raw + structured load/store + Sync (workgroup & device)
        EmitInst(body, DxbcOpcode.StoreRaw, 0, OpReg(DxbcOperandType.ThreadGroupSharedMemory, 0, 0x1), OpImm1(0u), OpSrcSelect(DxbcOperandType.Temp, 0, 0));
        EmitInst(body, DxbcOpcode.StoreStructured, 0, OpReg(DxbcOperandType.ThreadGroupSharedMemory, 1, 0xF), OpImm1(0u), OpImm1(0u), OpSrc(DxbcOperandType.Temp, 1));
        EmitInst(body, DxbcOpcode.Sync, 3u);  // workgroup + group sync
        EmitInst(body, DxbcOpcode.Sync, 8u);  // device memory barrier

        // Atomics on SSBO, TGSM, and typed storage image + Append/Consume counters
        EmitInst(body, DxbcOpcode.AtomicIAdd, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(0, 0, 0, 0), OpImm1(1u));
        EmitInst(body, DxbcOpcode.AtomicAnd, 0, OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), OpImm4(0, 0, 0, 0), OpImm1(0xFFu));
        EmitInst(body, DxbcOpcode.AtomicOr, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(4, 0, 0, 0), OpImm1(1u));
        EmitInst(body, DxbcOpcode.AtomicXor, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(8, 0, 0, 0), OpImm1(1u));
        EmitInst(body, DxbcOpcode.AtomicCmpStore, 0, OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpImm4(12, 0, 0, 0), OpImm1(0u), OpImm1(1u));
        EmitInst(body, DxbcOpcode.ImmAtomicIAdd, 0, OpReg(DxbcOperandType.Temp, 3, 0x1), OpSimple(DxbcOperandType.UnorderedAccessView, 3), OpImm4(0, 0, 0, 0), OpImm1(1u));
        EmitInst(body, DxbcOpcode.ImmAtomicAlloc, 0, OpReg(DxbcOperandType.Temp, 3, 0x2), OpSimple(DxbcOperandType.UnorderedAccessView, 2));
        EmitInst(body, DxbcOpcode.ImmAtomicConsume, 0, OpReg(DxbcOperandType.Temp, 3, 0x4), OpSimple(DxbcOperandType.UnorderedAccessView, 2));
        EmitInst(body, DxbcOpcode.Ret, 0);

        return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
    }

    private static byte[] BuildVertexStageWithLayerAndViewportDxbc()
    {
        var inputs = new List<SigSpec>
        {
            new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
            new("SV_InstanceID", 0, DxbcSystemValue.InstanceId, DxbcComponentType.UInt32, 1, 0x1)
        };
        var outputs = new List<SigSpec>
        {
            new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
            new("SV_RenderTargetArrayIndex", 0, DxbcSystemValue.RenderTargetArrayIndex, DxbcComponentType.UInt32, 1, 0x1),
            new("SV_ViewportArrayIndex", 0, DxbcSystemValue.ViewportArrayIndex, DxbcComponentType.UInt32, 2, 0x1)
        };
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclInput, 0, OpReg(DxbcOperandType.Input, 0, 0xF));
        EmitInst(body, DxbcOpcode.DclInputSgv, 0, OpReg(DxbcOperandType.Input, 1, 0x1), (uint)DxbcSystemValue.InstanceId);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 1, 0x1), (uint)DxbcSystemValue.RenderTargetArrayIndex);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 2, 0x1), (uint)DxbcSystemValue.ViewportArrayIndex);
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0x1), OpSrcSelect(DxbcOperandType.Input, 1, 0));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 2, 0x1), OpSrcSelect(DxbcOperandType.Input, 1, 0));
        EmitInst(body, DxbcOpcode.Ret, 0);
        return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
    }

    private static byte[] BuildGeometryTriangleDxbc()
    {
        var inputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
        var outputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclGsInputPrimitive, (uint)DxbcPrimitiveTopologyType.Triangle);
        EmitInst(body, DxbcOpcode.DclGsOutputPrimitiveTopology, (uint)DxbcOutputTopology.TriangleStrip);
        EmitInst(body, DxbcOpcode.DclMaxOutputVertexCount, 0, 3u);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
        for (uint v = 0; v < 3; v++)
        {
            EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpInput2D(v, 0));
            EmitInst(body, DxbcOpcode.Emit, 0);
        }
        EmitInst(body, DxbcOpcode.Cut, 0);
        EmitInst(body, DxbcOpcode.Ret, 0);
        return Assemble(DxbcShaderStage.Geometry, 5, 0, inputs, outputs, body);
    }

    private static byte[] BuildHullTriangleDxbc()
    {
        var inputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
        var outputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
        var patchConstants = new List<SigSpec>
        {
            new("SV_TessFactor", 0, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 0, 0x1),
            new("SV_TessFactor", 1, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 1, 0x1),
            new("SV_TessFactor", 2, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 2, 0x1),
            new("SV_InsideTessFactor", 0, DxbcSystemValue.FinalTriInsideTessFactor, DxbcComponentType.Float32, 3, 0x1)
        };
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.HsDecls, 0);
        EmitInst(body, DxbcOpcode.DclInputControlPointCount, 3u);
        EmitInst(body, DxbcOpcode.DclOutputControlPointCount, 3u);
        EmitInst(body, DxbcOpcode.DclTessDomain, (uint)DxbcTessellatorDomain.Triangle);
        EmitInst(body, DxbcOpcode.DclTessPartitioning, (uint)DxbcTessellatorPartitioning.Integer);
        EmitInst(body, DxbcOpcode.DclTessOutputPrimitive, (uint)DxbcTessellatorOutputPrimitive.TriangleCw);
        EmitInst(body, DxbcOpcode.HsForkPhase, 0);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0x1), (uint)DxbcSystemValue.FinalTriEdgeTessFactor);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 1, 0x1), (uint)DxbcSystemValue.FinalTriEdgeTessFactor);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 2, 0x1), (uint)DxbcSystemValue.FinalTriEdgeTessFactor);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 3, 0x1), (uint)DxbcSystemValue.FinalTriInsideTessFactor);
        uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 0, 0x1), OpImm1(oneF));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 1, 0x1), OpImm1(oneF));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 2, 0x1), OpImm1(oneF));
        EmitInst(body, DxbcOpcode.Mov, 0, OpReg(DxbcOperandType.Output, 3, 0x1), OpImm1(oneF));
        EmitInst(body, DxbcOpcode.Ret, 0);
        return Assemble(DxbcShaderStage.Hull, 5, 0, inputs, outputs, body, patchConstants);
    }

    private static byte[] BuildDomainTriangleDxbc()
    {
        var inputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
        var outputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclInputControlPointCount, 3u);
        EmitInst(body, DxbcOpcode.DclTessDomain, (uint)DxbcTessellatorDomain.Triangle);
        EmitInst(body, DxbcOpcode.DclTemps, 0, 1u);
        EmitInst(body, DxbcOpcode.DclOutputSiv, 0, OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position);
        EmitInst(body, DxbcOpcode.Mul, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpInputCp(0, 0), OpSystemVecSelect(DxbcOperandType.InputDomainPoint, 0));
        EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Temp, 0, 0xF), OpInputCp(1, 0), OpSystemVecSelect(DxbcOperandType.InputDomainPoint, 1), OpSrc(DxbcOperandType.Temp, 0));
        EmitInst(body, DxbcOpcode.Mad, 0, OpReg(DxbcOperandType.Output, 0, 0xF), OpInputCp(2, 0), OpSystemVecSelect(DxbcOperandType.InputDomainPoint, 2), OpSrc(DxbcOperandType.Temp, 0));
        EmitInst(body, DxbcOpcode.Ret, 0);
        return Assemble(DxbcShaderStage.Domain, 5, 0, inputs, outputs, body);
    }

    private static byte[] BuildSingleInstructionCompute(uint opcode, params object[] operands)
    {
        var body = new List<uint>();
        EmitInst(body, DxbcOpcode.DclTemps, 0, 1u);
        EmitInst(body, DxbcOpcode.DclThreadGroup, 0, 1u, 1u, 1u);
        EmitInst(body, opcode, 0, operands);
        EmitInst(body, DxbcOpcode.Ret, 0);
        return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
    }

    private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

    private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
        [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

    private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
        [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

    private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
        [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];

    private static uint[] OpSimple(DxbcOperandType type, uint slot) =>
        [0u | ((uint)type << 12) | (1u << 20), slot];

    private static uint[] OpCbSrc(uint slot, uint index) =>
        [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

    private static uint[] OpInput2D(uint vertexIdx, uint reg) =>
        [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.Input << 12) | (2u << 20), vertexIdx, reg];

    private static void AssertStoresToOutputPositionPerVertexArray(byte[] spirv)
    {
        var ops = DecodeSpirVInstructions(spirv);
        var positionStructs = ops
            .Where(static i => i.Opcode == SpirVOp.MemberDecorate && i.Words.Length >= 5 && i.Words[3] == SpirVDecoration.BuiltIn && i.Words[4] == SpirVBuiltIn.Position)
            .Select(static i => i.Words[1])
            .ToHashSet();
        var arrayTypesOfPosStruct = ops
            .Where(i => i.Opcode == SpirVOp.TypeArray && i.Words.Length >= 4 && positionStructs.Contains(i.Words[2]))
            .Select(static i => i.Words[1])
            .ToHashSet();
        var outPtrTypes = ops
            .Where(i => i.Opcode == SpirVOp.TypePointer && i.Words.Length >= 4 && i.Words[2] == SpirVStorageClass.Output && arrayTypesOfPosStruct.Contains(i.Words[3]))
            .Select(static i => i.Words[1])
            .ToHashSet();
        var outPosArrayVars = ops
            .Where(i => i.Opcode == SpirVOp.Variable && i.Words.Length >= 4 && i.Words[3] == SpirVStorageClass.Output && outPtrTypes.Contains(i.Words[1]))
            .Select(static i => i.Words[2])
            .ToHashSet();
        Assert.NotEmpty(outPosArrayVars);

        var accessChainPtrs = ops
            .Where(i => i.Opcode == SpirVOp.AccessChain && i.Words.Length >= 4 && outPosArrayVars.Contains(i.Words[3]))
            .Select(static i => i.Words[2])
            .ToHashSet();
        Assert.NotEmpty(accessChainPtrs);
        Assert.Contains(ops, i => i.Opcode == SpirVOp.Store && i.Words.Length >= 3 && accessChainPtrs.Contains(i.Words[1]));
    }

    private static uint[] OpInputCp(uint cpIdx, uint reg) =>
        [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.InputControlPoint << 12) | (2u << 20), cpIdx, reg];

    private static uint[] OpOutputCp(uint cpIdx, uint reg) =>
        [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.OutputControlPoint << 12) | (2u << 20), cpIdx, reg];

    private static uint[] OpSystemVecSelect(DxbcOperandType type, uint lane) =>
        [2u | (2u << 2) | (lane << 4) | ((uint)type << 12)];

    private static uint[] OpImm1(uint value) =>
        [1u | ((uint)DxbcOperandType.Immediate32 << 12), value];

    private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
        [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

    private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
    {
        var words = new List<uint> { 0u };
        foreach (var p in parts)
        {
            if (p is uint u) words.Add(u);
            else if (p is uint[] arr) words.AddRange(arr);
        }
        words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
        body.AddRange(words);
    }

    private static byte[] Assemble(
        DxbcShaderStage stage,
        int major,
        int minor,
        List<SigSpec> inputs,
        List<SigSpec> outputs,
        List<uint> body,
        List<SigSpec>? patchConstants = null)
    {
        var chunks = new List<(string FourCc, byte[] Payload)>();
        if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
        if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));
        if (patchConstants is { Count: > 0 }) chunks.Add(("PCSG", BuildSigChunk(patchConstants)));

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
