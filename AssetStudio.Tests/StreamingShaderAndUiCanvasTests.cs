#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services;
using K4os.Compression.LZ4;
using Xunit;

namespace AssetStudio.Tests;

public sealed class StreamingShaderAndUiCanvasTests
{
    [Fact]
    public void ShaderConverter_StreamingConvertToTextWriter_MatchesConvertExactly_MultiSegment()
    {
        var glslBodies = new[]
        {
            "// seg0_prog0\nvoid main() { gl_Position = vec4(1.0); }",
            "// seg0_prog1\nvoid main() { gl_FragColor = vec4(0.5); }",
            "// seg1_prog2\nvoid main() { gl_Position = vec4(2.0); }",
            "// seg1_prog3\nvoid main() { gl_FragColor = vec4(0.25); }",
            "// seg2_prog4\nvoid main() { gl_Position = vec4(3.0); }",
            "// seg3_prog5\nvoid main() { gl_FragColor = vec4(0.75); }"
        };
        var segmentForProgram = new[] { 0, 0, 1, 1, 2, 3 };

        var shader = BuildMultiSegmentSyntheticShader(
            shaderName: "Custom/StreamingMultiSegment",
            glslPrograms: glslBodies,
            segmentIndices: segmentForProgram,
            keywords: new[] { "LIGHTMAP_ON", "FOG_LINEAR" });

        string expected = shader.Convert();

        using var writer = new StringWriter(CultureInfo.InvariantCulture);
        shader.Convert(writer, CancellationToken.None);
        string streamed = writer.ToString();

        Assert.Equal(expected, streamed);
        Assert.Contains("Shader \"Custom/StreamingMultiSegment\"", streamed, StringComparison.Ordinal);
        foreach (var body in glslBodies)
        {
            Assert.Contains(body, streamed, StringComparison.Ordinal);
        }

        // Verify AssetExportHelper streams 100% identical UTF-8 (no BOM) content to disk.
        string tempDir = Path.Combine(Path.GetTempPath(), "as_shader_stream_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            string directPath = Path.Combine(tempDir, "direct.shader");
            AssetExportHelper.ExportShaderToFile(shader, directPath);

            byte[] rawBytes = File.ReadAllBytes(directPath);
            Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF,
                "Streamed shader export must not emit a UTF-8 BOM.");
            Assert.Equal(expected, Encoding.UTF8.GetString(rawBytes));

            string underRootPath = AssetExportHelper.ExportShaderToFileUnderRoot(shader, tempDir, "nested/export.shader");
            Assert.Equal(expected, File.ReadAllText(underRootPath, Encoding.UTF8));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ShaderConverter_ConvertPreview_StopsEarlyWithoutDecompressingLaterSegments_AndHonorsCancellation()
    {
        var glslBodies = new string[6];
        var segmentIndices = new int[6];
        for (int i = 0; i < glslBodies.Length; i++)
        {
            glslBodies[i] = $"// SEGMENT_{i}_START\n" + new string((char)('a' + i), 2000) + $"\n// SEGMENT_{i}_END";
            segmentIndices[i] = i;
        }

        var shader = BuildMultiSegmentSyntheticShader(
            shaderName: "Custom/LargePreviewStop",
            glslPrograms: glslBodies,
            segmentIndices: segmentIndices,
            keywords: Array.Empty<string>());

        var decompressedForPreview = new List<(int Platform, int Segment)>();
        const int previewBudget = 512;
        string preview = ShaderConverter.ConvertPreviewCore(
            shader,
            previewBudget,
            CancellationToken.None,
            (platform, segment) => decompressedForPreview.Add((platform, segment)));

        Assert.Single(decompressedForPreview);
        Assert.Equal((0, 0), decompressedForPreview[0]);
        Assert.Contains("Shader preview truncated", preview, StringComparison.Ordinal);
        Assert.Contains("export this shader", preview, StringComparison.OrdinalIgnoreCase);

        string full = shader.Convert();
        Assert.StartsWith(full.Substring(0, previewBudget), preview, StringComparison.Ordinal);
        Assert.DoesNotContain("SEGMENT_1_START", preview, StringComparison.Ordinal);
        Assert.Contains("SEGMENT_5_END", full, StringComparison.Ordinal);

        // When maxChars >= full length, ConvertPreview returns exact full content without truncation footer.
        var decompressedFull = new List<(int Platform, int Segment)>();
        string fullPreview = ShaderConverter.ConvertPreviewCore(
            shader,
            full.Length + 1024,
            CancellationToken.None,
            (platform, segment) => decompressedFull.Add((platform, segment)));
        Assert.Equal(full, fullPreview);
        Assert.Equal(6, decompressedFull.Count);

        // Pre-cancelled token throws immediately without decompressing any segment.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var decompressedCancelled = new List<(int Platform, int Segment)>();
        Assert.Throws<OperationCanceledException>(() =>
            ShaderConverter.ConvertPreviewCore(
                shader,
                previewBudget,
                cts.Token,
                (platform, segment) => decompressedCancelled.Add((platform, segment))));
        Assert.Empty(decompressedCancelled);
    }

    [Fact]
    public void ShaderConverter_LegacySubProgramBlobAndPlainText_StreamAndPreviewCleanly()
    {
        // Legacy plain script shader (pre-5.3 / text-only)
        var plainShader = CreateUncompressedScriptShader("Shader \"Legacy/Plain\" { SubShader { Pass { " + new string('X', 800) + " } } }");
        using (var sw = new StringWriter(CultureInfo.InvariantCulture))
        {
            plainShader.Convert(sw);
            Assert.Equal(plainShader.Convert(), sw.ToString());
        }
        string plainPreview = plainShader.ConvertPreview(200);
        Assert.Contains("Shader preview truncated", plainPreview, StringComparison.Ordinal);
        Assert.StartsWith(plainShader.Convert().Substring(0, 200), plainPreview, StringComparison.Ordinal);

        // Unity 5.3-5.4 m_SubProgramBlob shader
        var blobShader = CreateLegacy53SubProgramBlobShader(
            "Shader \"Legacy/Blob53\" {\nSubShader {\nPass {\nGpuProgramIndex 0\nGpuProgramIndex 1\n}\n}\n}",
            new[]
            {
                "// legacy_prog_0 " + new string('A', 400),
                "// legacy_prog_1 " + new string('B', 400)
            });

        string expectedBlob = blobShader.Convert();
        using (var sw = new StringWriter(CultureInfo.InvariantCulture))
        {
            blobShader.Convert(sw);
            Assert.Equal(expectedBlob, sw.ToString());
        }
        Assert.Contains("legacy_prog_0", expectedBlob, StringComparison.Ordinal);
        Assert.Contains("legacy_prog_1", expectedBlob, StringComparison.Ordinal);

        string blobPreview = blobShader.ConvertPreview(250);
        Assert.Contains("Shader preview truncated", blobPreview, StringComparison.Ordinal);
        Assert.DoesNotContain("legacy_prog_1", blobPreview, StringComparison.Ordinal);
    }

    [Fact]
    public void UiAndParticleSceneLoader_MaterializeSingleObject_DetachesReader_SupportsEphemeralAndLruEviction()
    {
        var am = new AssetsManager { LazyLoading = true };
        var (sf, rootGoPathId, _, nodeGoPathIds) = BuildSyntheticUiCanvasSerializedFile(
            am,
            panelCount: 25,
            itemsPerPanel: 25); // 1 + 25 + 625 = 651 GameObjects (> 500 LRU capacity)

        try
        {
            Assert.Empty(sf.Objects);
            Assert.Equal(0, am.LruCache.Count);

            // 1. Ephemeral read: detaches temporary reader, does NOT add to sf.Objects or LruCache.
            var ephemeral = UiAndParticleSceneLoader.ReadSingleObjectEphemeral(sf, rootGoPathId);
            Assert.IsType<GameObject>(ephemeral);
            Assert.True(ReferenceEquals(ephemeral!.reader.BaseStream, Stream.Null),
                "Ephemeral materialized object must detach its temporary FileReader stream.");
            Assert.Empty(sf.Objects);
            Assert.Empty(sf.ObjectsDic);
            Assert.Equal(0, am.LruCache.Count);

            // Cached lazy materialization: detaches temporary reader AND registers in LruCache so objects evict cleanly under budget.
            am.LruCache.MaxByteBudget = 64 * 1024;
            for (int i = 0; i < nodeGoPathIds.Count; i++)
            {
                var obj = UiAndParticleSceneLoader.MaterializeSingleObject(sf, nodeGoPathIds[i]);
                Assert.NotNull(obj);
                Assert.True(ReferenceEquals(obj!.reader.BaseStream, Stream.Null),
                    "Materialized object must detach its temporary cloned FileStream.");
            }

            Assert.True(am.LruCache.EstimatedBytes <= am.LruCache.MaxByteBudget,
                $"Expected LruCache to stay within byte budget ({am.LruCache.MaxByteBudget} B), got {am.LruCache.EstimatedBytes} B.");
            Assert.True(am.LruCache.Count < nodeGoPathIds.Count,
                $"Expected LruCache to evict materialized GameObjects below {nodeGoPathIds.Count}, got {am.LruCache.Count}.");
            Assert.Equal(am.LruCache.Count, sf.Objects.Count);
            Assert.Equal(sf.Objects.Count, sf.ObjectsDic.Count);
        }
        finally
        {
            sf.reader.Dispose();
        }
    }

    [Fact]
    public void UiCanvasPreviewBuilder_LargeHierarchy_BuildsAllNodes_ZeroCap_ZeroLruThrashing_ZeroRetainedBloat()
    {
        var am = new AssetsManager { LazyLoading = true };
        const int panelCount = 50;
        const int itemsPerPanel = 100;
        const int expectedNodeCount = 1 + panelCount + (panelCount * itemsPerPanel); // 5,051 UI nodes

        var (sf, rootGoPathId, canvasCompPathId, _) = BuildSyntheticUiCanvasSerializedFile(
            am,
            panelCount: panelCount,
            itemsPerPanel: itemsPerPanel);

        try
        {
            Assert.Empty(sf.Objects);
            Assert.Equal(0, am.LruCache.Count);

            // Start from an ephemeral Canvas component (matching lazy on-demand entry without pre-populating sf.Objects).
            var rootCanvasComp = UiAndParticleSceneLoader.ReadSingleObjectEphemeral(sf, canvasCompPathId);
            Assert.NotNull(rootCanvasComp);
            Assert.Equal(ClassIDType.Canvas, rootCanvasComp!.type);

            var sw = Stopwatch.StartNew();
            using var doc = UiCanvasPreviewBuilder.BuildFromObject(rootCanvasComp, UiAssetResolver.Default, CancellationToken.None);
            sw.Stop();

            Assert.Equal(expectedNodeCount, doc.TotalNodeCount);
            Assert.Equal(expectedNodeCount, doc.NodesByPathId.Count);
            Assert.Single(doc.Roots);
            Assert.Equal("HudRootCanvas", doc.Title);
            Assert.True(doc.Canvas.HasCanvasComponent);
            Assert.Equal(5, doc.Canvas.SortingOrder);

            var rootNode = doc.Roots[0];
            Assert.Equal(panelCount, rootNode.Children.Count);
            for (int p = 0; p < panelCount; p++)
            {
                var panelNode = rootNode.Children[p];
                Assert.Equal($"Panel_{p:D3}", panelNode.Name);
                Assert.Equal(itemsPerPanel, panelNode.Children.Count);
                Assert.Equal($"Item_{p:D3}_000", panelNode.Children[0].Name);
                Assert.Equal($"Item_{p:D3}_{itemsPerPanel - 1:D3}", panelNode.Children[itemsPerPanel - 1].Name);
            }

            // ZERO retained SerializedFile.Objects bloat and ZERO LruCache thrashing!
            Assert.Empty(sf.Objects);
            Assert.Empty(sf.ObjectsDic);
            Assert.Equal(0, am.LruCache.Count);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"Expected fast 5k-node Canvas build, took {sw.Elapsed.TotalMilliseconds:F0} ms.");

            // Also verify the full MaterializeSubtreeOnly(walkUpToCanvas: true) + BuildFromGameObject pipeline.
            var seedRootGo = UiAndParticleSceneLoader.MaterializeSubtreeOnly(
                rootCanvasComp,
                walkUpToCanvas: true,
                walkUpToParticleRoot: false,
                CancellationToken.None);
            Assert.NotNull(seedRootGo);
            Assert.Equal(rootGoPathId, seedRootGo!.m_PathID);
            Assert.Empty(sf.Objects);
            Assert.Equal(0, am.LruCache.Count);

            using var docFromPipeline = UiCanvasPreviewBuilder.BuildFromGameObject(seedRootGo, UiAssetResolver.Default, CancellationToken.None);
            Assert.Equal(expectedNodeCount, docFromPipeline.TotalNodeCount);
            Assert.Empty(sf.Objects);
            Assert.Equal(0, am.LruCache.Count);

            // Verify cancellation stops traversal immediately.
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                UiCanvasPreviewBuilder.BuildFromGameObject(seedRootGo, UiAssetResolver.Default, cts.Token));
        }
        finally
        {
            sf.reader.Dispose();
        }
    }

    // -------------------------------------------------------------------------
    // Synthetic Shader Builders
    // -------------------------------------------------------------------------

    private static Shader BuildMultiSegmentSyntheticShader(
        string shaderName,
        string[] glslPrograms,
        int[] segmentIndices,
        string[] keywords)
    {
        var serializedFile = CreateMinimalShaderSerializedFile("2020.1.0f1");
        int[] version = serializedFile.version;
        int segmentCount = segmentIndices.Max() + 1;

        var subProgramBlobs = new byte[glslPrograms.Length][];
        for (int i = 0; i < glslPrograms.Length; i++)
        {
            subProgramBlobs[i] = BuildGlslSubProgramPayload(glslPrograms[i], i == 0 ? keywords : Array.Empty<string>());
        }

        // Build per-segment raw buffers. Segment 0 starts with the entry table for all programs.
        const int entrySize = 12; // Offset + Length + Segment (Unity >= 2019.3)
        int tableSize = 4 + glslPrograms.Length * entrySize;
        var segmentStreams = new MemoryStream[segmentCount];
        for (int s = 0; s < segmentCount; s++)
        {
            segmentStreams[s] = new MemoryStream();
        }

        // Reserve entry table space at the start of segment 0.
        segmentStreams[0].Write(new byte[tableSize], 0, tableSize);

        var entryOffsets = new int[glslPrograms.Length];
        var entryLengths = new int[glslPrograms.Length];
        for (int i = 0; i < glslPrograms.Length; i++)
        {
            int seg = segmentIndices[i];
            entryOffsets[i] = (int)segmentStreams[seg].Position;
            entryLengths[i] = subProgramBlobs[i].Length;
            segmentStreams[seg].Write(subProgramBlobs[i], 0, subProgramBlobs[i].Length);
        }

        // Patch entry table into segment 0.
        segmentStreams[0].Position = 0;
        using (var tableWriter = new BinaryWriter(segmentStreams[0], Encoding.UTF8, leaveOpen: true))
        {
            tableWriter.Write(glslPrograms.Length);
            for (int i = 0; i < glslPrograms.Length; i++)
            {
                tableWriter.Write(entryOffsets[i]);
                tableWriter.Write(entryLengths[i]);
                tableWriter.Write(segmentIndices[i]);
            }
        }

        // LZ4-compress each segment independently into compressedBlob.
        var offsets = new uint[segmentCount];
        var compressedLengths = new uint[segmentCount];
        var decompressedLengths = new uint[segmentCount];
        byte[] compressedBlob;
        using (var blobMs = new MemoryStream())
        {
            for (int s = 0; s < segmentCount; s++)
            {
                byte[] rawSeg = segmentStreams[s].ToArray();
                segmentStreams[s].Dispose();
                byte[] compBuf = new byte[LZ4Codec.MaximumOutputSize(rawSeg.Length)];
                int compLen = LZ4Codec.Encode(rawSeg, 0, rawSeg.Length, compBuf, 0, compBuf.Length);
                offsets[s] = (uint)blobMs.Position;
                compressedLengths[s] = (uint)compLen;
                decompressedLengths[s] = (uint)rawSeg.Length;
                blobMs.Write(compBuf, 0, compLen);
            }
            compressedBlob = blobMs.ToArray();
        }

        byte[] shaderBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, shaderName);

            // SerializedProperties (1 float property)
            bw.Write(1);
            WriteAlignedString(bw, "_Intensity");
            WriteAlignedString(bw, "Intensity");
            bw.Write(0); // attributes
            bw.Write((int)SerializedPropertyType.Float);
            bw.Write(0u); // flags
            bw.Write(1.5f);
            bw.Write(0f);
            bw.Write(0f);
            bw.Write(0f);
            WriteAlignedString(bw, "");
            bw.Write((int)TextureDimension.None);

            // 1 SubShader with 1 Pass containing all programs in progVertex
            bw.Write(1);
            bw.Write(1); // 1 Pass
            bw.Write(0); // m_NameIndices
            bw.Write((int)PassType.Normal);

            // SerializedShaderState
            WriteAlignedString(bw, "ForwardPass");
            for (int rt = 0; rt < 8; rt++)
            {
                WriteFloatVal(bw, 1f, "");
                WriteFloatVal(bw, 0f, "");
                WriteFloatVal(bw, 1f, "");
                WriteFloatVal(bw, 0f, "");
                WriteFloatVal(bw, 0f, "");
                WriteFloatVal(bw, 0f, "");
                WriteFloatVal(bw, 0xf, "");
            }
            bw.Write(false); // rtSeparateBlend
            AlignStream(bw);

            WriteFloatVal(bw, 1f, ""); // ZClip
            WriteFloatVal(bw, 4f, ""); // ZTest
            WriteFloatVal(bw, 1f, ""); // ZWrite
            WriteFloatVal(bw, 2f, ""); // Culling
            WriteFloatVal(bw, 0f, ""); // Conservative
            WriteFloatVal(bw, 0f, ""); // offsetFactor
            WriteFloatVal(bw, 0f, ""); // offsetUnits
            WriteFloatVal(bw, 0f, ""); // alphaToMask

            for (int s = 0; s < 3; s++)
            {
                WriteFloatVal(bw, 0f, "");
                WriteFloatVal(bw, 0f, "");
                WriteFloatVal(bw, 0f, "");
                WriteFloatVal(bw, 8f, "");
            }
            WriteFloatVal(bw, 255f, "");
            WriteFloatVal(bw, 255f, "");
            WriteFloatVal(bw, 0f, "");

            WriteFloatVal(bw, 0f, "");
            WriteFloatVal(bw, 0f, "");
            WriteFloatVal(bw, 0f, "");
            for (int c = 0; c < 4; c++)
            {
                WriteFloatVal(bw, 0f, "");
            }
            WriteAlignedString(bw, "");
            bw.Write((int)FogMode.Unknown);
            bw.Write(77); // gpuProgramID
            bw.Write(0); // m_State.m_Tags
            bw.Write(0); // m_LOD
            bw.Write(false); // lighting
            AlignStream(bw);

            bw.Write(0u); // m_ProgramMask

            // progVertex references blob indices 0..N-1
            WriteSerializedProgramMulti(bw, glslPrograms.Length, version);
            // progFragment, progGeometry, progHull, progDomain, progRayTracing empty
            WriteSerializedProgramMulti(bw, 0, version);
            WriteSerializedProgramMulti(bw, 0, version);
            WriteSerializedProgramMulti(bw, 0, version);
            WriteSerializedProgramMulti(bw, 0, version);
            WriteSerializedProgramMulti(bw, 0, version);

            bw.Write(false); // m_HasInstancingVariant
            bw.Write(false); // m_HasProceduralInstancingVariant
            AlignStream(bw);
            WriteAlignedString(bw, "");
            WriteAlignedString(bw, "");
            WriteAlignedString(bw, "");
            bw.Write(0); // m_Tags

            bw.Write(0); // SubShader.m_Tags
            bw.Write(200); // SubShader.m_LOD

            WriteAlignedString(bw, shaderName);
            WriteAlignedString(bw, "CustomEditorGUI");
            WriteAlignedString(bw, "Diffuse");
            bw.Write(1); // m_Dependencies
            WriteAlignedString(bw, "BaseMapShader");
            WriteAlignedString(bw, "Hidden/BaseMap");
            bw.Write(false); // m_DisableNoSubshadersMessage
            AlignStream(bw);

            // Platforms (OpenGLCore)
            bw.Write(1);
            bw.Write((uint)ShaderCompilerPlatform.OpenGLCore);
            WriteUInt32ArrayArray(bw, new[] { offsets });
            WriteUInt32ArrayArray(bw, new[] { compressedLengths });
            WriteUInt32ArrayArray(bw, new[] { decompressedLengths });
            bw.Write(compressedBlob.Length);
            bw.Write(compressedBlob);
            AlignStream(bw);

            bw.Write(0); // m_DependenciesCount
            bw.Write(0); // m_NonModifiableTexturesCount
            bw.Write(true); // m_ShaderIsBaked
            AlignStream(bw);

            bw.Flush();
            shaderBytes = ms.ToArray();
        }

        var objectInfo = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)shaderBytes.Length,
            typeID = (int)ClassIDType.Shader,
            classID = (int)ClassIDType.Shader,
            m_PathID = 10
        };
        using var shaderStream = new MemoryStream(shaderBytes);
        using var endianReader = new EndianBinaryReader(shaderStream, EndianType.LittleEndian);
        var objectReader = new ObjectReader(endianReader, serializedFile, objectInfo);
        return new Shader(objectReader);
    }

    private static Shader CreateUncompressedScriptShader(string scriptText)
    {
        var sf = CreateMinimalShaderSerializedFile("5.2.0f3");
        byte[] shaderBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, "PlainLegacy");
            byte[] scriptBytes = Encoding.UTF8.GetBytes(scriptText);
            bw.Write(scriptBytes.Length);
            bw.Write(scriptBytes);
            AlignStream(bw);
            WriteAlignedString(bw, ""); // m_PathName
            bw.Write(0); // m_DependenciesCount
            bw.Write(true); // m_ShaderIsBaked
            AlignStream(bw);
            bw.Flush();
            shaderBytes = ms.ToArray();
        }

        var info = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)shaderBytes.Length,
            typeID = (int)ClassIDType.Shader,
            classID = (int)ClassIDType.Shader,
            m_PathID = 11
        };
        using var stream = new MemoryStream(shaderBytes);
        using var reader = new EndianBinaryReader(stream, EndianType.LittleEndian);
        return new Shader(new ObjectReader(reader, sf, info));
    }

    private static Shader CreateLegacy53SubProgramBlobShader(string scriptText, string[] glslPrograms)
    {
        var sf = CreateMinimalShaderSerializedFile("5.4.0f3");
        var subBlobs = glslPrograms.Select(code => BuildGlslSubProgramPayload(code, Array.Empty<string>(), subProgramVersion: 201510240)).ToArray();

        int tableSize = 4 + subBlobs.Length * 8; // pre-2019.3: Offset + Length only
        byte[] rawBlob;
        using (var blobMs = new MemoryStream())
        using (var blobBw = new BinaryWriter(blobMs, Encoding.UTF8, leaveOpen: true))
        {
            blobBw.Write(subBlobs.Length);
            int curOffset = tableSize;
            for (int i = 0; i < subBlobs.Length; i++)
            {
                blobBw.Write(curOffset);
                blobBw.Write(subBlobs[i].Length);
                curOffset += subBlobs[i].Length;
            }
            for (int i = 0; i < subBlobs.Length; i++)
            {
                blobBw.Write(subBlobs[i]);
            }
            blobBw.Flush();
            rawBlob = blobMs.ToArray();
        }

        byte[] compBuf = new byte[LZ4Codec.MaximumOutputSize(rawBlob.Length)];
        int compLen = LZ4Codec.Encode(rawBlob, 0, rawBlob.Length, compBuf, 0, compBuf.Length);
        byte[] compressedBlob = compBuf[..compLen];

        byte[] shaderBytes;
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            WriteAlignedString(bw, "LegacyBlob54");
            byte[] scriptBytes = Encoding.UTF8.GetBytes(scriptText);
            bw.Write(scriptBytes.Length);
            bw.Write(scriptBytes);
            AlignStream(bw);
            WriteAlignedString(bw, ""); // m_PathName
            bw.Write((uint)rawBlob.Length); // decompressedSize
            bw.Write(compressedBlob.Length);
            bw.Write(compressedBlob);
            AlignStream(bw);
            bw.Write(0); // m_DependenciesCount
            bw.Write(true); // m_ShaderIsBaked
            AlignStream(bw);
            bw.Flush();
            shaderBytes = ms.ToArray();
        }

        var info = new ObjectInfo
        {
            byteStart = 0,
            byteSize = (uint)shaderBytes.Length,
            typeID = (int)ClassIDType.Shader,
            classID = (int)ClassIDType.Shader,
            m_PathID = 12
        };
        using var stream = new MemoryStream(shaderBytes);
        using var reader = new EndianBinaryReader(stream, EndianType.LittleEndian);
        return new Shader(new ObjectReader(reader, sf, info));
    }

    private static byte[] BuildGlslSubProgramPayload(string glslCode, string[] keywords, int subProgramVersion = 201806140)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(subProgramVersion);
        bw.Write((int)ShaderGpuProgramType.GLCore32);
        bw.Write(new byte[subProgramVersion >= 201608170 ? 16 : 12]);
        bw.Write(keywords.Length);
        foreach (var kw in keywords)
        {
            WriteAlignedString(bw, kw);
        }
        if (subProgramVersion >= 201806140 && subProgramVersion < 202012090)
        {
            bw.Write(0); // m_LocalKeywordsSize
        }
        var codeBytes = Encoding.UTF8.GetBytes(glslCode);
        bw.Write(codeBytes.Length);
        bw.Write(codeBytes);
        AlignStream(bw);
        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteSerializedProgramMulti(BinaryWriter bw, int subProgramCount, int[] version)
    {
        bw.Write(subProgramCount);
        for (int i = 0; i < subProgramCount; i++)
        {
            bw.Write((uint)i); // m_BlobIndex
            bw.Write(0); // m_Channels
            AlignStream(bw);
            bw.Write(0u); // m_SourceMap
            if (version[0] >= 2019 && version[0] < 2021)
            {
                bw.Write(0);
                AlignStream(bw);
                bw.Write(0);
                AlignStream(bw);
            }
            else
            {
                bw.Write(0);
                AlignStream(bw);
            }
            bw.Write((sbyte)0); // m_ShaderHardwareTier
            bw.Write((sbyte)ShaderGpuProgramType.GLCore32); // m_GpuProgramType
            AlignStream(bw);
            for (int p = 0; p < 7; p++)
            {
                bw.Write(0);
            }
            bw.Write(0); // numSamplers
            bw.Write(0); // m_ShaderRequirements
        }
    }

    private static SerializedFile CreateMinimalShaderSerializedFile(string unityVersion)
    {
        byte[] metadata;
        using (var metaMs = new MemoryStream())
        using (var metaBw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            metaBw.Write(Encoding.UTF8.GetBytes(unityVersion));
            metaBw.Write((byte)0);
            metaBw.Write((int)BuildTarget.StandaloneWindows64);
            metaBw.Write(false);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write(0);
            metaBw.Write((byte)0);
            metaBw.Flush();
            metadata = metaMs.ToArray();
        }

        const int headerSize = 20;
        uint totalSize = (uint)(headerSize + metadata.Length);
        var fullBytes = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(0, 4), (uint)metadata.Length);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(4, 4), totalSize);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.RefactorTypeData);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(12, 4), totalSize);
        fullBytes[16] = 0;
        Buffer.BlockCopy(metadata, 0, fullBytes, headerSize, metadata.Length);

        var ms = new MemoryStream(fullBytes);
        var fileReader = new FileReader("synthetic_shader.assets", ms);
        return new SerializedFile(fileReader, new AssetsManager());
    }

    // -------------------------------------------------------------------------
    // Synthetic Binary SerializedFile Builder for Large UI Canvas Hierarchies
    // -------------------------------------------------------------------------

    private static (SerializedFile File, long RootGoPathId, long CanvasCompPathId, List<long> AllGameObjectPathIds)
        BuildSyntheticUiCanvasSerializedFile(AssetsManager assetsManager, int panelCount, int itemsPerPanel)
    {
        var entries = new List<(long PathId, int TypeIndex, byte[] Payload)>();
        var allGoPathIds = new List<long>();

        // Type indices: 0=GameObject(1), 1=RectTransform(224), 2=Canvas(223), 3=CanvasRenderer(222)
        long nextPathId = 1;
        long AllocId() => nextPathId++;

        long rootGoId = AllocId();
        long rootRtId = AllocId();
        long rootCanvasId = AllocId();
        long rootRendererId = AllocId();
        allGoPathIds.Add(rootGoId);

        var panelRtIds = new long[panelCount];
        var panelGoIds = new long[panelCount];
        var panelRendererIds = new long[panelCount];
        var itemRtIds = new long[panelCount][];
        var itemGoIds = new long[panelCount][];
        var itemRendererIds = new long[panelCount][];

        for (int p = 0; p < panelCount; p++)
        {
            panelGoIds[p] = AllocId();
            panelRtIds[p] = AllocId();
            panelRendererIds[p] = AllocId();
            allGoPathIds.Add(panelGoIds[p]);

            itemGoIds[p] = new long[itemsPerPanel];
            itemRtIds[p] = new long[itemsPerPanel];
            itemRendererIds[p] = new long[itemsPerPanel];
            for (int c = 0; c < itemsPerPanel; c++)
            {
                itemGoIds[p][c] = AllocId();
                itemRtIds[p][c] = AllocId();
                itemRendererIds[p][c] = AllocId();
                allGoPathIds.Add(itemGoIds[p][c]);
            }
        }

        // Emit root objects
        entries.Add((rootGoId, 0, BuildGameObjectPayload("HudRootCanvas", new[] { rootRtId, rootCanvasId, rootRendererId })));
        entries.Add((rootRtId, 1, BuildRectTransformPayload(rootGoId, fatherPathId: 0, panelRtIds, width: 1920f, height: 1080f)));
        entries.Add((rootCanvasId, 2, BuildCanvasPayload(rootGoId, renderMode: 0, sortingOrder: 5)));
        entries.Add((rootRendererId, 3, BuildCanvasRendererPayload(rootGoId)));

        // Emit panels and items in reverse-interleaved order to also exercise offset-sorted batch reading.
        for (int p = panelCount - 1; p >= 0; p--)
        {
            entries.Add((panelRendererIds[p], 3, BuildCanvasRendererPayload(panelGoIds[p])));
            entries.Add((panelRtIds[p], 1, BuildRectTransformPayload(panelGoIds[p], rootRtId, itemRtIds[p], width: 400f, height: 100f)));
            entries.Add((panelGoIds[p], 0, BuildGameObjectPayload($"Panel_{p:D3}", new[] { panelRtIds[p], panelRendererIds[p] })));

            for (int c = itemsPerPanel - 1; c >= 0; c--)
            {
                entries.Add((itemRendererIds[p][c], 3, BuildCanvasRendererPayload(itemGoIds[p][c])));
                entries.Add((itemGoIds[p][c], 0, BuildGameObjectPayload($"Item_{p:D3}_{c:D3}", new[] { itemRtIds[p][c], itemRendererIds[p][c] })));
                entries.Add((itemRtIds[p][c], 1, BuildRectTransformPayload(itemGoIds[p][c], panelRtIds[p], Array.Empty<long>(), width: 32f, height: 32f)));
            }
        }

        // Pack object data payloads (4-byte aligned)
        var relativeOffsets = new uint[entries.Count];
        byte[] dataSection;
        using (var dataMs = new MemoryStream())
        {
            for (int i = 0; i < entries.Count; i++)
            {
                while ((dataMs.Position & 3) != 0)
                {
                    dataMs.WriteByte(0);
                }
                relativeOffsets[i] = (uint)dataMs.Position;
                dataMs.Write(entries[i].Payload, 0, entries[i].Payload.Length);
            }
            dataSection = dataMs.ToArray();
        }

        // Build format 17 (RefactorTypeData) metadata section
        var classIds = new[]
        {
            (int)ClassIDType.GameObject,
            (int)ClassIDType.RectTransform,
            (int)ClassIDType.Canvas,
            (int)ClassIDType.CanvasRenderer
        };

        byte[] metadata;
        using (var metaMs = new MemoryStream())
        using (var bw = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
        {
            bw.Write(Encoding.UTF8.GetBytes("2020.3.10f1"));
            bw.Write((byte)0);
            bw.Write((int)BuildTarget.StandaloneWindows64);
            bw.Write(false); // m_EnableTypeTree

            bw.Write(classIds.Length);
            for (int t = 0; t < classIds.Length; t++)
            {
                bw.Write(classIds[t]);
                bw.Write(false); // m_IsStrippedType
                bw.Write((short)-1); // m_ScriptTypeIndex
                bw.Write(new byte[16]); // m_OldTypeHash
            }

            bw.Write(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                AlignStream(bw);
                bw.Write(entries[i].PathId);
                bw.Write(relativeOffsets[i]);
                bw.Write((uint)entries[i].Payload.Length);
                bw.Write(entries[i].TypeIndex);
            }

            bw.Write(0); // m_ScriptTypes
            bw.Write(0); // m_Externals
            bw.Write((byte)0); // userInformation
            bw.Flush();
            metadata = metaMs.ToArray();
        }

        const int headerSize = 20;
        uint dataOffset = (uint)((headerSize + metadata.Length + 15) & ~15);
        uint totalSize = dataOffset + (uint)dataSection.Length;
        var fullBytes = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(0, 4), (uint)metadata.Length);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(4, 4), totalSize);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(8, 4), (uint)SerializedFileFormatVersion.RefactorTypeData);
        BinaryPrimitives.WriteUInt32BigEndian(fullBytes.AsSpan(12, 4), dataOffset);
        fullBytes[16] = 0; // LittleEndian
        Buffer.BlockCopy(metadata, 0, fullBytes, headerSize, metadata.Length);
        Buffer.BlockCopy(dataSection, 0, fullBytes, (int)dataOffset, dataSection.Length);

        var ms = new MemoryStream(fullBytes);
        var fileReader = new FileReader("synthetic_large_ui.assets", ms);
        var sf = new SerializedFile(fileReader, assetsManager);
        return (sf, rootGoId, rootCanvasId, allGoPathIds);
    }

    private static byte[] BuildGameObjectPayload(string name, long[] componentPathIds)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(componentPathIds.Length);
        for (int i = 0; i < componentPathIds.Length; i++)
        {
            bw.Write(0); // m_FileID
            bw.Write(componentPathIds[i]); // m_PathID
        }
        bw.Write(5); // UI layer
        WriteAlignedString(bw, name);
        bw.Write((ushort)0); // m_Tag
        bw.Write(true); // m_IsActive
        AlignStream(bw);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildRectTransformPayload(long ownerGoPathId, long fatherPathId, long[] childRtPathIds, float width, float height)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(ownerGoPathId);
        // m_LocalRotation (identity)
        bw.Write(0f); bw.Write(0f); bw.Write(0f); bw.Write(1f);
        // m_LocalPosition
        bw.Write(0f); bw.Write(0f); bw.Write(0f);
        // m_LocalScale
        bw.Write(1f); bw.Write(1f); bw.Write(1f);
        // m_Children
        bw.Write(childRtPathIds.Length);
        for (int i = 0; i < childRtPathIds.Length; i++)
        {
            bw.Write(0);
            bw.Write(childRtPathIds[i]);
        }
        // m_Father
        bw.Write(0);
        bw.Write(fatherPathId);
        // RectTransform fields: AnchorMin, AnchorMax, AnchoredPosition, SizeDelta, Pivot
        bw.Write(0.5f); bw.Write(0.5f);
        bw.Write(0.5f); bw.Write(0.5f);
        bw.Write(0f); bw.Write(0f);
        bw.Write(width); bw.Write(height);
        bw.Write(0.5f); bw.Write(0.5f);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildCanvasPayload(long ownerGoPathId, int renderMode, short sortingOrder)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(ownerGoPathId);
        bw.Write((byte)1); // m_Enabled
        AlignStream(bw);
        bw.Write(renderMode);
        bw.Write(0); bw.Write(0L); // m_Camera
        bw.Write(100f); // m_PlaneDistance
        bw.Write(false); // m_PixelPerfect
        bw.Write(true); // m_ReceivesEvents
        bw.Write(false); // m_OverrideSorting
        bw.Write(false); // m_OverridePixelPerfect
        bw.Write(0f); // m_SortingBucketNormalizedSize
        bw.Write(0); // m_AdditionalShaderChannelsFlag
        bw.Write(0); // m_SortingLayerID
        bw.Write(sortingOrder); // m_SortingOrder
        bw.Write((sbyte)0); // m_TargetDisplay
        AlignStream(bw);
        bw.Flush();
        return ms.ToArray();
    }

    private static byte[] BuildCanvasRendererPayload(long ownerGoPathId)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(0);
        bw.Write(ownerGoPathId);
        bw.Write(true); // m_CullTransparentMesh
        AlignStream(bw);
        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteFloatVal(BinaryWriter bw, float val, string name)
    {
        bw.Write(val);
        WriteAlignedString(bw, name);
    }

    private static void WriteUInt32ArrayArray(BinaryWriter bw, uint[][] arrays)
    {
        bw.Write(arrays.Length);
        foreach (var inner in arrays)
        {
            bw.Write(inner.Length);
            foreach (var v in inner)
            {
                bw.Write(v);
            }
        }
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        if (bytes.Length > 0)
        {
            bw.Write(bytes);
            AlignStream(bw);
        }
    }

    private static void AlignStream(BinaryWriter bw)
    {
        long mod = bw.BaseStream.Position % 4;
        if (mod != 0)
        {
            for (int i = 0; i < 4 - mod; i++)
            {
                bw.Write((byte)0);
            }
        }
    }
}
