#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using AssetStudio.Fuzzing.Engine;

namespace AssetStudio.Fuzzing.Targets
{
    /// <summary>
    /// Fuzzes ComputeShaderInspector across serialized formats 22, 23, 26 (8-byte Binding), 28 (12-byte Binding +
    /// asset GUID trailer), legacy Unity 5.x/2018/2020 layouts, TypeTree fallback paths, ComputeShaderExporter
    /// reconstruction, SerializedComputeShaderPreview, and WebGPU GWCS/WGSL, DXBC, DXIL, SPIR-V, SMOL-V, GLSL,
    /// and Metal MSL disassembly paths.
    /// </summary>
    public sealed class ComputeShaderTarget : IFuzzTarget
    {
        private const int MaxInputSize = 256 * 1024;
        private const int MaxDisassembledKernelsPerRun = 8;

        private static readonly byte[] EnvelopeMagic = "CSFZ"u8.ToArray();

        private readonly record struct VersionProfile(
            string Tag,
            int[] UnityVersion,
            SerializedFileFormatVersion FormatVersion);

        private static readonly VersionProfile[] Profiles =
        {
            new("fmt22_2022_3", new[] { 2022, 3, 20, 1 }, SerializedFileFormatVersion.LargeFilesSupport),
            new("fmt23_6000_5", new[] { 6000, 5, 10, 1 }, (SerializedFileFormatVersion)23),
            new("fmt26_6000_7", new[] { 6000, 7, 1, 1 }, (SerializedFileFormatVersion)26),
            new("fmt28_7000_0", new[] { 7000, 0, 0, 22 }, SerializedFileFormatVersion.SharedTypeTrees),
            new("legacy_5_6", new[] { 5, 6, 7, 1 }, SerializedFileFormatVersion.RefactorTypeData),
            new("unity_2018_4", new[] { 2018, 4, 36, 1 }, SerializedFileFormatVersion.RefactorTypeData),
            new("unity_2019_4", new[] { 2019, 4, 40, 1 }, SerializedFileFormatVersion.RefactorTypeData),
            new("unity_2020_3", new[] { 2020, 3, 48, 1 }, SerializedFileFormatVersion.LargeFilesSupport),
            new("unity_6000_0", new[] { 6000, 0, 25, 1 }, SerializedFileFormatVersion.LargeFilesSupport)
        };

        public string Name => "compute-shader";
        public string Description => "ComputeShader formats 22/23/26/28, TypeTree fallback, GWCS/WGSL/DXBC/DXIL/SPIR-V/SMOL-V disassembly";

        public MutationHints Hints { get; } = new()
        {
            ProtectedPrefix = 6,
            PreferBigEndian = false,
            MaxInputBytes = MaxInputSize,
            Dictionary = Dictionaries.ComputeShader
        };

        public static byte[] WrapEnvelope(int profileIndex, byte modeFlags, ReadOnlySpan<byte> payload)
        {
            byte[] buf = new byte[6 + payload.Length];
            EnvelopeMagic.CopyTo(buf, 0);
            buf[4] = (byte)(profileIndex % Profiles.Length);
            buf[5] = modeFlags;
            payload.CopyTo(buf.AsSpan(6));
            return buf;
        }

