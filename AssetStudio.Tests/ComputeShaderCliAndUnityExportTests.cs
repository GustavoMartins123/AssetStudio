#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AssetStudio.CLI;
using AssetStudio.Modding;
using Xunit;

namespace AssetStudio.Tests;

[Collection("ResourceReaderXorHeuristic")]
public sealed class ComputeShaderCliAndUnityExportTests
{
    // =========================================================================
    // 1. CLI compute inspect (text / json / ndjson, multi-backend, --disasm, filters)
    // =========================================================================

    [Fact]
    public void Cli_ComputeInspect_JsonAndNdjson_ExposeMultiPlatformBindingsCountersIndirectAndDisassembly()
    {
        var tempDir = Directory.CreateTempSubdirectory("as-cs-cli-inspect-");
        try
        {
            string bundlePath = Path.Combine(tempDir.FullName, "compute_multi.bundle");
            BuildMultiPlatformComputeBundle(bundlePath);

            // 1) JSON + --disasm
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = CliRunner.Run(
                ["compute", "inspect", bundlePath, "--disasm", "--format", "json"],
                stdout,
                stderr);

            Assert.Equal(CliRunner.ExitSuccess, exit);
            Assert.Equal(string.Empty, stderr.ToString());

            using (var doc = JsonDocument.Parse(stdout.ToString()))
            {
                var root = doc.RootElement;
                Assert.Equal("compute inspect", root.GetProperty("command").GetString());
                Assert.Equal(3, root.GetProperty("count").GetInt32());
                Assert.Equal(0, root.GetProperty("failedCount").GetInt32());

                var items = root.GetProperty("computeShaders").EnumerateArray().ToList();
                Assert.Equal(3, items.Count);

                // Multi-platform D3D11 + Vulkan asset
                var sim = items.Single(e => e.GetProperty("name").GetString() == "ParticleSimCompute");
                Assert.True(sim.GetProperty("success").GetBoolean());
                Assert.False(sim.GetProperty("isIncludeOnly").GetBoolean());
                Assert.Equal(2, sim.GetProperty("variantCount").GetInt32());
                Assert.Equal(2, sim.GetProperty("kernelCount").GetInt32());
                Assert.True(sim.GetProperty("counterResourceCount").GetInt32() >= 1);
                Assert.True(sim.GetProperty("indirectArgBufferCount").GetInt32() >= 1);

                var d3d11Variant = sim.GetProperty("variants").EnumerateArray()
                    .Single(v => v.GetProperty("targetRenderer").GetString() == "Direct3D11");
                Assert.Equal("Direct3D11", d3d11Variant.GetProperty("rendererName").GetString());
                Assert.Equal(2, d3d11Variant.GetProperty("constantBuffers").GetArrayLength());

                var d3dParent = d3d11Variant.GetProperty("kernelParents")[0];
                Assert.Equal("CSStep", d3dParent.GetProperty("name").GetString());
                Assert.Contains("USE_TURBULENCE", d3dParent.GetProperty("globalKeywords").EnumerateArray().Select(x => x.GetString()));
                Assert.Contains("LOCAL_BOUNDS", d3dParent.GetProperty("localKeywords").EnumerateArray().Select(x => x.GetString()));
                Assert.Contains("DYN_COLLIDE", d3dParent.GetProperty("dynamicKeywords").EnumerateArray().Select(x => x.GetString()));

                var d3dKernel = d3dParent.GetProperty("uniqueVariants")[0];
                Assert.Equal(new uint[] { 8, 8, 1 }, d3dKernel.GetProperty("threadGroupSize").EnumerateArray().Select(x => x.GetUInt32()).ToArray());
                Assert.Equal("Dxbc", d3dKernel.GetProperty("bytecodeFormat").GetString());
                Assert.True(d3dKernel.GetProperty("constantBuffers").GetArrayLength() >= 1);
                Assert.True(d3dKernel.GetProperty("textures").GetArrayLength() >= 1);
                Assert.True(d3dKernel.GetProperty("builtinSamplers").GetArrayLength() >= 1);
                Assert.True(d3dKernel.GetProperty("inBuffers").GetArrayLength() >= 1);
                Assert.True(d3dKernel.GetProperty("outBuffers").GetArrayLength() >= 2);
                Assert.True(d3dKernel.GetProperty("counterResources").GetArrayLength() >= 1);
                Assert.True(d3dKernel.GetProperty("indirectArgumentBuffers").GetArrayLength() >= 1);

                var d3dDisasm = d3dKernel.GetProperty("disassembly");
                Assert.True(d3dDisasm.GetProperty("success").GetBoolean());
                Assert.Equal("Dxbc", d3dDisasm.GetProperty("format").GetString());
                Assert.Contains("dcl_thread_group 8, 8, 1", d3dDisasm.GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);

                var vkVariant = sim.GetProperty("variants").EnumerateArray()
                    .Single(v => v.GetProperty("targetRenderer").GetString() == "Vulkan");
                var vkKernel = vkVariant.GetProperty("kernelParents")[0].GetProperty("uniqueVariants")[0];
                Assert.Equal("SpirV", vkKernel.GetProperty("bytecodeFormat").GetString());
                var vkDisasm = vkKernel.GetProperty("disassembly");
                Assert.True(vkDisasm.GetProperty("success").GetBoolean());
                Assert.Contains("OpEntryPoint GLCompute", vkDisasm.GetProperty("text").GetString(), StringComparison.Ordinal);

                // WebGPU GWCS WGSL asset
                var webgpu = items.Single(e => e.GetProperty("name").GetString() == "WebGpuFluidCompute");
                var wgKernel = webgpu.GetProperty("variants")[0].GetProperty("kernelParents")[0].GetProperty("uniqueVariants")[0];
                Assert.Equal("WgslGwcs", wgKernel.GetProperty("bytecodeFormat").GetString());
                var wgDisasm = wgKernel.GetProperty("disassembly");
                Assert.True(wgDisasm.GetProperty("success").GetBoolean());
                Assert.Contains("rgba16float", wgDisasm.GetProperty("text").GetString(), StringComparison.Ordinal);
                Assert.Contains("@workgroup_size(4, 4, 1)", wgDisasm.GetProperty("text").GetString(), StringComparison.Ordinal);

                // Zero-variant include-only asset
                var inc = items.Single(e => e.GetProperty("name").GetString() == "CommonMathInclude");
                Assert.True(inc.GetProperty("success").GetBoolean());
                Assert.True(inc.GetProperty("isIncludeOnly").GetBoolean());
                Assert.Equal(0, inc.GetProperty("variantCount").GetInt32());
            }

            // 2) Streaming NDJSON + filters (--platform Vulkan --kernel CSStep --name Particle)
            var ndOut = new StringWriter();
            var ndErr = new StringWriter();
            int ndExit = CliRunner.Run(
                ["compute", "inspect", bundlePath, "--name", "Particle", "--platform", "Vulkan", "--kernel", "CSStep", "--format", "ndjson"],
                ndOut,
                ndErr);

            Assert.Equal(CliRunner.ExitSuccess, ndExit);
            Assert.Equal(string.Empty, ndErr.ToString());

            var lines = ndOut.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(2, lines.Length);

            using (var recDoc = JsonDocument.Parse(lines[0]))
            {
                Assert.Equal("computeShader", recDoc.RootElement.GetProperty("recordType").GetString());
                var payload = recDoc.RootElement.GetProperty("payload");
                Assert.Equal("ParticleSimCompute", payload.GetProperty("name").GetString());
                Assert.Equal(1, payload.GetProperty("variantCount").GetInt32());
                Assert.Equal("Vulkan", payload.GetProperty("variants")[0].GetProperty("targetRenderer").GetString());
            }

            using (var sumDoc = JsonDocument.Parse(lines[1]))
            {
                Assert.Equal("summary", sumDoc.RootElement.GetProperty("recordType").GetString());
                Assert.Equal("compute inspect", sumDoc.RootElement.GetProperty("command").GetString());
                Assert.Equal(1, sumDoc.RootElement.GetProperty("payload").GetProperty("count").GetInt32());
            }

            // 3) Human text output
            var txtOut = new StringWriter();
            var txtErr = new StringWriter();
            int txtExit = CliRunner.Run(
                ["compute", "inspect", bundlePath, "--name", "ParticleSimCompute", "--disasm", "--format", "text"],
                txtOut,
                txtErr);
            Assert.Equal(CliRunner.ExitSuccess, txtExit);
            string textReport = txtOut.ToString();
            Assert.Contains("ComputeShader: ParticleSimCompute", textReport, StringComparison.Ordinal);
            Assert.Contains("[numthreads(8, 8, 1)]", textReport, StringComparison.Ordinal);
            Assert.Contains("Counters:", textReport, StringComparison.Ordinal);
            Assert.Contains("Indirect:", textReport, StringComparison.Ordinal);
            Assert.Contains("Inspected 1 ComputeShader asset(s)", textReport, StringComparison.Ordinal);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Cli_ComputeInspect_SupportsLegacyUnity2021SerializedFileAndHelpAndValidation()
    {
        var tempDir = Directory.CreateTempSubdirectory("as-cs-cli-legacy-");
        try
        {
            string assetsPath = Path.Combine(tempDir.FullName, "legacy2021.assets");
            byte[] cs2021Obj = BuildComputeShaderObjectBinary(
                "LegacyExposureCompute",
                Serialize2021ComputePayload(BuildValidDxbcComputeShader(16, 8, 1)));
            byte[] sfBytes = FormatsAndCliTests.BuildSerializedFileWithObjects(
                "2021.3.35f1",
                [(PathId: 901L, ClassId: (int)ClassIDType.ComputeShader, Data: cs2021Obj, IncludeTextAssetTypeTree: false)]);
            File.WriteAllBytes(assetsPath, sfBytes);

            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = CliRunner.Run(["compute", "inspect", assetsPath, "--json"], stdout, stderr);
            Assert.Equal(CliRunner.ExitSuccess, exit);

            using var doc = JsonDocument.Parse(stdout.ToString());
            var cs = doc.RootElement.GetProperty("computeShaders")[0];
            Assert.Equal("LegacyExposureCompute", cs.GetProperty("name").GetString());
            Assert.Equal(0L, cs.GetProperty("trailingBytes").GetInt64());
            var parent = cs.GetProperty("variants")[0].GetProperty("kernelParents")[0];
            Assert.Contains("USE_HDR", parent.GetProperty("validKeywords").EnumerateArray().Select(x => x.GetString()));

            // Help and argument validation
            var helpOut = new StringWriter();
            Assert.Equal(CliRunner.ExitSuccess, CliRunner.Run(["compute", "--help"], helpOut, new StringWriter()));
            Assert.Contains("compute inspect", helpOut.ToString(), StringComparison.Ordinal);
            Assert.Contains("compute export", helpOut.ToString(), StringComparison.Ordinal);

            var errOut = new StringWriter();
            Assert.Equal(CliRunner.ExitInvalidArguments, CliRunner.Run(["compute", "inspect", assetsPath, "--platform", "NoSuchGpuApi"], new StringWriter(), errOut));
            Assert.Contains("unknown compute renderer", errOut.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // =========================================================================
    // 2. CLI compute export (--meta --disasm, text/json/ndjson) & export --type ComputeShader
    // =========================================================================

    [Fact]
    public void Cli_ComputeExport_WritesReconstructedComputeCanonicalMetaAndDisassembly_AndConfinesPaths()
    {
        var tempDir = Directory.CreateTempSubdirectory("as-cs-cli-export-");
        try
        {
            string bundlePath = Path.Combine(tempDir.FullName, "compute_export.bundle");
            BuildMultiPlatformComputeBundle(bundlePath, includeTraversalNamedShader: true);

            string exportDir = Path.Combine(tempDir.FullName, "out_compute");
            var stdout = new StringWriter();
            var stderr = new StringWriter();
            int exit = CliRunner.Run(
                ["compute", "export", bundlePath, "--output", exportDir, "--meta", "--disasm", "--format", "ndjson"],
                stdout,
                stderr);

            Assert.Equal(CliRunner.ExitSuccess, exit);
            Assert.Equal(string.Empty, stderr.ToString());

            var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(5, lines.Length); // 4 exported compute shaders + 1 summary

            // Normal multi-platform shader -> ComputeShaderImporter
            string simComputePath = Path.Combine(exportDir, "ParticleSimCompute.compute");
            string simMetaPath = simComputePath + ".meta";
            string simDisasmPath = Path.Combine(exportDir, "ParticleSimCompute.disasm.txt");
            string simDisasmMetaPath = simDisasmPath + ".meta";

            Assert.True(File.Exists(simComputePath));
            Assert.True(File.Exists(simMetaPath));
            Assert.True(File.Exists(simDisasmPath));
            Assert.True(File.Exists(simDisasmMetaPath));

            string simSource = File.ReadAllText(simComputePath);
            Assert.Contains("AssetStudio Reconstructed ComputeShader", simSource, StringComparison.Ordinal);
            Assert.Contains("#pragma kernel CSStep", simSource, StringComparison.Ordinal);
            Assert.Contains("[numthreads(8, 8, 1)]", simSource, StringComparison.Ordinal);

            string simMeta = File.ReadAllText(simMetaPath);
            Assert.Contains("fileFormatVersion: 2", simMeta, StringComparison.Ordinal);
            Assert.Contains("ComputeShaderImporter:", simMeta, StringComparison.Ordinal);

            string simDisasm = File.ReadAllText(simDisasmPath);
            Assert.Contains("dcl_thread_group 8, 8, 1", simDisasm, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("OpEntryPoint GLCompute", simDisasm, StringComparison.Ordinal);

            // Zero-variant include-only shader -> ShaderIncludeImporter
            string incComputePath = Path.Combine(exportDir, "CommonMathInclude.compute");
            string incMetaPath = incComputePath + ".meta";
            Assert.True(File.Exists(incComputePath));
            Assert.True(File.Exists(incMetaPath));
            string incMeta = File.ReadAllText(incMetaPath);
            Assert.Contains("ShaderIncludeImporter:", incMeta, StringComparison.Ordinal);
            Assert.DoesNotContain("ComputeShaderImporter:", incMeta, StringComparison.Ordinal);

            // Path traversal named shader must NEVER escape exportDir
            Assert.False(File.Exists(Path.Combine(tempDir.FullName, "escape", "EvilCompute.compute")));
            Assert.All(Directory.EnumerateFiles(exportDir, "*.compute"), f =>
                Assert.True(AssetExportService.IsPathWithinRoot(f, exportDir)));

            // Verify JSON format with --platform WebGPU + --name filter
            string webgpuOutDir = Path.Combine(tempDir.FullName, "out_webgpu");
            var jsonOut = new StringWriter();
            var jsonErr = new StringWriter();
            int webgpuExit = CliRunner.Run(
                ["compute", "export", bundlePath, "--output", webgpuOutDir, "--platform", "WebGPU", "--name", "WebGpuFluid", "--disasm", "--format", "json"],
                jsonOut,
                jsonErr);
            Assert.Equal(CliRunner.ExitSuccess, webgpuExit);
            using var doc = JsonDocument.Parse(jsonOut.ToString());
            Assert.Equal(1, doc.RootElement.GetProperty("exportedCount").GetInt32());
            var exp = doc.RootElement.GetProperty("exported")[0];
            Assert.Equal("WebGpuFluidCompute", exp.GetProperty("name").GetString());
            Assert.Contains("@workgroup_size(4, 4, 1)", File.ReadAllText(exp.GetProperty("disassemblyPath").GetString()!), StringComparison.Ordinal);

            // Verify text format summary
            string txtOutDir = Path.Combine(tempDir.FullName, "out_text");
            var txtOut = new StringWriter();
            var txtErr = new StringWriter();
            int txtExit = CliRunner.Run(
                ["compute", "export", bundlePath, "--output", txtOutDir, "--platform", "WebGPU", "--meta", "--format", "text"],
                txtOut,
                txtErr);
            Assert.Equal(CliRunner.ExitSuccess, txtExit);
            Assert.Contains("ComputeShader export complete: 2 exported, 0 failed", txtOut.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void Cli_StandardExportTypeComputeShader_AndLazyProjectLoadingIndexNamesCleanly()
    {
        var tempDir = Directory.CreateTempSubdirectory("as-cs-std-export-");
        try
        {
            Assert.True(ProjectLoadingService.IsLazyExportableType(ClassIDType.ComputeShader));
            Assert.Contains(ClassIDType.ComputeShader, CliAssetExporter.AllTypes);
            Assert.True(CliAssetExporter.TryParseType("ComputeShader", out var parsed));
            Assert.Equal(ClassIDType.ComputeShader, parsed);

            string bundlePath = Path.Combine(tempDir.FullName, "compute_std.bundle");
            BuildMultiPlatformComputeBundle(bundlePath);

            // 1) Lazy list --type ComputeShader --exportable must expose real ComputeShader names
            var listOut = new StringWriter();
            var listErr = new StringWriter();
            int listExit = CliRunner.Run(["list", bundlePath, "--type", "ComputeShader", "--exportable", "--format", "json"], listOut, listErr);
            Assert.Equal(CliRunner.ExitSuccess, listExit);
            using (var listDoc = JsonDocument.Parse(listOut.ToString()))
            {
                var names = listDoc.RootElement.GetProperty("assets").EnumerateArray()
                    .Select(a => a.GetProperty("name").GetString())
                    .ToList();
                Assert.Contains("ParticleSimCompute", names);
                Assert.Contains("WebGpuFluidCompute", names);
                Assert.Contains("CommonMathInclude", names);
                Assert.DoesNotContain(names, n => n != null && n.StartsWith("Unnamed_", StringComparison.Ordinal));
            }

            // 2) Standard CLI export --type ComputeShader exports .compute files cleanly
            string exportDir = Path.Combine(tempDir.FullName, "std_out");
            var expOut = new StringWriter();
            var expErr = new StringWriter();
            int expExit = CliRunner.Run(["export", bundlePath, "--type", "ComputeShader", "--output", exportDir], expOut, expErr);
            Assert.Equal(CliRunner.ExitSuccess, expExit);
            Assert.Equal(string.Empty, expErr.ToString());

            var exportedFiles = Directory.GetFiles(exportDir, "*.compute", SearchOption.AllDirectories);
            Assert.Equal(3, exportedFiles.Length);
            Assert.Contains(exportedFiles, f => Path.GetFileName(f).Equals("ParticleSimCompute.compute", StringComparison.OrdinalIgnoreCase));
            string content = File.ReadAllText(exportedFiles.Single(f => Path.GetFileName(f).Equals("ParticleSimCompute.compute", StringComparison.OrdinalIgnoreCase)));
            Assert.Contains("#pragma kernel CSStep", content, StringComparison.Ordinal);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void AssetExportService_ExportComputeShaderToFile_StreamsComputeAndOptionalDisassembly()
    {
        var tempDir = Directory.CreateTempSubdirectory("as-cs-svc-export-");
        try
        {
            var (cs, sf) = CreateInMemoryComputeShader(
                "StreamedServiceCompute",
                pathId: 777L,
                fileName: "sharedassets0.assets",
                version: [6000, 3, 1, 1],
                variantsPayload: BuildD3D11AndVulkanPayload());

            using (sf.reader)
            {
                string outCompute = Path.Combine(tempDir.FullName, "StreamedServiceCompute.compute");
                bool ok = AssetExportService.ExportComputeShaderToFile(
                    cs,
                    outCompute,
                    writeDisassemblyCompanion: true);

                Assert.True(ok);
                Assert.True(File.Exists(outCompute));
                string disasmPath = Path.ChangeExtension(outCompute, ".disasm.txt");
                Assert.True(File.Exists(disasmPath));
                Assert.Contains("#pragma kernel CSStep", File.ReadAllText(outCompute), StringComparison.Ordinal);
                Assert.Contains("dcl_thread_group 8, 8, 1", File.ReadAllText(disasmPath), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // =========================================================================
    // 3. Unity Project Reconstruction (.compute + .compute.meta + PPtr 7200000 + Manifest)
    // =========================================================================

    [Fact]
    public void UnityProjectExporter_ExportsComputeShadersMetaDisasmRewritesPPtrAndPopulatesManifest()
    {
        var tempDir = Directory.CreateTempSubdirectory("as-cs-unity-export-");
        try
        {
            var sf = CreateSyntheticSerializedFile("level0", [6000, 3, 1, 1]);

            var (simCompute, simSf) = CreateInMemoryComputeShader(
                "FluidSolverCompute",
                pathId: 7201L,
                fileName: sf.fileName,
                version: [6000, 3, 1, 1],
                variantsPayload: BuildD3D11AndVulkanPayload(),
                existingFile: sf);

            var (includeCompute, _) = CreateInMemoryComputeShader(
                "SharedConstantsInclude",
                pathId: 7202L,
                fileName: sf.fileName,
                version: [6000, 3, 1, 1],
                variantsPayload: BitConverter.GetBytes(0),
                existingFile: sf);

            var (selectedCompute, selectedSf) = CreateInMemoryComputeShader(
                "StandalonePostCompute",
                pathId: 7203L,
                fileName: "resources.assets",
                version: [6000, 3, 1, 1],
                variantsPayload: BuildWebGpuPayload());

            using (simSf.reader)
            using (selectedSf.reader)
            {
                var monoScript = CreateSyntheticMonoScript(sf, 500L, "Demo.Compute", "FluidSimulationController", "Assembly-CSharp.dll");
                var rootGo = CreateSyntheticGameObject(sf, 100L, "FluidSimulationRoot", isActive: true, layer: 0);
                var rootTr = CreateSyntheticTransform(sf, 101L, rootGo);
                var controllerMb = CreateSyntheticMonoBehaviour(sf, 102L, rootGo, monoScript, "FluidSimulationController");
                AttachComponents(rootGo, rootTr, controllerMb);

                var mbFields = new OrderedDictionary
                {
                    ["m_SolverCompute"] = new OrderedDictionary
                    {
                        ["m_FileID"] = 0,
                        ["m_PathID"] = simCompute.m_PathID
                    },
                    ["m_Iterations"] = 4
                };

                var exporter = new UnityProjectExporterService();
                var result = exporter.ExportSceneToUnityProject(
                    [rootGo],
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = tempDir.FullName,
                        SceneName = "ComputeScene",
                        UnityVersion = "6000.3.1f1",
                        ExportComputeShaders = true,
                        IncludeComputeShaderDisassembly = true,
                        SelectedComputeShaders = [selectedCompute],
                        MonoBehaviourFieldProvider = mb => ReferenceEquals(mb, controllerMb) ? mbFields : null
                    });

                Assert.True(result.Success, result.ErrorMessage);
                Assert.NotNull(result.Manifest);

                string expectedSimGuid = UnityProjectGuidUtility.ComputeAssetGuid("ComputeShader", sf.fileName, simCompute.m_PathID, "FluidSolverCompute");
                string expectedIncGuid = UnityProjectGuidUtility.ComputeAssetGuid("ComputeShader", sf.fileName, includeCompute.m_PathID, "SharedConstantsInclude");
                string expectedSelGuid = UnityProjectGuidUtility.ComputeAssetGuid("ComputeShader", selectedSf.fileName, selectedCompute.m_PathID, "StandalonePostCompute");

                // 1) Folder and folder .meta
                string computeDir = Path.Combine(tempDir.FullName, "Assets", "ComputeShaders");
                Assert.True(Directory.Exists(computeDir));
                Assert.True(File.Exists(Path.Combine(tempDir.FullName, "Assets", "ComputeShaders.meta")));

                // 2) Compiled compute shader (.compute + .compute.meta + .disasm.txt + .disasm.txt.meta)
                string simPath = Path.Combine(computeDir, "FluidSolverCompute.compute");
                string simMetaPath = simPath + ".meta";
                string simDisasmPath = Path.Combine(computeDir, "FluidSolverCompute.disasm.txt");
                string simDisasmMetaPath = simDisasmPath + ".meta";
                Assert.True(File.Exists(simPath));
                Assert.True(File.Exists(simMetaPath));
                Assert.True(File.Exists(simDisasmPath));
                Assert.True(File.Exists(simDisasmMetaPath));

                string simSource = File.ReadAllText(simPath);
                Assert.Contains("AssetStudio Reconstructed ComputeShader", simSource, StringComparison.Ordinal);
                Assert.Contains("#pragma kernel CSStep", simSource, StringComparison.Ordinal);

                string simMeta = File.ReadAllText(simMetaPath);
                Assert.Contains("fileFormatVersion: 2", simMeta, StringComparison.Ordinal);
                Assert.Contains($"guid: {expectedSimGuid}", simMeta, StringComparison.Ordinal);
                Assert.Contains("ComputeShaderImporter:", simMeta, StringComparison.Ordinal);

                string simDisasm = File.ReadAllText(simDisasmPath);
                Assert.Contains("dcl_thread_group 8, 8, 1", simDisasm, StringComparison.OrdinalIgnoreCase);

                // 3) Zero-variant include-only compute shader -> ShaderIncludeImporter
                string incMeta = File.ReadAllText(Path.Combine(computeDir, "SharedConstantsInclude.compute.meta"));
                Assert.Contains("fileFormatVersion: 2", incMeta, StringComparison.Ordinal);
                Assert.Contains($"guid: {expectedIncGuid}", incMeta, StringComparison.Ordinal);
                Assert.Contains("ShaderIncludeImporter:", incMeta, StringComparison.Ordinal);

                // 4) Explicitly selected compute shader
                string selMeta = File.ReadAllText(Path.Combine(computeDir, "StandalonePostCompute.compute.meta"));
                Assert.Contains($"guid: {expectedSelGuid}", selMeta, StringComparison.Ordinal);
                Assert.Contains("ComputeShaderImporter:", selMeta, StringComparison.Ordinal);

                // 5) Scene YAML PPtr wiring: {fileID: 7200000, guid: <exactGuid>, type: 3}
                string sceneYaml = File.ReadAllText(result.SceneFilePath);
                Assert.Contains($"m_SolverCompute: {{fileID: 7200000, guid: {expectedSimGuid}, type: 3}}", sceneYaml, StringComparison.Ordinal);

                // 6) ExportManifest.json computeShaders entries & statistics
                Assert.Equal(3, result.Manifest!.Statistics.UniqueComputeShaders);
                Assert.Equal(3, result.Manifest.ComputeShaders.Count);

                using var manifestDoc = JsonDocument.Parse(File.ReadAllText(result.ManifestPath!));
                Assert.Equal(3, manifestDoc.RootElement.GetProperty("statistics").GetProperty("uniqueComputeShaders").GetInt32());
                var manifestComputeShaders = manifestDoc.RootElement.GetProperty("computeShaders").EnumerateArray().ToList();
                Assert.Equal(3, manifestComputeShaders.Count);

                var simEntry = manifestComputeShaders.Single(e => e.GetProperty("name").GetString() == "FluidSolverCompute");
                Assert.Equal("Assets/ComputeShaders/FluidSolverCompute.compute", simEntry.GetProperty("relativeAssetPath").GetString());
                Assert.Equal("Assets/ComputeShaders/FluidSolverCompute.disasm.txt", simEntry.GetProperty("disassemblyRelativeAssetPath").GetString());
                Assert.Equal(expectedSimGuid, simEntry.GetProperty("deterministicGuid").GetString());
                Assert.Equal("StructuralReconstruction", simEntry.GetProperty("recoveryKind").GetString());
                Assert.False(simEntry.GetProperty("isIncludeOnly").GetBoolean());
                Assert.Equal(2, simEntry.GetProperty("kernelCount").GetInt32());
                Assert.True(simEntry.GetProperty("counterResourceCount").GetInt32() >= 1);
                Assert.True(simEntry.GetProperty("indirectArgBufferCount").GetInt32() >= 1);
                var platforms = simEntry.GetProperty("platforms").EnumerateArray().Select(p => p.GetString()).ToList();
                Assert.Contains("Direct3D11", platforms);
                Assert.Contains("Vulkan", platforms);

                var incEntry = manifestComputeShaders.Single(e => e.GetProperty("name").GetString() == "SharedConstantsInclude");
                Assert.True(incEntry.GetProperty("isIncludeOnly").GetBoolean());
                Assert.Equal(expectedIncGuid, incEntry.GetProperty("deterministicGuid").GetString());
                Assert.Equal("StructuralReconstruction", incEntry.GetProperty("recoveryKind").GetString());
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void UnityProjectExporter_SceneWithoutComputeShaders_DoesNotCreateComputeShadersDirectoryOrMeta()
    {
        var tempDir = Directory.CreateTempSubdirectory("as-cs-unity-none-");
        try
        {
            var sf = CreateSyntheticSerializedFile("level0", [2022, 3, 20, 1]);
            var rootGo = CreateSyntheticGameObject(sf, 200L, "EmptyRoot", isActive: true, layer: 0);
            var rootTr = CreateSyntheticTransform(sf, 201L, rootGo);
            AttachComponents(rootGo, rootTr);

            var exporter = new UnityProjectExporterService();
            var result = exporter.ExportSceneToUnityProject(
                [rootGo],
                new UnityProjectExportOptions
                {
                    OutputDirectory = tempDir.FullName,
                    SceneName = "NoComputeScene",
                    UnityVersion = "2022.3.20f1"
                });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.False(Directory.Exists(Path.Combine(tempDir.FullName, "Assets", "ComputeShaders")));
            Assert.False(File.Exists(Path.Combine(tempDir.FullName, "Assets", "ComputeShaders.meta")));
            Assert.Equal(0, result.Manifest!.Statistics.UniqueComputeShaders);
            Assert.Empty(result.Manifest.ComputeShaders);
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    [Fact]
    public void UnityProjectExporter_DisabledExportComputeShaders_SkipsDiscoveryAndRejectsSelectedComputeShaders()
    {
        var tempDir = Directory.CreateTempSubdirectory("as-cs-unity-disabled-");
        try
        {
            var sf = CreateSyntheticSerializedFile("level0", [6000, 3, 1, 1]);
            var (cs, csSf) = CreateInMemoryComputeShader(
                "SkippedCompute",
                pathId: 7301L,
                fileName: sf.fileName,
                version: [6000, 3, 1, 1],
                variantsPayload: BuildWebGpuPayload(),
                existingFile: sf);
            using (csSf.reader)
            {
                var rootGo = CreateSyntheticGameObject(sf, 300L, "Root", isActive: true, layer: 0);
                var rootTr = CreateSyntheticTransform(sf, 301L, rootGo);
                AttachComponents(rootGo, rootTr);

                var exporter = new UnityProjectExporterService();

                var skippedRes = exporter.ExportSceneToUnityProject(
                    [rootGo],
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = Path.Combine(tempDir.FullName, "disabled_ok"),
                        SceneName = "DisabledScene",
                        UnityVersion = "6000.3.1f1",
                        ExportComputeShaders = false
                    });
                Assert.True(skippedRes.Success, skippedRes.ErrorMessage);
                Assert.False(Directory.Exists(Path.Combine(tempDir.FullName, "disabled_ok", "Assets", "ComputeShaders")));
                Assert.Equal(0, skippedRes.Manifest!.Statistics.UniqueComputeShaders);

                var conflictRes = exporter.ExportSceneToUnityProject(
                    [rootGo],
                    new UnityProjectExportOptions
                    {
                        OutputDirectory = Path.Combine(tempDir.FullName, "disabled_conflict"),
                        SceneName = "ConflictScene",
                        UnityVersion = "6000.3.1f1",
                        ExportComputeShaders = false,
                        SelectedComputeShaders = [cs]
                    });
                Assert.False(conflictRes.Success);
                Assert.Contains("compute shaders", conflictRes.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            tempDir.Delete(recursive: true);
        }
    }

    // =========================================================================
    // Synthetic Binary Fixture Builders
    // =========================================================================

    private static void BuildMultiPlatformComputeBundle(string bundlePath, bool includeTraversalNamedShader = false)
    {
        var entries = new List<(long PathId, int ClassId, byte[] Data, bool IncludeTextAssetTypeTree)>
        {
            (100L, (int)ClassIDType.ComputeShader, BuildComputeShaderObjectBinary("ParticleSimCompute", BuildD3D11AndVulkanPayload()), false),
            (200L, (int)ClassIDType.ComputeShader, BuildComputeShaderObjectBinary("WebGpuFluidCompute", BuildWebGpuPayload()), false),
            (300L, (int)ClassIDType.ComputeShader, BuildComputeShaderObjectBinary("CommonMathInclude", BitConverter.GetBytes(0)), false)
        };

        if (includeTraversalNamedShader)
        {
            entries.Add((400L, (int)ClassIDType.ComputeShader, BuildComputeShaderObjectBinary("../../escape/EvilCompute", BuildWebGpuPayload()), false));
        }

        byte[] serializedBytes = FormatsAndCliTests.BuildSerializedFileWithObjects("6000.3.1f1", entries.ToArray());
        byte[] bundleBytes = BuildUnityFsV6Bundle("CAB-computetest01/compute.assets", serializedBytes);
        File.WriteAllBytes(bundlePath, bundleBytes);
    }

    private static byte[] BuildComputeShaderObjectBinary(string name, byte[] variantsPayload)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteAlignedString(bw, name);
        bw.Write(variantsPayload);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildD3D11AndVulkanPayload()
    {
        byte[] dxbc = OperatingSystem.IsWindows()
            ? CompileTestHlslComputeShader(
                """
                cbuffer SimParams : register(b1) { float4 _Gravity; };
                float _DeltaTime;
                Texture2D<float4> _NoiseTex : register(t0);
                SamplerState sampler_NoiseTex : register(s0);
                StructuredBuffer<uint> _StructuredIn : register(t1);
                ByteAddressBuffer _IndirectArgsBuffer : register(t2);
                AppendStructuredBuffer<uint> _AppendOut : register(u0);
                RWTexture2D<float4> _RwTexOut : register(u2);

                [numthreads(8, 8, 1)]
                void CSStep(uint3 id : SV_DispatchThreadID)
                {
                    uint v = _StructuredIn[id.x] + _IndirectArgsBuffer.Load(0);
                    float4 n = _NoiseTex.SampleLevel(sampler_NoiseTex, float2(id.xy) * _DeltaTime, 0);
                    _AppendOut.Append(v);
                    _RwTexOut[id.xy] = n + _Gravity;
                }
                """,
                "CSStep",
                "cs_5_0")
            : BuildDxbcWithRdefAndShex(8, 8, 1);
        byte[] spirv = BuildMinimalComputeSpirV(8, 8, 1, "CSStep");

        return SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.Direct3D11,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSStep",
                            [
                                new ModernKernelVariantSpec(
                                    [0u, 1u],
                                    [
                                        new ResourceSpec("$Globals", "", 0, -1, -1, 0),
                                        new ResourceSpec("SimParams", "", 1, -1, -1, 0)
                                    ],
                                    [new ResourceSpec("_NoiseTex", "", 0, 0, 2, 0)],
                                    [(0x00000001u, 0)],
                                    [
                                        new ResourceSpec("_StructuredIn", "", 1, -1, -1, 0),
                                        new ResourceSpec("_IndirectArgsBuffer", "", 2, -1, -1, 0)
                                    ],
                                    [
                                        new ResourceSpec("_AppendOut", "", 0, -1, -1, 0),
                                        new ResourceSpec("_RwTexOut", "", 2, -1, 2, 0)
                                    ],
                                    dxbc,
                                    [8u, 8u, 1u],
                                    0x4001L)
                            ],
                            [("", 0u), ("USE_TURBULENCE", 0u)],
                            ["USE_TURBULENCE"],
                            ["LOCAL_BOUNDS"],
                            ["DYN_COLLIDE"])
                    ],
                    [
                        new CbSpec("$Globals", 16, [new ParamSpec("_DeltaTime", 0, 0, 0, 1, 1)]),
                        new CbSpec("SimParams", 32, [new ParamSpec("_Gravity", 0, 0, 0, 1, 4)])
                    ],
                    true),
                new ModernVariantSpec(
                    ComputeShaderRenderer.Vulkan,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSStep",
                            [
                                new ModernKernelVariantSpec(
                                    [0u],
                                    [new ResourceSpec("$Globals", "", 0, -1, -1, 0)],
                                    [],
                                    [],
                                    [],
                                    [new ResourceSpec("_AppendOut", "", 0, -1, -1, 0)],
                                    spirv,
                                    [8u, 8u, 1u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            [], [], [])
                    ],
                    [new CbSpec("$Globals", 16, [new ParamSpec("_DeltaTime", 0, 0, 0, 1, 1)])],
                    true)
            ]);
    }

    private static byte[] BuildWebGpuPayload()
    {
        const string wgsl =
            "@group(0) @binding(0) var _OutputTex : texture_storage_2d<rgba16float, write>;\n" +
            "@compute @workgroup_size(4, 4, 1)\n" +
            "fn CSFluid(@builtin(global_invocation_id) id : vec3<u32>) {\n" +
            "}\n";
        byte[] gwcs = BuildGwcsContainer([(0x00000000u, 36u, "rgba16float")], wgsl);

        return SerializeModern2022Plus(
            is6000_3OrUp: true,
            variants:
            [
                new ModernVariantSpec(
                    ComputeShaderRenderer.WebGpu,
                    50,
                    [
                        new ModernKernelParentSpec(
                            "CSFluid",
                            [
                                new ModernKernelVariantSpec(
                                    [],
                                    [],
                                    [],
                                    [],
                                    [],
                                    [new ResourceSpec("_OutputTex", "", 0, -1, 2, 0)],
                                    gwcs,
                                    [4u, 4u, 1u],
                                    0x4001L)
                            ],
                            [("", 0u)],
                            [], [], [])
                    ],
                    [],
                    true)
            ]);
    }

    private static (ComputeShader Compute, SerializedFile File) CreateInMemoryComputeShader(
        string name,
        long pathId,
        string fileName,
        int[] version,
        byte[] variantsPayload,
        SerializedFile? existingFile = null)
    {
        byte[] objBytes = BuildComputeShaderObjectBinary(name, variantsPayload);
        SerializedFile sf;
        long byteStart;

        if (existingFile != null && existingFile.reader != null)
        {
            sf = existingFile;
            var prev = ((MemoryStream)sf.reader.BaseStream).ToArray();
            var combined = new byte[prev.Length + objBytes.Length];
            Buffer.BlockCopy(prev, 0, combined, 0, prev.Length);
            Buffer.BlockCopy(objBytes, 0, combined, prev.Length, objBytes.Length);
            byteStart = prev.Length;
            sf.reader.Dispose();
            sf.reader = new FileReader(fileName, new MemoryStream(combined, writable: false))
            {
                Endian = EndianType.LittleEndian
            };
        }
        else
        {
            sf = existingFile ?? CreateSyntheticSerializedFile(fileName, version);
            sf.reader?.Dispose();
            sf.reader = new FileReader(fileName, new MemoryStream(objBytes, writable: false))
            {
                Endian = EndianType.LittleEndian
            };
            byteStart = 0L;
        }

        var info = new ObjectInfo
        {
            byteStart = byteStart,
            byteSize = (uint)objBytes.Length,
            classID = (int)ClassIDType.ComputeShader,
            m_PathID = pathId,
            serializedType = new SerializedType { classID = (int)ClassIDType.ComputeShader }
        };
        sf.m_Objects.Add(info);
        sf.ObjectInfoDic[pathId] = info;

        var objReader = new ObjectReader(sf.reader, sf, info);
        var cs = new ComputeShader(objReader);
        sf.Objects.Add(cs);
        sf.ObjectsDic[pathId] = cs;
        return (cs, sf);
    }

    private static SerializedFile CreateSyntheticSerializedFile(string fileName, int[] version)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = fileName;
        sf.originalPath = fileName;
        sf.fullName = fileName;
        sf.version = version;
        sf.unityVersion = string.Join(".", version);
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Types = new List<SerializedType>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(sf, new object());
        return sf;
    }

    private static T CreateSyntheticObject<T>(SerializedFile sf, long pathId, ClassIDType type) where T : Object
    {
        var obj = (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
        obj.assetsFile = sf;
        obj.m_PathID = pathId;
        obj.type = type;
        obj.version = sf.version;
        obj.platform = sf.m_TargetPlatform;
        sf.Objects.Add(obj);
        sf.ObjectsDic[pathId] = obj;
        return obj;
    }

    private static PPtr<T> CreatePPtr<T>(SerializedFile sf, int fileId, long pathId) where T : Object
        => new(fileId, pathId, sf);

    private static GameObject CreateSyntheticGameObject(SerializedFile sf, long pathId, string name, bool isActive, int layer)
    {
        var go = CreateSyntheticObject<GameObject>(sf, pathId, ClassIDType.GameObject);
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Tag = 0;
        go.m_Components = Array.Empty<PPtr<Component>>();
        return go;
    }

    private static Transform CreateSyntheticTransform(SerializedFile sf, long pathId, GameObject go)
    {
        var tr = CreateSyntheticObject<Transform>(sf, pathId, ClassIDType.Transform);
        tr.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = Vector3.One;
        tr.m_Children = Array.Empty<PPtr<Transform>>();
        tr.m_Father = CreatePPtr<Transform>(sf, 0, 0);
        go.m_Transform = tr;
        return tr;
    }

    private static MonoScript CreateSyntheticMonoScript(SerializedFile sf, long pathId, string ns, string className, string assemblyName)
    {
        var ms = CreateSyntheticObject<MonoScript>(sf, pathId, ClassIDType.MonoScript);
        ms.m_Name = className;
        ms.m_Namespace = ns;
        ms.m_ClassName = className;
        ms.m_AssemblyName = assemblyName;
        return ms;
    }

    private static MonoBehaviour CreateSyntheticMonoBehaviour(SerializedFile sf, long pathId, GameObject go, MonoScript script, string name)
    {
        var mb = CreateSyntheticObject<MonoBehaviour>(sf, pathId, ClassIDType.MonoBehaviour);
        mb.m_GameObject = CreatePPtr<GameObject>(sf, 0, go.m_PathID);
        mb.m_Enabled = 1;
        mb.m_Script = CreatePPtr<MonoScript>(sf, 0, script.m_PathID);
        mb.m_Name = name;
        return mb;
    }

    private static void AttachComponents(GameObject go, params Component[] components)
    {
        go.m_Components = components.Select(c => CreatePPtr<Component>(go.assetsFile, 0, c.m_PathID)).ToArray();
    }

    private sealed record ResourceSpec(string Name, string GeneratedName, int BindPoint, int Secondary, int TexDim, int ResType);
    private sealed record ParamSpec(string Name, int Type, uint Offset, uint ArraySize, uint Rows, uint Cols);
    private sealed record CbSpec(string Name, int ByteSize, ParamSpec[] Params);
    private sealed record ModernKernelVariantSpec(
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

    private static byte[] Serialize2021ComputePayload(byte[] code)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(1); // variantCount
        bw.Write((int)ComputeShaderRenderer.Direct3D11);
        bw.Write(0);
        bw.Write(1); // kernelParentCount
        WriteAlignedString(bw, "CSExposure");
        bw.Write(1); // uniqueVariants
        WriteAlignedString(bw, "USE_HDR"); // cacheKey
        bw.Write(1); bw.Write(0u); // cbVariantIndices
        bw.Write(1);
        WriteAlignedString(bw, "$Globals");
        WriteAlignedString(bw, "");
        bw.Write(0); bw.Write(-1); bw.Write(-1);
        bw.Write(0); // textures
        bw.Write(0); // builtinSamplers
        bw.Write(0); // inBuffers
        bw.Write(0); // outBuffers
        bw.Write(code.Length); bw.Write(code); Align4(bw);
        bw.Write(3); bw.Write(16u); bw.Write(8u); bw.Write(1u);
        bw.Write(0x4001L); // requirements
        bw.Write(1); WriteAlignedString(bw, "USE_HDR"); // validKeywords
        bw.Write(0); // invalidKeywords
        bw.Write(1);
        WriteAlignedString(bw, "$Globals");
        bw.Write(16);
        bw.Write(1);
        WriteAlignedString(bw, "_Exposure");
        bw.Write(0); bw.Write(0u); bw.Write(0u); bw.Write(1u); bw.Write(1u);
        bw.Write(true); Align4(bw);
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

    private static byte[] BuildValidDxbcComputeShader(uint tx, uint ty, uint tz)
    {
        uint[] shexWords =
        [
            0x00050050u,
            8u,
            (1u << 24) | (1u << 11) | 106u,
            (4u << 24) | 155u, tx, ty, tz,
            (1u << 24) | 62u
        ];
        return BuildDxbcContainer([("SHEX", WordsToBytes(shexWords))]);
    }

    private static byte[] BuildDxbcWithRdefAndShex(uint tx, uint ty, uint tz)
    {
        const uint UavOperandToken = (1u << 20) | (30u << 12);
        const uint ResourceOperandToken = (1u << 20) | (7u << 12);
        uint[] shexWords =
        [
            0x00050050u,
            21u,
            (1u << 24) | (1u << 11) | 106u,
            (4u << 24) | 155u, tx, ty, tz,
            (4u << 24) | (1u << 23) | 165u, UavOperandToken, 0u, 16u,
            (3u << 24) | 163u, UavOperandToken, 1u,
            (3u << 24) | 161u, ResourceOperandToken, 2u,
            (4u << 24) | 162u, ResourceOperandToken, 1u, 16u,
            (1u << 24) | 62u
        ];

        var bindings = new (string Name, uint Type, uint Dim, uint Stride, uint BindPoint)[]
        {
            ("_StructuredIn", 5u, 11u, 16u, 1u),
            ("_IndirectArgsBuffer", 7u, 11u, 0u, 2u),
            ("_AppendOut", 9u, 11u, 16u, 0u),
            ("_RwTexOut", 4u, 4u, 0u, 2u)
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
                stringStream.Write(Encoding.ASCII.GetBytes(bindings[i].Name));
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

        words.Add((6u << 16) | 16u); words.Add(4u); words.Add(17u); words.Add(lx); words.Add(ly); words.Add(lz);
        words.Add((2u << 16) | 19u); words.Add(1u);
        words.Add((3u << 16) | 33u); words.Add(2u); words.Add(1u);
        words.Add((5u << 16) | 54u); words.Add(1u); words.Add(4u); words.Add(0u); words.Add(2u);
        words.Add((2u << 16) | 248u); words.Add(3u);
        words.Add((1u << 16) | 253u);
        words.Add((1u << 16) | 56u);
        return WordsToBytes(words.ToArray());
    }

    private static byte[] BuildUnityFsV6Bundle(string nodePath, byte[] nodePayload)
    {
        byte[] blocksInfoBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            Span<byte> big = stackalloc byte[8];
            bw.Write(new byte[16]);
            BinaryPrimitives.WriteInt32BigEndian(big[..4], 1);
            bw.Write(big[..4]);
            BinaryPrimitives.WriteUInt32BigEndian(big[..4], (uint)nodePayload.Length);
            bw.Write(big[..4]);
            BinaryPrimitives.WriteUInt32BigEndian(big[..4], (uint)nodePayload.Length);
            bw.Write(big[..4]);
            BinaryPrimitives.WriteUInt16BigEndian(big[..2], 0);
            bw.Write(big[..2]);

            BinaryPrimitives.WriteInt32BigEndian(big[..4], 1);
            bw.Write(big[..4]);
            BinaryPrimitives.WriteInt64BigEndian(big, 0L);
            bw.Write(big);
            BinaryPrimitives.WriteInt64BigEndian(big, nodePayload.Length);
            bw.Write(big);
            BinaryPrimitives.WriteUInt32BigEndian(big[..4], 4u);
            bw.Write(big[..4]);
            bw.Write(Encoding.UTF8.GetBytes(nodePath));
            bw.Write((byte)0);
            bw.Flush();
            blocksInfoBytes = ms.ToArray();
        }

        using var outMs = new MemoryStream();
        using var outBw = new BinaryWriter(outMs, Encoding.UTF8, leaveOpen: true);
        Span<byte> buf = stackalloc byte[8];

        outBw.Write(Encoding.UTF8.GetBytes("UnityFS")); outBw.Write((byte)0);
        BinaryPrimitives.WriteUInt32BigEndian(buf[..4], 6u); outBw.Write(buf[..4]);
        outBw.Write(Encoding.UTF8.GetBytes("5.x.x")); outBw.Write((byte)0);
        outBw.Write(Encoding.UTF8.GetBytes("6000.3.1f1")); outBw.Write((byte)0);

        long sizePos = outMs.Position;
        outBw.Write(0L);
        BinaryPrimitives.WriteUInt32BigEndian(buf[..4], (uint)blocksInfoBytes.Length); outBw.Write(buf[..4]);
        BinaryPrimitives.WriteUInt32BigEndian(buf[..4], (uint)blocksInfoBytes.Length); outBw.Write(buf[..4]);
        BinaryPrimitives.WriteUInt32BigEndian(buf[..4], (uint)ArchiveFlags.BlocksAndDirectoryInfoCombined); outBw.Write(buf[..4]);

        outBw.Write(blocksInfoBytes);
        outBw.Write(nodePayload);
        outBw.Flush();

        long totalSize = outMs.Length;
        outMs.Position = sizePos;
        BinaryPrimitives.WriteInt64BigEndian(buf, totalSize);
        outMs.Write(buf);
        return outMs.ToArray();
    }

    private static byte[] WordsToBytes(uint[] words)
    {
        var bytes = new byte[words.Length * 4];
        for (int i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
        }
        return bytes;
    }

    private static void WriteAlignedString(BinaryWriter bw, string text)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        bw.Write(utf8.Length);
        bw.Write(utf8);
        Align4(bw);
    }

    private static void Align4(BinaryWriter bw)
    {
        long rem = bw.BaseStream.Position & 3L;
        if (rem != 0)
        {
            for (long i = 0; i < 4 - rem; i++)
            {
                bw.Write((byte)0);
            }
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint GetBufferPointerDelegate(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint GetBufferSizeDelegate(nint blob);

    private static byte[] CompileTestHlslComputeShader(string hlsl, string entryPoint, string target)
    {
        byte[] src = Encoding.UTF8.GetBytes(hlsl);
        nint codeBlob = 0;
        nint errBlob = 0;
        try
        {
            int hr = D3DCompile(src, (nuint)src.Length, null, 0, 0, entryPoint, target, 0, 0, out codeBlob, out errBlob);
            if (hr < 0 || codeBlob == 0)
            {
                string errText = errBlob != 0 ? Encoding.UTF8.GetString(ReadBlobBytes(errBlob)).TrimEnd('\0') : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"D3DCompile failed: {errText}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            if (codeBlob != 0) Marshal.Release(codeBlob);
            if (errBlob != 0) Marshal.Release(errBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtable = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<GetBufferPointerDelegate>(Marshal.ReadIntPtr(vtable, 3 * nint.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<GetBufferSizeDelegate>(Marshal.ReadIntPtr(vtable, 4 * nint.Size));
        nint ptr = getPtr(blob);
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
        [In] byte[] srcData,
        nuint srcDataSize,
        string? sourceName,
        nint defines,
        nint include,
        string entryPoint,
        string target,
        uint flags1,
        uint flags2,
        out nint code,
        out nint errorMsgs);
}
