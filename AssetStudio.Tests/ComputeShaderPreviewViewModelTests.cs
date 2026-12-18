#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests;

public sealed class ComputeShaderPreviewViewModelTests
{
    [Fact]
    public async Task MultiPlatformReport_SwitchesVariantsLazilyDisassemblesAndInvokesPureMvvmCommands()
    {
        byte[] dxbcBytes = OperatingSystem.IsWindows()
            ? CompileValidDxbcWithCounterAndIndirectForTest()
            : BuildSyntheticDxbcWithRdefAndShex();
        byte[] spirvBytes = BuildMinimalComputeSpirV(16, 4, 2, "CSVulkan");
        const string wgslSource =
            "//Packages/com.unity.render-pipelines.core/Runtime/Compute/TestKernel.compute\n" +
            "@group(1) @binding(0) var<uniform> x_0 : CGlobals;\n" +
            "@group(0) @binding(3) var x_tex : texture_storage_2d<r32uint             , write>;\n\n" +
            "@compute @workgroup_size(4u, 4u, 2u)\n" +
            "fn CSWebGpu(@builtin(global_invocation_id) id : vec3u) {}\n";
        byte[] gwcsBytes = BuildGwcsContainer([(0x38000003u, 150u, "r32uint")], wgslSource);

        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSD3DMain",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u, 1u],
                                    [
                                        new ResourceSpec("$Globals", "", 0, -1, -1, 0),
                                        new ResourceSpec("LightingParams", "", 1, -1, -1, 0)
                                    ],
                                    [new ResourceSpec("_ColorTex", "_ColorTex_gen", 0, 0, 2, 0)],
                                    [(0x55u, 0)],
                                    [
                                        new ResourceSpec("_StructuredIn", "", 1, -1, -1, 0),
                                        new ResourceSpec("_IndirectDispatchArgs", "", 2, -1, -1, 0)
                                    ],
                                    [
                                        new ResourceSpec("_AppendOut", "", 0, -1, -1, 0),
                                        new ResourceSpec("_RwTexOut", "", 1, -1, 2, 0)
                                    ],
                                    dxbcBytes,
                                    [8u, 8u, 1u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            ["USE_FAST_PATH"],
                            ["LOCAL_TILE_8X8"],
                            ["DYN_SHADOWS"])
                    ],
                    [
                        new CbSpec("$Globals", 32, [
                            new ParamSpec("_Scale", 0, 0, 0, 1, 4),
                            new ParamSpec("_Count", 5, 16, 0, 1, 1)
                        ]),
                        new CbSpec("LightingParams", 64, [
                            new ParamSpec("_ViewProj", 0, 0, 0, 4, 4)
                        ])
                    ],
                    true),
                new ModernVariantSpec(
                    ComputeShaderRenderer.Vulkan,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSVulkan",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [],
                                    [],
                                    [new ResourceSpec("_VkInBuf", "", 0, -1, -1, 0)],
                                    [new ResourceSpec("_VkOutBuf", "", 1, -1, -1, 0)],
                                    spirvBytes,
                                    [0u, 0u, 0u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            [],
                            [],
                            [])
                    ],
                    [new CbSpec("$Globals", 16, [new ParamSpec("_VkScale", 0, 0, 0, 1, 1)])],
                    true),
                new ModernVariantSpec(
                    ComputeShaderRenderer.WebGpu,
                    0,
                    [
                        new ModernKernelParentSpec(
                            "CSWebGpu",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("CGlobals", "", 0x00010000, -1, -1, 0)],
                                    [],
                                    [],
                                    [],
                                    [new ResourceSpec("_OutStorageTex", "", unchecked((int)0xC2200003), -1, 2, 0)],
                                    gwcsBytes,
                                    [0u, 0u, 0u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            [],
                            [],
                            [])
                    ],
                    [new CbSpec("CGlobals", 16, [new ParamSpec("ElementCount", 5, 0, 0, 1, 1)])],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [6000, 3, 18, 1], "MultiPlatformCompute");
        Assert.True(report.Success, string.Join("; ", report.Diagnostics.Select(static d => d.Message)));

        string? lastCopied = null;
        string? exportedFileName = null;
        string? exportedContent = null;

        var vm = new ComputeShaderPreviewViewModel();
        vm.Load(
            report,
            copyTextAction: text => lastCopied = text,
            exportFileAction: (fileName, content) =>
            {
                exportedFileName = fileName;
                exportedContent = content;
                return Task.CompletedTask;
            });

        // Initial load must be lazy: zero eager disassembly and zero eager HLSL reconstruction
        Assert.True(vm.HasReport);
        Assert.Equal("MultiPlatformCompute", vm.ShaderName);
        Assert.Equal("Unity 6000.3.18.1", vm.UnityVersionSummary);
        Assert.Equal(ComputeShaderViewTab.Bindings, vm.ActiveViewTab);
        Assert.Equal(0, vm.CachedDisassemblyCount);
        Assert.False(vm.IsReconstructedHlslCached);
        Assert.Equal(string.Empty, vm.DisassemblyDisplayText);
        Assert.Equal(string.Empty, vm.ReconstructedHlslDisplayText);

        // Variant 0: Direct3D 11
        Assert.Equal(3, vm.Variants.Count);
        Assert.Equal("Direct3D 11", vm.SelectedVariant!.PlatformDisplayName);
        Assert.Single(vm.KernelParents);
        Assert.Equal("CSD3DMain", vm.SelectedKernelParent!.Name);
        Assert.Equal("[numthreads(8, 8, 1)]", vm.ThreadGroupSizeText);
        Assert.Equal(2, vm.ConstantBuffers.Count);
        Assert.Equal("$Globals", vm.SelectedConstantBuffer!.Name);
        Assert.Equal(2, vm.ConstantBufferParameters.Count);
        Assert.Equal("_Scale", vm.ConstantBufferParameters[0].Name);
        Assert.Equal("float4", vm.ConstantBufferParameters[0].HlslType);
        Assert.Equal("1×4", vm.ConstantBufferParameters[0].DimensionsText);

        // Selecting second CB updates ConstantBufferParameters
        vm.SelectedConstantBuffer = vm.ConstantBuffers[1];
        Assert.Single(vm.ConstantBufferParameters);
        Assert.Equal("_ViewProj", vm.ConstantBufferParameters[0].Name);
        Assert.Equal("float4x4", vm.ConstantBufferParameters[0].HlslType);
        Assert.Equal("4×4", vm.ConstantBufferParameters[0].DimensionsText);

        // Textures, Built-in Samplers, InBuffers, OutBuffers, Counters & Indirect Args
        var texRow = Assert.Single(vm.Textures);
        Assert.Equal("_ColorTex", texRow.Name);
        Assert.Equal("_ColorTex_gen", texRow.GeneratedName);
        Assert.Equal("s0", texRow.SamplerSlotText);
        Assert.Equal("Texture2D", texRow.TextureDimensionText);

        var samplerRow = Assert.Single(vm.BuiltinSamplers);
        Assert.Equal("sampler_LinearClamp", samplerRow.Name);
        Assert.Equal("s0", samplerRow.SlotText);

        Assert.Equal(2, vm.InputBuffers.Count);
        Assert.Equal("StructuredBuffer", vm.InputBuffers[0].ReflectedKindText);
        Assert.True(vm.InputBuffers[1].IsIndirectArgs);
        Assert.Equal("Indirect Args", vm.InputBuffers[1].IndirectArgsBadgeText);

        Assert.Equal(2, vm.OutputBuffers.Count);
        Assert.Equal("AppendStructuredBuffer", vm.OutputBuffers[0].ReflectedKindText);
        Assert.True(vm.OutputBuffers[0].HasCounter);
        Assert.Equal("RWTexture2D", vm.OutputBuffers[1].ReflectedKindText);

        Assert.True(vm.HasCounters);
        Assert.True(vm.HasIndirectArgs);
        Assert.Equal(2, vm.CounterAndIndirectSummaryRows.Count);
        Assert.Contains("Has Counters", vm.FlagsSummary);
        Assert.Contains("Has Indirect Args", vm.FlagsSummary);

        // Switch to Disassembly tab lazily disassembles D3D11 DXBC (1 entry cached)
        vm.SelectDisassemblyTabCommand.Execute();
        Assert.True(vm.IsDisassemblyTabActive);
        string d3dDisasm = vm.DisassemblyDisplayText;
        Assert.Equal(1, vm.CachedDisassemblyCount);
        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("cs_5_0", d3dDisasm);
            Assert.Contains("dcl_thread_group 8, 8, 1", d3dDisasm);
        }
        else
        {
            Assert.NotEmpty(d3dDisasm);
        }

        // Switch to Variant 1: Vulkan SPIR-V
        vm.SelectedVariant = vm.Variants[1];
        Assert.Equal("Vulkan", vm.SelectedVariant.PlatformDisplayName);
        Assert.Equal("CSVulkan", vm.SelectedKernelParent!.Name);
        Assert.Equal("[numthreads(16, 4, 2)]", vm.ThreadGroupSizeText);
        Assert.False(vm.HasCounters);
        Assert.False(vm.HasIndirectArgs);
        Assert.Empty(vm.CounterAndIndirectSummaryRows);

        string vkDisasm = vm.DisassemblyDisplayText;
        Assert.Equal(2, vm.CachedDisassemblyCount);
        Assert.Contains("; SPIR-V", vkDisasm);
        Assert.Contains("OpEntryPoint GLCompute", vkDisasm);
        Assert.Contains("\"CSVulkan\"", vkDisasm);

        // Switch to Variant 2: WebGPU GWCS WGSL with bit-packed bind points
        vm.SelectedVariant = vm.Variants[2];
        Assert.Equal("WebGPU", vm.SelectedVariant.PlatformDisplayName);
        Assert.Equal("CSWebGpu", vm.SelectedKernelParent!.Name);
        Assert.Equal("[numthreads(4, 4, 2)]", vm.ThreadGroupSizeText);
        Assert.Equal("Packages/com.unity.render-pipelines.core/Runtime/Compute/TestKernel.compute", vm.SourcePathComment);
        Assert.True(vm.HasSourcePathComment);

        var webGpuCb = Assert.Single(vm.ConstantBuffers);
        Assert.True(webGpuCb.IsBitPacked);
        Assert.Equal("0x00010000", webGpuCb.RawSlotText);
        Assert.Equal("set 1 / b0", webGpuCb.SlotText);

        var webGpuOut = Assert.Single(vm.OutputBuffers);
        Assert.True(webGpuOut.IsBitPacked);
        Assert.Equal("0xC2200003", webGpuOut.RawBindPointHex);
        Assert.Equal("r32uint", webGpuOut.StorageFormat);

        string wgslDisasm = vm.DisassemblyDisplayText;
        Assert.Equal(3, vm.CachedDisassemblyCount);
        Assert.Contains("r32uint", wgslDisasm);
        Assert.Contains("@workgroup_size(4u, 4u, 2u)", wgslDisasm);

        // Switching back to Vulkan reuses cached disassembly without re-running
        vm.SelectedVariant = vm.Variants[1];
        Assert.Equal(vkDisasm, vm.DisassemblyText);
        Assert.Equal(3, vm.CachedDisassemblyCount);

        // Switch to Reconstructed HLSL tab generates HLSL once and caches it
        vm.SelectHlslTabCommand.Execute();
        Assert.True(vm.IsHlslTabActive);
        string hlsl = vm.ReconstructedHlslDisplayText;
        Assert.True(vm.IsReconstructedHlslCached);
        Assert.Contains("#pragma kernel CSD3DMain", hlsl);
        Assert.Contains("AppendStructuredBuffer<uint> _AppendOut;", hlsl);

        // Commands invoke callbacks cleanly
        Assert.True(vm.CopyReconstructedComputeCommand.CanExecute());
        vm.CopyReconstructedComputeCommand.Execute();
        Assert.Equal(hlsl, lastCopied);

        Assert.True(vm.CopyDisassemblyCommand.CanExecute());
        vm.CopyDisassemblyCommand.Execute();
        Assert.Equal(vkDisasm, lastCopied);

        Assert.True(vm.ExportComputeShaderCommand.CanExecute());
        await vm.ExportComputeShaderCommand.ExecuteAsync();
        Assert.Equal("MultiPlatformCompute.compute", exportedFileName);
        Assert.Equal(hlsl, exportedContent);

        // Clear releases report, cached disassembly, cached HLSL, and collections
        vm.Clear();
        Assert.False(vm.HasReport);
        Assert.Equal(0, vm.CachedDisassemblyCount);
        Assert.False(vm.IsReconstructedHlslCached);
        Assert.Empty(vm.Variants);
        Assert.Empty(vm.KernelParents);
        Assert.Empty(vm.KernelVariants);
        Assert.Empty(vm.ConstantBuffers);
        Assert.Empty(vm.ConstantBufferParameters);
        Assert.Empty(vm.OutputBuffers);
        Assert.False(vm.CopyReconstructedComputeCommand.CanExecute());
        Assert.False(vm.CopyDisassemblyCommand.CanExecute());
        Assert.False(vm.ExportComputeShaderCommand.CanExecute());
    }

    [Fact]
    public void KernelParentAndVariantSwitching_ResolvesDuplicateCbNamesAndShowsAllKeywordScopes()
    {
        byte[] dxbc = BuildMinimalDxbcComputeShader(64, 1, 1);

        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSPassA",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [], [], [], [],
                                    dxbc,
                                    [64u, 1u, 1u],
                                    0x4001L),
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [1u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [], [], [], [],
                                    dxbc,
                                    [32u, 2u, 1u],
                                    0x4001L | (1L << 23))
                            ],
                            [
                                ("", 0u),
                                ("LOW_QUALITY", 0u),
                                ("HIGH_QUALITY", 1u),
                                ("HIGH_QUALITY EXTRA_DETAIL", 1u)
                            ],
                            ["HIGH_QUALITY"],
                            ["LOW_QUALITY", "EXTRA_DETAIL"],
                            ["DYNAMIC_BRANCH_A"]),
                        new ModernKernelParentSpec(
                            "CSPassB",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [2u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [], [], [], [],
                                    dxbc,
                                    [16u, 16u, 1u],
                                    0x4001L)
                            ],
                            [("PASS_B_ONLY", 0u)],
                            ["PASS_B_ONLY"],
                            [],
                            [])
                    ],
                    [
                        new CbSpec("$Globals", 16, [new ParamSpec("_FastParam", 0, 0, 0, 1, 1)]),
                        new CbSpec("$Globals", 64, [new ParamSpec("_HighQualityMatrix", 0, 0, 0, 4, 4)]),
                        new CbSpec("$Globals", 32, [new ParamSpec("_PassBWeights", 0, 0, 0, 1, 4)])
                    ],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectBytes(payload, [6000, 3, 18, 1], "DuplicateCbCompute");
        Assert.True(report.Success);

        var vm = new ComputeShaderPreviewViewModel();
        vm.Load(report);

        Assert.Equal(2, vm.KernelParents.Count);
        Assert.Equal("CSPassA", vm.SelectedKernelParent!.Name);
        Assert.Equal(2, vm.KernelVariants.Count);

        // Unique variant #0 resolves to 16-byte $Globals with _FastParam
        Assert.Equal(16, vm.ConstantBuffers[0].ByteSize);
        Assert.Equal("_FastParam", vm.ConstantBufferParameters[0].Name);
        Assert.Contains("Global: HIGH_QUALITY", vm.KeywordsSummary);
        Assert.Contains("Local: LOW_QUALITY, EXTRA_DETAIL", vm.KeywordsSummary);
        Assert.Contains("Dynamic: DYNAMIC_BRANCH_A", vm.KeywordsSummary);

        // Switch to unique variant #1 -> resolves to 64-byte $Globals with _HighQualityMatrix (no collision!)
        vm.SelectedKernelVariant = vm.KernelVariants[1];
        Assert.Equal("[numthreads(32, 2, 1)]", vm.ThreadGroupSizeText);
        Assert.Equal(64, vm.ConstantBuffers[0].ByteSize);
        Assert.Equal("_HighQualityMatrix", vm.ConstantBufferParameters[0].Name);
        Assert.Contains("HIGH_QUALITY", vm.KeywordsSummary);
        Assert.Contains("int64", vm.RequirementsSummary);

        // Switch to second kernel parent CSPassB -> resolves to 32-byte $Globals with _PassBWeights
        vm.SelectedKernelParent = vm.KernelParents[1];
        Assert.Equal("CSPassB", vm.SelectedKernelParent.Name);
        Assert.Equal("[numthreads(16, 16, 1)]", vm.ThreadGroupSizeText);
        Assert.Equal(32, vm.ConstantBuffers[0].ByteSize);
        Assert.Equal("_PassBWeights", vm.ConstantBufferParameters[0].Name);
        Assert.Contains("PASS_B_ONLY", vm.KeywordsSummary);
    }

    [Fact]
    public void IncludeOnlyAndParseErrorComputeShaders_SurfaceDiagnosticsCleanlyWithoutThrowing()
    {
        var vm = new ComputeShaderPreviewViewModel();

        // 1. Include-only (0 variants)
        byte[] emptyPayload = [0, 0, 0, 0];
        var includeOnlyReport = ComputeShaderInspector.InspectBytes(emptyPayload, [6000, 4, 0, 1], "HelperInclude");
        string? copied = null;
        vm.Load(includeOnlyReport, copyTextAction: s => copied = s);

        Assert.True(vm.HasReport);
        Assert.True(vm.IsIncludeOnly);
        Assert.True(vm.HasNoVariants);
        Assert.False(vm.HasVariants);
        Assert.False(vm.HasErrors);
        Assert.Contains("Include-Only", vm.FlagsSummary);
        Assert.Contains(vm.Diagnostics, static d => d.Code == "ComputeShaderHasNoCompiledVariants");
        Assert.True(vm.CopyReconstructedComputeCommand.CanExecute());
        Assert.False(vm.CopyDisassemblyCommand.CanExecute());

        vm.CopyReconstructedComputeCommand.Execute();
        Assert.NotNull(copied);
        Assert.Contains("zero compiled variants", copied);

        // 2. Parse error (corrupt truncated stream)
        byte[] corruptPayload = [1, 0, 0, 0, 2, 0, 0, 0, 50, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0x7F];
        var errorReport = ComputeShaderInspector.InspectBytes(corruptPayload, [6000, 3, 1, 1], "CorruptCompute");
        vm.Load(errorReport, copyTextAction: s => copied = s);

        Assert.True(vm.HasReport);
        Assert.False(vm.IsIncludeOnly);
        Assert.True(vm.HasErrors);
        Assert.True(vm.HasNoVariants);
        Assert.Contains("Parse Error", vm.FlagsSummary);
        var errDiag = Assert.Single(vm.Diagnostics, static d => d.Code == "ComputeShaderBinaryParseError");
        Assert.True(errDiag.IsError);
        Assert.True(errDiag.HasOffset);
        Assert.Contains("12", errDiag.OffsetText);
        Assert.Contains("failed to parse", vm.DisassemblyText);
        Assert.False(vm.CopyDisassemblyCommand.CanExecute());
    }

    [Fact]
    public void HighVariantCount_LoadsWithoutArtificialCapsOrEagerDisassembly()
    {
        const int variantCount = 256;
        byte[] spirv = BuildMinimalComputeSpirV(64, 1, 1, "CSLarge");
        var kernelVariants = new ModernKernelVariantSpec[variantCount];
        var aliases = new (string, uint)[variantCount];

        for (int i = 0; i < variantCount; i++)
        {
            string kw = $"KW_{i:D3}";
            kernelVariants[i] = new ModernKernelVariantSpec(
                string.Empty,
                [0u],
                [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                [], [], [], [],
                spirv,
                [64u, 1u, 1u],
                0x4001L);
            aliases[i] = (kw, (uint)i);
        }

        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Vulkan,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSLarge",
                            kernelVariants,
                            aliases,
                            aliases.Select(static a => a.Item1).ToArray(),
                            [],
                            [])
                    ],
                    [new CbSpec("$Globals", 16, [new ParamSpec("_Id", 5, 0, 0, 1, 1)])],
                    true)
            ]);

        var report = ComputeShaderInspector.InspectMemory(payload, [6000, 3, 1, 1], "LargeVariantCompute");
        Assert.True(report.Success);

        var vm = new ComputeShaderPreviewViewModel();
        vm.Load(report);

        Assert.Equal(variantCount, vm.KernelVariants.Count);
        Assert.Equal(0, vm.CachedDisassemblyCount);
        Assert.False(vm.IsReconstructedHlslCached);

        // Switching to the last variant and inspecting disassembly materializes only that 1 variant
        vm.SelectedKernelVariant = vm.KernelVariants[variantCount - 1];
        Assert.Equal(0, vm.CachedDisassemblyCount);
        string text = vm.DisassemblyText;
        Assert.Contains("OpEntryPoint GLCompute", text);
        Assert.Equal(1, vm.CachedDisassemblyCount);
    }

    [Fact]
    public void PreviewSessionViewModel_ShowsAndClearsComputeShaderPreviewCleanly()
    {
        byte[] emptyPayload = [0, 0, 0, 0];
        var report = ComputeShaderInspector.InspectBytes(emptyPayload, [6000, 3, 1, 1], "SessionCompute");

        using var session = new PreviewSessionViewModel();
        Assert.False(session.IsComputeShaderPreviewVisible);
        Assert.False(session.ComputeShaderPreview.HasReport);

        session.ShowComputeShaderPreview(asset: null, report);
        Assert.Equal(PreviewSurfaceKind.ComputeShader, session.ActiveKind);
        Assert.True(session.IsComputeShaderPreviewVisible);
        Assert.True(session.ComputeShaderPreview.HasReport);
        Assert.Equal("SessionCompute", session.ComputeShaderPreview.ShaderName);

        // Switching to text preview clears compute shader preview visibility & memory
        session.ShowTextPreview("plain text");
        Assert.False(session.IsComputeShaderPreviewVisible);
        Assert.False(session.ComputeShaderPreview.HasReport);

        // Showing again then calling ClearPreview resets cleanly
        session.ShowComputeShaderPreview(asset: null, report);
        Assert.True(session.IsComputeShaderPreviewVisible);
        session.ClearPreview();
        Assert.False(session.IsComputeShaderPreviewVisible);
        Assert.False(session.ComputeShaderPreview.HasReport);
    }

    [Fact]
    public void StructuredInspectorService_EnrichesStrippedTypeTreeComputeShaderWithFullMetadata()
    {
        byte[] dxbcWithRdef = BuildSyntheticDxbcWithRdefAndShex();
        byte[] payload = SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSStrippedTree",
                            [
                                new ModernKernelVariantSpec(
                                    string.Empty,
                                    [0u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [new ResourceSpec("_Albedo", "", 0, 0, 2, 0)],
                                    [(0x55u, 0)],
                                    [
                                        new ResourceSpec("_StructuredIn", "", 1, -1, -1, 0),
                                        new ResourceSpec("_IndirectDispatchArgs", "", 2, -1, -1, 0)
                                    ],
                                    [
                                        new ResourceSpec("_AppendOut", "", 0, -1, -1, 0),
                                        new ResourceSpec("_RwTexOut", "", 1, -1, 2, 0)
                                    ],
                                    dxbcWithRdef,
                                    [8u, 8u, 1u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            ["ENABLE_AO"],
                            [],
                            [])
                    ],
                    [new CbSpec("$Globals", 16, [new ParamSpec("_Intensity", 0, 0, 0, 1, 1)])],
                    true)
            ]);

        var (cs, assetsFile) = CreateStrippedTypeTreeComputeShader("StrippedTreeCompute", [6000, 3, 18, 1], payload);
        using (assetsFile.reader)
        {
            Assert.Null(cs.serializedType);

            var doc = StructuredInspectorService.Build(cs);

            Assert.Equal("StrippedTreeCompute", doc.ObjectName);
            Assert.Equal(ClassIDType.ComputeShader, doc.ClassType);
            Assert.True(doc.UsedMetadataFallback);

            var allNodes = FlattenNodes(doc.Roots).ToList();
            Assert.Contains(allNodes, static n => n.CanonicalFieldPath == "m_Name" && n.ValueText == "\"StrippedTreeCompute\"");
            Assert.Contains(allNodes, static n => n.CanonicalFieldPath == "variantCount" && n.ValueText == "1");
            Assert.Contains(allNodes, static n => n.DisplayName == "targetRenderer" && n.ValueText == "\"Direct3D11\"");
            Assert.Contains(allNodes, static n => n.DisplayName == "numthreads" && n.ValueText == "\"[numthreads(8, 8, 1)]\"");
            Assert.Contains(allNodes, static n => n.DisplayName == "bytecodeFormat" && n.ValueText == "\"Dxbc\"");
            Assert.Contains(allNodes, static n => n.DisplayName == "name" && n.ValueText == "\"_Intensity\"");
            Assert.Contains(allNodes, static n => n.DisplayName == "counterResources" && n.IsArrayContainer && n.Children.Count == 1);
            Assert.Contains(allNodes, static n => n.DisplayName == "indirectArgumentBuffers" && n.IsArrayContainer && n.Children.Count == 1);
            Assert.Contains(allNodes, static n => n.DisplayName == "inferredKind" && n.ValueText == "\"AppendStructuredBuffer\"");
            Assert.Contains(allNodes, static n => n.DisplayName == "inferredKind" && n.ValueText == "\"IndirectArgumentsBuffer\"");
            Assert.Contains(allNodes, static n => n.DisplayName == "globalKeywords" && n.ValueText == "\"ENABLE_AO\"");
        }
    }

    // =========================================================================
    // Test Helpers
    // =========================================================================

    private static IEnumerable<StructuredInspectorNode> FlattenNodes(IReadOnlyList<StructuredInspectorNode> roots)
    {
        var stack = new Stack<StructuredInspectorNode>(roots.Reverse());
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;
            for (int i = current.Children.Count - 1; i >= 0; i--)
            {
                stack.Push(current.Children[i]);
            }
        }
    }

    private sealed record ResourceSpec(string Name, string GeneratedName, int BindPoint, int Secondary, int TexDim, int ResType);
    private sealed record ParamSpec(string Name, int Type, uint Offset, uint ArraySize, uint Rows, uint Cols);
    private sealed record CbSpec(string Name, int ByteSize, ParamSpec[] Params);
    private sealed record ModernKernelVariantSpec(
        string CacheKey,
        uint[] CbVariantIndices,
        ResourceSpec[] Cbs,
        ResourceSpec[] Textures,
        (uint Sampler, int BindPoint)[] BuiltinSamplers,
        ResourceSpec[] InBuffers,
        ResourceSpec[] OutBuffers,
        byte[] Code,
        uint[] Threads,
        long Requirements);
    private sealed record ModernKernelParentSpec(
        string Name,
        ModernKernelVariantSpec[] UniqueVariants,
        (string Key, uint Index)[] VariantAliases,
        string[] GlobalKeywords,
        string[] LocalKeywords,
        string[] DynamicKeywords);
    private sealed record ModernVariantSpec(
        ComputeShaderRenderer Renderer,
        int TargetLevel,
        ModernKernelParentSpec[] KernelParents,
        CbSpec[] ConstantBuffers,
        bool ResourcesResolved);

    private static (ComputeShader Shader, SerializedFile File) CreateStrippedTypeTreeComputeShader(
        string name,
        int[] unityVersion,
        byte[] variantsPayload)
    {
        byte[] objectBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, name);
            bw.Write(variantsPayload);
            objectBytes = ms.ToArray();
        }

        var backingStream = new MemoryStream(objectBytes, writable: false);
        var fileReader = new FileReader("stripped.assets", backingStream)
        {
            Endian = EndianType.LittleEndian
        };
        var serializedFile = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        serializedFile.reader = fileReader;
        serializedFile.fileName = "stripped.assets";
        serializedFile.version = unityVersion;
        serializedFile.unityVersion = string.Join(".", unityVersion);
        serializedFile.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        serializedFile.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        serializedFile.ObjectInfoDic = new Dictionary<long, ObjectInfo>();

        var objInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)objectBytes.Length,
            classID = (int)ClassIDType.ComputeShader,
            m_PathID = 2001L,
            serializedType = null
        };
        serializedFile.ObjectInfoDic[objInfo.m_PathID] = objInfo;

        var objReader = new ObjectReader(fileReader, serializedFile, objInfo);
        var cs = new ComputeShader(objReader);
        return (cs, serializedFile);
    }

    private static byte[] SerializeModern2022Plus(bool is6000_3OrUp, ModernVariantSpec[] variants)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(variants.Length);
        foreach (var v in variants)
        {
            bw.Write((int)v.Renderer);
            bw.Write(v.TargetLevel);
            bw.Write(v.KernelParents.Length);
            foreach (var p in v.KernelParents)
            {
                WriteAlignedString(bw, p.Name);
                bw.Write(p.UniqueVariants.Length);
                foreach (var uv in p.UniqueVariants)
                {
                    bw.Write(uv.CbVariantIndices.Length);
                    foreach (uint idx in uv.CbVariantIndices) bw.Write(idx);

                    WriteModernResources(bw, uv.Cbs, is6000_3OrUp);
                    WriteModernResources(bw, uv.Textures, is6000_3OrUp);

                    bw.Write(uv.BuiltinSamplers.Length);
                    foreach (var (smp, bp) in uv.BuiltinSamplers)
                    {
                        bw.Write(smp);
                        bw.Write(bp);
                    }

                    WriteModernResources(bw, uv.InBuffers, is6000_3OrUp);
                    WriteModernResources(bw, uv.OutBuffers, is6000_3OrUp);

                    bw.Write(uv.Code.Length);
                    bw.Write(uv.Code);
                    Align4(bw);

                    bw.Write(uv.Threads.Length);
                    foreach (uint t in uv.Threads) bw.Write(t);

                    bw.Write(uv.Requirements);
                }

                bw.Write(p.VariantAliases.Length);
                foreach (var (key, idx) in p.VariantAliases)
                {
                    WriteAlignedString(bw, key);
                    bw.Write(idx);
                }

                bw.Write(p.GlobalKeywords.Length);
                foreach (var kw in p.GlobalKeywords) WriteAlignedString(bw, kw);

                bw.Write(p.LocalKeywords.Length);
                foreach (var kw in p.LocalKeywords) WriteAlignedString(bw, kw);

                bw.Write(p.DynamicKeywords.Length);
                foreach (var kw in p.DynamicKeywords) WriteAlignedString(bw, kw);
            }

            bw.Write(v.ConstantBuffers.Length);
            foreach (var cb in v.ConstantBuffers)
            {
                WriteAlignedString(bw, cb.Name);
                bw.Write(cb.ByteSize);
                bw.Write(cb.Params.Length);
                foreach (var prm in cb.Params)
                {
                    WriteAlignedString(bw, prm.Name);
                    bw.Write(prm.Type);
                    bw.Write(prm.Offset);
                    bw.Write(prm.ArraySize);
                    bw.Write(prm.Rows);
                    bw.Write(prm.Cols);
                }
            }

            bw.Write(v.ResourcesResolved);
            Align4(bw);
        }

        return ms.ToArray();
    }

    private static void WriteModernResources(BinaryWriter bw, ResourceSpec[] items, bool is6000_3OrUp)
    {
        bw.Write(items.Length);
        foreach (var r in items)
        {
            WriteAlignedString(bw, r.Name);
            WriteAlignedString(bw, r.GeneratedName);
            bw.Write(r.BindPoint);
            bw.Write(r.Secondary);
            bw.Write(r.TexDim);
            if (is6000_3OrUp)
            {
                bw.Write(r.ResType);
            }
        }
    }

    private static byte[] BuildMinimalDxbcComputeShader(uint tx, uint ty, uint tz)
    {
        uint[] shexWords =
        [
            0x00050050u,
            8u,
            (1u << 24) | (1u << 11) | 106u,
            (4u << 24) | 155u,
            tx, ty, tz,
            (1u << 24) | 62u
        ];
        return BuildDxbcContainer([("SHEX", WordsToBytes(shexWords))]);
    }

    private static byte[] BuildSyntheticDxbcWithRdefAndShex()
    {
        const uint UavOperandToken = (1u << 20) | (30u << 12);
        const uint ResourceOperandToken = (1u << 20) | (7u << 12);
        uint[] shexWords =
        [
            0x00050050u,
            15u,
            (1u << 24) | (1u << 11) | 106u,
            (4u << 24) | 155u, 8u, 8u, 1u,
            (4u << 24) | (1u << 23) | 165u, UavOperandToken, 0u, 16u,
            (4u << 24) | 162u, ResourceOperandToken, 1u, 16u,
            (1u << 24) | 62u
        ];

        var bindings = new (string Name, uint Type, uint Dim, uint Stride, uint BindPoint)[]
        {
            ("_StructuredIn", 5u, 11u, 16u, 1u),
            ("_AppendOut", 9u, 11u, 16u, 0u),
            ("_RwTexOut", 4u, 4u, 0u, 1u)
        };

        byte[] rdef;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            uint rbOffset = 28u;
            uint stringsStart = rbOffset + (uint)bindings.Length * 32u;
            var nameOffsets = new uint[bindings.Length];
            var stringStream = new MemoryStream();
            for (int i = 0; i < bindings.Length; i++)
            {
                nameOffsets[i] = stringsStart + (uint)stringStream.Position;
                var nb = Encoding.ASCII.GetBytes(bindings[i].Name);
                stringStream.Write(nb);
                stringStream.WriteByte(0);
            }
            uint creatorOffset = stringsStart + (uint)stringStream.Position;
            stringStream.Write("AssetStudioTest\0"u8);

            bw.Write(0u);
            bw.Write(0u);
            bw.Write((uint)bindings.Length);
            bw.Write(rbOffset);
            bw.Write((byte)0);
            bw.Write((byte)5);
            bw.Write((ushort)0x4353);
            bw.Write(0u);
            bw.Write(creatorOffset);

            for (int i = 0; i < bindings.Length; i++)
            {
                bw.Write(nameOffsets[i]);
                bw.Write(bindings[i].Type);
                bw.Write(0u);
                bw.Write(bindings[i].Dim);
                bw.Write(bindings[i].Stride);
                bw.Write(bindings[i].BindPoint);
                bw.Write(1u);
                bw.Write(0u);
            }
            bw.Write(stringStream.ToArray());
            rdef = ms.ToArray();
        }

        return BuildDxbcContainer([("RDEF", rdef), ("SHEX", WordsToBytes(shexWords))]);
    }

    private static byte[] CompileValidDxbcWithCounterAndIndirectForTest()
    {
        const string hlsl = """
            StructuredBuffer<uint> _StructuredIn : register(t1);
            StructuredBuffer<uint> _IndirectDispatchArgs : register(t2);
            AppendStructuredBuffer<uint> _AppendOut : register(u0);
            RWTexture2D<float4> _RwTexOut : register(u1);

            [numthreads(8, 8, 1)]
            void CSD3DMain(uint3 id : SV_DispatchThreadID)
            {
                uint v = _StructuredIn[id.x] + _IndirectDispatchArgs[0];
                _AppendOut.Append(v);
                _RwTexOut[id.xy] = float4(1, 0, 0, 1);
            }
            """;

        byte[] srcBytes = Encoding.UTF8.GetBytes(hlsl);
        int hr = D3DCompile(
            srcBytes,
            (nuint)srcBytes.Length,
            "CSD3DMain.hlsl",
            IntPtr.Zero,
            IntPtr.Zero,
            "CSD3DMain",
            "cs_5_0",
            0u,
            0u,
            out IntPtr codeBlob,
            out IntPtr errorBlob);
        try
        {
            if (hr < 0 || codeBlob == IntPtr.Zero)
            {
                return BuildSyntheticDxbcWithRdefAndShex();
            }

            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (codeBlob != IntPtr.Zero) Marshal.Release(codeBlob);
            if (errorBlob != IntPtr.Zero) Marshal.Release(errorBlob);
        }
    }

    private static byte[] BuildDxbcContainer((string FourCc, byte[] Body)[] chunks)
    {
        int headerSize = 32 + chunks.Length * 4;
        int totalSize = headerSize;
        var offsets = new uint[chunks.Length];
        for (int i = 0; i < chunks.Length; i++)
        {
            offsets[i] = (uint)totalSize;
            totalSize += 8 + chunks[i].Body.Length;
        }

        var buffer = new byte[totalSize];
        "DXBC"u8.CopyTo(buffer);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24), (uint)totalSize);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(28), (uint)chunks.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(32 + i * 4), offsets[i]);
            int pos = (int)offsets[i];
            Encoding.ASCII.GetBytes(chunks[i].FourCc, buffer.AsSpan(pos, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(pos + 4), (uint)chunks[i].Body.Length);
            chunks[i].Body.CopyTo(buffer, pos + 8);
        }
        return buffer;
    }

    private static byte[] BuildGwcsContainer((uint EncodedBind, uint WgslOffset, string Format)[] entries, string wgslSource)
    {
        byte[] wgslBytes = Encoding.UTF8.GetBytes(wgslSource);
        byte[] result = new byte[6 + entries.Length * 40 + wgslBytes.Length];
        "GWCS"u8.CopyTo(result);
        result[4] = 1;
        result[5] = (byte)entries.Length;
        for (int i = 0; i < entries.Length; i++)
        {
            int off = 6 + i * 40;
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off), entries[i].EncodedBind);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(off + 4), entries[i].WgslOffset);
            Encoding.ASCII.GetBytes(entries[i].Format).CopyTo(result, off + 8);
        }
        wgslBytes.CopyTo(result, 6 + entries.Length * 40);
        return result;
    }

    private static byte[] BuildMinimalComputeSpirV(uint lx, uint ly, uint lz, string entryName)
    {
        var words = new List<uint>
        {
            0x07230203u,
            0x00010300u,
            0u,
            5u,
            0u,
            (2u << 16) | 17u, 1u,
            (3u << 16) | 14u, 0u, 1u
        };

        byte[] nameBytes = Encoding.UTF8.GetBytes(entryName + "\0");
        int nameWords = (nameBytes.Length + 3) / 4;
        words.Add(((uint)(3 + nameWords) << 16) | 15u);
        words.Add(5u);
        words.Add(4u);
        for (int i = 0; i < nameWords; i++)
        {
            uint w = 0;
            for (int b = 0; b < 4; b++)
            {
                int idx = i * 4 + b;
                if (idx < nameBytes.Length)
                {
                    w |= (uint)nameBytes[idx] << (b * 8);
                }
            }
            words.Add(w);
        }

        words.Add((6u << 16) | 16u);
        words.Add(4u);
        words.Add(17u);
        words.Add(lx);
        words.Add(ly);
        words.Add(lz);

        words.Add((2u << 16) | 19u); words.Add(1u);
        words.Add((3u << 16) | 33u); words.Add(2u); words.Add(1u);
        words.Add((5u << 16) | 54u); words.Add(1u); words.Add(4u); words.Add(0u); words.Add(2u);
        words.Add((2u << 16) | 248u); words.Add(3u);
        words.Add((1u << 16) | 253u);
        words.Add((1u << 16) | 56u);

        return WordsToBytes(words.ToArray());
    }

    private static byte[] WordsToBytes(uint[] words)
    {
        byte[] bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        }
        return bytes;
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align4(bw);
    }

    private static void Align4(BinaryWriter bw)
    {
        long mod = bw.BaseStream.Position & 3L;
        if (mod != 0)
        {
            for (long i = 0; i < 4 - mod; i++)
            {
                bw.Write((byte)0);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr GetBufferPointerDelegate(IntPtr blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint GetBufferSizeDelegate(IntPtr blob);

    private static byte[] ReadBlobBytes(IntPtr blob)
    {
        IntPtr vtable = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<GetBufferPointerDelegate>(Marshal.ReadIntPtr(vtable, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<GetBufferSizeDelegate>(Marshal.ReadIntPtr(vtable, 4 * IntPtr.Size));
        IntPtr ptr = getPtr(blob);
        int len = checked((int)getSize(blob));
        var bytes = new byte[len];
        if (len > 0)
        {
            Marshal.Copy(ptr, bytes, 0, len);
        }
        return bytes;
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int D3DCompile(
        [In] byte[] pSrcData,
        nuint srcDataSize,
        string? pSourceName,
        IntPtr pDefines,
        IntPtr pInclude,
        string pEntrypoint,
        string pTarget,
        uint flags1,
        uint flags2,
        out IntPtr ppCode,
        out IntPtr ppErrorMsgs);
}