        public IEnumerable<NamedSeed> BuiltinSeeds()
        {
            byte[] dxilCompute = DxilSm6Target.GetCs60ComputeSeed();
            byte[] dxbcMinimal = BuildMinimalDxbcBlob();
            byte[] spirvMinimal = BuildMinimalSpirVBlob();
            byte[] smolvMinimal = BuildMinimalSmolVBlob();
            byte[] gwcsWgsl = BuildGwcsWgslBlob();
            byte[] glslSource = Encoding.UTF8.GetBytes("#version 430\nlayout(local_size_x=8,local_size_y=8,local_size_z=1) in;\nvoid main(){}\n");
            byte[] mslSource = Encoding.UTF8.GetBytes("#include <metal_stdlib>\nusing namespace metal;\nkernel void CSMain(uint3 id [[thread_position_in_grid]]) {}\n");

            // Format 22 (Unity 2022.3) with DXBC bytecode
            yield return new NamedSeed("fmt22_dxbc", WrapEnvelope(0, 0, BuildModernComputePayload(
                bindingBytes: 4, hasResType: false, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.Direct3D11, kernelCode: dxbcMinimal)));

            // Format 23 (Unity 6000.5) with DXIL compute bytecode
            yield return new NamedSeed("fmt23_6000_5_dxil", WrapEnvelope(1, 0, BuildModernComputePayload(
                bindingBytes: 4, hasResType: true, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.Direct3D12, kernelCode: dxilCompute)));

            // Format 26 (Unity 6000.7, 8-byte Binding) with DXIL bytecode
            yield return new NamedSeed("fmt26_6000_7_8b_binding", WrapEnvelope(2, 0, BuildModernComputePayload(
                bindingBytes: 8, hasResType: true, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.Direct3D12, kernelCode: dxilCompute)));

            // Format 28 (Unity 7000.0, 12-byte Binding + 24-byte asset GUID trailer)
            yield return new NamedSeed("fmt28_7000_0_12b_guid", WrapEnvelope(3, 0, BuildModernComputePayload(
                bindingBytes: 12, hasResType: false, includeAssetGuidTrailer: true,
                renderer: ComputeShaderRenderer.Direct3D12, kernelCode: dxilCompute)));

            // Format 26 with WebGPU GWCS + WGSL source
            yield return new NamedSeed("fmt26_webgpu_gwcs_wgsl", WrapEnvelope(2, 0, BuildModernComputePayload(
                bindingBytes: 8, hasResType: true, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.WebGpu, kernelCode: gwcsWgsl)));

            // Format 22 with Vulkan SPIR-V bytecode
            yield return new NamedSeed("fmt22_vulkan_spirv", WrapEnvelope(0, 0, BuildModernComputePayload(
                bindingBytes: 4, hasResType: false, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.Vulkan, kernelCode: spirvMinimal)));

            // Format 22 with SMOL-V compressed SPIR-V bytecode
            yield return new NamedSeed("fmt22_vulkan_smolv", WrapEnvelope(0, 0, BuildModernComputePayload(
                bindingBytes: 4, hasResType: false, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.Vulkan, kernelCode: smolvMinimal)));

            // Format 22 with OpenGL Core GLSL text kernel
            yield return new NamedSeed("fmt22_glcore_glsl", WrapEnvelope(0, 0, BuildModernComputePayload(
                bindingBytes: 4, hasResType: false, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.OpenGLCore, kernelCode: glslSource)));

            // Format 22 with Metal MSL text kernel
            yield return new NamedSeed("fmt22_metal_msl", WrapEnvelope(0, 0, BuildModernComputePayload(
                bindingBytes: 4, hasResType: false, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.Metal, kernelCode: mslSource)));

            // SerializedFile + ComputeShader object TryInspect (format 26 & format 28)
            yield return new NamedSeed("fmt26_tryinspect_obj", WrapEnvelope(2, 1, BuildModernComputePayload(
                bindingBytes: 8, hasResType: true, includeAssetGuidTrailer: false,
                renderer: ComputeShaderRenderer.Direct3D12, kernelCode: dxbcMinimal)));

            yield return new NamedSeed("fmt28_tryinspect_obj", WrapEnvelope(3, 1, BuildModernComputePayload(
                bindingBytes: 12, hasResType: false, includeAssetGuidTrailer: true,
                renderer: ComputeShaderRenderer.Direct3D12, kernelCode: dxbcMinimal)));

            // TypeTree fallback path (bit 1 set): malformed binary header triggers TypeTree fallback inspection
            yield return new NamedSeed("typetree_fallback_minimal", WrapEnvelope(2, 2, BuildTypeTreeFallbackPayload()));

            // Format 28 edge case: unexpected 12-byte trailing bytes (should fail closed)
            byte[] badTrail = BuildModernComputePayload(12, false, true, ComputeShaderRenderer.Direct3D12, dxbcMinimal)
                .Concat(new byte[12]).ToArray();
            yield return new NamedSeed("fmt28_bad_trailing", WrapEnvelope(3, 0, badTrail));

            // Direct bytecode disassembly mode (bit 2 set) for WebGPU GWCS/WGSL
            yield return new NamedSeed("direct_gwcs_disasm", WrapEnvelope(2, 4, gwcsWgsl));
        }

        public byte[] Generate(FuzzRng rng)
        {
            int profileIdx = rng.Pick(new[] { 0, 1, 2, 3, 4, 6, 8 });
            byte modeFlags = (byte)rng.Pick(new[] { 0, 0, 0, 1, 2, 4 });

            if ((modeFlags & 4) != 0)
            {
                byte[] code = rng.Next(5) switch
                {
                    0 => BuildGwcsWgslBlob(),
                    1 => BuildMinimalDxbcBlob(),
                    2 => BuildMinimalSpirVBlob(),
                    3 => BuildMinimalSmolVBlob(),
                    _ => Encoding.UTF8.GetBytes("@compute @workgroup_size(4, 4, 1) fn CSMain() {}")
                };
                return WrapEnvelope(profileIdx, modeFlags, code);
            }

            int bindingBytes = profileIdx switch
            {
                2 => 8,
                3 => 12,
                _ => 4
            };
            bool hasResType = profileIdx is 1 or 2;
            bool guidTrailer = profileIdx == 3 && rng.Chance(80);
            var renderer = rng.Pick(new[]
            {
                ComputeShaderRenderer.Direct3D11,
                ComputeShaderRenderer.Direct3D12,
                ComputeShaderRenderer.Vulkan,
                ComputeShaderRenderer.Metal,
                ComputeShaderRenderer.OpenGLCore,
                ComputeShaderRenderer.WebGpu
            });
            byte[] kernelCode = renderer switch
            {
                ComputeShaderRenderer.WebGpu => BuildGwcsWgslBlob(),
                ComputeShaderRenderer.Vulkan => rng.NextBool() ? BuildMinimalSpirVBlob() : BuildMinimalSmolVBlob(),
                ComputeShaderRenderer.Metal => Encoding.UTF8.GetBytes("kernel void CSMain() {}"),
                ComputeShaderRenderer.OpenGLCore => Encoding.UTF8.GetBytes("#version 430\nvoid main(){}"),
                _ => rng.Chance(40) ? DxilSm6Target.GetCs60ComputeSeed() : BuildMinimalDxbcBlob()
            };

            byte[] payload = BuildModernComputePayload(bindingBytes, hasResType, guidTrailer, renderer, kernelCode);
            if (rng.Chance(25) && payload.Length > 16)
            {
                int cut = rng.Next(4, payload.Length);
                Array.Resize(ref payload, cut);
            }
            return WrapEnvelope(profileIdx, modeFlags, payload);
        }

        public string Execute(byte[] data, FuzzContext context)
        {
            var fb = new Feedback();
            if (data.Length == 0)
            {
                return "empty";
            }

            if (data.Length > MaxInputSize)
            {
                throw new InvalidDataException($"ComputeShader fuzz input exceeds {MaxInputSize} bytes.");
            }

            int profileIdx;
            byte modeFlags;
            ReadOnlySpan<byte> payload;

            if (data.Length >= 6 && data.AsSpan(0, 4).SequenceEqual(EnvelopeMagic))
            {
                profileIdx = data[4] % Profiles.Length;
                modeFlags = data[5];
                payload = data.AsSpan(6);
            }
            else
            {
                // Raw un-enveloped input: exercise formats 22, 26, 28 plus direct GWCS/disassembly.
                profileIdx = data[0] % Profiles.Length;
                modeFlags = 0;
                payload = data;
            }

            var profile = Profiles[profileIdx];
            fb.Add(profile.Tag);

            // Direct GWCS/WGSL extraction and multi-renderer disassembly stress path.
            if (ComputeShaderInspector.TryExtractGwcsWgsl(payload, out var gwcsEntries, out string wgsl))
            {
                fb.Add($"gwcs:{gwcsEntries.Count}:{Fz.Bucket(wgsl.Length)}");
            }

            if ((modeFlags & 4) != 0 || payload.Length <= 4096)
            {
                ExerciseDirectDisassembly(payload, fb);
            }

            // Primary binary inspection across the selected Unity version profile.
            byte[] payloadArr = payload.ToArray();
            var report = Fz.Controlled(
                () => ComputeShaderInspector.InspectBytes(payloadArr, profile.UnityVersion, "FuzzCS"),
                fb,
                "inspect");

            if (report != null)
            {
                ExerciseReport(report, payloadArr, profile.UnityVersion, fb);
            }

            // Also cross-check format 26 (6000.7) and format 28 (7000.0) on non-enveloped or sampled payloads.
            if (data.Length < 6 || !data.AsSpan(0, 4).SequenceEqual(EnvelopeMagic))
            {
                foreach (int altIdx in new[] { 2, 3 })
                {
                    if (altIdx == profileIdx) continue;
                    var altProfile = Profiles[altIdx];
                    var altReport = Fz.Controlled(
                        () => ComputeShaderInspector.InspectBytes(payloadArr, altProfile.UnityVersion, "FuzzCSAlt"),
                        fb,
                        altProfile.Tag);
                    if (altReport != null && altReport.Success)
                    {
                        ExerciseReport(altReport, payloadArr, altProfile.UnityVersion, fb);
                    }
                }
            }

            // SerializedFile + ComputeShader object TryInspect (format header + optional TypeTree fallback).
            if ((modeFlags & 1) != 0 || (modeFlags & 2) != 0)
            {
                ExerciseObjectTryInspect(payloadArr, profile, attachTypeTree: (modeFlags & 2) != 0, fb);
            }

            return fb.ToString();
        }

        private static void ExerciseReport(
            ComputeShaderInspectionReport report,
            byte[] payloadArr,
            int[] unityVersion,
            Feedback fb)
        {
            fb.Add(report.Success ? $"ok:v={report.Variants.Count}:t={report.TrailingBytes}" : $"err:d={report.Diagnostics.Count}");

            int disassembled = 0;
            foreach (var variant in report.Variants)
            {
                _ = ComputeShaderInspector.GetRendererDisplayName(variant.TargetRenderer);
                _ = ComputeShaderInspector.TryMapRendererToPlatform(variant.TargetRenderer, out _);

                foreach (var parent in variant.KernelParents)
                {
                    foreach (var kv in parent.UniqueVariants)
                    {
                        if (disassembled++ >= MaxDisassembledKernelsPerRun)
                        {
                            break;
                        }

                        Fz.Controlled(() =>
                        {
                            var disasm = ComputeShaderInspector.DisassembleKernel(kv);
                            fb.Add($"dis:{kv.BytecodeFormat}:{disasm.Success}");
                        }, fb, "dis");

                        foreach (var tex in kv.Textures.Take(4))
                        {
                            _ = ComputeShaderInspector.DecodeBindPoint(variant.TargetRenderer, tex.Slot);
                        }
                    }
                }
            }

            if (report.Success || report.Variants.Count > 0)
            {
                Fz.Controlled(() =>
                {
                    string hlsl = ComputeShaderExporter.ReconstructComputeShader(
                        report,
                        new ComputeShaderExportOptions
                        {
                            IncludeDisassemblyComments = true,
                            IncludeDiagnosticsComments = true
                        });
                    fb.Add("hlsl=" + Fz.Bucket(hlsl.Length));
                    _ = ComputeShaderExporter.BuildComputeShaderMeta("0123456789abcdef0123456789abcdef", report);
                }, fb, "export");
            }

            Fz.Controlled(() =>
            {
                var preview = SerializedComputeShaderPreview.ReadFromPayload(report.Name, unityVersion, payloadArr);
                fb.Add("prev=" + Fz.Bucket(preview.GetKernelNames().Count));
            }, fb, "preview");
        }

        private static void ExerciseDirectDisassembly(ReadOnlySpan<byte> rawCode, Feedback fb)
        {
            byte[] bytes = rawCode.ToArray();
            var formats = new[]
            {
                (ComputeShaderRenderer.Direct3D11, ComputeShaderBytecodeFormat.Dxbc),
                (ComputeShaderRenderer.Direct3D12, ComputeShaderBytecodeFormat.Dxil),
                (ComputeShaderRenderer.Vulkan, ComputeShaderBytecodeFormat.SpirV),
                (ComputeShaderRenderer.Vulkan, ComputeShaderBytecodeFormat.SmolV),
                (ComputeShaderRenderer.WebGpu, ComputeShaderBytecodeFormat.WgslGwcs),
                (ComputeShaderRenderer.OpenGLCore, ComputeShaderBytecodeFormat.Glsl),
                (ComputeShaderRenderer.Metal, ComputeShaderBytecodeFormat.MetalMsl)
            };

            int idx = bytes.Length > 0 ? bytes[0] % formats.Length : 0;
            var (renderer, fmt) = formats[idx];
            var syntheticKernel = new ComputeShaderKernelVariantReport(
                KernelName: "CSMain",
                UniqueVariantIndex: 0,
                TargetRenderer: renderer,
                CacheKey: "fuzz",
                Keywords: Array.Empty<string>(),
                KeywordAliases: Array.Empty<string>(),
                ThreadGroupSizeX: 8,
                ThreadGroupSizeY: 8,
                ThreadGroupSizeZ: 1,
                Requirements: 0,
                BytecodeFormat: fmt,
                BytecodeSize: bytes.Length,
                RawCode: bytes,
                ConstantBufferVariantIndices: Array.Empty<uint>(),
                ConstantBuffers: Array.Empty<ComputeShaderResourceReport>(),
                Textures: Array.Empty<ComputeShaderResourceReport>(),
                BuiltinSamplers: Array.Empty<ComputeShaderBuiltinSamplerReport>(),
                InBuffers: Array.Empty<ComputeShaderResourceReport>(),
                OutBuffers: Array.Empty<ComputeShaderResourceReport>(),
                CounterResources: Array.Empty<ComputeShaderResourceReport>(),
                IndirectArgumentBuffers: Array.Empty<ComputeShaderResourceReport>(),
                BytecodeReflection: ComputeShaderBytecodeReflection.Empty,
                Diagnostics: Array.Empty<ComputeShaderDiagnostic>());

            Fz.Controlled(() =>
            {
                var res = ComputeShaderInspector.DisassembleKernel(syntheticKernel);
                fb.Add($"rawdis:{fmt}:{res.Success}");
            }, fb, "rawdis");
        }

        private static void ExerciseObjectTryInspect(
            byte[] variantsPayload,
            VersionProfile profile,
            bool attachTypeTree,
            Feedback fb)
        {
            using var objMs = new MemoryStream();
            using (var bw = new BinaryWriter(objMs, Encoding.UTF8, leaveOpen: true))
            {
                byte[] nameBytes = "FuzzCS"u8.ToArray();
                bw.Write(nameBytes.Length);
                bw.Write(nameBytes);
                int pad = (4 - (nameBytes.Length & 3)) & 3;
                for (int i = 0; i < pad; i++) bw.Write((byte)0);
                bw.Write(variantsPayload);
            }
            byte[] objectBytes = objMs.ToArray();

            var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
            sf.header = new SerializedFileHeader { m_Version = profile.FormatVersion };
            sf.version = profile.UnityVersion;
            sf.unityVersion = string.Join(".", profile.UnityVersion);
            sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
            sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
            using var reader = new FileReader("fuzz_cs.assets", new MemoryStream(objectBytes, writable: false))
            {
                Endian = EndianType.LittleEndian
            };
            sf.reader = reader;

            SerializedType? serializedType = attachTypeTree ? BuildMinimalComputeShaderTypeTree() : null;
            var info = new ObjectInfo
            {
                byteStart = 0,
                byteSize = (uint)objectBytes.Length,
                m_PathID = 1001,
                classID = (int)ClassIDType.ComputeShader,
                serializedType = serializedType
            };
            sf.ObjectInfoDic[info.m_PathID] = info;

            Fz.Controlled(() =>
            {
                var objReader = new ObjectReader(sf.reader, sf, info);
                var cs = new ComputeShader(objReader);
                var rep = ComputeShaderInspector.TryInspect(cs);
                fb.Add($"obj:{rep.Success}:tt={rep.ParsedWithTypeTreeFallback}");
            }, fb, "tryinspect");
        }

        private static SerializedType BuildMinimalComputeShaderTypeTree()
        {
            var nodes = new List<TypeTreeNode>
            {
                new("ComputeShader", "Base", 0, false),
                new("string", "m_Name", 1, false),
                new("Array", "Array", 2, true),
                new("int", "size", 3, false),
                new("char", "data", 3, false),
                new("vector", "variants", 1, false),
                new("Array", "Array", 2, false),
                new("int", "size", 3, false),
                new("ComputeShaderVariant", "data", 3, false),
                new("int", "targetRenderer", 4, false),
                new("int", "targetLevel", 4, false),
                new("vector", "kernels", 4, false),
                new("Array", "Array", 5, false),
                new("int", "size", 6, false),
                new("ComputeShaderKernelParent", "data", 6, false),
                new("string", "name", 7, false),
                new("Array", "Array", 8, true),
                new("int", "size", 9, false),
                new("char", "data", 9, false),
                new("vector", "constantBuffers", 4, false),
                new("Array", "Array", 5, false),
                new("int", "size", 6, false),
                new("ComputeShaderCB", "data", 6, false),
                new("bool", "resourcesResolved", 4, true)
            };

            return new SerializedType
            {
                classID = (int)ClassIDType.ComputeShader,
                m_Type = new TypeTree { m_Nodes = nodes }
            };
        }

        private static byte[] BuildTypeTreeFallbackPayload()
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            // variants.size = 1
            bw.Write(1);
            // targetRenderer = Direct3D12 (18), targetLevel = 2
            bw.Write((int)ComputeShaderRenderer.Direct3D12);
            bw.Write(2);
            // kernels.size = 1, name = "TTKernel"
            bw.Write(1);
            byte[] name = "TTKernel"u8.ToArray();
            bw.Write(name.Length);
            bw.Write(name);
            // constantBuffers.size = 0, resourcesResolved = 1 + align
            bw.Write(0);
            bw.Write((byte)1);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
            bw.Flush();
            return ms.ToArray();
        }

        private static byte[] BuildGwcsWgslBlob()
        {
            string wgsl = "@compute @workgroup_size(8, 8, 1)\nfn CSMain(@builtin(global_invocation_id) id: vec3<u32>) {}\n";
            byte[] wgslBytes = Encoding.UTF8.GetBytes(wgsl);
            // GWCS header (16 bytes) + 1 format entry (40 bytes) + WGSL UTF-8 source.
            byte[] buf = new byte[16 + 40 + wgslBytes.Length];
            "GWCS"u8.CopyTo(buf);
            buf[4] = 1; // version
            buf[5] = 1; // format entry count
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 0x00010002u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 0u);
            "rgba8unorm"u8.CopyTo(buf.AsSpan(24));
            wgslBytes.CopyTo(buf.AsSpan(56));
            return buf;
        }

        private static byte[] BuildMinimalDxbcBlob()
        {
            byte[] buf = new byte[56];
            "DXBC"u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(24, 4), 56u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(28, 4), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(32, 4), 36u);
            "SHEX"u8.CopyTo(buf.AsSpan(36));
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(40, 4), 12u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(44, 4), 0x00050050u); // cs_5_0
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(48, 4), 3u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(52, 4), 0x0100003Eu); // ret
            return buf;
        }

        private static byte[] BuildMinimalSpirVBlob()
        {
            uint[] words =
            {
                0x07230203u, 0x00010000u, 0u, 5u, 0u,
                (2u << 16) | 17u, 1u,          // OpCapability Shader
                (3u << 16) | 14u, 0u, 1u,      // OpMemoryModel Logical GLSL450
                (2u << 16) | 19u, 1u,          // OpTypeVoid %1
                (3u << 16) | 33u, 2u, 1u,      // OpTypeFunction %2 %1
                (5u << 16) | 54u, 1u, 3u, 0u, 2u,
                (2u << 16) | 248u, 4u,
                (1u << 16) | 253u,
                (1u << 16) | 56u
            };
            byte[] bytes = new byte[words.Length * 4];
            for (int i = 0; i < words.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4, 4), words[i]);
            }
            return bytes;
        }

        private static byte[] BuildMinimalSmolVBlob()
        {
            byte[] buf = new byte[32];
            "SMOL"u8.CopyTo(buf);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), 0x00010000u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(12, 4), 4u);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 64u);
            return buf;
        }

        internal static byte[] BuildModernComputePayload(
            int bindingBytes,
            bool hasResType,
            bool includeAssetGuidTrailer,
            ComputeShaderRenderer renderer,
            byte[] kernelCode)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            void WriteAlignedStr(string s)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(s);
                bw.Write(utf8.Length);
                bw.Write(utf8);
                int pad = (4 - (utf8.Length & 3)) & 3;
                for (int i = 0; i < pad; i++) bw.Write((byte)0);
            }

            void WriteBinding(uint enc, int slot, uint extra)
            {
                if (bindingBytes == 4)
                {
                    bw.Write(slot);
                }
                else if (bindingBytes == 8)
                {
                    bw.Write(enc);
                    bw.Write(slot);
                }
                else
                {
                    bw.Write(enc);
                    bw.Write(slot);
                    bw.Write(extra);
                }
            }

            void WriteResource(string name, string gen, uint enc, int slot, uint extra, uint smpEnc, int smpSlot, int texDim, int resType)
            {
                WriteAlignedStr(name);
                WriteAlignedStr(gen);
                WriteBinding(enc, slot, extra);
                WriteBinding(smpEnc, smpSlot, 0u);
                bw.Write(texDim);
                if (hasResType) bw.Write(resType);
            }

            uint texEnc = bindingBytes == 12 ? 0x30012000u : (bindingBytes == 8 ? 0x00010002u : 0u);
            uint texExtra = bindingBytes == 12 ? 0x000000A5u : 0u;
            uint bufInEnc = bindingBytes == 12 ? 0x10012000u : 0u;
            uint bufOutEnc = bindingBytes == 12 ? 0x10032000u : 0u;
            uint smpEnc = bindingBytes == 12 ? 0x50012000u : 0u;

            bw.Write(1); // variants count
            bw.Write((int)renderer);
            bw.Write(2); // targetLevel

            bw.Write(1); // kernels count
            WriteAlignedStr("CSMain");
            bw.Write(1); // uniqueVariants count

            bw.Write(1); bw.Write(0u); // cbVariantIndices
            bw.Write(1); WriteResource("$Globals", "", 0u, 0, 0u, 0u, -1, -1, 0);
            bw.Write(1); WriteResource("_SourceTex", "", texEnc, 0, texExtra, smpEnc, 3, 2, 1);
            bw.Write(1); bw.Write(0x55u); WriteBinding(smpEnc, 0, 0u);
            bw.Write(1); WriteResource("_RawIn", "", bufInEnc, 2, 0u, 0u, -1, -1, 1);
            bw.Write(1); WriteResource("_RawOut", "", bufOutEnc, 1, 0u, 0u, -1, -1, 1);

            bw.Write(kernelCode.Length);
            bw.Write(kernelCode);
            int codePad = (4 - (kernelCode.Length & 3)) & 3;
            for (int i = 0; i < codePad; i++) bw.Write((byte)0);

            bw.Write(3); bw.Write(8u); bw.Write(8u); bw.Write(1u);
            bw.Write(0x4001L);

            bw.Write(1);
            WriteAlignedStr("");
            bw.Write(0u);

            bw.Write(0);
            bw.Write(1); WriteAlignedStr("USE_FAST_PATH");
            bw.Write(0);

            bw.Write(1);
            WriteAlignedStr("$Globals");
            bw.Write(16);
            bw.Write(1);
            WriteAlignedStr("_Scale");
            bw.Write(0);
            bw.Write(0u); bw.Write(0u); bw.Write(1u); bw.Write(1u);

            bw.Write((byte)1);
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);

            if (includeAssetGuidTrailer)
            {
                byte[] guid = { 0xDC, 0xDD, 0x44, 0xD6, 0x72, 0x7A, 0x93, 0x45, 0xA2, 0xDB, 0x15, 0x88, 0x2E, 0x06, 0x7B, 0x21 };
                bw.Write(guid);
                bw.Write(7200000L);
            }

            bw.Flush();
            return ms.ToArray();
        }
    }
}
