using SkiaSharp;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime;
using System.Text;

namespace AssetStudio
{
    public class FbxSharpieExporter
    {
        internal Func<string, string>? StageOutputPath { get; init; }
        public bool ReleaseImportedBuffersAfterEncode { get; set; }
        internal bool LastExportUsedStreamingWriter { get; private set; }
        internal string? LastTempObjectsPathForTests { get; private set; }

        private const int StreamBufferSize = 65536;
        private const int ArrayChunkSize = 65536;
        private const int ZlibOutputChunkSize = 8192;
        private const int AsciiArrayMaxLineLength = 260;
        private const int BinaryCompressionThreshold = 1024;
        private const long Max32BitSafePayloadBytes = AutodeskBinaryWriter.Max32BitSafePayloadBytes;
        private const int SmoothKeyAttrFlag = 24840;
        private const int SteppedKeyAttrFlag = 2; // FBX eInterpolationConstant | eConstantStandard

        private static readonly byte[] BinaryHeadMagic = Encoding.ASCII.GetBytes("Kaydara FBX Binary  \0\u001a\0");
        private static readonly byte[] BinaryFootId = { 0xfa, 0xbc, 0xab, 0x09, 0xd0, 0xc8, 0xd4, 0x66, 0xb1, 0x76, 0xfb, 0x83, 0x1c, 0xf7, 0x26, 0x7e };
        private static readonly byte[] BinaryExtMagic = { 0xf8, 0x5a, 0x8c, 0x6a, 0xde, 0xf5, 0xd9, 0x7e, 0xec, 0xe9, 0x0c, 0xe3, 0x75, 0x8f, 0x29, 0x0b };
        private static readonly byte[] BinaryNullSentinel32 = new byte[13];
        private static readonly byte[] BinaryNullSentinel64 = new byte[25];
        private static readonly byte[] BinaryFooterZeros120 = new byte[120];
        private static readonly byte[] StandardFileId = { 0x28, 0xb3, 0x2a, 0xeb, 0xb6, 0x24, 0xcc, 0xc2, 0xbf, 0xc8, 0xb0, 0x2a, 0xa9, 0x2b, 0xfc, 0xf1 };
        private static readonly byte[] TabBytes = { (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t', (byte)'\t' };
        private static readonly int[] DefaultKeyAttrFlags = { SmoothKeyAttrFlag };
        private static readonly float[] DefaultKeyAttrDataFloat = { 0f, 0f, 9.419963E-30f, 0f };

        private static readonly string[] DefinitionObjectTypes =
        {
            "GlobalSettings",
            "Model",
            "Geometry",
            "Material",
            "Texture",
            "Video",
            "NodeAttribute",
            "Deformer",
            "Pose",
            "AnimationStack",
            "AnimationLayer",
            "AnimationCurveNode",
            "AnimationCurve"
        };

        private static readonly string[] FallbackMaterialTextureSlots =
        {
            "DiffuseFactor",
            "SpecularFactor",
            "EmissiveFactor",
            "AmbientFactor",
            "ReflectionColor",
            "ShininessExponent",
            "TransparencyFactor",
            "TransparentColor",
            "Bump"
        };

        private readonly float _scaleFactor;
        private readonly int _versionIndex;
        private readonly bool _isAscii;
        private readonly bool _is60Fps;
        private readonly bool _exportSkins;
        private readonly bool _exportAnimations;
        private readonly bool _exportBlendShape;
        private readonly bool _castToBone;
        private readonly bool _exportMeshes;
        private readonly bool _writeExportReport;
        private readonly bool _deterministicTimestamps;
        private readonly bool _useRelativeTexturePaths;
        private readonly AssetStudio.Interchange.FbxAxisMetadata? _axisMetadata;
        private readonly float _boneSize;

        private long _nextId = 1000;
        private long _documentId;
        private string? _exportDirectory;
        private ImportedFrame? _rootFrame;
        private FbxStreamWriter? _objectsWriter;

        private readonly Dictionary<string, int> _objectTypeCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        private int _totalObjectCount;
        private readonly List<FbxConnection> _connections = new List<FbxConnection>();
        private readonly Dictionary<long, System.Numerics.Matrix4x4> _bindPoseMatrixByModelId = new Dictionary<long, System.Numerics.Matrix4x4>();
        private readonly List<long> _extraMeshModelIds = new List<long>();
        private readonly List<long> _exportedFrameModelIds = new List<long>();
        private readonly Dictionary<ImportedFrame, long> _frameRefIdMap = new Dictionary<ImportedFrame, long>(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<ImportedFrame, System.Numerics.Matrix4x4> _frameGlobalMatrixByRef = new Dictionary<ImportedFrame, System.Numerics.Matrix4x4>(ReferenceEqualityComparer.Instance);
        private readonly HashSet<ImportedFrame> _meshFrameSet = new HashSet<ImportedFrame>(ReferenceEqualityComparer.Instance);
        private readonly HashSet<long> _attachedGeometryModelIds = new HashSet<long>();
        private readonly Dictionary<string, long> _frameIdMap = new Dictionary<string, long>();
        private readonly Dictionary<string, string?> _frameUniqueSuffixMap = new Dictionary<string, string?>();
        private readonly Dictionary<string, ImportedFrame> _frameByPathMap = new Dictionary<string, ImportedFrame>();
        private readonly Dictionary<string, ImportedFrame?> _frameUniqueLeafMap = new Dictionary<string, ImportedFrame?>();
        private readonly Dictionary<string, System.Numerics.Matrix4x4> _frameGlobalMatrixMap = new Dictionary<string, System.Numerics.Matrix4x4>();
        private readonly Dictionary<string, long> _materialIdMap = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _meshIdMap = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _blendShapeChannelMap = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _textureIdMap = new Dictionary<string, long>();
        private readonly Dictionary<string, long> _videoIdMap = new Dictionary<string, long>();
        private readonly Dictionary<string, ImportedTexture> _sourceTextureMap = new Dictionary<string, ImportedTexture>();
        private readonly Dictionary<string, int> _fbxNameCounts = new Dictionary<string, int>();
        private readonly HashSet<string> _bonePathSet = new HashSet<string>();
        private readonly HashSet<string> _skinBonePathSet = new HashSet<string>();
        private readonly HashSet<string> _meshPathSet = new HashSet<string>();
        private readonly List<(string Name, long Start, long Stop)> _takes = new List<(string Name, long Start, long Stop)>();
        private readonly List<int> _rleFlagsScratch = new List<int>();
        private readonly List<float> _rleDataScratch = new List<float>();
        private readonly List<int> _rleRefCountScratch = new List<int>();
        private readonly List<MeshDiagnosticInfo> _meshDiagnostics = new List<MeshDiagnosticInfo>();

        private int _exportedFrameCount;
        private int _exportedBoneCount;
        private int _exportedMeshCount;
        private int _exportedSkinCount;
        private int _candidateClusterCount;
        private int _exportedClusterCount;
        private int _omittedClusterCount;
        private int _exportedMaterialCount;
        private int _exportedTextureCount;
        private int _exportedAnimationStackCount;
        private int _exportedAnimationTrackCount;
        private int _exportedAnimationCurveCount;
        private int _missingAnimationTrackCount;

        private readonly struct FbxConnection
        {
            public readonly long ChildId;
            public readonly long ParentId;
            public readonly string? PropertyName;

            public FbxConnection(long childId, long parentId, string? propertyName)
            {
                ChildId = childId;
                ParentId = parentId;
                PropertyName = propertyName;
            }
        }

        private sealed class MeshDiagnosticInfo
        {
            public string Path { get; set; } = string.Empty;
            public int VertexCount { get; set; }
            public int PolygonCount { get; set; }
            public int MaxIndex { get; set; } = -1;
            public int MinIndex { get; set; } = int.MaxValue;
            public int SkippedFaces { get; set; }
            public List<SubmeshDiagnosticInfo> Submeshes { get; set; } = new List<SubmeshDiagnosticInfo>();
        }

        private sealed class SubmeshDiagnosticInfo
        {
            public int Index { get; set; }
            public int FirstVertex { get; set; } = int.MaxValue;
            public int BaseVertex { get; set; }
            public int VertexCount { get; set; }
            public int IndexCount { get; set; }
            public int RawFaceCount { get; set; }
            public string Material { get; set; } = string.Empty;
            public int MinIndex { get; set; } = int.MaxValue;
            public int MaxIndex { get; set; } = -1;
        }

        private readonly struct BinaryPatchSlots
        {
            public readonly long TimeModePos;
            public readonly long CustomFrameRatePos;
            public readonly long TimeSpanStopPos;
            public readonly long DefinitionsTotalPos;
            public readonly Dictionary<string, long> DefinitionTypePositions;

            public BinaryPatchSlots(
                long timeModePos,
                long customFrameRatePos,
                long timeSpanStopPos,
                long definitionsTotalPos,
                Dictionary<string, long> definitionTypePositions)
            {
                TimeModePos = timeModePos;
                CustomFrameRatePos = customFrameRatePos;
                TimeSpanStopPos = timeSpanStopPos;
                DefinitionsTotalPos = definitionsTotalPos;
                DefinitionTypePositions = definitionTypePositions;
            }
        }

        public FbxSharpieExporter(string fileName, float scaleFactor, int versionIndex, bool isAscii, bool is60Fps,
            bool exportSkins = true, bool exportAnimations = true, bool exportBlendShape = true, bool castToBone = false, float boneSize = 10f, bool exportMeshes = true, bool writeExportReport = true)
            : this(fileName, scaleFactor, versionIndex, isAscii, is60Fps, exportSkins, exportAnimations, exportBlendShape, castToBone, boneSize, exportMeshes, writeExportReport, axisMetadata: null, deterministicTimestamps: !isAscii, useRelativeTexturePaths: false)
        {
        }

        public FbxSharpieExporter(string fileName, float scaleFactor, int versionIndex, bool isAscii, bool is60Fps,
            bool exportSkins, bool exportAnimations, bool exportBlendShape, bool castToBone, float boneSize, bool exportMeshes, bool writeExportReport,
            AssetStudio.Interchange.FbxAxisMetadata? axisMetadata, bool deterministicTimestamps = true, bool useRelativeTexturePaths = true)
        {
            _ = fileName;
            _scaleFactor = scaleFactor;
            _versionIndex = versionIndex;
            _isAscii = isAscii;
            _is60Fps = is60Fps;
            _exportSkins = exportSkins;
            _exportAnimations = exportAnimations;
            _exportBlendShape = exportBlendShape;
            _castToBone = castToBone;
            _boneSize = boneSize;
            _exportMeshes = exportMeshes;
            _writeExportReport = writeExportReport;
            _axisMetadata = axisMetadata;
            _deterministicTimestamps = deterministicTimestamps;
            _useRelativeTexturePaths = useRelativeTexturePaths;
        }

        private string FormatObjectName(string? name, string className)
        {
            var cleanName = name ?? string.Empty;
            return _isAscii ? $"{className}::{cleanName}" : $"{cleanName}\0\u0001{className}";
        }

        public void Export(IImported convert, string exportPath)
        {
            ArgumentNullException.ThrowIfNull(convert);
            if (string.IsNullOrWhiteSpace(exportPath))
            {
                throw new ArgumentException("Export path cannot be empty.", nameof(exportPath));
            }

            var currentCulture = System.Threading.Thread.CurrentThread.CurrentCulture;
            var currentUICulture = System.Threading.Thread.CurrentThread.CurrentUICulture;
            FileStream? asciiTempObjectsStream = null;
            string? asciiTempObjectsPath = null;
            FbxStreamWriter? binaryWriter = null;
            FbxStreamWriter? asciiObjectsWriter = null;
            string? createdOutputPath = null;
            bool exportSucceeded = false;

            try
            {
                System.Threading.Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
                System.Threading.Thread.CurrentThread.CurrentUICulture = CultureInfo.InvariantCulture;

                ResetExportState();
                LastExportUsedStreamingWriter = true;
                LastTempObjectsPathForTests = null;

                _rootFrame = convert.RootFrame;
                _exportDirectory = Path.GetDirectoryName(exportPath);
                if (!string.IsNullOrEmpty(_exportDirectory))
                    Directory.CreateDirectory(_exportDirectory);

                BuildSourceTextureMap(convert.TextureList);
                BuildFrameLookupMaps(convert.RootFrame);
                BuildBonePathSet(convert);

                var morphTargetPaths = BuildMorphTargetPathSet(convert);
                var now = (_isAscii && !_deterministicTimestamps)
                    ? DateTime.UtcNow
                    : new DateTime(1970, 1, 1, 10, 0, 0, 0, DateTimeKind.Utc);
                _documentId = GenId();

                BinaryPatchSlots binaryPatchSlots = default;
                int fbxVersion;
                if (_isAscii)
                {
                    fbxVersion = _versionIndex >= 5 ? 7500 : 7400;
                    string tempDir = Path.GetTempPath();
                    Directory.CreateDirectory(tempDir);
                    asciiTempObjectsPath = Path.Combine(tempDir, $"as_fbx_objects_{Guid.NewGuid():N}.tmp");
                    LastTempObjectsPathForTests = asciiTempObjectsPath;
                    asciiTempObjectsStream = new FileStream(
                        asciiTempObjectsPath,
                        FileMode.CreateNew,
                        FileAccess.ReadWrite,
                        FileShare.None,
                        StreamBufferSize,
                        FileOptions.DeleteOnClose);
                    asciiObjectsWriter = FbxStreamWriter.CreateAscii(asciiTempObjectsStream, fbxVersion, baseIndent: 1, leaveOpen: true);
                    _objectsWriter = asciiObjectsWriter;
                }
                else
                {
                    long estimatedBytes = EstimateExportBinaryBytes(convert);
                    bool use64Bit = _versionIndex >= 5 || estimatedBytes > Max32BitSafePayloadBytes;
                    fbxVersion = use64Bit ? 7500 : 7400;

                    var outputPath = StageOutputPath?.Invoke(exportPath) ?? exportPath;
                    var outDir = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(outDir))
                        Directory.CreateDirectory(outDir);

                    var outFs = new FileStream(
                        outputPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.Read,
                        bufferSize: 4096,
                        FileOptions.SequentialScan);
                    createdOutputPath = outputPath;
                    binaryWriter = FbxStreamWriter.CreateBinary(outFs, fbxVersion, use64Bit, leaveOpen: false);
                    binaryWriter.WriteFileHeader();
                    WriteHeaderNodes(binaryWriter, fbxVersion, now);
                    binaryPatchSlots = WriteBinaryPreambleWithPlaceholders(binaryWriter);
                    binaryWriter.BeginNode("Objects");
                    _objectsWriter = binaryWriter;
                }

                // Stream all Objects directly to disk (final FileStream in binary mode, temp FileStream in ASCII mode).
                if (convert.RootFrame != null)
                {
                    ExportFrame(convert.RootFrame, 0, System.Numerics.Matrix4x4.Identity);
                }

                if (_exportMeshes && convert.MaterialList != null)
                {
                    for (int i = 0; i < convert.MaterialList.Count; i++)
                        ExportMaterial(convert.MaterialList[i]);
                }

                if (ReleaseImportedBuffersAfterEncode)
                {
                    if (convert.TextureList != null)
                    {
                        for (int i = 0; i < convert.TextureList.Count; i++)
                            convert.TextureList[i]?.ReleaseData();
                    }
                    _sourceTextureMap.Clear();
                    SKGraphics.PurgeAllCaches();
                }

                if (_exportMeshes && convert.MeshList != null)
                {
                    long decodedSpilledBytesSinceGc = 0;
                    for (int i = 0; i < convert.MeshList.Count; i++)
                    {
                        var mesh = convert.MeshList[i];
                        long estSpilledBytes = mesh?.SpilledFlatData != null
                            ? (long)mesh.EffectiveVertexCount * 48L
                            : 0L;

                        ExportMesh(mesh, convert);

                        if (ReleaseImportedBuffersAfterEncode && mesh != null)
                        {
                            var normPath = NormalizeFramePath(mesh.Path);
                            bool neededForMorph = morphTargetPaths != null
                                && ((!string.IsNullOrEmpty(mesh.Path) && morphTargetPaths.Contains(mesh.Path))
                                    || (!string.IsNullOrEmpty(normPath) && morphTargetPaths.Contains(normPath)));
                            if (!neededForMorph)
                            {
                                mesh.ReleaseMeshPayload();
                            }
                        }

                        if (ReleaseImportedBuffersAfterEncode && estSpilledBytes > 0)
                        {
                            decodedSpilledBytesSinceGc += estSpilledBytes;
                            if (decodedSpilledBytesSinceGc >= 128L * 1024 * 1024)
                            {
                                decodedSpilledBytesSinceGc = 0;
                                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                            }
                        }
                    }
                }

                if (convert.RootFrame != null || _extraMeshModelIds.Count > 0)
                {
                    ExportBindPose();
                }

                if (_exportBlendShape && convert.MorphList != null)
                {
                    for (int i = 0; i < convert.MorphList.Count; i++)
                        ExportMorph(convert.MorphList[i], convert);

                    if (ReleaseImportedBuffersAfterEncode && morphTargetPaths != null && convert.MeshList != null)
                    {
                        for (int i = 0; i < convert.MeshList.Count; i++)
                            convert.MeshList[i]?.ReleaseMeshPayload();
                    }
                }

                if (_exportAnimations && convert.AnimationList != null)
                {
                    for (int i = 0; i < convert.AnimationList.Count; i++)
                        ExportAnimation(convert.AnimationList[i]);
                }

                var (timeMode, fps, maxStop) = ComputeGlobalSettingsTiming(convert);

                if (_writeExportReport)
                    WriteExportReport(exportPath, convert);

                if (_isAscii)
                {
                    asciiObjectsWriter!.Flush();
                    asciiObjectsWriter.Dispose();
                    asciiObjectsWriter = null;
                    _objectsWriter = null;

                    var outputPath = StageOutputPath?.Invoke(exportPath) ?? exportPath;
                    var outDir = Path.GetDirectoryName(outputPath);
                    if (!string.IsNullOrEmpty(outDir))
                        Directory.CreateDirectory(outDir);

                    using var outFs = new FileStream(
                        outputPath,
                        FileMode.Create,
                        FileAccess.Write,
                        FileShare.Read,
                        bufferSize: 4096,
                        FileOptions.SequentialScan);
                    createdOutputPath = outputPath;
                    using var finalWriter = FbxStreamWriter.CreateAscii(outFs, fbxVersion, baseIndent: 0, leaveOpen: true);
                    finalWriter.WriteFileHeader();
                    WriteHeaderNodes(finalWriter, fbxVersion, now);
                    WriteGlobalSettingsAscii(finalWriter, timeMode, fps, maxStop);
                    WriteDocumentsAndReferences(finalWriter);
                    WriteDefinitionsAscii(finalWriter);

                    if (_totalObjectCount == 0)
                    {
                        finalWriter.WriteEmptyNode("Objects");
                    }
                    else
                    {
                        finalWriter.WriteAsciiRaw("Objects: {\n");
                        finalWriter.Flush();
                        CopyStreamWithRentedBuffer(asciiTempObjectsStream!, outFs);
                        finalWriter.WriteAsciiRaw("}\n\n");
                    }

                    WriteConnectionsSection(finalWriter);
                    WriteTakesSection(finalWriter);
                    finalWriter.Flush();
                }
                else
                {
                    // Close Objects node and patch fixed-size GlobalSettings & Definitions slots.
                    binaryWriter!.EndNode();
                    _objectsWriter = null;

                    binaryWriter.PatchInt32(binaryPatchSlots.TimeModePos, timeMode);
                    binaryWriter.PatchDouble(binaryPatchSlots.CustomFrameRatePos, SanitizeDouble(fps));
                    binaryWriter.PatchInt64(binaryPatchSlots.TimeSpanStopPos, maxStop);

                    int totalDefCount = 1 + _totalObjectCount;
                    binaryWriter.PatchInt32(binaryPatchSlots.DefinitionsTotalPos, totalDefCount);
                    foreach (var kv in binaryPatchSlots.DefinitionTypePositions!)
                    {
                        int typeCount = string.Equals(kv.Key, "GlobalSettings", StringComparison.Ordinal)
                            ? 1
                            : _objectTypeCounts.GetValueOrDefault(kv.Key);
                        binaryWriter.PatchInt32(kv.Value, typeCount);
                    }

                    WriteConnectionsSection(binaryWriter);
                    WriteTakesSection(binaryWriter);
                    binaryWriter.WriteBinaryFooter();
                    binaryWriter.Flush();
                }

                exportSucceeded = true;
            }
            finally
            {
                _objectsWriter = null;

                if (asciiObjectsWriter != null)
                {
                    try { asciiObjectsWriter.Dispose(); } catch { }
                }

                if (asciiTempObjectsStream != null)
                {
                    try { asciiTempObjectsStream.Dispose(); } catch { }
                }

                if (!string.IsNullOrEmpty(asciiTempObjectsPath))
                {
                    try
                    {
                        if (File.Exists(asciiTempObjectsPath))
                            File.Delete(asciiTempObjectsPath);
                    }
                    catch
                    {
                    }
                }

                if (binaryWriter != null)
                {
                    try { binaryWriter.Dispose(); } catch { }
                }

                if (!exportSucceeded && StageOutputPath == null && !string.IsNullOrEmpty(createdOutputPath))
                {
                    AssetExportHelper.TryDeletePartialExport(createdOutputPath);
                }

                ClearTransientState();
                System.Threading.Thread.CurrentThread.CurrentCulture = currentCulture;
                System.Threading.Thread.CurrentThread.CurrentUICulture = currentUICulture;
            }
        }

        private void ResetExportState()
        {
            ClearTransientState();
            _nextId = 1000;
            _documentId = 0;
            _totalObjectCount = 0;
            _exportedFrameCount = 0;
            _exportedBoneCount = 0;
            _exportedMeshCount = 0;
            _exportedSkinCount = 0;
            _candidateClusterCount = 0;
            _exportedClusterCount = 0;
            _omittedClusterCount = 0;
            _exportedMaterialCount = 0;
            _exportedTextureCount = 0;
            _exportedAnimationStackCount = 0;
            _exportedAnimationTrackCount = 0;
            _exportedAnimationCurveCount = 0;
            _missingAnimationTrackCount = 0;
        }

        private void ClearTransientState()
        {
            _rootFrame = null;
            _objectTypeCounts.Clear();
            _connections.Clear();
            _bindPoseMatrixByModelId.Clear();
            _extraMeshModelIds.Clear();
            _exportedFrameModelIds.Clear();
            _frameRefIdMap.Clear();
            _frameGlobalMatrixByRef.Clear();
            _meshFrameSet.Clear();
            _attachedGeometryModelIds.Clear();
            _frameIdMap.Clear();
            _frameUniqueSuffixMap.Clear();
            _frameByPathMap.Clear();
            _frameUniqueLeafMap.Clear();
            _frameGlobalMatrixMap.Clear();
            _materialIdMap.Clear();
            _meshIdMap.Clear();
            _blendShapeChannelMap.Clear();
            _textureIdMap.Clear();
            _videoIdMap.Clear();
            _sourceTextureMap.Clear();
            _fbxNameCounts.Clear();
            _bonePathSet.Clear();
            _skinBonePathSet.Clear();
            _meshPathSet.Clear();
            _meshFrameSet.Clear();
            _takes.Clear();
            _rleFlagsScratch.Clear();
            _rleDataScratch.Clear();
            _rleRefCountScratch.Clear();
            _meshDiagnostics.Clear();
        }

        private HashSet<string>? BuildMorphTargetPathSet(IImported convert)
        {
            if (!_exportBlendShape || convert.MorphList == null || convert.MorphList.Count == 0)
                return null;

            var set = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < convert.MorphList.Count; i++)
            {
                var path = convert.MorphList[i]?.Path;
                if (string.IsNullOrEmpty(path))
                    continue;

                set.Add(path);
                var norm = NormalizeFramePath(path);
                if (!string.IsNullOrEmpty(norm))
                    set.Add(norm);
            }

            return set.Count > 0 ? set : null;
        }

        private long EstimateExportBinaryBytes(IImported convert)
        {
            long total = 4096;
            total += CountFrames(convert.RootFrame) * 512L;
            if (_exportMeshes && convert.MaterialList != null)
                total += convert.MaterialList.Count * 1024L;
            if (_exportMeshes && convert.TextureList != null)
                total += convert.TextureList.Count * 512L;

            if (_exportMeshes && convert.MeshList != null)
            {
                for (int i = 0; i < convert.MeshList.Count; i++)
                {
                    var mesh = convert.MeshList[i];
                    if (mesh == null) continue;
                    long vCount = mesh.EffectiveVertexCount;
                    if (vCount <= 0) continue;

                    long faceCount = GetMeshFaceCountWithoutMaterializing(mesh);
                    total += vCount * 24L; // Vertices
                    total += faceCount * 12L; // PolygonVertexIndex
                    if (mesh.hasNormal) total += faceCount * 72L;
                    if (mesh.hasUV != null)
                    {
                        for (int u = 0; u < mesh.hasUV.Length; u++)
                        {
                            if (mesh.hasUV[u])
                                total += vCount * 16L + faceCount * 12L;
                        }
                    }
                    if (mesh.hasTangent) total += faceCount * 144L; // Tangents + Binormals
                    if (mesh.hasColor) total += faceCount * 96L;
                    total += faceCount * 4L; // Materials
                    if (_exportSkins && mesh.BoneList != null && mesh.BoneList.Count > 0)
                    {
                        total += vCount * 48L + mesh.BoneList.Count * 512L;
                    }
                }
            }

            if (_exportBlendShape && convert.MorphList != null)
            {
                for (int i = 0; i < convert.MorphList.Count; i++)
                {
                    var morph = convert.MorphList[i];
                    if (morph?.Channels == null) continue;
                    for (int c = 0; c < morph.Channels.Count; c++)
                    {
                        var kfs = morph.Channels[c]?.KeyframeList;
                        if (kfs == null) continue;
                        for (int k = 0; k < kfs.Count; k++)
                        {
                            var kf = kfs[k];
                            if (kf?.VertexList == null) continue;
                            total += kf.VertexList.Count * (kf.hasNormals ? 52L : 28L);
                        }
                    }
                }
            }

            if (_exportAnimations && convert.AnimationList != null)
            {
                for (int i = 0; i < convert.AnimationList.Count; i++)
                {
                    var anim = convert.AnimationList[i];
                    if (anim?.TrackList == null) continue;
                    for (int t = 0; t < anim.TrackList.Count; t++)
                    {
                        var track = anim.TrackList[t];
                        if (track == null) continue;
                        long keys = (long)track.Translations.Count * 3L
                            + (long)track.Rotations.Count * 3L
                            + (long)track.Scalings.Count * 3L
                            + track.Visibilities.Count;
                        if (track.BlendShapes != null)
                        {
                            for (int b = 0; b < track.BlendShapes.Count; b++)
                                keys += track.BlendShapes[b]?.Keyframes?.Count ?? 0;
                        }
                        total += keys * 16L + 512L;
                    }
                }
            }

            return total;
        }

        private static long GetMeshFaceCountWithoutMaterializing(ImportedMesh mesh)
        {
            var flatSubs = mesh.GetFlatSubmeshes();
            if (flatSubs != null)
            {
                long count = 0;
                for (int i = 0; i < flatSubs.Length; i++)
                {
                    if (flatSubs[i] != null)
                        count += flatSubs[i].IndexCount / 3;
                }
                return count;
            }

            if (mesh.HasFlatData)
                return 0;

            var subList = mesh.SubmeshList;
            if (subList == null)
                return 0;

            long legacyCount = 0;
            for (int i = 0; i < subList.Count; i++)
                legacyCount += subList[i].FaceList?.Count ?? 0;
            return legacyCount;
        }

        private static void CopyStreamWithRentedBuffer(Stream source, Stream destination)
        {
            source.Position = 0;
            byte[] rented = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                int read;
                while ((read = source.Read(rented, 0, StreamBufferSize)) > 0)
                {
                    destination.Write(rented, 0, read);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private void RecordObjectEmitted(string typeName)
        {
            _totalObjectCount++;
            _objectTypeCounts.TryGetValue(typeName, out int existing);
            _objectTypeCounts[typeName] = existing + 1;
        }

        private void BeginObjectNode(string typeName, long id, string formattedName, string subType, bool alwaysSentinel = false)
        {
            RecordObjectEmitted(typeName);
            _objectsWriter!.BeginNode(typeName, id, formattedName, subType, alwaysSentinel);
        }

        private void ExportFrame(ImportedFrame frame, long parentId, System.Numerics.Matrix4x4 parentGlobal)
        {
            var id = GenId();
            _exportedFrameCount++;
            _exportedFrameModelIds.Add(id);
            _frameRefIdMap[frame] = id;
            var normalizedPath = NormalizeFramePath(frame.Path);
            _frameIdMap.TryAdd(normalizedPath, id);
            var globalMatrix = BuildLocalMatrix(frame) * parentGlobal;
            _frameGlobalMatrixByRef[frame] = globalMatrix;
            _frameGlobalMatrixMap.TryAdd(normalizedPath, globalMatrix);
            _bindPoseMatrixByModelId[id] = globalMatrix;
            var isBone = IsBonePath(normalizedPath);
            var zeroTransform = ShouldZeroBoneTransform(normalizedPath);
            var isMeshFrame = _exportMeshes && (_meshFrameSet.Contains(frame) || _meshPathSet.Contains(normalizedPath));
            var modelType = isMeshFrame ? "Mesh" : isBone ? "LimbNode" : "Null";
            var fbxName = GetUniqueFbxName(frame.Name);

            var w = _objectsWriter!;
            BeginObjectNode("Model", id, FormatObjectName(fbxName, "Model"), modelType);
            w.BeginNode("Properties70");
            w.WriteP("Lcl Translation", "Lcl Translation", "", "A+",
                zeroTransform ? 0 : SanitizeDouble(frame.LocalPosition.X),
                zeroTransform ? 0 : SanitizeDouble(frame.LocalPosition.Y),
                zeroTransform ? 0 : SanitizeDouble(frame.LocalPosition.Z));
            w.WriteP("Lcl Rotation", "Lcl Rotation", "", "A+",
                zeroTransform ? 0 : SanitizeDouble(frame.LocalRotation.X),
                zeroTransform ? 0 : SanitizeDouble(frame.LocalRotation.Y),
                zeroTransform ? 0 : SanitizeDouble(frame.LocalRotation.Z));
            w.WriteP("Lcl Scaling", "Lcl Scaling", "", "A+",
                SanitizeDouble(frame.LocalScale.X),
                SanitizeDouble(frame.LocalScale.Y),
                SanitizeDouble(frame.LocalScale.Z));
            w.WriteP("Visibility", "Visibility", "", "A", 1.0);
            w.EndNode(); // Properties70
            w.EndNode(); // Model

            Connect(id, parentId);

            if (isBone)
            {
                _exportedBoneCount++;
                ExportSkeletonAttribute(fbxName, id);
            }

            for (int i = 0; i < frame.Count; i++)
                ExportFrame(frame[i], id, globalMatrix);
        }

        private void ExportSkeletonAttribute(string name, long modelId)
        {
            var attrId = GenId();
            var w = _objectsWriter!;
            BeginObjectNode("NodeAttribute", attrId, FormatObjectName(name, "NodeAttribute"), "LimbNode");
            w.WriteLeafNode("TypeFlags", "Skeleton");
            w.BeginNode("Properties70");
            w.WriteP("Size", "double", "Number", "", (double)_boneSize);
            w.EndNode(); // Properties70
            w.EndNode(); // NodeAttribute

            Connect(attrId, modelId);
        }

        private void ExportBindPose()
        {
            if (_exportedFrameModelIds.Count == 0 && _frameIdMap.Count == 0 && _extraMeshModelIds.Count == 0)
                return;

            var poseNodes = new List<(long NodeId, System.Numerics.Matrix4x4 Matrix)>(_exportedFrameModelIds.Count + _extraMeshModelIds.Count);
            var includedIds = new HashSet<long>();

            for (int i = 0; i < _exportedFrameModelIds.Count; i++)
            {
                long frameModelId = _exportedFrameModelIds[i];
                if (includedIds.Add(frameModelId) && _bindPoseMatrixByModelId.TryGetValue(frameModelId, out var bindMat))
                {
                    poseNodes.Add((frameModelId, bindMat));
                }
            }

            foreach (var item in _frameIdMap)
            {
                if (_bindPoseMatrixByModelId.TryGetValue(item.Value, out var bindMat))
                {
                    if (includedIds.Add(item.Value))
                        poseNodes.Add((item.Value, bindMat));
                }
                else if (_frameGlobalMatrixMap.TryGetValue(item.Key, out var globalMat))
                {
                    if (includedIds.Add(item.Value))
                        poseNodes.Add((item.Value, globalMat));
                }
            }

            for (int i = 0; i < _extraMeshModelIds.Count; i++)
            {
                long extraId = _extraMeshModelIds[i];
                if (includedIds.Add(extraId))
                {
                    var mat = _bindPoseMatrixByModelId.TryGetValue(extraId, out var bindMat)
                        ? bindMat
                        : System.Numerics.Matrix4x4.Identity;
                    poseNodes.Add((extraId, mat));
                }
            }

            if (poseNodes.Count == 0)
                return;

            var w = _objectsWriter!;
            BeginObjectNode("Pose", GenId(), FormatObjectName("BindPose", "Pose"), "BindPose");
            w.WriteLeafNode("Type", "BindPose");
            w.WriteLeafNode("Version", 100);
            w.WriteLeafNode("NbPoseNodes", poseNodes.Count);

            Span<double> mat16 = stackalloc double[16];
            for (int i = 0; i < poseNodes.Count; i++)
            {
                var (nodeId, matrix) = poseNodes[i];
                w.BeginNode("PoseNode");
                w.WriteLeafNode("Node", nodeId);
                FillFbxMatrix(matrix, mat16);
                w.WriteDoubleArrayNode("Matrix", mat16);
                w.EndNode(); // PoseNode
            }

            w.EndNode(); // Pose
        }

        private void ExportMesh(ImportedMesh? mesh, IImported convert)
        {
            if (mesh == null)
                return;

            int vertexCount = mesh.EffectiveVertexCount;
            if (vertexCount <= 0)
                return;

            ImportedFlatMeshData? flatData = mesh.HasFlatData ? mesh.TryReadFlatData() : null;
            List<ImportedVertex>? legacyVerts = null;
            if (flatData != null)
            {
                vertexCount = flatData.VertexCount;
                if (vertexCount <= 0 || flatData.Positions == null || flatData.Positions.Length < vertexCount * 3)
                    return;
            }
            else
            {
                legacyVerts = mesh.VertexList;
                if (legacyVerts == null || legacyVerts.Count == 0)
                    return;
                vertexCount = legacyVerts.Count;
            }

            long modelId = 0;
            if (mesh.TargetFrame != null && _frameRefIdMap.TryGetValue(mesh.TargetFrame, out var exactFrameModelId))
                modelId = exactFrameModelId;
            else if (mesh.Path != null && TryGetFrameId(mesh.Path, out var meshModelId))
                modelId = meshModelId;

            var meshGlobalMatrix = (mesh.TargetFrame != null && _frameGlobalMatrixByRef.TryGetValue(mesh.TargetFrame, out var exactGlobalMatrix))
                ? exactGlobalMatrix
                : GetFrameMatrix(mesh.Path, System.Numerics.Matrix4x4.Identity);

            bool isSkinned = _exportSkins && mesh.BoneList != null && mesh.BoneList.Count > 0;
            var normalizedMeshPath = NormalizeFramePath(mesh.Path);
            var w = _objectsWriter!;

            // If this is a skinned mesh whose path points to an ancestor of its own bones (e.g. RootFrame),
            // or if this Model node already has a Geometry attached (e.g. duplicate sibling paths or multi-renderer nodes),
            // create a dedicated child Model node of type "Mesh" so the FBX hierarchy stays acyclic and no Geometry overwrites another.
            if (modelId != 0 && ((isSkinned && IsAncestorOfAnyBone(normalizedMeshPath)) || _attachedGeometryModelIds.Contains(modelId)))
            {
                long parentModelId = modelId;
                modelId = GenId();
                _exportedFrameCount++;
                var meshName = string.IsNullOrEmpty(mesh.Path) ? "CombinedMesh" : $"{mesh.Path}_Mesh";
                var lastSlash = meshName.LastIndexOf('/');
                if (lastSlash >= 0) meshName = meshName.Substring(lastSlash + 1);
                var fbxName = GetUniqueFbxName(meshName);

                BeginObjectNode("Model", modelId, FormatObjectName(fbxName, "Model"), "Mesh");
                w.BeginNode("Properties70");
                w.WriteP("Lcl Translation", "Lcl Translation", "", "A+", 0.0, 0.0, 0.0);
                w.WriteP("Lcl Rotation", "Lcl Rotation", "", "A+", 0.0, 0.0, 0.0);
                w.WriteP("Lcl Scaling", "Lcl Scaling", "", "A+", 1.0, 1.0, 1.0);
                w.EndNode();
                w.EndNode();

                Connect(modelId, parentModelId);
                _extraMeshModelIds.Add(modelId);
                _bindPoseMatrixByModelId[modelId] = meshGlobalMatrix;
            }
            else if (modelId == 0)
            {
                modelId = GenId();
                _exportedFrameCount++;
                var meshName = mesh.Path ?? "UnnamedMesh";
                var lastSlash = meshName.LastIndexOf('/');
                if (lastSlash >= 0) meshName = meshName.Substring(lastSlash + 1);
                var fbxName = GetUniqueFbxName(meshName);

                BeginObjectNode("Model", modelId, FormatObjectName(fbxName, "Model"), "Mesh");
                w.BeginNode("Properties70");
                w.WriteP("Lcl Translation", "Lcl Translation", "", "A+", 0.0, 0.0, 0.0);
                w.WriteP("Lcl Rotation", "Lcl Rotation", "", "A+", 0.0, 0.0, 0.0);
                w.WriteP("Lcl Scaling", "Lcl Scaling", "", "A+", 1.0, 1.0, 1.0);
                w.EndNode();
                w.EndNode();

                Connect(modelId, 0); // connect to root
                _extraMeshModelIds.Add(modelId);
                _bindPoseMatrixByModelId[modelId] = System.Numerics.Matrix4x4.Identity;
            }

            _attachedGeometryModelIds.Add(modelId);

            var geoId = GenId();
            _exportedMeshCount++;
            if (mesh.Path != null)
                _meshIdMap[mesh.Path] = geoId;

            BeginObjectNode("Geometry", geoId, FormatObjectName(mesh.Path, "Geometry"), "Mesh");

            StreamVertices(w, flatData, legacyVerts, vertexCount);

            var faceSummary = AnalyzeMeshFaces(mesh, flatData, vertexCount);
            StreamPolygonVertexIndex(w, mesh, flatData, vertexCount, faceSummary.ValidFaceCount);

            if (mesh.hasNormal)
                StreamLayerElementNormal(w, mesh, flatData, legacyVerts, vertexCount, faceSummary.ValidFaceCount);

            if (mesh.hasUV != null)
            {
                for (int uvIndex = 0; uvIndex < mesh.hasUV.Length; uvIndex++)
                {
                    if (mesh.hasUV[uvIndex])
                        StreamLayerElementUV(w, mesh, flatData, legacyVerts, uvIndex, vertexCount, faceSummary.ValidFaceCount);
                }
            }

            if (mesh.hasTangent)
            {
                StreamLayerElementTangent(w, mesh, flatData, legacyVerts, vertexCount, faceSummary.ValidFaceCount);
                StreamLayerElementBinormal(w, mesh, flatData, legacyVerts, vertexCount, faceSummary.ValidFaceCount);
            }

            if (mesh.hasColor)
                StreamLayerElementColor(w, mesh, flatData, legacyVerts, vertexCount, faceSummary.ValidFaceCount);

            List<string>? materialOrder = null;
            bool hasSubmeshes = faceSummary.SubmeshCount > 0;
            if (hasSubmeshes)
            {
                materialOrder = GetMeshMaterialOrder(mesh, flatData);
                StreamLayerElementMaterial(w, mesh, flatData, materialOrder, faceSummary.ValidFacesPerSubmesh, faceSummary.ValidFaceCount);
            }

            StreamLayer(w, mesh, hasSubmeshes);
            w.EndNode(); // Geometry

            Connect(geoId, modelId);
            ConnectMaterialsToModel(materialOrder, modelId, convert);

            if (_exportSkins && mesh.BoneList != null && mesh.BoneList.Count > 0)
                ExportSkin(mesh, flatData, legacyVerts, vertexCount, geoId, modelId, meshGlobalMatrix);
        }

        private readonly struct MeshFaceSummary
        {
            public readonly int SubmeshCount;
            public readonly int[] ValidFacesPerSubmesh;
            public readonly int ValidFaceCount;

            public MeshFaceSummary(int submeshCount, int[] validFacesPerSubmesh, int validFaceCount)
            {
                SubmeshCount = submeshCount;
                ValidFacesPerSubmesh = validFacesPerSubmesh;
                ValidFaceCount = validFaceCount;
            }
        }

        private static void StreamVertices(FbxStreamWriter w, ImportedFlatMeshData? flatData, List<ImportedVertex>? legacyVerts, int vertexCount)
        {
            using var arr = w.BeginArrayNode("Vertices", 'd', 8, vertexCount * 3);
            if (flatData != null)
            {
                var positions = flatData.Positions;
                for (int i = 0; i < vertexCount; i++)
                {
                    int off = i * 3;
                    arr.WriteDouble(SanitizeFinite(positions[off]));
                    arr.WriteDouble(SanitizeFinite(positions[off + 1]));
                    arr.WriteDouble(SanitizeFinite(positions[off + 2]));
                }
            }
            else
            {
                var verts = legacyVerts!;
                for (int i = 0; i < vertexCount; i++)
                {
                    var v = verts[i].Vertex;
                    arr.WriteDouble(SanitizeFinite(v.X));
                    arr.WriteDouble(SanitizeFinite(v.Y));
                    arr.WriteDouble(SanitizeFinite(v.Z));
                }
            }
        }

        private MeshFaceSummary AnalyzeMeshFaces(ImportedMesh mesh, ImportedFlatMeshData? flatData, int vertexCount)
        {
            int skippedFaces = 0;
            int totalValidFaces = 0;

            var meshDiag = new MeshDiagnosticInfo
            {
                Path = mesh.Path ?? "<no path>",
                VertexCount = vertexCount,
                PolygonCount = 0
            };

            if (flatData != null)
            {
                var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                var flatIndices = flatData.Indices ?? Array.Empty<int>();
                int submeshCount = flatSubs.Length;
                var validFacesPerSubmesh = submeshCount > 0 ? new int[submeshCount] : Array.Empty<int>();
                meshDiag.Submeshes = new List<SubmeshDiagnosticInfo>(submeshCount);

                for (int subIdx = 0; subIdx < submeshCount; subIdx++)
                {
                    var fs = flatSubs[subIdx];
                    int rawFaceCount = fs.IndexCount / 3;
                    int end = Math.Min(fs.IndexOffset + rawFaceCount * 3, flatIndices.Length);
                    int actualRawFaces = end > fs.IndexOffset ? (end - fs.IndexOffset) / 3 : 0;
                    int baseVertex = fs.BaseVertex;
                    int validSubFaces = 0;

                    var subDiag = new SubmeshDiagnosticInfo
                    {
                        Index = subIdx,
                        BaseVertex = baseVertex,
                        Material = fs.Material ?? "<none>",
                        IndexCount = actualRawFaces * 3,
                        RawFaceCount = actualRawFaces
                    };

                    for (int idx = fs.IndexOffset; idx + 2 < end; idx += 3)
                    {
                        if (!TryResolveTriangleIndices(flatIndices[idx], flatIndices[idx + 1], flatIndices[idx + 2], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                        {
                            skippedFaces++;
                            continue;
                        }

                        validSubFaces++;
                        totalValidFaces++;
                        meshDiag.PolygonCount++;
                        UpdateDiagnosticBounds(subDiag, meshDiag, i0, i1, i2);
                    }

                    validFacesPerSubmesh[subIdx] = validSubFaces;
                    FinalizeSubmeshDiagnostic(subDiag);
                    meshDiag.Submeshes.Add(subDiag);
                }

                meshDiag.SkippedFaces = skippedFaces;
                _meshDiagnostics.Add(meshDiag);
                if (skippedFaces > 0)
                    Logger.Warning($"Mesh '{mesh.Path}' skipped {skippedFaces} FBX faces because their vertex indices were outside the exported vertex buffer.");

                return new MeshFaceSummary(submeshCount, validFacesPerSubmesh, totalValidFaces);
            }
            else
            {
                var submeshList = mesh.SubmeshList;
                int submeshCount = submeshList?.Count ?? 0;
                var validFacesPerSubmesh = submeshCount > 0 ? new int[submeshCount] : Array.Empty<int>();
                meshDiag.Submeshes = new List<SubmeshDiagnosticInfo>(submeshCount);

                for (int subIdx = 0; submeshList != null && subIdx < submeshCount; subIdx++)
                {
                    var sub = submeshList[subIdx];
                    var faceList = sub.FaceList;
                    int subFaceCount = faceList?.Count ?? 0;
                    int baseVertex = sub.BaseVertex;
                    int validSubFaces = 0;

                    var subDiag = new SubmeshDiagnosticInfo
                    {
                        Index = subIdx,
                        BaseVertex = baseVertex,
                        Material = sub.Material ?? "<none>",
                        IndexCount = subFaceCount * 3,
                        RawFaceCount = subFaceCount
                    };

                    for (int f = 0; faceList != null && f < subFaceCount; f++)
                    {
                        if (!TryResolveFaceIndices(faceList[f], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                        {
                            skippedFaces++;
                            continue;
                        }

                        validSubFaces++;
                        totalValidFaces++;
                        meshDiag.PolygonCount++;
                        UpdateDiagnosticBounds(subDiag, meshDiag, i0, i1, i2);
                    }

                    validFacesPerSubmesh[subIdx] = validSubFaces;
                    FinalizeSubmeshDiagnostic(subDiag);
                    meshDiag.Submeshes.Add(subDiag);
                }

                meshDiag.SkippedFaces = skippedFaces;
                _meshDiagnostics.Add(meshDiag);
                if (skippedFaces > 0)
                    Logger.Warning($"Mesh '{mesh.Path}' skipped {skippedFaces} FBX faces because their vertex indices were outside the exported vertex buffer.");

                return new MeshFaceSummary(submeshCount, validFacesPerSubmesh, totalValidFaces);
            }
        }

        private static void UpdateDiagnosticBounds(SubmeshDiagnosticInfo subDiag, MeshDiagnosticInfo meshDiag, int i0, int i1, int i2)
        {
            if (i0 < subDiag.MinIndex) subDiag.MinIndex = i0;
            if (i1 < subDiag.MinIndex) subDiag.MinIndex = i1;
            if (i2 < subDiag.MinIndex) subDiag.MinIndex = i2;

            if (i0 > subDiag.MaxIndex) subDiag.MaxIndex = i0;
            if (i1 > subDiag.MaxIndex) subDiag.MaxIndex = i1;
            if (i2 > subDiag.MaxIndex) subDiag.MaxIndex = i2;

            if (i0 < meshDiag.MinIndex) meshDiag.MinIndex = i0;
            if (i1 < meshDiag.MinIndex) meshDiag.MinIndex = i1;
            if (i2 < meshDiag.MinIndex) meshDiag.MinIndex = i2;

            if (i0 > meshDiag.MaxIndex) meshDiag.MaxIndex = i0;
            if (i1 > meshDiag.MaxIndex) meshDiag.MaxIndex = i1;
            if (i2 > meshDiag.MaxIndex) meshDiag.MaxIndex = i2;
        }

        private static void FinalizeSubmeshDiagnostic(SubmeshDiagnosticInfo subDiag)
        {
            if (subDiag.MaxIndex >= subDiag.MinIndex)
            {
                subDiag.FirstVertex = subDiag.MinIndex;
                subDiag.VertexCount = subDiag.MaxIndex - subDiag.MinIndex + 1;
            }
            else
            {
                subDiag.FirstVertex = 0;
                subDiag.VertexCount = 0;
            }
        }

        private static void StreamPolygonVertexIndex(FbxStreamWriter w, ImportedMesh mesh, ImportedFlatMeshData? flatData, int vertexCount, int validFaceCount)
        {
            using var arr = w.BeginArrayNode("PolygonVertexIndex", 'i', 4, validFaceCount * 3);
            if (validFaceCount == 0)
                return;

            if (flatData != null)
            {
                var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                var flatIndices = flatData.Indices ?? Array.Empty<int>();
                for (int s = 0; s < flatSubs.Length; s++)
                {
                    var fs = flatSubs[s];
                    int rawFaces = fs.IndexCount / 3;
                    int end = Math.Min(fs.IndexOffset + rawFaces * 3, flatIndices.Length);
                    int baseVertex = fs.BaseVertex;
                    for (int idx = fs.IndexOffset; idx + 2 < end; idx += 3)
                    {
                        if (!TryResolveTriangleIndices(flatIndices[idx], flatIndices[idx + 1], flatIndices[idx + 2], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                            continue;

                        arr.WriteInt(i0);
                        arr.WriteInt(i1);
                        arr.WriteInt(~i2);
                    }
                }
            }
            else
            {
                var submeshList = mesh.SubmeshList;
                for (int s = 0; submeshList != null && s < submeshList.Count; s++)
                {
                    var sub = submeshList[s];
                    var faceList = sub.FaceList;
                    int baseVertex = sub.BaseVertex;
                    for (int f = 0; faceList != null && f < faceList.Count; f++)
                    {
                        if (!TryResolveFaceIndices(faceList[f], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                            continue;

                        arr.WriteInt(i0);
                        arr.WriteInt(i1);
                        arr.WriteInt(~i2);
                    }
                }
            }
        }

        private static bool TryResolveFaceIndices(ImportedFace? face, int baseVertex, int vertexCount, out int index0, out int index1, out int index2)
        {
            index0 = index1 = index2 = 0;
            if (face?.VertexIndices == null || face.VertexIndices.Length < 3)
                return false;

            return TryResolveTriangleIndices(face.VertexIndices[0], face.VertexIndices[1], face.VertexIndices[2], baseVertex, vertexCount, out index0, out index1, out index2);
        }

        private static bool TryResolveTriangleIndices(int raw0, int raw1, int raw2, int baseVertex, int vertexCount, out int index0, out int index1, out int index2)
        {
            index0 = raw0 + baseVertex;
            index1 = raw1 + baseVertex;
            index2 = raw2 + baseVertex;
            if (IsValidIndex(index0, vertexCount) && IsValidIndex(index1, vertexCount) && IsValidIndex(index2, vertexCount))
                return true;

            index0 = raw0;
            index1 = raw1;
            index2 = raw2;
            return IsValidIndex(index0, vertexCount) && IsValidIndex(index1, vertexCount) && IsValidIndex(index2, vertexCount);
        }

        private static bool IsValidIndex(int index, int vertexCount)
        {
            return (uint)index < (uint)vertexCount;
        }

        private static void StreamLayerElementNormal(FbxStreamWriter w, ImportedMesh mesh, ImportedFlatMeshData? flatData, List<ImportedVertex>? legacyVerts, int vertexCount, int validFaceCount)
        {
            w.BeginNode("LayerElementNormal", 0);
            w.WriteLeafNode("Version", 101);
            w.WriteLeafNode("Name", "");
            w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
            w.WriteLeafNode("ReferenceInformationType", "Direct");

            using (var arr = w.BeginArrayNode("Normals", 'd', 8, validFaceCount * 9))
            {
                if (validFaceCount > 0)
                {
                    if (flatData != null)
                    {
                        var normals = flatData.Normals;
                        int normalLen = normals?.Length ?? 0;
                        var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                        var flatIndices = flatData.Indices ?? Array.Empty<int>();
                        for (int s = 0; s < flatSubs.Length; s++)
                        {
                            var fs = flatSubs[s];
                            int rawFaces = fs.IndexCount / 3;
                            int end = Math.Min(fs.IndexOffset + rawFaces * 3, flatIndices.Length);
                            int baseVertex = fs.BaseVertex;
                            for (int idx = fs.IndexOffset; idx + 2 < end; idx += 3)
                            {
                                if (!TryResolveTriangleIndices(flatIndices[idx], flatIndices[idx + 1], flatIndices[idx + 2], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                arr.WriteFlatVec3(normals, normalLen, i0);
                                arr.WriteFlatVec3(normals, normalLen, i1);
                                arr.WriteFlatVec3(normals, normalLen, i2);
                            }
                        }
                    }
                    else
                    {
                        var verts = legacyVerts!;
                        var submeshList = mesh.SubmeshList;
                        for (int s = 0; submeshList != null && s < submeshList.Count; s++)
                        {
                            var sub = submeshList[s];
                            var faceList = sub.FaceList;
                            int baseVertex = sub.BaseVertex;
                            for (int f = 0; faceList != null && f < faceList.Count; f++)
                            {
                                if (!TryResolveFaceIndices(faceList[f], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                arr.WriteLegacyVec3(verts[i0].Normal);
                                arr.WriteLegacyVec3(verts[i1].Normal);
                                arr.WriteLegacyVec3(verts[i2].Normal);
                            }
                        }
                    }
                }
            }

            w.EndNode(); // LayerElementNormal
        }

        private static void StreamLayerElementUV(FbxStreamWriter w, ImportedMesh mesh, ImportedFlatMeshData? flatData, List<ImportedVertex>? legacyVerts, int uvIndex, int vertexCount, int validFaceCount)
        {
            w.BeginNode("LayerElementUV", uvIndex);
            w.WriteLeafNode("Version", 101);
            w.WriteLeafNode("Name", uvIndex == 0 ? "UVMap" : $"UVMap_{uvIndex}");
            w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
            w.WriteLeafNode("ReferenceInformationType", "IndexToDirect");

            using (var uvArr = w.BeginArrayNode("UV", 'd', 8, vertexCount * 2))
            {
                if (flatData != null)
                {
                    float[]? ch = (flatData.Uvs != null && uvIndex < flatData.Uvs.Length) ? flatData.Uvs[uvIndex] : null;
                    int chLen = ch?.Length ?? 0;
                    for (int i = 0; i < vertexCount; i++)
                    {
                        int off = i * 2;
                        if (ch != null && off + 1 < chLen)
                        {
                            uvArr.WriteDouble(SanitizeFinite(ch[off]));
                            uvArr.WriteDouble(SanitizeFinite(ch[off + 1]));
                        }
                        else
                        {
                            uvArr.WriteDouble(0.0);
                            uvArr.WriteDouble(0.0);
                        }
                    }
                }
                else
                {
                    var verts = legacyVerts!;
                    for (int i = 0; i < vertexCount; i++)
                    {
                        var uvChannels = verts[i].UV;
                        if (uvChannels != null && uvIndex < uvChannels.Length && uvChannels[uvIndex] != null && uvChannels[uvIndex].Length >= 2)
                        {
                            uvArr.WriteDouble(SanitizeFinite(uvChannels[uvIndex][0]));
                            uvArr.WriteDouble(SanitizeFinite(uvChannels[uvIndex][1]));
                        }
                        else
                        {
                            uvArr.WriteDouble(0.0);
                            uvArr.WriteDouble(0.0);
                        }
                    }
                }
            }

            using (var idxArr = w.BeginArrayNode("UVIndex", 'i', 4, validFaceCount * 3))
            {
                if (validFaceCount > 0)
                {
                    if (flatData != null)
                    {
                        var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                        var flatIndices = flatData.Indices ?? Array.Empty<int>();
                        for (int s = 0; s < flatSubs.Length; s++)
                        {
                            var fs = flatSubs[s];
                            int rawFaces = fs.IndexCount / 3;
                            int end = Math.Min(fs.IndexOffset + rawFaces * 3, flatIndices.Length);
                            int baseVertex = fs.BaseVertex;
                            for (int idx = fs.IndexOffset; idx + 2 < end; idx += 3)
                            {
                                if (!TryResolveTriangleIndices(flatIndices[idx], flatIndices[idx + 1], flatIndices[idx + 2], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                idxArr.WriteInt(i0);
                                idxArr.WriteInt(i1);
                                idxArr.WriteInt(i2);
                            }
                        }
                    }
                    else
                    {
                        var submeshList = mesh.SubmeshList;
                        for (int s = 0; submeshList != null && s < submeshList.Count; s++)
                        {
                            var sub = submeshList[s];
                            var faceList = sub.FaceList;
                            int baseVertex = sub.BaseVertex;
                            for (int f = 0; faceList != null && f < faceList.Count; f++)
                            {
                                if (!TryResolveFaceIndices(faceList[f], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                idxArr.WriteInt(i0);
                                idxArr.WriteInt(i1);
                                idxArr.WriteInt(i2);
                            }
                        }
                    }
                }
            }

            w.EndNode(); // LayerElementUV
        }

        private static void StreamLayerElementTangent(FbxStreamWriter w, ImportedMesh mesh, ImportedFlatMeshData? flatData, List<ImportedVertex>? legacyVerts, int vertexCount, int validFaceCount)
        {
            w.BeginNode("LayerElementTangent", 0);
            w.WriteLeafNode("Version", 101);
            w.WriteLeafNode("Name", "");
            w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
            w.WriteLeafNode("ReferenceInformationType", "Direct");

            using (var arr = w.BeginArrayNode("Tangents", 'd', 8, validFaceCount * 9))
            {
                if (validFaceCount > 0)
                {
                    if (flatData != null)
                    {
                        var tangents = flatData.Tangents;
                        int tanLen = tangents?.Length ?? 0;
                        var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                        var flatIndices = flatData.Indices ?? Array.Empty<int>();
                        for (int s = 0; s < flatSubs.Length; s++)
                        {
                            var fs = flatSubs[s];
                            int rawFaces = fs.IndexCount / 3;
                            int end = Math.Min(fs.IndexOffset + rawFaces * 3, flatIndices.Length);
                            int baseVertex = fs.BaseVertex;
                            for (int idx = fs.IndexOffset; idx + 2 < end; idx += 3)
                            {
                                if (!TryResolveTriangleIndices(flatIndices[idx], flatIndices[idx + 1], flatIndices[idx + 2], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                arr.WriteFlatTangentXyz(tangents, tanLen, i0);
                                arr.WriteFlatTangentXyz(tangents, tanLen, i1);
                                arr.WriteFlatTangentXyz(tangents, tanLen, i2);
                            }
                        }
                    }
                    else
                    {
                        var verts = legacyVerts!;
                        var submeshList = mesh.SubmeshList;
                        for (int s = 0; submeshList != null && s < submeshList.Count; s++)
                        {
                            var sub = submeshList[s];
                            var faceList = sub.FaceList;
                            int baseVertex = sub.BaseVertex;
                            for (int f = 0; faceList != null && f < faceList.Count; f++)
                            {
                                if (!TryResolveFaceIndices(faceList[f], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                arr.WriteLegacyTangentXyz(verts[i0].Tangent);
                                arr.WriteLegacyTangentXyz(verts[i1].Tangent);
                                arr.WriteLegacyTangentXyz(verts[i2].Tangent);
                            }
                        }
                    }
                }
            }

            w.EndNode(); // LayerElementTangent
        }

        private static void StreamLayerElementBinormal(FbxStreamWriter w, ImportedMesh mesh, ImportedFlatMeshData? flatData, List<ImportedVertex>? legacyVerts, int vertexCount, int validFaceCount)
        {
            w.BeginNode("LayerElementBinormal", 0);
            w.WriteLeafNode("Version", 101);
            w.WriteLeafNode("Name", "");
            w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
            w.WriteLeafNode("ReferenceInformationType", "Direct");

            using (var arr = w.BeginArrayNode("Binormals", 'd', 8, validFaceCount * 9))
            {
                if (validFaceCount > 0)
                {
                    if (flatData != null)
                    {
                        var normals = flatData.Normals;
                        int normLen = normals?.Length ?? 0;
                        var tangents = flatData.Tangents;
                        int tanLen = tangents?.Length ?? 0;
                        var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                        var flatIndices = flatData.Indices ?? Array.Empty<int>();
                        for (int s = 0; s < flatSubs.Length; s++)
                        {
                            var fs = flatSubs[s];
                            int rawFaces = fs.IndexCount / 3;
                            int end = Math.Min(fs.IndexOffset + rawFaces * 3, flatIndices.Length);
                            int baseVertex = fs.BaseVertex;
                            for (int idx = fs.IndexOffset; idx + 2 < end; idx += 3)
                            {
                                if (!TryResolveTriangleIndices(flatIndices[idx], flatIndices[idx + 1], flatIndices[idx + 2], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                arr.WriteFlatBinormal(normals, normLen, tangents, tanLen, i0);
                                arr.WriteFlatBinormal(normals, normLen, tangents, tanLen, i1);
                                arr.WriteFlatBinormal(normals, normLen, tangents, tanLen, i2);
                            }
                        }
                    }
                    else
                    {
                        var verts = legacyVerts!;
                        var submeshList = mesh.SubmeshList;
                        for (int s = 0; submeshList != null && s < submeshList.Count; s++)
                        {
                            var sub = submeshList[s];
                            var faceList = sub.FaceList;
                            int baseVertex = sub.BaseVertex;
                            for (int f = 0; faceList != null && f < faceList.Count; f++)
                            {
                                if (!TryResolveFaceIndices(faceList[f], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                arr.WriteLegacyBinormal(verts[i0]);
                                arr.WriteLegacyBinormal(verts[i1]);
                                arr.WriteLegacyBinormal(verts[i2]);
                            }
                        }
                    }
                }
            }

            w.EndNode(); // LayerElementBinormal
        }

        private static void StreamLayerElementColor(FbxStreamWriter w, ImportedMesh mesh, ImportedFlatMeshData? flatData, List<ImportedVertex>? legacyVerts, int vertexCount, int validFaceCount)
        {
            w.BeginNode("LayerElementColor", 0);
            w.WriteLeafNode("Version", 101);
            w.WriteLeafNode("Name", "");
            w.WriteLeafNode("MappingInformationType", "ByPolygonVertex");
            w.WriteLeafNode("ReferenceInformationType", "Direct");

            using (var arr = w.BeginArrayNode("Colors", 'd', 8, validFaceCount * 12))
            {
                if (validFaceCount > 0)
                {
                    if (flatData != null)
                    {
                        var colors = flatData.Colors;
                        int colLen = colors?.Length ?? 0;
                        var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                        var flatIndices = flatData.Indices ?? Array.Empty<int>();
                        for (int s = 0; s < flatSubs.Length; s++)
                        {
                            var fs = flatSubs[s];
                            int rawFaces = fs.IndexCount / 3;
                            int end = Math.Min(fs.IndexOffset + rawFaces * 3, flatIndices.Length);
                            int baseVertex = fs.BaseVertex;
                            for (int idx = fs.IndexOffset; idx + 2 < end; idx += 3)
                            {
                                if (!TryResolveTriangleIndices(flatIndices[idx], flatIndices[idx + 1], flatIndices[idx + 2], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                arr.WriteFlatColor(colors, colLen, i0);
                                arr.WriteFlatColor(colors, colLen, i1);
                                arr.WriteFlatColor(colors, colLen, i2);
                            }
                        }
                    }
                    else
                    {
                        var verts = legacyVerts!;
                        var submeshList = mesh.SubmeshList;
                        for (int s = 0; submeshList != null && s < submeshList.Count; s++)
                        {
                            var sub = submeshList[s];
                            var faceList = sub.FaceList;
                            int baseVertex = sub.BaseVertex;
                            for (int f = 0; faceList != null && f < faceList.Count; f++)
                            {
                                if (!TryResolveFaceIndices(faceList[f], baseVertex, vertexCount, out int i0, out int i1, out int i2))
                                    continue;

                                arr.WriteLegacyColor(verts[i0].Color);
                                arr.WriteLegacyColor(verts[i1].Color);
                                arr.WriteLegacyColor(verts[i2].Color);
                            }
                        }
                    }
                }
            }

            w.EndNode(); // LayerElementColor
        }

        private static void StreamLayerElementMaterial(FbxStreamWriter w, ImportedMesh mesh, ImportedFlatMeshData? flatData, List<string> materialOrder, int[] validFacesPerSubmesh, int validFaceCount)
        {
            w.BeginNode("LayerElementMaterial", 0);
            w.WriteLeafNode("Version", 101);
            w.WriteLeafNode("Name", "");
            w.WriteLeafNode("MappingInformationType", "ByPolygon");
            w.WriteLeafNode("ReferenceInformationType", "IndexToDirect");

            var materialIndexByName = new Dictionary<string, int>(materialOrder.Count);
            for (var i = 0; i < materialOrder.Count; i++)
                materialIndexByName[materialOrder[i]] = i;

            using (var arr = w.BeginArrayNode("Materials", 'i', 4, validFaceCount))
            {
                if (flatData != null)
                {
                    var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                    for (int subIdx = 0; subIdx < flatSubs.Length; subIdx++)
                    {
                        var matName = flatSubs[subIdx].Material;
                        int materialIndex = (!string.IsNullOrEmpty(matName) && materialIndexByName.TryGetValue(matName, out int idx)) ? idx : 0;
                        int subValidFaces = validFacesPerSubmesh[subIdx];
                        for (int f = 0; f < subValidFaces; f++)
                            arr.WriteInt(materialIndex);
                    }
                }
                else
                {
                    var submeshList = mesh.SubmeshList;
                    for (int subIdx = 0; subIdx < submeshList.Count; subIdx++)
                    {
                        var matName = submeshList[subIdx].Material;
                        int materialIndex = (!string.IsNullOrEmpty(matName) && materialIndexByName.TryGetValue(matName, out int idx)) ? idx : 0;
                        int subValidFaces = validFacesPerSubmesh[subIdx];
                        for (int f = 0; f < subValidFaces; f++)
                            arr.WriteInt(materialIndex);
                    }
                }
            }

            w.EndNode(); // LayerElementMaterial
        }

        private static void StreamLayer(FbxStreamWriter w, ImportedMesh mesh, bool hasSubmeshes)
        {
            w.BeginNode("Layer", 0);
            w.WriteLeafNode("Version", 100);

            if (mesh.hasNormal)
                WriteLayerRef(w, "LayerElementNormal");
            if (mesh.hasUV != null && mesh.hasUV.Length > 0 && mesh.hasUV[0])
                WriteLayerRef(w, "LayerElementUV", 0);
            if (mesh.hasTangent)
            {
                WriteLayerRef(w, "LayerElementTangent");
                WriteLayerRef(w, "LayerElementBinormal");
            }
            if (mesh.hasColor)
                WriteLayerRef(w, "LayerElementColor");
            if (hasSubmeshes)
                WriteLayerRef(w, "LayerElementMaterial");

            w.EndNode(); // Layer 0

            if (mesh.hasUV != null)
            {
                for (int uvIndex = 1; uvIndex < mesh.hasUV.Length; uvIndex++)
                {
                    if (mesh.hasUV[uvIndex])
                    {
                        w.BeginNode("Layer", uvIndex);
                        w.WriteLeafNode("Version", 100);
                        WriteLayerRef(w, "LayerElementUV", uvIndex);
                        w.EndNode();
                    }
                }
            }
        }

        private static void WriteLayerRef(FbxStreamWriter w, string typeName, int index = 0)
        {
            w.BeginNode("LayerElement");
            w.WriteLeafNode("Type", typeName);
            w.WriteLeafNode("TypedIndex", index);
            w.EndNode();
        }

        private void ConnectMaterialsToModel(List<string>? materialOrder, long modelId, IImported convert)
        {
            if (modelId == 0 || convert.MaterialList == null || materialOrder == null)
                return;

            for (int i = 0; i < materialOrder.Count; i++)
            {
                if (_materialIdMap.TryGetValue(materialOrder[i], out var matId))
                    Connect(matId, modelId);
            }
        }

        private static List<string> GetMeshMaterialOrder(ImportedMesh mesh, ImportedFlatMeshData? flatData)
        {
            if (flatData != null)
            {
                var flatSubs = flatData.Submeshes ?? Array.Empty<ImportedFlatSubmesh>();
                var materials = new List<string>(flatSubs.Length);
                var seen = new HashSet<string>();
                for (int i = 0; i < flatSubs.Length; i++)
                {
                    var matName = flatSubs[i].Material;
                    if (string.IsNullOrEmpty(matName) || !seen.Add(matName))
                        continue;

                    materials.Add(matName);
                }
                return materials;
            }

            var submeshList = mesh.SubmeshList;
            var legacyMaterials = new List<string>(submeshList.Count);
            var legacySeen = new HashSet<string>();
            for (int i = 0; i < submeshList.Count; i++)
            {
                var matName = submeshList[i].Material;
                if (string.IsNullOrEmpty(matName) || !legacySeen.Add(matName))
                    continue;

                legacyMaterials.Add(matName);
            }
            return legacyMaterials;
        }

        /// <summary>
        /// Computes the exact active bone mask matching <see cref="ExportSkin"/> so Unity scene/prefab
        /// SkinnedMeshRenderer m_Bones arrays align 1:1 with the bindposes written into the exported FBX mesh.
        /// </summary>
        public static bool[] ComputeActiveSkinBoneMask(Mesh? mesh, int boneCount)
        {
            if (boneCount <= 0)
            {
                return Array.Empty<bool>();
            }

            var active = new bool[boneCount];
            if (mesh?.m_Skin == null || mesh.m_Skin.Length == 0)
            {
                return active;
            }

            var skin = mesh.m_Skin;
            for (int v = 0; v < skin.Length; v++)
            {
                var inf = skin[v];
                var boneIndices = inf?.boneIndex;
                var weights = inf?.weight;
                if (boneIndices == null || weights == null)
                {
                    continue;
                }

                int slots = Math.Min(boneIndices.Length, weights.Length);
                for (int w = 0; w < slots; w++)
                {
                    float weight = weights[w];
                    int bIdx = boneIndices[w];
                    if (weight > 0f && float.IsFinite(weight) && (uint)bIdx < (uint)boneCount)
                    {
                        active[bIdx] = true;
                    }
                }
            }

            return active;
        }

        private void ExportSkin(
            ImportedMesh mesh,
            ImportedFlatMeshData? flatData,
            List<ImportedVertex>? legacyVerts,
            int vertexCount,
            long geoId,
            long meshModelId,
            System.Numerics.Matrix4x4 meshBindMatrix)
        {
            var skinId = GenId();
            _exportedSkinCount++;
            var w = _objectsWriter!;
            BeginObjectNode("Deformer", skinId, FormatObjectName("Skin", "Deformer"), "Skin");
            w.WriteLeafNode("Version", 101);
            w.WriteLeafNode("Link_DeformAcuracy", 50.0);
            w.EndNode(); // Skin Deformer
            Connect(skinId, geoId);

            if (meshModelId != 0)
            {
                _bindPoseMatrixByModelId[meshModelId] = meshBindMatrix;
            }

            var boneList = mesh.BoneList;
            if (boneList == null || boneList.Count == 0)
                return;

            int boneCount = boneList.Count;
            var influenceCounts = ArrayPool<int>.Shared.Rent(boneCount);
            var boneOffsets = ArrayPool<int>.Shared.Rent(boneCount);
            var writeCursor = ArrayPool<int>.Shared.Rent(boneCount);
            int[]? allIndices = null;
            double[]? allWeights = null;

            try
            {
                Array.Clear(influenceCounts, 0, boneCount);

                // Single-pass count per bone with per-vertex duplicate bone slot deduplication and no 4-weight cap.
                if (flatData == null && legacyVerts != null)
                {
                    for (int v = 0; v < vertexCount; v++)
                    {
                        var vert = legacyVerts[v];
                        var boneIndices = vert.BoneIndices;
                        var weights = vert.Weights;
                        if (boneIndices == null || weights == null) continue;
                        int weightSlots = boneIndices.Length < weights.Length ? boneIndices.Length : weights.Length;
                        for (int wi = 0; wi < weightSlots; wi++)
                        {
                            float weight = weights[wi];
                            if (weight > 0f && !float.IsNaN(weight) && !float.IsInfinity(weight))
                            {
                                int bIdx = boneIndices[wi];
                                if ((uint)bIdx < (uint)boneCount && boneList[bIdx].Path != null)
                                {
                                    bool duplicate = false;
                                    for (int p = 0; p < wi; p++)
                                    {
                                        if (boneIndices[p] == bIdx && weights[p] > 0f && !float.IsNaN(weights[p]) && !float.IsInfinity(weights[p]))
                                        {
                                            duplicate = true;
                                            break;
                                        }
                                    }
                                    if (!duplicate)
                                    {
                                        influenceCounts[bIdx]++;
                                    }
                                }
                            }
                        }
                    }
                }

                int totalInfluences = 0;
                for (int b = 0; b < boneCount; b++)
                {
                    boneOffsets[b] = totalInfluences;
                    writeCursor[b] = totalInfluences;
                    totalInfluences += influenceCounts[b];
                }

                if (totalInfluences > 0 && flatData == null && legacyVerts != null)
                {
                    allIndices = ArrayPool<int>.Shared.Rent(totalInfluences);
                    allWeights = ArrayPool<double>.Shared.Rent(totalInfluences);

                    for (int v = 0; v < vertexCount; v++)
                    {
                        var vert = legacyVerts[v];
                        var boneIndices = vert.BoneIndices;
                        var weights = vert.Weights;
                        if (boneIndices == null || weights == null) continue;
                        int weightSlots = boneIndices.Length < weights.Length ? boneIndices.Length : weights.Length;
                        for (int wi = 0; wi < weightSlots; wi++)
                        {
                            float weight = weights[wi];
                            if (weight > 0f && !float.IsNaN(weight) && !float.IsInfinity(weight))
                            {
                                int bIdx = boneIndices[wi];
                                if ((uint)bIdx < (uint)boneCount && influenceCounts[bIdx] > 0)
                                {
                                    bool duplicate = false;
                                    for (int p = 0; p < wi; p++)
                                    {
                                        if (boneIndices[p] == bIdx && weights[p] > 0f && !float.IsNaN(weights[p]) && !float.IsInfinity(weights[p]))
                                        {
                                            duplicate = true;
                                            break;
                                        }
                                    }
                                    if (duplicate)
                                        continue;

                                    double totalWeight = weight;
                                    for (int p = wi + 1; p < weightSlots; p++)
                                    {
                                        if (boneIndices[p] == bIdx && weights[p] > 0f && !float.IsNaN(weights[p]) && !float.IsInfinity(weights[p]))
                                        {
                                            totalWeight += weights[p];
                                        }
                                    }

                                    int pos = writeCursor[bIdx]++;
                                    allIndices[pos] = v;
                                    allWeights[pos] = totalWeight;
                                }
                            }
                        }
                    }
                }

                Span<double> mat16 = stackalloc double[16];
                for (int boneIdx = 0; boneIdx < boneCount; boneIdx++)
                {
                    var bone = boneList[boneIdx];
                    if (bone.Path == null)
                        continue;

                    var linkMatrix = GetBindPoseLinkMatrix(meshBindMatrix, bone);
                    if (TryGetFrameId(bone.Path, out var boneModelId))
                    {
                        _bindPoseMatrixByModelId[boneModelId] = linkMatrix;
                    }

                    _candidateClusterCount++;

                    int count = influenceCounts[boneIdx];
                    if (count == 0)
                    {
                        _omittedClusterCount++;
                        Logger.Verbose($"Omitted zero-weight skin cluster for mesh '{mesh.Path}' and bone '{bone.Path}'.");
                        continue;
                    }

                    var clusterId = GenId();
                    _exportedClusterCount++;
                    BeginObjectNode("Deformer", clusterId, FormatObjectName(bone.Path, "SubDeformer"), "Cluster");
                    w.WriteLeafNode("Version", 100);
                    w.WriteLeafNode("Mode", "Total1");
                    w.WriteLeafNode("UserData", "");

                    int startOff = boneOffsets[boneIdx];
                    w.WriteIntArrayNode("Indexes", allIndices.AsSpan(startOff, count));
                    w.WriteDoubleArrayNode("Weights", allWeights.AsSpan(startOff, count));

                    FillFbxMatrix(UnityBindPoseToNumerics(bone.Matrix), mat16);
                    w.WriteDoubleArrayNode("Transform", mat16);

                    FillFbxMatrix(linkMatrix, mat16);
                    w.WriteDoubleArrayNode("TransformLink", mat16);

                    if (TryGetArmatureAssociateGlobalMatrix(bone.Path, out var associateMatrix))
                    {
                        FillFbxMatrix(associateMatrix, mat16);
                        w.WriteDoubleArrayNode("TransformAssociateModel", mat16);
                    }

                    w.EndNode(); // Cluster Deformer
                    Connect(clusterId, skinId);

                    if (boneModelId != 0)
                        Connect(boneModelId, clusterId);
                }
            }
            finally
            {
                if (allIndices != null) ArrayPool<int>.Shared.Return(allIndices);
                if (allWeights != null) ArrayPool<double>.Shared.Return(allWeights);
                ArrayPool<int>.Shared.Return(influenceCounts);
                ArrayPool<int>.Shared.Return(boneOffsets);
                ArrayPool<int>.Shared.Return(writeCursor);
            }
        }

        private void ExportMaterial(ImportedMaterial mat)
        {
            var id = GenId();
            _exportedMaterialCount++;
            _materialIdMap[mat.Name] = id;

            var w = _objectsWriter!;
            BeginObjectNode("Material", id, FormatObjectName(mat.Name, "Material"), "");
            w.WriteLeafNode("Version", 102);
            w.WriteLeafNode("ShadingModel", "Phong");

            w.BeginNode("Properties70");
            WriteColorP(w, "DiffuseColor", mat.Diffuse);
            WriteColorP(w, "AmbientColor", mat.Ambient);
            WriteColorP(w, "EmissiveColor", mat.Emissive);
            WriteColorP(w, "SpecularColor", mat.Specular);
            w.WriteP("Shininess", "Number", "", "A", SanitizeDouble(SanitizeFinite(mat.Shininess)));
            w.WriteP("TransparencyFactor", "Number", "", "A", SanitizeDouble(SanitizeFinite(mat.Transparency)));
            w.EndNode(); // Properties70
            w.EndNode(); // Material

            ExportMaterialTextures(mat, id);
        }

        private void ExportMaterialTextures(ImportedMaterial mat, long materialId)
        {
            if (mat.Textures == null)
                return;

            bool hasExplicitDiffuse = false;
            for (int i = 0; i < mat.Textures.Count; i++)
            {
                if (!string.IsNullOrEmpty(mat.Textures[i].Name) && mat.Textures[i].Dest == 0)
                {
                    hasExplicitDiffuse = true;
                    break;
                }
            }

            var usedSlots = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < mat.Textures.Count; i++)
            {
                var matTex = mat.Textures[i];
                if (string.IsNullOrEmpty(matTex.Name))
                    continue;

                _sourceTextureMap.TryGetValue(matTex.Name, out var texture);
                long textureId = ExportTexture(matTex.Name, texture, matTex.Offset, matTex.Scale);

                string slotName = GetMaterialTextureProperty(matTex.Dest);
                if (matTex.Dest < 0)
                {
                    if (!hasExplicitDiffuse && !usedSlots.Contains("DiffuseColor"))
                    {
                        slotName = "DiffuseColor";
                    }
                    else
                    {
                        slotName = PickUnusedMaterialSlot(usedSlots);
                    }
                }
                else if (usedSlots.Contains(slotName))
                {
                    slotName = PickUnusedMaterialSlot(usedSlots);
                }

                usedSlots.Add(slotName);
                ConnectProperty(textureId, materialId, slotName);
            }
        }

        private static string PickUnusedMaterialSlot(HashSet<string> usedSlots)
        {
            for (int i = 0; i < FallbackMaterialTextureSlots.Length; i++)
            {
                if (!usedSlots.Contains(FallbackMaterialTextureSlots[i]))
                {
                    return FallbackMaterialTextureSlots[i];
                }
            }

            return "DiffuseFactor";
        }

        private void BuildSourceTextureMap(List<ImportedTexture>? textureList)
        {
            _sourceTextureMap.Clear();
            if (textureList == null)
                return;

            for (int i = 0; i < textureList.Count; i++)
            {
                var tex = textureList[i];
                if (tex != null && !string.IsNullOrEmpty(tex.Name) && !_sourceTextureMap.ContainsKey(tex.Name))
                {
                    _sourceTextureMap[tex.Name] = tex;
                }
            }
        }

        private void BuildFrameLookupMaps(ImportedFrame? rootFrame)
        {
            _frameByPathMap.Clear();
            _frameUniqueLeafMap.Clear();
            _frameUniqueSuffixMap.Clear();

            if (rootFrame == null)
                return;

            var visited = new HashSet<ImportedFrame>();
            var stack = new Stack<ImportedFrame>();
            stack.Push(rootFrame);

            while (stack.Count > 0)
            {
                var frame = stack.Pop();
                if (frame == null || !visited.Add(frame))
                    continue;

                var normalizedPath = NormalizeFramePath(frame.Path);
                if (!string.IsNullOrEmpty(normalizedPath))
                {
                    if (!_frameByPathMap.ContainsKey(normalizedPath))
                        _frameByPathMap[normalizedPath] = frame;

                    // Register all slash-separated suffixes for O(1) unique suffix lookup
                    int slashIdx = normalizedPath.IndexOf('/');
                    while (slashIdx >= 0 && slashIdx + 1 < normalizedPath.Length)
                    {
                        var suffix = normalizedPath.Substring(slashIdx + 1);
                        if (_frameUniqueSuffixMap.TryGetValue(suffix, out var existing))
                        {
                            if (existing != null && !string.Equals(existing, normalizedPath, StringComparison.Ordinal))
                                _frameUniqueSuffixMap[suffix] = null; // ambiguous
                        }
                        else
                        {
                            _frameUniqueSuffixMap[suffix] = normalizedPath;
                        }
                        slashIdx = normalizedPath.IndexOf('/', slashIdx + 1);
                    }
                }

                if (!string.IsNullOrEmpty(frame.Name))
                {
                    if (_frameUniqueLeafMap.TryGetValue(frame.Name, out var existingLeaf))
                    {
                        if (existingLeaf != null && !ReferenceEquals(existingLeaf, frame))
                            _frameUniqueLeafMap[frame.Name] = null; // ambiguous
                    }
                    else
                    {
                        _frameUniqueLeafMap[frame.Name] = frame;
                    }
                }

                for (int i = frame.Count - 1; i >= 0; i--)
                    stack.Push(frame[i]);
            }
        }

        private ImportedFrame? FindFrameFast(string normalizedPath)
        {
            if (string.IsNullOrEmpty(normalizedPath))
                return null;

            if (_frameByPathMap.TryGetValue(normalizedPath, out var exactFrame))
                return exactFrame;

            if (_frameUniqueSuffixMap.TryGetValue(normalizedPath, out var canonicalPath)
                && canonicalPath != null
                && _frameByPathMap.TryGetValue(canonicalPath, out var suffixFrame))
            {
                return suffixFrame;
            }

            if (normalizedPath.IndexOf('/') < 0
                && _frameUniqueLeafMap.TryGetValue(normalizedPath, out var leafFrame)
                && leafFrame != null)
            {
                return leafFrame;
            }

            return _rootFrame?.FindFrameByPath(normalizedPath);
        }

        private long ExportTexture(string textureName, ImportedTexture? texture, Vector2 offset = default, Vector2 scale = default)
        {
            if (_textureIdMap.TryGetValue(textureName, out var existingTextureId))
                return existingTextureId;

            var textureId = GenId();
            var videoId = GenId();
            _textureIdMap[textureName] = textureId;
            _videoIdMap[textureName] = videoId;

            var relativeFileName = FixTextureFileName(textureName);
            var fileName = string.IsNullOrEmpty(_exportDirectory)
                ? relativeFileName
                : Path.Combine(_exportDirectory, relativeFileName);

            if (texture != null && texture.HasData)
            {
                var targetPath = StageOutputPath?.Invoke(fileName) ?? fileName;
                var targetDir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDir))
                    Directory.CreateDirectory(targetDir);

                using var texFs = new FileStream(
                    targetPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    StreamBufferSize,
                    FileOptions.SequentialScan);
                texture.CopyDataTo(texFs);

                if (ReleaseImportedBuffersAfterEncode)
                {
                    texture.ReleaseData();
                }
            }

            var w = _objectsWriter!;
            var formattedTexName = FormatObjectName(textureName, "Texture");
            var formattedVideoName = FormatObjectName(textureName, "Video");
            var fbxFileNameValue = _useRelativeTexturePaths ? relativeFileName : fileName;

            BeginObjectNode("Texture", textureId, formattedTexName, "");
            w.WriteLeafNode("Type", "TextureVideoClip");
            w.WriteLeafNode("Version", 202);
            w.WriteLeafNode("TextureName", formattedTexName);
            w.WriteLeafNode("Media", formattedVideoName);
            w.WriteLeafNode("FileName", fbxFileNameValue);
            w.WriteLeafNode("RelativeFilename", relativeFileName);

            double scaleX = (scale.X == 0f && scale.Y == 0f) ? 1.0 : SanitizeFinite(scale.X);
            double scaleY = (scale.X == 0f && scale.Y == 0f) ? 1.0 : SanitizeFinite(scale.Y);
            w.BeginNode("Properties70");
            w.WriteP("Translation", "Vector", "", "A", SanitizeDouble(offset.X), SanitizeDouble(offset.Y), 0.0);
            w.WriteP("Scaling", "Vector", "", "A", SanitizeDouble(scaleX), SanitizeDouble(scaleY), 1.0);
            w.EndNode(); // Properties70
            w.EndNode(); // Texture

            BeginObjectNode("Video", videoId, formattedVideoName, "Clip");
            w.WriteLeafNode("Type", "Clip");
            w.WriteLeafNode("UseMipMap", 0);
            w.WriteLeafNode("Filename", fbxFileNameValue);
            w.WriteLeafNode("RelativeFilename", relativeFileName);
            w.EndNode(); // Video

            _exportedTextureCount++;
            Connect(videoId, textureId);
            return textureId;
        }

        private static string FixTextureFileName(string name)
        {
            return AssetExportHelper.FixFileName(name);
        }

        private static string GetMaterialTextureProperty(int dest)
        {
            switch (dest)
            {
                case 0:
                    return "DiffuseColor";
                case 1:
                    return "NormalMap";
                case 2:
                    return "SpecularColor";
                case 3:
                    return "ReflectionFactor";
                case 4:
                    return "EmissiveColor";
                case 5:
                    return "AmbientColor";
                case 6:
                    return "Bump";
                case 7:
                    return "DiffuseFactor";
                case 8:
                    return "ShininessExponent";
                case 9:
                    return "TransparencyFactor";
                default:
                    return "DiffuseFactor";
            }
        }

        private string GetUniqueFbxName(string name)
        {
            if (string.IsNullOrEmpty(name))
                name = "Node";

            if (!_fbxNameCounts.TryGetValue(name, out var count))
            {
                _fbxNameCounts[name] = 1;
                return name;
            }

            _fbxNameCounts[name] = count + 1;
            return $"{name}_{count}";
        }

        private void ExportAnimation(ImportedKeyframedAnimation anim)
        {
            if (anim.TrackList == null || anim.TrackList.Count == 0)
                return;

            var validTracks = new List<(ImportedAnimationKeyframedTrack Track, long ModelId, List<(ImportedBlendShape BlendShape, long ChannelId)> MatchedBlendShapes)>(anim.TrackList.Count);
            var missingTrackCount = 0;
            float maxTime = 0;

            for (int tIdx = 0; tIdx < anim.TrackList.Count; tIdx++)
            {
                var track = anim.TrackList[tIdx];
                if (track.Path == null) continue;

                long modelId = 0;
                bool hasModel = TryGetFrameId(track.Path, out modelId);
                var matchedBlendShapes = new List<(ImportedBlendShape BlendShape, long ChannelId)>();

                if (track.BlendShapes != null && track.BlendShapes.Count > 0)
                {
                    var normTrackPath = NormalizeFramePath(track.Path);
                    for (int b = 0; b < track.BlendShapes.Count; b++)
                    {
                        var bs = track.BlendShapes[b];
                        if (bs == null || bs.Keyframes == null || bs.Keyframes.Count == 0)
                            continue;

                        if (TryResolveBlendShapeChannelId(track.Path, normTrackPath, bs.ChannelName, out var bsChannelId))
                        {
                            matchedBlendShapes.Add((bs, bsChannelId));
                        }
                    }
                }

                bool hasTrsOrVis = hasModel && (
                    track.Translations.Count > 0
                    || track.Rotations.Count > 0
                    || track.Scalings.Count > 0
                    || track.Visibilities.Count > 0);
                bool hasBs = matchedBlendShapes.Count > 0;
                if (!hasTrsOrVis && !hasBs)
                {
                    bool hadAnyKeys = track.Translations.Count > 0
                        || track.Rotations.Count > 0
                        || track.Scalings.Count > 0
                        || track.Visibilities.Count > 0
                        || (track.BlendShapes != null && track.BlendShapes.Exists(bs => bs?.Keyframes?.Count > 0));
                    if (!hasModel && hadAnyKeys)
                    {
                        missingTrackCount++;
                        _missingAnimationTrackCount++;
                    }
                    continue;
                }

                for (int i = 0; i < track.Translations.Count; i++)
                {
                    float t = (float)SanitizeFinite(track.Translations[i].time);
                    if (t > maxTime) maxTime = t;
                }
                for (int i = 0; i < track.Rotations.Count; i++)
                {
                    float t = (float)SanitizeFinite(track.Rotations[i].time);
                    if (t > maxTime) maxTime = t;
                }
                for (int i = 0; i < track.Scalings.Count; i++)
                {
                    float t = (float)SanitizeFinite(track.Scalings[i].time);
                    if (t > maxTime) maxTime = t;
                }
                for (int i = 0; i < track.Visibilities.Count; i++)
                {
                    float t = (float)SanitizeFinite(track.Visibilities[i].time);
                    if (t > maxTime) maxTime = t;
                }
                for (int b = 0; b < matchedBlendShapes.Count; b++)
                {
                    var bsKeys = matchedBlendShapes[b].BlendShape.Keyframes;
                    for (int i = 0; i < bsKeys.Count; i++)
                    {
                        float t = (float)SanitizeFinite(bsKeys[i].time);
                        if (t > maxTime) maxTime = t;
                    }
                }

                validTracks.Add((track, modelId, matchedBlendShapes));
            }

            if (validTracks.Count == 0)
            {
                Logger.Warning($"Animation '{anim.Name}' has {anim.TrackList.Count} tracks, but none matched the exported frame hierarchy.");
                return;
            }

            var w = _objectsWriter!;
            var stackId = GenId();
            _exportedAnimationStackCount++;
            var fbxTime = (long)Math.Round(maxTime * 46186158000.0);
            _takes.Add((anim.Name, 0, fbxTime));

            BeginObjectNode("AnimationStack", stackId, FormatObjectName(anim.Name, "AnimStack"), "", alwaysSentinel: true);
            w.BeginNode("Properties70");
            w.WriteP("Description", "KString", "", "", "");
            w.WriteP("LocalStart", "KTime", "Time", "", 0L);
            w.WriteP("LocalStop", "KTime", "Time", "", fbxTime);
            w.WriteP("ReferenceStart", "KTime", "Time", "", 0L);
            w.WriteP("ReferenceStop", "KTime", "Time", "", fbxTime);
            w.EndNode(); // Properties70
            w.EndNode(); // AnimationStack

            var layerId = GenId();
            RecordObjectEmitted("AnimationLayer");
            w.WriteAnimationLayerNode(layerId, FormatObjectName("Base Layer", "AnimLayer"));
            Connect(layerId, stackId);

            var exportedTrackCount = 0;
            for (int i = 0; i < validTracks.Count; i++)
            {
                var (track, modelId, matchedBlendShapes) = validTracks[i];
                var exportedTrack = false;
                if (modelId != 0)
                {
                    if (track.Translations.Count > 0)
                    {
                        ExportCurveNode(layerId, modelId, "T", "Lcl Translation", track.Translations, isRotation: false);
                        exportedTrack = true;
                    }
                    if (track.Rotations.Count > 0)
                    {
                        ExportCurveNode(layerId, modelId, "R", "Lcl Rotation", track.Rotations, isRotation: true);
                        exportedTrack = true;
                    }
                    if (track.Scalings.Count > 0)
                    {
                        ExportCurveNode(layerId, modelId, "S", "Lcl Scaling", track.Scalings, isRotation: false);
                        exportedTrack = true;
                    }
                    if (track.Visibilities.Count > 0)
                    {
                        ExportCurveNode1D(layerId, modelId, "Visibility", "Visibility", track.Visibilities, forceStepped: true);
                        exportedTrack = true;
                    }
                }

                for (int b = 0; b < matchedBlendShapes.Count; b++)
                {
                    var (bs, bsChannelId) = matchedBlendShapes[b];
                    ExportCurveNode1D(layerId, bsChannelId, bs.ChannelName, "DeformPercent", bs.Keyframes, forceStepped: false);
                    exportedTrack = true;
                }

                if (exportedTrack)
                {
                    _exportedAnimationTrackCount++;
                    exportedTrackCount++;
                }
            }

            if (missingTrackCount > 0)
                Logger.Warning($"Animation '{anim.Name}' exported {exportedTrackCount} tracks; {missingTrackCount} track paths did not match the exported frame hierarchy.");
        }

        private bool TryResolveBlendShapeChannelId(string rawTrackPath, string normTrackPath, string? rawChannelName, out long channelId)
        {
            channelId = 0;
            if (string.IsNullOrEmpty(rawChannelName))
                return false;

            const string bsPrefix = "blendShape.";
            string cleanName = rawChannelName.StartsWith(bsPrefix, StringComparison.OrdinalIgnoreCase)
                ? rawChannelName.Substring(bsPrefix.Length)
                : rawChannelName;

            if (_blendShapeChannelMap.TryGetValue(rawTrackPath + "::" + cleanName, out channelId))
                return true;
            if (_blendShapeChannelMap.TryGetValue(rawTrackPath + "::" + rawChannelName, out channelId))
                return true;

            if (!string.IsNullOrEmpty(normTrackPath))
            {
                if (_blendShapeChannelMap.TryGetValue(normTrackPath + "::" + cleanName, out channelId))
                    return true;
                if (_blendShapeChannelMap.TryGetValue(normTrackPath + "::" + rawChannelName, out channelId))
                    return true;

                if (_frameUniqueSuffixMap.TryGetValue(normTrackPath, out var canonicalPath) && !string.IsNullOrEmpty(canonicalPath))
                {
                    if (_blendShapeChannelMap.TryGetValue(canonicalPath + "::" + cleanName, out channelId))
                        return true;
                }
            }

            // Unique channel-name fallback across exported morphs when track path was relative or unprefixed
            string suffix = "::" + cleanName;
            long uniqueMatch = 0;
            foreach (var kv in _blendShapeChannelMap)
            {
                if (kv.Key.EndsWith(suffix, StringComparison.Ordinal))
                {
                    if (uniqueMatch == 0)
                    {
                        uniqueMatch = kv.Value;
                    }
                    else if (uniqueMatch != kv.Value)
                    {
                        uniqueMatch = 0;
                        break; // ambiguous across multiple meshes
                    }
                }
            }
            if (uniqueMatch != 0)
            {
                channelId = uniqueMatch;
                return true;
            }

            return false;
        }

        private bool TryGetFrameId(string path, out long modelId)
        {
            modelId = 0;
            var normalizedPath = NormalizeFramePath(path);
            if (string.IsNullOrEmpty(normalizedPath))
            {
                if (_rootFrame != null)
                {
                    var rootPath = NormalizeFramePath(_rootFrame.Path);
                    if (!string.IsNullOrEmpty(rootPath) && _frameIdMap.TryGetValue(rootPath, out modelId))
                    {
                        return true;
                    }
                }
                return false;
            }

            if (_frameIdMap.TryGetValue(normalizedPath, out modelId))
                return true;

            if (_frameUniqueSuffixMap.TryGetValue(normalizedPath, out var canonicalPath) && canonicalPath != null)
            {
                return _frameIdMap.TryGetValue(canonicalPath, out modelId);
            }

            var rootMatch = FindFrameFast(normalizedPath);
            if (rootMatch != null && _frameIdMap.TryGetValue(NormalizeFramePath(rootMatch.Path), out modelId))
                return true;

            return false;
        }

        private bool TryGetArmatureAssociateGlobalMatrix(string? bonePath, out System.Numerics.Matrix4x4 associateMatrix)
        {
            associateMatrix = System.Numerics.Matrix4x4.Identity;
            var normalizedBonePath = NormalizeFramePath(bonePath);
            if (string.IsNullOrEmpty(normalizedBonePath))
            {
                return false;
            }

            // Walk up past all bone (LimbNode) ancestors to find the first non-bone container
            // that DCC importers (notably Blender's io_scene_fbx) convert into the Armature object.
            // When that Armature container sits beneath non-root parent transforms, writing its exact
            // global bind matrix in TransformAssociateModel prevents importers from confusing its
            // parent-relative local bind_matrix with a global matrix (which otherwise double-applies
            // ancestor transforms and explodes skinned meshes).
            var cur = FindFrameFast(normalizedBonePath);
            while (cur != null && IsBonePath(NormalizeFramePath(cur.Path)))
            {
                cur = cur.Parent;
            }

            if (cur == null || cur.Parent == null)
            {
                return false;
            }

            var armaturePath = NormalizeFramePath(cur.Path);
            if (!string.IsNullOrEmpty(armaturePath) && _frameGlobalMatrixMap.TryGetValue(armaturePath, out var globalMat))
            {
                associateMatrix = globalMat;
                return true;
            }

            return false;
        }

        private System.Numerics.Matrix4x4 GetBindPoseLinkMatrix(System.Numerics.Matrix4x4 meshBindMatrix, ImportedBone bone)
        {
            if (TryGetInverseBindPoseMatrix(bone.Matrix, out var inverseBindPose))
            {
                // In row-vector convention: P_row * B_row = M_row => B_row = inverse(P_row) * M_row
                return inverseBindPose * meshBindMatrix;
            }

            Logger.Warning($"Unable to invert bind pose for bone '{bone.Path}' while exporting FBX skin cluster; using frame transform.");
            return GetFrameMatrix(bone.Path, System.Numerics.Matrix4x4.Identity);
        }

        private static bool TryGetInverseBindPoseMatrix(Matrix4x4 matrix, out System.Numerics.Matrix4x4 inverseBindPose)
        {
            return System.Numerics.Matrix4x4.Invert(UnityBindPoseToNumerics(matrix), out inverseBindPose);
        }

        private static System.Numerics.Matrix4x4 UnityBindPoseToNumerics(Matrix4x4 matrix)
        {
            return new System.Numerics.Matrix4x4(
                matrix[0, 0], matrix[0, 1], matrix[0, 2], matrix[0, 3],
                matrix[1, 0], matrix[1, 1], matrix[1, 2], matrix[1, 3],
                matrix[2, 0], matrix[2, 1], matrix[2, 2], matrix[2, 3],
                matrix[3, 0], matrix[3, 1], matrix[3, 2], matrix[3, 3]);
        }

        private System.Numerics.Matrix4x4 GetFrameMatrix(string? path, System.Numerics.Matrix4x4 fallback)
        {
            var normalizedPath = NormalizeFramePath(path);
            if (!string.IsNullOrEmpty(normalizedPath))
            {
                if (_frameGlobalMatrixMap.TryGetValue(normalizedPath, out var matrix))
                    return matrix;

                if (_frameUniqueSuffixMap.TryGetValue(normalizedPath, out var canonicalPath)
                    && canonicalPath != null
                    && _frameGlobalMatrixMap.TryGetValue(canonicalPath, out var suffixMatrix))
                {
                    return suffixMatrix;
                }
            }

            return fallback;
        }

        private static System.Numerics.Matrix4x4 BuildLocalMatrix(ImportedFrame frame)
        {
            var scale = System.Numerics.Matrix4x4.CreateScale(
                (float)SanitizeDouble(frame.LocalScale.X),
                (float)SanitizeDouble(frame.LocalScale.Y),
                (float)SanitizeDouble(frame.LocalScale.Z));
            var rotation =
                System.Numerics.Matrix4x4.CreateRotationX(ToRadians(frame.LocalRotation.X)) *
                System.Numerics.Matrix4x4.CreateRotationY(ToRadians(frame.LocalRotation.Y)) *
                System.Numerics.Matrix4x4.CreateRotationZ(ToRadians(frame.LocalRotation.Z));
            var translation = System.Numerics.Matrix4x4.CreateTranslation(
                (float)SanitizeDouble(frame.LocalPosition.X),
                (float)SanitizeDouble(frame.LocalPosition.Y),
                (float)SanitizeDouble(frame.LocalPosition.Z));

            return scale * rotation * translation;
        }

        private static float ToRadians(float degrees)
        {
            return (float)(SanitizeDouble(degrees) * Math.PI / 180.0);
        }

        private static void FillFbxMatrix(System.Numerics.Matrix4x4 matrix, Span<double> dest)
        {
            dest[0] = SanitizeDouble(matrix.M11);
            dest[1] = SanitizeDouble(matrix.M12);
            dest[2] = SanitizeDouble(matrix.M13);
            dest[3] = SanitizeDouble(matrix.M14);
            dest[4] = SanitizeDouble(matrix.M21);
            dest[5] = SanitizeDouble(matrix.M22);
            dest[6] = SanitizeDouble(matrix.M23);
            dest[7] = SanitizeDouble(matrix.M24);
            dest[8] = SanitizeDouble(matrix.M31);
            dest[9] = SanitizeDouble(matrix.M32);
            dest[10] = SanitizeDouble(matrix.M33);
            dest[11] = SanitizeDouble(matrix.M34);
            dest[12] = SanitizeDouble(matrix.M41);
            dest[13] = SanitizeDouble(matrix.M42);
            dest[14] = SanitizeDouble(matrix.M43);
            dest[15] = SanitizeDouble(matrix.M44);
        }

        private void BuildBonePathSet(IImported convert)
        {
            _bonePathSet.Clear();
            _skinBonePathSet.Clear();
            _meshPathSet.Clear();
            _meshFrameSet.Clear();

            if (convert.MeshList == null)
                return;

            for (int m = 0; m < convert.MeshList.Count; m++)
            {
                var mesh = convert.MeshList[m];
                if (mesh.BoneList == null)
                    continue;

                for (int b = 0; b < mesh.BoneList.Count; b++)
                {
                    var bone = mesh.BoneList[b];
                    var normalizedPath = NormalizeFramePath(bone.Path);
                    if (string.IsNullOrEmpty(normalizedPath))
                        continue;

                    var frame = FindFrameFast(normalizedPath);
                    var resolvedPath = NormalizeFramePath(frame?.Path ?? normalizedPath);
                    if (!string.IsNullOrEmpty(resolvedPath))
                        _skinBonePathSet.Add(resolvedPath);
                    AddBonePathWithParent(frame, normalizedPath);
                }
            }

            for (int m = 0; m < convert.MeshList.Count; m++)
            {
                var mesh = convert.MeshList[m];
                var meshPath = NormalizeFramePath(mesh.Path);
                if (string.IsNullOrEmpty(meshPath))
                    continue;

                bool isSkinned = _exportSkins && mesh.BoneList != null && mesh.BoneList.Count > 0;
                if (isSkinned && IsAncestorOfAnyBone(meshPath))
                {
                    // Do not mark a bone ancestor (e.g. RootFrame) as a "Mesh" Model node; ExportMesh creates a dedicated child Mesh node.
                    continue;
                }

                if (mesh.TargetFrame != null)
                {
                    _meshFrameSet.Add(mesh.TargetFrame);
                }
                else
                {
                    _meshPathSet.Add(meshPath);
                }
            }
        }

        private bool IsAncestorOfAnyBone(string normalizedPath)
        {
            if (string.IsNullOrEmpty(normalizedPath) || _bonePathSet.Count == 0)
                return false;

            if (normalizedPath == NormalizeFramePath(_rootFrame?.Path))
                return true;

            string prefix = normalizedPath + "/";
            foreach (var bonePath in _bonePathSet)
            {
                if (bonePath.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private void AddBonePathWithParent(ImportedFrame? frame, string fallbackPath)
        {
            var normalizedPath = NormalizeFramePath(frame?.Path ?? fallbackPath);
            if (string.IsNullOrEmpty(normalizedPath))
                return;

            _bonePathSet.Add(normalizedPath);

            var parentPath = NormalizeFramePath(frame?.Parent?.Path);
            if (!string.IsNullOrEmpty(parentPath))
                _bonePathSet.Add(parentPath);
        }

        private bool IsBonePath(string normalizedPath)
        {
            if (string.IsNullOrEmpty(normalizedPath))
                return false;

            if (normalizedPath == NormalizeFramePath(_rootFrame?.Path))
                return false;

            if (_castToBone)
                return true;

            return _bonePathSet.Contains(normalizedPath);
        }

        private static bool ShouldZeroBoneTransform(string normalizedPath)
        {
            _ = normalizedPath;
            return false;
        }

        private static string NormalizeFramePath(string? path)
        {
            return string.IsNullOrEmpty(path) ? string.Empty : path.Replace('\\', '/').Trim('/');
        }

        private void ExportCurveNode1D(long layerId, long targetId, string channelName, string propName, List<ImportedKeyframe<float>> keyframes, bool forceStepped = false)
        {
            var sorted = PrepareSortedFloatKeyframes(keyframes);
            var curveNodeId = GenId();
            string channelProp = $"d|{propName}";

            var w = _objectsWriter!;
            BeginObjectNode("AnimationCurveNode", curveNodeId, FormatObjectName(channelName, "AnimCurveNode"), "");
            w.BeginNode("Properties70");
            w.WriteP(channelProp, "Number", "", "A", SanitizeDouble(sorted.Count > 0 ? sorted[0].value : 0));
            w.EndNode(); // Properties70
            w.EndNode(); // AnimationCurveNode

            Connect(curveNodeId, layerId);
            ConnectProperty(curveNodeId, targetId, propName);

            int keyCount = sorted.Count;
            if (keyCount == 0)
            {
                ExportCurve(curveNodeId, channelProp, ReadOnlySpan<long>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<bool>.Empty);
                return;
            }

            long[] timesArr = ArrayPool<long>.Shared.Rent(keyCount);
            float[] valuesArr = ArrayPool<float>.Shared.Rent(keyCount);
            bool[] steppedArr = ArrayPool<bool>.Shared.Rent(keyCount);
            try
            {
                int writePos = 0;
                for (int i = 0; i < keyCount; i++)
                {
                    var k = sorted[i];
                    long kTime = (long)Math.Round(SanitizeFinite(k.time) * 46186158000.0);
                    float val = (float)SanitizeDouble(k.value);
                    bool stepped = forceStepped || k.isStepped;
                    if (writePos > 0 && kTime == timesArr[writePos - 1])
                    {
                        valuesArr[writePos - 1] = val;
                        steppedArr[writePos - 1] = stepped;
                    }
                    else
                    {
                        timesArr[writePos] = kTime;
                        valuesArr[writePos] = val;
                        steppedArr[writePos] = stepped;
                        writePos++;
                    }
                }

                ExportCurve(curveNodeId, channelProp, timesArr.AsSpan(0, writePos), valuesArr.AsSpan(0, writePos), steppedArr.AsSpan(0, writePos));
            }
            finally
            {
                ArrayPool<long>.Shared.Return(timesArr);
                ArrayPool<float>.Shared.Return(valuesArr);
                ArrayPool<bool>.Shared.Return(steppedArr);
            }
        }

        private void ExportCurveNode(long layerId, long modelId, string channel, string propName, List<ImportedKeyframe<Vector3>> keyframes, bool isRotation = false)
        {
            var sorted = PrepareSortedVector3Keyframes(keyframes, isRotation);
            var curveNodeId = GenId();
            var defaultValue = sorted.Count > 0 ? sorted[0].value : Vector3.Zero;

            var w = _objectsWriter!;
            BeginObjectNode("AnimationCurveNode", curveNodeId, FormatObjectName(channel, "AnimCurveNode"), "");
            w.BeginNode("Properties70");
            w.WriteP("d", "Compound", "", "");
            w.WriteP("d|X", "Number", "", "A", SanitizeDouble(defaultValue.X));
            w.WriteP("d|Y", "Number", "", "A", SanitizeDouble(defaultValue.Y));
            w.WriteP("d|Z", "Number", "", "A", SanitizeDouble(defaultValue.Z));
            w.EndNode(); // Properties70
            w.EndNode(); // AnimationCurveNode

            Connect(curveNodeId, layerId);
            ConnectProperty(curveNodeId, modelId, propName);

            int keyCount = sorted.Count;
            if (keyCount == 0)
            {
                ExportCurve(curveNodeId, "d|X", ReadOnlySpan<long>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<bool>.Empty);
                ExportCurve(curveNodeId, "d|Y", ReadOnlySpan<long>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<bool>.Empty);
                ExportCurve(curveNodeId, "d|Z", ReadOnlySpan<long>.Empty, ReadOnlySpan<float>.Empty, ReadOnlySpan<bool>.Empty);
                return;
            }

            long[] timesArr = ArrayPool<long>.Shared.Rent(keyCount);
            float[] xArr = ArrayPool<float>.Shared.Rent(keyCount);
            float[] yArr = ArrayPool<float>.Shared.Rent(keyCount);
            float[] zArr = ArrayPool<float>.Shared.Rent(keyCount);
            bool[] steppedArr = ArrayPool<bool>.Shared.Rent(keyCount);
            try
            {
                int writePos = 0;
                for (int i = 0; i < keyCount; i++)
                {
                    var k = sorted[i];
                    long kTime = (long)Math.Round(SanitizeFinite(k.time) * 46186158000.0);
                    float vx = (float)SanitizeDouble(k.value.X);
                    float vy = (float)SanitizeDouble(k.value.Y);
                    float vz = (float)SanitizeDouble(k.value.Z);
                    if (writePos > 0 && kTime == timesArr[writePos - 1])
                    {
                        xArr[writePos - 1] = vx;
                        yArr[writePos - 1] = vy;
                        zArr[writePos - 1] = vz;
                        steppedArr[writePos - 1] = k.isStepped;
                    }
                    else
                    {
                        timesArr[writePos] = kTime;
                        xArr[writePos] = vx;
                        yArr[writePos] = vy;
                        zArr[writePos] = vz;
                        steppedArr[writePos] = k.isStepped;
                        writePos++;
                    }
                }

                var timesSpan = timesArr.AsSpan(0, writePos);
                var steppedSpan = steppedArr.AsSpan(0, writePos);
                ExportCurve(curveNodeId, "d|X", timesSpan, xArr.AsSpan(0, writePos), steppedSpan);
                ExportCurve(curveNodeId, "d|Y", timesSpan, yArr.AsSpan(0, writePos), steppedSpan);
                ExportCurve(curveNodeId, "d|Z", timesSpan, zArr.AsSpan(0, writePos), steppedSpan);
            }
            finally
            {
                ArrayPool<long>.Shared.Return(timesArr);
                ArrayPool<float>.Shared.Return(xArr);
                ArrayPool<float>.Shared.Return(yArr);
                ArrayPool<float>.Shared.Return(zArr);
                ArrayPool<bool>.Shared.Return(steppedArr);
            }
        }

        private static List<ImportedKeyframe<float>> PrepareSortedFloatKeyframes(List<ImportedKeyframe<float>> keyframes)
        {
            bool needsSort = false;
            for (int i = 1; i < keyframes.Count; i++)
            {
                if (keyframes[i].time < keyframes[i - 1].time)
                {
                    needsSort = true;
                    break;
                }
            }
            if (!needsSort)
                return keyframes;

            var copy = new List<ImportedKeyframe<float>>(keyframes);
            copy.Sort((a, b) => a.time.CompareTo(b.time));
            return copy;
        }

        private static List<ImportedKeyframe<Vector3>> PrepareSortedVector3Keyframes(List<ImportedKeyframe<Vector3>> keyframes, bool unwrapRotation)
        {
            bool needsSort = false;
            bool needsUnwrap = false;
            for (int i = 1; i < keyframes.Count; i++)
            {
                if (keyframes[i].time < keyframes[i - 1].time)
                    needsSort = true;

                if (unwrapRotation)
                {
                    var p = keyframes[i - 1].value;
                    var c = keyframes[i].value;
                    if (MathF.Abs(c.X - p.X) > 180f || MathF.Abs(c.Y - p.Y) > 180f || MathF.Abs(c.Z - p.Z) > 180f)
                        needsUnwrap = true;
                }
            }
            if (!needsSort && !needsUnwrap)
                return keyframes;

            var copy = new List<ImportedKeyframe<Vector3>>(keyframes.Count);
            for (int i = 0; i < keyframes.Count; i++)
            {
                var k = keyframes[i];
                copy.Add(new ImportedKeyframe<Vector3>(k.time, k.value, k.isStepped));
            }
            if (needsSort)
                copy.Sort((a, b) => a.time.CompareTo(b.time));
            if (unwrapRotation)
                HumanoidMuscleDecoder.UnwrapEulerKeyframes(copy);
            return copy;
        }

        private void ExportCurve(long curveNodeId, string channel, ReadOnlySpan<long> times, ReadOnlySpan<float> floatValues, ReadOnlySpan<bool> steppedFlags)
        {
            var curveId = GenId();
            _exportedAnimationCurveCount++;

            var w = _objectsWriter!;
            BeginObjectNode("AnimationCurve", curveId, FormatObjectName("", "AnimCurve"), "");
            w.WriteLeafNode("Default", 0.0);
            w.WriteLeafNode("KeyVer", 4009);
            w.WriteLongArrayNode("KeyTime", times);
            w.WriteFloatArrayNode("KeyValueFloat", floatValues);

            bool hasAnyStepped = false;
            if (steppedFlags.Length == floatValues.Length)
            {
                for (int i = 0; i < steppedFlags.Length; i++)
                {
                    if (steppedFlags[i])
                    {
                        hasAnyStepped = true;
                        break;
                    }
                }
            }

            if (!hasAnyStepped)
            {
                w.WriteIntArrayNode("KeyAttrFlags", DefaultKeyAttrFlags);
                w.WriteFloatArrayNode("KeyAttrDataFloat", DefaultKeyAttrDataFloat);
                Span<int> refCount = stackalloc int[1];
                refCount[0] = floatValues.Length;
                w.WriteIntArrayNode("KeyAttrRefCount", refCount);
            }
            else
            {
                _rleFlagsScratch.Clear();
                _rleDataScratch.Clear();
                _rleRefCountScratch.Clear();

                for (int i = 0; i < steppedFlags.Length; i++)
                {
                    int flag = steppedFlags[i] ? SteppedKeyAttrFlag : SmoothKeyAttrFlag;
                    if (_rleFlagsScratch.Count > 0 && _rleFlagsScratch[^1] == flag)
                    {
                        _rleRefCountScratch[^1]++;
                    }
                    else
                    {
                        _rleFlagsScratch.Add(flag);
                        _rleDataScratch.Add(0f);
                        _rleDataScratch.Add(0f);
                        _rleDataScratch.Add(flag == SmoothKeyAttrFlag ? 9.419963E-30f : 0f);
                        _rleDataScratch.Add(0f);
                        _rleRefCountScratch.Add(1);
                    }
                }

                w.WriteIntArrayNode("KeyAttrFlags", System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_rleFlagsScratch));
                w.WriteFloatArrayNode("KeyAttrDataFloat", System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_rleDataScratch));
                w.WriteIntArrayNode("KeyAttrRefCount", System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_rleRefCountScratch));
            }

            w.EndNode(); // AnimationCurve
            ConnectProperty(curveId, curveNodeId, channel);
        }

        private void Connect(long childId, long parentId)
        {
            _connections.Add(new FbxConnection(childId, parentId, propertyName: null));
        }

        private void ConnectProperty(long childId, long parentId, string propertyName)
        {
            _connections.Add(new FbxConnection(childId, parentId, propertyName));
        }

        private void ExportMorph(ImportedMorph morph, IImported convert)
        {
            if (morph.Channels == null || morph.Channels.Count == 0) return;
            if (morph.Path == null) return;
            if (!_meshIdMap.TryGetValue(morph.Path, out var geoId)) return;

            ImportedMesh? baseMesh = null;
            if (convert.MeshList != null)
            {
                baseMesh = ImportedHelpers.FindMesh(morph.Path, convert.MeshList);
                if (baseMesh == null)
                {
                    var normMorphPath = NormalizeFramePath(morph.Path);
                    for (int m = 0; m < convert.MeshList.Count; m++)
                    {
                        if (string.Equals(NormalizeFramePath(convert.MeshList[m].Path), normMorphPath, StringComparison.Ordinal))
                        {
                            baseMesh = convert.MeshList[m];
                            break;
                        }
                    }
                }
            }

            ImportedFlatMeshData? baseFlat = baseMesh != null && baseMesh.HasFlatData ? baseMesh.TryReadFlatData() : null;
            List<ImportedVertex>? baseLegacyVerts = (baseMesh != null && baseFlat == null) ? baseMesh.VertexList : null;

            var w = _objectsWriter!;
            var blendShapeId = GenId();
            BeginObjectNode("Deformer", blendShapeId, FormatObjectName("BlendShape", "Deformer"), "BlendShape");
            w.WriteLeafNode("Version", 100);
            w.EndNode(); // BlendShape Deformer
            Connect(blendShapeId, geoId);

            for (int cIdx = 0; cIdx < morph.Channels.Count; cIdx++)
            {
                var channel = morph.Channels[cIdx];
                var channelId = GenId();
                BeginObjectNode("Deformer", channelId, FormatObjectName(channel.Name, "SubDeformer"), "BlendShapeChannel");
                w.WriteLeafNode("Version", 100);
                w.WriteLeafNode("DeformPercent", 0.0);

                w.BeginNode("Properties70");
                w.WriteP("DeformPercent", "Number", "", "A", 0.0);
                w.EndNode();

                int kfCount = channel.KeyframeList.Count;
                using (var fwArr = w.BeginArrayNode("FullWeights", 'd', 8, kfCount))
                {
                    for (int i = 0; i < kfCount; i++)
                        fwArr.WriteDouble(SanitizeFinite(channel.KeyframeList[i].Weight));
                }

                w.EndNode(); // BlendShapeChannel Deformer
                Connect(channelId, blendShapeId);

                _blendShapeChannelMap[morph.Path + "::" + channel.Name] = channelId;
                var normMorphPath = NormalizeFramePath(morph.Path);
                if (!string.IsNullOrEmpty(normMorphPath))
                {
                    _blendShapeChannelMap[normMorphPath + "::" + channel.Name] = channelId;
                }

                for (int kIdx = 0; kIdx < kfCount; kIdx++)
                {
                    var keyframe = channel.KeyframeList[kIdx];
                    var shapeId = GenId();
                    var shapeName = kfCount > 1 ? $"{channel.Name}_Frame{kIdx}" : channel.Name;
                    BeginObjectNode("Geometry", shapeId, FormatObjectName(shapeName, "Geometry"), "Shape");
                    w.WriteLeafNode("Version", 100);

                    var morphVerts = keyframe.VertexList;
                    int vertCount = morphVerts.Count;

                    using (var idxArr = w.BeginArrayNode("Indexes", 'i', 4, vertCount))
                    {
                        for (int i = 0; i < vertCount; i++)
                            idxArr.WriteInt((int)morphVerts[i].Index);
                    }

                    using (var vertArr = w.BeginArrayNode("Vertices", 'd', 8, vertCount * 3))
                    {
                        float[]? basePosArr = baseFlat?.Positions;
                        int basePosLen = basePosArr?.Length ?? 0;
                        int baseFlatCount = baseFlat?.VertexCount ?? 0;
                        for (int i = 0; i < vertCount; i++)
                        {
                            var v = morphVerts[i];
                            Vector3 basePos = default;
                            if (baseFlat != null && v.Index < (uint)baseFlatCount)
                            {
                                int off = (int)v.Index * 3;
                                if (basePosArr != null && off + 2 < basePosLen)
                                {
                                    basePos = new Vector3(basePosArr[off], basePosArr[off + 1], basePosArr[off + 2]);
                                }
                            }
                            else if (baseLegacyVerts != null && v.Index < (uint)baseLegacyVerts.Count)
                            {
                                basePos = baseLegacyVerts[(int)v.Index].Vertex;
                            }

                            vertArr.WriteDouble(SanitizeFinite((double)v.Vertex.Vertex.X - basePos.X));
                            vertArr.WriteDouble(SanitizeFinite((double)v.Vertex.Vertex.Y - basePos.Y));
                            vertArr.WriteDouble(SanitizeFinite((double)v.Vertex.Vertex.Z - basePos.Z));
                        }
                    }

                    if (keyframe.hasNormals)
                    {
                        using var normArr = w.BeginArrayNode("Normals", 'd', 8, vertCount * 3);
                        for (int i = 0; i < vertCount; i++)
                        {
                            var n = morphVerts[i].Vertex.Normal;
                            normArr.WriteDouble(SanitizeFinite(n.X));
                            normArr.WriteDouble(SanitizeFinite(n.Y));
                            normArr.WriteDouble(SanitizeFinite(n.Z));
                        }
                    }

                    w.EndNode(); // Shape Geometry
                    Connect(shapeId, channelId);
                }
            }
        }

        private void WriteHeaderNodes(FbxStreamWriter w, int fbxVersion, DateTime now)
        {
            w.BeginNode("FBXHeaderExtension");
            w.WriteLeafNode("FBXHeaderVersion", 1003);
            w.WriteLeafNode("FBXVersion", fbxVersion);
            w.WriteLeafNode("EncryptionType", 0);

            w.BeginNode("CreationTimeStamp");
            w.WriteLeafNode("Version", 1000);
            w.WriteLeafNode("Year", now.Year);
            w.WriteLeafNode("Month", now.Month);
            w.WriteLeafNode("Day", now.Day);
            w.WriteLeafNode("Hour", now.Hour);
            w.WriteLeafNode("Minute", now.Minute);
            w.WriteLeafNode("Second", now.Second);
            w.WriteLeafNode("Millisecond", now.Millisecond);
            w.EndNode(); // CreationTimeStamp

            w.WriteLeafNode("Creator", "AssetStudio");

            w.BeginNode("SceneInfo", FormatObjectName("GlobalInfo", "SceneInfo"), "UserData");
            w.WriteLeafNode("Type", "UserData");
            w.WriteLeafNode("Version", 100);
            w.BeginNode("MetaData");
            w.WriteLeafNode("Version", 100);
            w.WriteLeafNode("Title", "");
            w.WriteLeafNode("Subject", "");
            w.WriteLeafNode("Author", "");
            w.WriteLeafNode("Keywords", "");
            w.WriteLeafNode("Revision", "");
            w.WriteLeafNode("Comment", "");
            w.EndNode(); // MetaData

            w.BeginNode("Properties70");
            w.WriteP("DocumentUrl", "KString", "", "", "/model.fbx");
            w.WriteP("SrcDocumentUrl", "KString", "", "", "/model.fbx");
            w.EndNode(); // Properties70
            w.EndNode(); // SceneInfo
            w.EndNode(); // FBXHeaderExtension

            w.WriteByteArrayNode("FileId", StandardFileId);
            w.WriteLeafNode("CreationTime", now.ToString("yyyy-MM-dd HH:mm:ss:fff", CultureInfo.InvariantCulture));
            w.WriteLeafNode("Creator", "AssetStudio");
        }

        private void WriteGlobalSettingsBaseProperties(FbxStreamWriter w)
        {
            int upAxis = _axisMetadata?.UpAxis ?? 1;
            int upAxisSign = _axisMetadata?.UpAxisSign ?? 1;
            int frontAxis = _axisMetadata?.FrontAxis ?? 2;
            int frontAxisSign = _axisMetadata?.FrontAxisSign ?? 1;
            int coordAxis = _axisMetadata?.CoordAxis ?? 0;
            int coordAxisSign = _axisMetadata?.CoordAxisSign ?? 1;

            w.WriteP("UpAxis", "int", "Integer", "", upAxis);
            w.WriteP("UpAxisSign", "int", "Integer", "", upAxisSign);
            w.WriteP("FrontAxis", "int", "Integer", "", frontAxis);
            w.WriteP("FrontAxisSign", "int", "Integer", "", frontAxisSign);
            w.WriteP("CoordAxis", "int", "Integer", "", coordAxis);
            w.WriteP("CoordAxisSign", "int", "Integer", "", coordAxisSign);
            w.WriteP("OriginalUpAxis", "int", "Integer", "", -1);
            w.WriteP("OriginalUpAxisSign", "int", "Integer", "", 1);
            w.WriteP("source", "KString", "", "", "Unity3D");
            w.WriteP("platform", "KString", "", "", "Windows");

            double effectiveUnitScale = _axisMetadata.HasValue && double.IsFinite(_axisMetadata.Value.UnitScaleFactor) && _axisMetadata.Value.UnitScaleFactor > 0.0
                ? _axisMetadata.Value.UnitScaleFactor
                : 100.0 * SanitizeDouble(_scaleFactor);
            if (effectiveUnitScale <= 0)
                effectiveUnitScale = 100.0;

            w.WriteP("UnitScaleFactor", "double", "Number", "", effectiveUnitScale);
            w.WriteP("OriginalUnitScaleFactor", "double", "Number", "", effectiveUnitScale);
        }

        private BinaryPatchSlots WriteBinaryPreambleWithPlaceholders(FbxStreamWriter w)
        {
            w.BeginNode("GlobalSettings");
            w.WriteLeafNode("Version", 1000);
            w.BeginNode("Properties70");
            WriteGlobalSettingsBaseProperties(w);
            w.WritePatchableIntP("TimeMode", "enum", "", "", 0, out long timeModePos);
            w.WritePatchableDoubleP("CustomFrameRate", "double", "Number", "", 0.0, out long customFpsPos);
            w.WriteP("TimeSpanStart", "KTime", "Time", "", 0L);
            w.WritePatchableLongP("TimeSpanStop", "KTime", "Time", "", 0L, out long timeSpanStopPos);
            w.EndNode(); // Properties70
            w.EndNode(); // GlobalSettings

            WriteDocumentsAndReferences(w);

            var defTypePositions = new Dictionary<string, long>(DefinitionObjectTypes.Length, StringComparer.Ordinal);
            w.BeginNode("Definitions");
            w.WriteLeafNode("Version", 100);
            w.WritePatchableIntLeafNode("Count", 0, out long definitionsTotalPos);
            for (int i = 0; i < DefinitionObjectTypes.Length; i++)
            {
                string typeName = DefinitionObjectTypes[i];
                w.BeginNode("ObjectType", typeName);
                w.WritePatchableIntLeafNode("Count", 0, out long typeCountPos);
                defTypePositions[typeName] = typeCountPos;
                w.EndNode(); // ObjectType
            }
            w.EndNode(); // Definitions

            return new BinaryPatchSlots(timeModePos, customFpsPos, timeSpanStopPos, definitionsTotalPos, defTypePositions);
        }

        private void WriteGlobalSettingsAscii(FbxStreamWriter w, int timeMode, double fps, long maxStop)
        {
            w.BeginNode("GlobalSettings");
            w.WriteLeafNode("Version", 1000);
            w.BeginNode("Properties70");
            WriteGlobalSettingsBaseProperties(w);
            w.WriteP("TimeMode", "enum", "", "", timeMode);
            w.WriteP("CustomFrameRate", "double", "Number", "", SanitizeDouble(fps));
            w.WriteP("TimeSpanStart", "KTime", "Time", "", 0L);
            w.WriteP("TimeSpanStop", "KTime", "Time", "", maxStop);
            w.EndNode(); // Properties70
            w.EndNode(); // GlobalSettings
        }

        private void WriteDocumentsAndReferences(FbxStreamWriter w)
        {
            w.BeginNode("Documents");
            w.WriteLeafNode("Count", 1);
            w.BeginNode("Document", _documentId, FormatObjectName("Scene", "Document"), "Scene");
            w.WriteEmptyNode("Properties70");
            w.WriteLeafNode("RootNode", 0L);
            w.EndNode(); // Document
            w.EndNode(); // Documents

            w.WriteEmptyNode("References");
        }

        private void WriteDefinitionsAscii(FbxStreamWriter w)
        {
            w.BeginNode("Definitions");
            w.WriteLeafNode("Version", 100);
            w.WriteLeafNode("Count", 1 + _totalObjectCount);
            for (int i = 0; i < DefinitionObjectTypes.Length; i++)
            {
                string typeName = DefinitionObjectTypes[i];
                int typeCount = string.Equals(typeName, "GlobalSettings", StringComparison.Ordinal)
                    ? 1
                    : _objectTypeCounts.GetValueOrDefault(typeName);
                w.BeginNode("ObjectType", typeName);
                w.WriteLeafNode("Count", typeCount);
                w.EndNode();
            }
            w.EndNode(); // Definitions
        }

        private void WriteConnectionsSection(FbxStreamWriter w)
        {
            if (_connections.Count == 0)
            {
                w.WriteEmptyNode("Connections");
                return;
            }

            w.BeginNode("Connections");
            for (int i = 0; i < _connections.Count; i++)
            {
                var c = _connections[i];
                if (c.PropertyName == null)
                    w.WriteConnectionOO(c.ChildId, c.ParentId);
                else
                    w.WriteConnectionOP(c.ChildId, c.ParentId, c.PropertyName);
            }
            w.EndNode(); // Connections
        }

        private void WriteTakesSection(FbxStreamWriter w)
        {
            w.BeginNode("Takes");
            if (_takes.Count == 0)
            {
                w.WriteLeafNode("Current", "");
            }
            else
            {
                w.WriteLeafNode("Current", _takes[0].Name);
                for (int i = 0; i < _takes.Count; i++)
                {
                    var takeInfo = _takes[i];
                    w.BeginNode("Take", takeInfo.Name);
                    w.WriteLeafNode("FileName", $"{takeInfo.Name}.tak");
                    w.WriteLeafNode("LocalTime", takeInfo.Start, takeInfo.Stop);
                    w.WriteLeafNode("ReferenceTime", takeInfo.Start, takeInfo.Stop);
                    w.EndNode(); // Take
                }
            }
            w.EndNode(); // Takes
        }

        private (int TimeMode, double Fps, long MaxStop) ComputeGlobalSettingsTiming(IImported convert)
        {
            double fps = _is60Fps ? 60.0 : 30.0;
            if (convert.AnimationList != null)
            {
                for (int i = 0; i < convert.AnimationList.Count; i++)
                {
                    var sr = convert.AnimationList[i].SampleRate;
                    if (sr > 0f && !float.IsNaN(sr) && !float.IsInfinity(sr))
                    {
                        fps = sr;
                        break;
                    }
                }
            }

            int timeMode;
            if (Math.Abs(fps - 30.0) < 1e-3)
            {
                timeMode = 6; // eFrames30
                fps = 30.0;
            }
            else if (Math.Abs(fps - 60.0) < 1e-3)
            {
                timeMode = 14; // eFrames60
                fps = 60.0;
            }
            else
            {
                timeMode = 11; // eCustom
            }

            long maxStop = 0;
            for (int i = 0; i < _takes.Count; i++)
            {
                if (_takes[i].Stop > maxStop)
                    maxStop = _takes[i].Stop;
            }
            if (maxStop <= 0)
            {
                maxStop = 46186158000L;
            }

            return (timeMode, fps, maxStop);
        }

        private void WriteExportReport(string exportPath, IImported convert)
        {
            if (string.IsNullOrEmpty(_exportDirectory))
                return;

            var reportPath = Path.Combine(_exportDirectory, Path.GetFileNameWithoutExtension(exportPath) + ".fbx-export-report.txt");
            using (var writer = new StreamWriter(StageOutputPath?.Invoke(reportPath) ?? reportPath, false, Encoding.UTF8))
            {
                writer.WriteLine("AssetStudio FBX export report");
                writer.WriteLine($"Created at: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
                writer.WriteLine();
                writer.WriteLine($"Source frames: {CountFrames(convert.RootFrame)}");
                writer.WriteLine($"Source meshes: {convert.MeshList?.Count ?? 0}");
                writer.WriteLine($"Source materials: {convert.MaterialList?.Count ?? 0}");
                writer.WriteLine($"Source textures: {convert.TextureList?.Count ?? 0}");
                writer.WriteLine($"Source animations: {convert.AnimationList?.Count ?? 0}");
                writer.WriteLine();
                writer.WriteLine($"Exported frames: {_exportedFrameCount}");
                writer.WriteLine($"Exported bone models: {_exportedBoneCount}");
                writer.WriteLine($"Exported meshes: {_exportedMeshCount}");
                writer.WriteLine($"Exported skins: {_exportedSkinCount}");
                writer.WriteLine($"Candidate bone bindings: {_candidateClusterCount}");
                writer.WriteLine($"Active FBX skin clusters: {_exportedClusterCount}");
                writer.WriteLine($"Zero-weight bindings omitted: {_omittedClusterCount}");
                writer.WriteLine($"Exported materials: {_exportedMaterialCount}");
                writer.WriteLine($"Exported textures: {_exportedTextureCount}");
                writer.WriteLine($"Exported animation stacks: {_exportedAnimationStackCount}");
                writer.WriteLine($"Exported animation tracks: {_exportedAnimationTrackCount}");
                writer.WriteLine($"Exported animation curves: {_exportedAnimationCurveCount}");
                writer.WriteLine($"Missing animation track targets: {_missingAnimationTrackCount}");

                writer.WriteLine();
                writer.WriteLine("Materials:");
                if (convert.MaterialList?.Count > 0)
                {
                    foreach (var material in convert.MaterialList)
                    {
                        writer.WriteLine($"  {material.Name} ({material.Textures?.Count ?? 0} textures)");
                    }
                }
                else
                {
                    writer.WriteLine("  <none>");
                }

                writer.WriteLine();
                writer.WriteLine("Mesh material assignments:");
                if (convert.MeshList?.Count > 0)
                {
                    int diagCursor = 0;
                    foreach (var mesh in convert.MeshList)
                    {
                        writer.WriteLine($"  Mesh: {mesh.Path ?? "<no path>"}");
                        if (diagCursor < _meshDiagnostics.Count && string.Equals(_meshDiagnostics[diagCursor].Path, mesh.Path ?? "<no path>", StringComparison.Ordinal))
                        {
                            var diag = _meshDiagnostics[diagCursor++];
                            for (int i = 0; i < diag.Submeshes.Count; i++)
                            {
                                var subDiag = diag.Submeshes[i];
                                writer.WriteLine($"    Submesh {i}: {subDiag.Material} ({subDiag.RawFaceCount} faces)");
                            }
                        }
                        else
                        {
                            var flatSubs = mesh.GetFlatSubmeshes();
                            if (flatSubs != null)
                            {
                                for (int i = 0; i < flatSubs.Length; i++)
                                {
                                    var fs = flatSubs[i];
                                    writer.WriteLine($"    Submesh {i}: {fs.Material ?? "<none>"} ({fs.IndexCount / 3} faces)");
                                }
                            }
                            else if (!mesh.HasFlatData && mesh.SubmeshList != null)
                            {
                                for (var i = 0; i < mesh.SubmeshList.Count; i++)
                                {
                                    var submesh = mesh.SubmeshList[i];
                                    writer.WriteLine($"    Submesh {i}: {submesh.Material ?? "<none>"} ({submesh.FaceList?.Count ?? 0} faces)");
                                }
                            }
                        }
                    }
                }
                else
                {
                    writer.WriteLine("  <none>");
                }

                writer.WriteLine();
                writer.WriteLine("Mesh Diagnostics & Statistics:");
                if (_meshDiagnostics.Count > 0)
                {
                    foreach (var mDiag in _meshDiagnostics)
                    {
                        writer.WriteLine($"  Mesh: {mDiag.Path}");
                        writer.WriteLine($"    Vertex Count: {mDiag.VertexCount}");
                        writer.WriteLine($"    Polygon Count (written): {mDiag.PolygonCount}");
                        writer.WriteLine($"    Min Index Written: {(mDiag.MinIndex == int.MaxValue ? -1 : mDiag.MinIndex)}");
                        writer.WriteLine($"    Max Index Written: {mDiag.MaxIndex}");
                        writer.WriteLine($"    Skipped Faces Count (out of range): {mDiag.SkippedFaces}");
                        writer.WriteLine("    Submeshes:");
                        foreach (var sDiag in mDiag.Submeshes)
                        {
                            writer.WriteLine($"      Submesh {sDiag.Index}:");
                            writer.WriteLine($"        Material: {sDiag.Material}");
                            writer.WriteLine($"        Base Vertex: {sDiag.BaseVertex}");
                            writer.WriteLine($"        First Vertex (Min Index): {(sDiag.FirstVertex == int.MaxValue ? -1 : sDiag.FirstVertex)}");
                            writer.WriteLine($"        Vertex Count (Index range length): {sDiag.VertexCount}");
                            writer.WriteLine($"        Index Count: {sDiag.IndexCount}");
                            writer.WriteLine($"        Index Range: {(sDiag.MinIndex == int.MaxValue ? -1 : sDiag.MinIndex)} to {sDiag.MaxIndex}");
                        }
                    }
                }
                else
                {
                    writer.WriteLine("  <none>");
                }
            }
        }

        private static int CountFrames(ImportedFrame? frame)
        {
            if (frame == null)
                return 0;

            var count = 1;
            for (int i = 0; i < frame.Count; i++)
                count += CountFrames(frame[i]);
            return count;
        }

        private long GenId()
        {
            return _nextId++;
        }

        private static void WriteColorP(FbxStreamWriter w, string name, Color color)
        {
            w.WriteP(name, "Color", "", "A", SanitizeFinite(color.R), SanitizeFinite(color.G), SanitizeFinite(color.B));
        }

        private static double SanitizeFinite(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return 0;

            return value;
        }

        private static double SanitizeDouble(double value)
        {
            if (double.IsNaN(value) || double.IsInfinity(value))
                return 0;

            if (Math.Abs(value) < 1e-12)
                return 0;

            return value;
        }

        private static string NormalizeBinaryObjectName(string strValue)
        {
            if (string.IsNullOrEmpty(strValue) || strValue.IndexOf('\0') >= 0)
                return strValue;

            int sep = strValue.IndexOf("::", StringComparison.Ordinal);
            if (sep > 0)
            {
                var prefix = strValue.AsSpan(0, sep);
                if (IsFbxObjectClassPrefix(prefix))
                {
                    return string.Concat(strValue.AsSpan(sep + 2), "\0\u0001", prefix);
                }
            }

            return strValue;
        }

        private static bool IsFbxObjectClassPrefix(ReadOnlySpan<char> prefix)
        {
            return prefix.SequenceEqual("Model")
                || prefix.SequenceEqual("Geometry")
                || prefix.SequenceEqual("Material")
                || prefix.SequenceEqual("Texture")
                || prefix.SequenceEqual("Video")
                || prefix.SequenceEqual("Deformer")
                || prefix.SequenceEqual("SubDeformer")
                || prefix.SequenceEqual("Pose")
                || prefix.SequenceEqual("AnimStack")
                || prefix.SequenceEqual("AnimationStack")
                || prefix.SequenceEqual("AnimLayer")
                || prefix.SequenceEqual("AnimationLayer")
                || prefix.SequenceEqual("AnimCurveNode")
                || prefix.SequenceEqual("AnimationCurveNode")
                || prefix.SequenceEqual("AnimCurve")
                || prefix.SequenceEqual("AnimationCurve")
                || prefix.SequenceEqual("NodeAttribute")
                || prefix.SequenceEqual("SceneInfo")
                || prefix.SequenceEqual("Document");
        }

        // ------------------------------------------------------------------
        // Streaming SOH-Buffered Binary & ASCII FBX Writers
        // ------------------------------------------------------------------

        private sealed class BufferedBinaryFbxStream : Stream
        {
            private FileStream? _inner;
            private readonly bool _leaveOpen;
            private byte[]? _buf;
            private long _bufFileOffset;
            private int _bufCount;

            public BufferedBinaryFbxStream(FileStream inner, bool leaveOpen)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _leaveOpen = leaveOpen;
                _buf = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
                _bufFileOffset = inner.Position;
                _bufCount = 0;
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => _inner != null;
            public override long Length => _bufFileOffset + _bufCount;

            public override long Position
            {
                get => _bufFileOffset + _bufCount;
                set => throw new NotSupportedException();
            }

            public override void WriteByte(byte value)
            {
                if (_bufCount == StreamBufferSize)
                    FlushBuffer();

                _buf![_bufCount++] = value;
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
                Write(buffer.AsSpan(offset, count));
            }

            public override void Write(ReadOnlySpan<byte> buffer)
            {
                int offset = 0;
                while (offset < buffer.Length)
                {
                    int space = StreamBufferSize - _bufCount;
                    if (space == 0)
                    {
                        FlushBuffer();
                        space = StreamBufferSize;
                    }

                    int remaining = buffer.Length - offset;
                    if (_bufCount == 0 && remaining >= StreamBufferSize)
                    {
                        _inner!.Write(buffer.Slice(offset));
                        _bufFileOffset += remaining;
                        return;
                    }

                    int toCopy = remaining < space ? remaining : space;
                    buffer.Slice(offset, toCopy).CopyTo(_buf.AsSpan(_bufCount));
                    _bufCount += toCopy;
                    offset += toCopy;
                }
            }

            public void PatchBytes(long fileOffset, ReadOnlySpan<byte> data)
            {
                if (fileOffset >= _bufFileOffset && fileOffset + data.Length <= _bufFileOffset + _bufCount)
                {
                    data.CopyTo(_buf.AsSpan((int)(fileOffset - _bufFileOffset), data.Length));
                    return;
                }

                FlushBuffer();
                long endPos = _bufFileOffset;
                _inner!.Position = fileOffset;
                _inner.Write(data);
                _inner.Position = endPos;
            }

            private void FlushBuffer()
            {
                if (_bufCount > 0)
                {
                    _inner!.Write(_buf!, 0, _bufCount);
                    _bufFileOffset += _bufCount;
                    _bufCount = 0;
                }
            }

            public override void Flush()
            {
                FlushBuffer();
                _inner?.Flush();
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    var inner = _inner;
                    var buf = _buf;
                    if (inner != null && buf != null)
                    {
                        try
                        {
                            FlushBuffer();
                            inner.Flush();
                        }
                        catch
                        {
                        }
                    }

                    _buf = null;
                    if (buf != null)
                    {
                        ArrayPool<byte>.Shared.Return(buf);
                    }

                    _inner = null;
                    if (inner != null && !_leaveOpen)
                    {
                        inner.Dispose();
                    }
                }
                base.Dispose(disposing);
            }
        }

        private sealed class BufferedAsciiFbxStream : IDisposable
        {
            private Stream? _inner;
            private readonly bool _leaveOpen;
            private byte[]? _buf;
            private int _bufCount;

            public BufferedAsciiFbxStream(Stream inner, bool leaveOpen)
            {
                _inner = inner ?? throw new ArgumentNullException(nameof(inner));
                _leaveOpen = leaveOpen;
                _buf = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
                _bufCount = 0;
            }

            public void WriteByte(byte value)
            {
                if (_bufCount == StreamBufferSize)
                    FlushBuffer();

                _buf![_bufCount++] = value;
            }

            public void WriteBytes(ReadOnlySpan<byte> bytes)
            {
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int space = StreamBufferSize - _bufCount;
                    if (space == 0)
                    {
                        FlushBuffer();
                        space = StreamBufferSize;
                    }

                    int remaining = bytes.Length - offset;
                    if (_bufCount == 0 && remaining >= StreamBufferSize)
                    {
                        _inner!.Write(bytes.Slice(offset));
                        return;
                    }

                    int toCopy = remaining < space ? remaining : space;
                    bytes.Slice(offset, toCopy).CopyTo(_buf.AsSpan(_bufCount));
                    _bufCount += toCopy;
                    offset += toCopy;
                }
            }

            public void WriteAscii(ReadOnlySpan<char> text)
            {
                int offset = 0;
                while (offset < text.Length)
                {
                    int space = StreamBufferSize - _bufCount;
                    if (space == 0)
                    {
                        FlushBuffer();
                        space = StreamBufferSize;
                    }

                    int count = text.Length - offset;
                    if (count > space) count = space;

                    var dst = _buf!;
                    int dstPos = _bufCount;
                    for (int i = 0; i < count; i++)
                    {
                        dst[dstPos + i] = (byte)text[offset + i];
                    }
                    _bufCount = dstPos + count;
                    offset += count;
                }
            }

            public void WriteUtf8(string? text)
            {
                if (string.IsNullOrEmpty(text))
                    return;

                int maxBytes = Encoding.UTF8.GetMaxByteCount(text.Length);
                if (maxBytes <= 512)
                {
                    Span<byte> tmp = stackalloc byte[512];
                    int written = Encoding.UTF8.GetBytes(text.AsSpan(), tmp);
                    WriteBytes(tmp.Slice(0, written));
                }
                else
                {
                    byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
                    try
                    {
                        int written = Encoding.UTF8.GetBytes(text.AsSpan(), rented);
                        WriteBytes(rented.AsSpan(0, written));
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
            }

            public void WriteTabs(int count)
            {
                while (count > 0)
                {
                    int chunk = count < TabBytes.Length ? count : TabBytes.Length;
                    WriteBytes(TabBytes.AsSpan(0, chunk));
                    count -= chunk;
                }
            }

            public int WriteInt(int value)
            {
                Span<char> chars = stackalloc char[16];
                value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
                WriteAscii(chars.Slice(0, written));
                return written;
            }

            public int WriteLong(long value)
            {
                Span<char> chars = stackalloc char[24];
                value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
                WriteAscii(chars.Slice(0, written));
                return written;
            }

            public int WriteDouble(double value)
            {
                Span<char> chars = stackalloc char[32];
                value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
                WriteAscii(chars.Slice(0, written));
                return written;
            }

            public int WriteFloat(float value)
            {
                Span<char> chars = stackalloc char[32];
                value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
                WriteAscii(chars.Slice(0, written));
                return written;
            }

            public int WriteByteNumber(byte value)
            {
                Span<char> chars = stackalloc char[4];
                value.TryFormat(chars, out int written, default, CultureInfo.InvariantCulture);
                WriteAscii(chars.Slice(0, written));
                return written;
            }

            public void Flush()
            {
                FlushBuffer();
                _inner?.Flush();
            }

            private void FlushBuffer()
            {
                if (_bufCount > 0)
                {
                    _inner!.Write(_buf!, 0, _bufCount);
                    _bufCount = 0;
                }
            }

            public void Dispose()
            {
                var inner = _inner;
                var buf = _buf;
                if (inner != null && buf != null)
                {
                    try
                    {
                        FlushBuffer();
                        inner.Flush();
                    }
                    catch
                    {
                    }
                }

                _buf = null;
                if (buf != null)
                {
                    ArrayPool<byte>.Shared.Return(buf);
                }

                _inner = null;
                if (inner != null && !_leaveOpen)
                {
                    inner.Dispose();
                }
            }
        }

        private struct OpenBinaryNode
        {
            public long StartPos;
            public long PropStartPos;
            public long PropEndPos;
            public bool HasChildren;
            public bool AlwaysSentinel;
        }

        private sealed class FbxStreamWriter : IDisposable
        {
            public readonly bool IsAscii;
            private readonly bool _use64Bit;
            private readonly int _versionNumber;
            private readonly int _baseIndent;
            internal BufferedBinaryFbxStream? BinaryStream;
            internal BufferedAsciiFbxStream? AsciiStream;
            private readonly OpenBinaryNode[] _binStack = new OpenBinaryNode[16];
            private int _depth;
            private ZLibEncoder? _zlibEncoder;
            private byte[]? _zlibOutputBuf;

            public int CurrentIndent => _baseIndent + _depth;
            public bool IsTopLevel => _depth == 0 && _baseIndent == 0;

            private FbxStreamWriter(bool isAscii, int versionNumber, bool use64Bit, int baseIndent, BufferedBinaryFbxStream? bin, BufferedAsciiFbxStream? ascii)
            {
                IsAscii = isAscii;
                _versionNumber = versionNumber;
                _use64Bit = use64Bit;
                _baseIndent = baseIndent;
                BinaryStream = bin;
                AsciiStream = ascii;
            }

            public static FbxStreamWriter CreateBinary(FileStream stream, int versionNumber, bool use64Bit, bool leaveOpen)
            {
                return new FbxStreamWriter(false, versionNumber, use64Bit, 0, new BufferedBinaryFbxStream(stream, leaveOpen), null);
            }

            public static FbxStreamWriter CreateAscii(Stream stream, int versionNumber, int baseIndent, bool leaveOpen)
            {
                return new FbxStreamWriter(true, versionNumber, false, baseIndent, null, new BufferedAsciiFbxStream(stream, leaveOpen));
            }

            public void WriteFileHeader()
            {
                if (IsAscii)
                {
                    int major = _versionNumber / 1000;
                    int minor = (_versionNumber / 100) % 10;
                    AsciiStream!.WriteAscii("; FBX ");
                    AsciiStream.WriteInt(major);
                    AsciiStream.WriteByte((byte)'.');
                    AsciiStream.WriteInt(minor);
                    AsciiStream.WriteAscii(".0 project file\n\n");
                }
                else
                {
                    BinaryStream!.Write(BinaryHeadMagic);
                    WriteRawInt32(_versionNumber);
                }
            }

            public void WriteBinaryFooter()
            {
                var bin = BinaryStream!;
                bin.Write(_use64Bit ? BinaryNullSentinel64 : BinaryNullSentinel32);
                bin.Write(BinaryFootId);
                WriteRawInt32(0);

                long pos = bin.Position;
                int pad = (int)(((pos + 15) & ~15) - pos);
                if (pad == 0) pad = 16;
                Span<byte> padBytes = stackalloc byte[16];
                padBytes.Clear();
                bin.Write(padBytes.Slice(0, pad));

                WriteRawInt32(_versionNumber);
                bin.Write(BinaryFooterZeros120);
                bin.Write(BinaryExtMagic);
            }

            public void WriteAsciiRaw(ReadOnlySpan<char> raw)
            {
                AsciiStream!.WriteAscii(raw);
            }

            public void Flush()
            {
                BinaryStream?.Flush();
                AsciiStream?.Flush();
            }

            internal ZLibEncoder AcquireZLibEncoder()
            {
                if (_zlibEncoder == null)
                {
                    _zlibEncoder = new ZLibEncoder(quality: 1);
                }
                else
                {
                    _zlibEncoder.Reset();
                }

                return _zlibEncoder;
            }

            internal byte[] GetZLibOutputBuffer()
            {
                return _zlibOutputBuf ??= ArrayPool<byte>.Shared.Rent(ZlibOutputChunkSize);
            }

            public void Dispose()
            {
                _zlibEncoder?.Dispose();
                _zlibEncoder = null;
                if (_zlibOutputBuf != null)
                {
                    ArrayPool<byte>.Shared.Return(_zlibOutputBuf);
                    _zlibOutputBuf = null;
                }
                BinaryStream?.Dispose();
                BinaryStream = null;
                AsciiStream?.Dispose();
                AsciiStream = null;
            }

            private void MarkParentHasChild()
            {
                if (!IsAscii && _depth > 0)
                    _binStack[_depth - 1].HasChildren = true;
            }

            public void BeginNode(string name)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": {\n");
                    _depth++;
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 0, out long propStart);
                    _binStack[_depth++] = new OpenBinaryNode
                    {
                        StartPos = startPos,
                        PropStartPos = propStart,
                        PropEndPos = propStart,
                        HasChildren = false,
                        AlwaysSentinel = false
                    };
                }
            }

            public void BeginNode(string name, int p0)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    a.WriteInt(p0);
                    a.WriteAscii(" {\n");
                    _depth++;
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
                    WriteBinaryIntProp(p0);
                    _binStack[_depth++] = new OpenBinaryNode
                    {
                        StartPos = startPos,
                        PropStartPos = propStart,
                        PropEndPos = BinaryStream!.Position,
                        HasChildren = false,
                        AlwaysSentinel = false
                    };
                }
            }

            public void BeginNode(string name, string p0)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    WriteAsciiString(p0);
                    a.WriteAscii(" {\n");
                    _depth++;
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
                    WriteBinaryStringProp(p0);
                    _binStack[_depth++] = new OpenBinaryNode
                    {
                        StartPos = startPos,
                        PropStartPos = propStart,
                        PropEndPos = BinaryStream!.Position,
                        HasChildren = false,
                        AlwaysSentinel = false
                    };
                }
            }

            public void BeginNode(string name, string p0, string p1)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    WriteAsciiString(p0);
                    a.WriteAscii(", ");
                    WriteAsciiString(p1);
                    a.WriteAscii(" {\n");
                    _depth++;
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 2, out long propStart);
                    WriteBinaryStringProp(p0);
                    WriteBinaryStringProp(p1);
                    _binStack[_depth++] = new OpenBinaryNode
                    {
                        StartPos = startPos,
                        PropStartPos = propStart,
                        PropEndPos = BinaryStream!.Position,
                        HasChildren = false,
                        AlwaysSentinel = false
                    };
                }
            }

            public void BeginNode(string name, long p0, string p1, string p2, bool alwaysSentinel = false)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    a.WriteLong(p0);
                    a.WriteAscii(", ");
                    WriteAsciiString(p1);
                    a.WriteAscii(", ");
                    WriteAsciiString(p2);
                    a.WriteAscii(" {\n");
                    _depth++;
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 3, out long propStart);
                    WriteBinaryLongProp(p0);
                    WriteBinaryStringProp(p1);
                    WriteBinaryStringProp(p2);
                    _binStack[_depth++] = new OpenBinaryNode
                    {
                        StartPos = startPos,
                        PropStartPos = propStart,
                        PropEndPos = BinaryStream!.Position,
                        HasChildren = false,
                        AlwaysSentinel = alwaysSentinel
                    };
                }
            }

            public void EndNode()
            {
                if (IsAscii)
                {
                    _depth--;
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii("}\n");
                    if (IsTopLevel)
                        a.WriteByte((byte)'\n');
                }
                else
                {
                    var frame = _binStack[--_depth];
                    var bin = BinaryStream!;
                    if (frame.HasChildren || frame.AlwaysSentinel)
                    {
                        bin.Write(_use64Bit ? BinaryNullSentinel64 : BinaryNullSentinel32);
                    }
                    long endPos = bin.Position;
                    PatchBinaryNodeHeader(frame.StartPos, endPos, frame.PropEndPos - frame.PropStartPos);
                }
            }

            public void WriteEmptyNode(string name)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(":\n");
                    if (IsTopLevel)
                        a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 0, out _);
                    PatchBinaryNodeHeader(startPos, BinaryStream!.Position, propLen: 0);
                }
            }

            public void WriteAnimationLayerNode(long id, string formattedName)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii("AnimationLayer: ");
                    a.WriteLong(id);
                    a.WriteAscii(", ");
                    WriteAsciiString(formattedName);
                    a.WriteAscii(", \"\"\n");
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("AnimationLayer", propCount: 3, out long propStart);
                    WriteBinaryLongProp(id);
                    WriteBinaryStringProp(formattedName);
                    WriteBinaryStringProp("");
                    long propEnd = BinaryStream!.Position;
                    BinaryStream.Write(_use64Bit ? BinaryNullSentinel64 : BinaryNullSentinel32);
                    PatchBinaryNodeHeader(startPos, BinaryStream.Position, propEnd - propStart);
                }
            }

            public void WriteLeafNode(string name, int value)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    a.WriteInt(value);
                    a.WriteByte((byte)'\n');
                    if (IsTopLevel) a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
                    WriteBinaryIntProp(value);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WritePatchableIntLeafNode(string name, int placeholder, out long valuePatchPos)
            {
                MarkParentHasChild();
                long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
                BinaryStream!.WriteByte((byte)'I');
                valuePatchPos = BinaryStream.Position;
                WriteRawInt32(placeholder);
                long endPos = BinaryStream.Position;
                PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
            }

            public void WriteLeafNode(string name, long value)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    a.WriteLong(value);
                    a.WriteByte((byte)'\n');
                    if (IsTopLevel) a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
                    WriteBinaryLongProp(value);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteLeafNode(string name, long v0, long v1)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    a.WriteLong(v0);
                    a.WriteAscii(", ");
                    a.WriteLong(v1);
                    a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 2, out long propStart);
                    WriteBinaryLongProp(v0);
                    WriteBinaryLongProp(v1);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteLeafNode(string name, double value)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    a.WriteDouble(value);
                    a.WriteByte((byte)'\n');
                    if (IsTopLevel) a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
                    WriteBinaryDoubleProp(value);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteLeafNode(string name, string value)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": ");
                    WriteAsciiString(value);
                    a.WriteByte((byte)'\n');
                    if (IsTopLevel) a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
                    WriteBinaryStringProp(value);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteByteArrayNode(string name, ReadOnlySpan<byte> bytes)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": *");
                    a.WriteInt(bytes.Length);
                    a.WriteAscii(" {\n");
                    a.WriteTabs(CurrentIndent + 1);
                    a.WriteAscii("a: ");
                    int lineLen = CurrentIndent + 1 + 3;
                    for (int i = 0; i < bytes.Length; i++)
                    {
                        if (i > 0)
                        {
                            a.WriteByte((byte)',');
                            lineLen++;
                            if (lineLen >= AsciiArrayMaxLineLength)
                            {
                                a.WriteByte((byte)'\n');
                                lineLen = 0;
                            }
                        }
                        lineLen += a.WriteByteNumber(bytes[i]);
                    }
                    a.WriteByte((byte)'\n');
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii("}\n");
                    if (IsTopLevel) a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStart);
                    BinaryStream!.WriteByte((byte)'R');
                    WriteRawInt32(bytes.Length);
                    BinaryStream.Write(bytes);
                    long endPos = BinaryStream.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteConnectionOO(long childId, long parentId)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii("C: \"OO\", ");
                    a.WriteLong(childId);
                    a.WriteAscii(", ");
                    a.WriteLong(parentId);
                    a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("C", propCount: 3, out long propStart);
                    WriteBinaryStringProp("OO");
                    WriteBinaryLongProp(childId);
                    WriteBinaryLongProp(parentId);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteConnectionOP(long childId, long parentId, string propertyName)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii("C: \"OP\", ");
                    a.WriteLong(childId);
                    a.WriteAscii(", ");
                    a.WriteLong(parentId);
                    a.WriteAscii(", ");
                    WriteAsciiString(propertyName);
                    a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("C", propCount: 4, out long propStart);
                    WriteBinaryStringProp("OP");
                    WriteBinaryLongProp(childId);
                    WriteBinaryLongProp(parentId);
                    WriteBinaryStringProp(propertyName);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteP(string name, string type1, string type2, string flags)
            {
                if (IsAscii)
                {
                    WriteAsciiPHeader(name, type1, type2, flags);
                    AsciiStream!.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("P", propCount: 4, out long propStart);
                    WriteBinaryStringProp(name);
                    WriteBinaryStringProp(type1);
                    WriteBinaryStringProp(type2);
                    WriteBinaryStringProp(flags);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteP(string name, string type1, string type2, string flags, int value)
            {
                if (IsAscii)
                {
                    WriteAsciiPHeader(name, type1, type2, flags);
                    AsciiStream!.WriteAscii(", ");
                    AsciiStream.WriteInt(value);
                    AsciiStream.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
                    WriteBinaryStringProp(name);
                    WriteBinaryStringProp(type1);
                    WriteBinaryStringProp(type2);
                    WriteBinaryStringProp(flags);
                    WriteBinaryIntProp(value);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WritePatchableIntP(string name, string type1, string type2, string flags, int placeholder, out long valuePatchPos)
            {
                MarkParentHasChild();
                long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
                WriteBinaryStringProp(name);
                WriteBinaryStringProp(type1);
                WriteBinaryStringProp(type2);
                WriteBinaryStringProp(flags);
                BinaryStream!.WriteByte((byte)'I');
                valuePatchPos = BinaryStream.Position;
                WriteRawInt32(placeholder);
                long endPos = BinaryStream.Position;
                PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
            }

            public void WriteP(string name, string type1, string type2, string flags, long value)
            {
                if (IsAscii)
                {
                    WriteAsciiPHeader(name, type1, type2, flags);
                    AsciiStream!.WriteAscii(", ");
                    AsciiStream.WriteLong(value);
                    AsciiStream.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
                    WriteBinaryStringProp(name);
                    WriteBinaryStringProp(type1);
                    WriteBinaryStringProp(type2);
                    WriteBinaryStringProp(flags);
                    WriteBinaryLongProp(value);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WritePatchableLongP(string name, string type1, string type2, string flags, long placeholder, out long valuePatchPos)
            {
                MarkParentHasChild();
                long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
                WriteBinaryStringProp(name);
                WriteBinaryStringProp(type1);
                WriteBinaryStringProp(type2);
                WriteBinaryStringProp(flags);
                BinaryStream!.WriteByte((byte)'L');
                valuePatchPos = BinaryStream.Position;
                WriteRawInt64(placeholder);
                long endPos = BinaryStream.Position;
                PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
            }

            public void WriteP(string name, string type1, string type2, string flags, double value)
            {
                if (IsAscii)
                {
                    WriteAsciiPHeader(name, type1, type2, flags);
                    AsciiStream!.WriteAscii(", ");
                    AsciiStream.WriteDouble(value);
                    AsciiStream.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
                    WriteBinaryStringProp(name);
                    WriteBinaryStringProp(type1);
                    WriteBinaryStringProp(type2);
                    WriteBinaryStringProp(flags);
                    WriteBinaryDoubleProp(value);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WritePatchableDoubleP(string name, string type1, string type2, string flags, double placeholder, out long valuePatchPos)
            {
                MarkParentHasChild();
                long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
                WriteBinaryStringProp(name);
                WriteBinaryStringProp(type1);
                WriteBinaryStringProp(type2);
                WriteBinaryStringProp(flags);
                BinaryStream!.WriteByte((byte)'D');
                valuePatchPos = BinaryStream.Position;
                WriteRawDouble(placeholder);
                long endPos = BinaryStream.Position;
                PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
            }

            public void WriteP(string name, string type1, string type2, string flags, string value)
            {
                if (IsAscii)
                {
                    WriteAsciiPHeader(name, type1, type2, flags);
                    AsciiStream!.WriteAscii(", ");
                    WriteAsciiString(value);
                    AsciiStream.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("P", propCount: 5, out long propStart);
                    WriteBinaryStringProp(name);
                    WriteBinaryStringProp(type1);
                    WriteBinaryStringProp(type2);
                    WriteBinaryStringProp(flags);
                    WriteBinaryStringProp(value);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public void WriteP(string name, string type1, string type2, string flags, double x, double y, double z)
            {
                if (IsAscii)
                {
                    WriteAsciiPHeader(name, type1, type2, flags);
                    var a = AsciiStream!;
                    a.WriteAscii(", ");
                    a.WriteDouble(x);
                    a.WriteAscii(", ");
                    a.WriteDouble(y);
                    a.WriteAscii(", ");
                    a.WriteDouble(z);
                    a.WriteByte((byte)'\n');
                }
                else
                {
                    MarkParentHasChild();
                    long startPos = BeginBinaryNodeHeader("P", propCount: 7, out long propStart);
                    WriteBinaryStringProp(name);
                    WriteBinaryStringProp(type1);
                    WriteBinaryStringProp(type2);
                    WriteBinaryStringProp(flags);
                    WriteBinaryDoubleProp(x);
                    WriteBinaryDoubleProp(y);
                    WriteBinaryDoubleProp(z);
                    long endPos = BinaryStream!.Position;
                    PatchBinaryNodeHeader(startPos, endPos, endPos - propStart);
                }
            }

            public FbxArrayScope BeginArrayNode(string name, char typeChar, int elemSize, int totalCount)
            {
                if (IsAscii)
                {
                    var a = AsciiStream!;
                    a.WriteTabs(CurrentIndent);
                    a.WriteAscii(name);
                    a.WriteAscii(": *");
                    a.WriteInt(totalCount);
                    a.WriteAscii(" {\n");
                    a.WriteTabs(CurrentIndent + 1);
                    a.WriteAscii("a: ");
                    return new FbxArrayScope(this, isAscii: true, 0, 0, 0, 0, false, null, null, CurrentIndent + 1 + 3);
                }
                else
                {
                    MarkParentHasChild();
                    long nodeStartPos = BeginBinaryNodeHeader(name, propCount: 1, out long propStartPos);
                    var bin = BinaryStream!;
                    bin.WriteByte((byte)typeChar);
                    WriteRawInt32(totalCount);

                    long uncompressedBytes = (long)totalCount * elemSize;
                    if (uncompressedBytes < BinaryCompressionThreshold)
                    {
                        WriteRawInt32(0); // encoding = 0 (uncompressed)
                        WriteRawInt32((int)uncompressedBytes);
                        byte[]? chunkBuf = totalCount > 0 ? ArrayPool<byte>.Shared.Rent(4096) : null;
                        return new FbxArrayScope(this, isAscii: false, nodeStartPos, propStartPos, 0, 0, false, null, chunkBuf, 0);
                    }
                    else
                    {
                        WriteRawInt32(1); // encoding = 1 (zlib compressed)
                        long compLenPatchPos = bin.Position;
                        WriteRawInt32(0); // compressed length placeholder
                        long payloadStartPos = bin.Position;

                        var encoder = AcquireZLibEncoder();
                        byte[] chunkBuf = ArrayPool<byte>.Shared.Rent(ArrayChunkSize);
                        return new FbxArrayScope(this, isAscii: false, nodeStartPos, propStartPos, compLenPatchPos, payloadStartPos, true, encoder, chunkBuf, 0);
                    }
                }
            }

            public void WriteDoubleArrayNode(string name, ReadOnlySpan<double> values)
            {
                using var arr = BeginArrayNode(name, 'd', 8, values.Length);
                for (int i = 0; i < values.Length; i++)
                    arr.WriteDouble(values[i]);
            }

            public void WriteFloatArrayNode(string name, ReadOnlySpan<float> values)
            {
                using var arr = BeginArrayNode(name, 'f', 4, values.Length);
                for (int i = 0; i < values.Length; i++)
                    arr.WriteFloat(values[i]);
            }

            public void WriteIntArrayNode(string name, ReadOnlySpan<int> values)
            {
                using var arr = BeginArrayNode(name, 'i', 4, values.Length);
                for (int i = 0; i < values.Length; i++)
                    arr.WriteInt(values[i]);
            }

            public void WriteLongArrayNode(string name, ReadOnlySpan<long> values)
            {
                using var arr = BeginArrayNode(name, 'l', 8, values.Length);
                for (int i = 0; i < values.Length; i++)
                    arr.WriteLong(values[i]);
            }

            public void PatchInt32(long pos, int value)
            {
                Span<byte> b = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(b, value);
                BinaryStream!.PatchBytes(pos, b);
            }

            public void PatchInt64(long pos, long value)
            {
                Span<byte> b = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(b, value);
                BinaryStream!.PatchBytes(pos, b);
            }

            public void PatchDouble(long pos, double value)
            {
                Span<byte> b = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(b, BitConverter.DoubleToInt64Bits(value));
                BinaryStream!.PatchBytes(pos, b);
            }

            internal void PatchBinaryNodeHeader(long startPos, long endOffset, long propLen)
            {
                var bin = BinaryStream!;
                if (_use64Bit)
                {
                    Span<byte> endBytes = stackalloc byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(endBytes, (ulong)endOffset);
                    bin.PatchBytes(startPos, endBytes);

                    Span<byte> propBytes = stackalloc byte[8];
                    BinaryPrimitives.WriteUInt64LittleEndian(propBytes, (ulong)propLen);
                    bin.PatchBytes(startPos + 16, propBytes);
                }
                else
                {
                    if ((ulong)endOffset > uint.MaxValue)
                        throw new InvalidOperationException($"Binary FBX 7400 node offset ({endOffset}) exceeded 32-bit limit; use FBX 7500 (versionIndex >= 5).");

                    Span<byte> endBytes = stackalloc byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(endBytes, (uint)endOffset);
                    bin.PatchBytes(startPos, endBytes);

                    Span<byte> propBytes = stackalloc byte[4];
                    BinaryPrimitives.WriteUInt32LittleEndian(propBytes, (uint)propLen);
                    bin.PatchBytes(startPos + 8, propBytes);
                }
            }

            private void WriteAsciiPHeader(string name, string type1, string type2, string flags)
            {
                var a = AsciiStream!;
                a.WriteTabs(CurrentIndent);
                a.WriteAscii("P: ");
                WriteAsciiString(name);
                a.WriteAscii(", ");
                WriteAsciiString(type1);
                a.WriteAscii(", ");
                WriteAsciiString(type2);
                a.WriteAscii(", ");
                WriteAsciiString(flags);
            }

            private void WriteAsciiString(string? value)
            {
                var a = AsciiStream!;
                a.WriteByte((byte)'"');
                a.WriteUtf8(value);
                a.WriteByte((byte)'"');
            }

            private long BeginBinaryNodeHeader(string name, int propCount, out long propStartPos)
            {
                var bin = BinaryStream!;
                long startPos = bin.Position;

                if (_use64Bit)
                {
                    Span<byte> hdr = stackalloc byte[24];
                    hdr.Clear();
                    BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(8, 8), (ulong)propCount);
                    bin.Write(hdr);
                }
                else
                {
                    Span<byte> hdr = stackalloc byte[12];
                    hdr.Clear();
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(4, 4), (uint)propCount);
                    bin.Write(hdr);
                }

                if (string.IsNullOrEmpty(name))
                {
                    bin.WriteByte(0);
                }
                else
                {
                    int maxBytes = Encoding.UTF8.GetMaxByteCount(name.Length);
                    if (maxBytes <= 512)
                    {
                        Span<byte> nameBuf = stackalloc byte[512];
                        int encoded = Encoding.UTF8.GetBytes(name.AsSpan(), nameBuf);
                        int nameLen = encoded < 255 ? encoded : 255;
                        bin.WriteByte((byte)nameLen);
                        bin.Write(nameBuf.Slice(0, nameLen));
                    }
                    else
                    {
                        byte[] rented = ArrayPool<byte>.Shared.Rent(maxBytes);
                        try
                        {
                            int encoded = Encoding.UTF8.GetBytes(name.AsSpan(), rented);
                            int nameLen = encoded < 255 ? encoded : 255;
                            bin.WriteByte((byte)nameLen);
                            bin.Write(rented.AsSpan(0, nameLen));
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(rented);
                        }
                    }
                }

                propStartPos = bin.Position;
                return startPos;
            }

            private void WriteRawInt32(int value)
            {
                Span<byte> b = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(b, value);
                BinaryStream!.Write(b);
            }

            private void WriteRawInt64(long value)
            {
                Span<byte> b = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(b, value);
                BinaryStream!.Write(b);
            }

            private void WriteRawDouble(double value)
            {
                Span<byte> b = stackalloc byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(b, BitConverter.DoubleToInt64Bits(value));
                BinaryStream!.Write(b);
            }

            private void WriteBinaryIntProp(int value)
            {
                Span<byte> b = stackalloc byte[5];
                b[0] = (byte)'I';
                BinaryPrimitives.WriteInt32LittleEndian(b.Slice(1, 4), value);
                BinaryStream!.Write(b);
            }

            private void WriteBinaryLongProp(long value)
            {
                Span<byte> b = stackalloc byte[9];
                b[0] = (byte)'L';
                BinaryPrimitives.WriteInt64LittleEndian(b.Slice(1, 8), value);
                BinaryStream!.Write(b);
            }

            private void WriteBinaryDoubleProp(double value)
            {
                Span<byte> b = stackalloc byte[9];
                b[0] = (byte)'D';
                BinaryPrimitives.WriteInt64LittleEndian(b.Slice(1, 8), BitConverter.DoubleToInt64Bits(value));
                BinaryStream!.Write(b);
            }

            private void WriteBinaryStringProp(string? raw)
            {
                var strValue = NormalizeBinaryObjectName(raw ?? string.Empty);
                int byteLen = Encoding.UTF8.GetByteCount(strValue);
                var bin = BinaryStream!;
                Span<byte> hdr = stackalloc byte[5];
                hdr[0] = (byte)'S';
                BinaryPrimitives.WriteInt32LittleEndian(hdr.Slice(1, 4), byteLen);
                bin.Write(hdr);

                if (byteLen > 0)
                {
                    if (byteLen <= 512)
                    {
                        Span<byte> strBuf = stackalloc byte[byteLen];
                        Encoding.UTF8.GetBytes(strValue.AsSpan(), strBuf);
                        bin.Write(strBuf);
                    }
                    else
                    {
                        byte[] rented = ArrayPool<byte>.Shared.Rent(byteLen);
                        try
                        {
                            Encoding.UTF8.GetBytes(strValue.AsSpan(), rented);
                            bin.Write(rented.AsSpan(0, byteLen));
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(rented);
                        }
                    }
                }
            }
        }

        private ref struct FbxArrayScope
        {
            private readonly FbxStreamWriter _owner;
            private readonly bool _isAscii;
            private readonly long _nodeStartPos;
            private readonly long _propStartPos;
            private readonly long _compLenPatchPos;
            private readonly long _payloadStartPos;
            private readonly bool _compressed;
            private ZLibEncoder? _zlibEncoder;
            private byte[]? _chunkBuf;
            private readonly int _chunkCapacity;
            private int _chunkPos;
            private int _lineLen;
            private bool _first;
            private bool _disposed;

            public FbxArrayScope(
                FbxStreamWriter owner,
                bool isAscii,
                long nodeStartPos,
                long propStartPos,
                long compLenPatchPos,
                long payloadStartPos,
                bool compressed,
                ZLibEncoder? zlibEncoder,
                byte[]? chunkBuf,
                int initialLineLen)
            {
                _owner = owner;
                _isAscii = isAscii;
                _nodeStartPos = nodeStartPos;
                _propStartPos = propStartPos;
                _compLenPatchPos = compLenPatchPos;
                _payloadStartPos = payloadStartPos;
                _compressed = compressed;
                _zlibEncoder = zlibEncoder;
                _chunkBuf = chunkBuf;
                _chunkCapacity = chunkBuf != null ? Math.Min(chunkBuf.Length, ArrayChunkSize) : 0;
                _chunkPos = 0;
                _lineLen = initialLineLen;
                _first = true;
                _disposed = false;
            }

            public void WriteDouble(double value)
            {
                if (_isAscii)
                {
                    WriteAsciiSeparator();
                    _lineLen += _owner.AsciiStream!.WriteDouble(value);
                    return;
                }

                if (_chunkPos + 8 > _chunkCapacity)
                    FlushBinaryChunk();

                BinaryPrimitives.WriteInt64LittleEndian(_chunkBuf.AsSpan(_chunkPos, 8), BitConverter.DoubleToInt64Bits(value));
                _chunkPos += 8;
            }

            public void WriteFloat(float value)
            {
                if (_isAscii)
                {
                    WriteAsciiSeparator();
                    _lineLen += _owner.AsciiStream!.WriteFloat(value);
                    return;
                }

                if (_chunkPos + 4 > _chunkCapacity)
                    FlushBinaryChunk();

                BinaryPrimitives.WriteInt32LittleEndian(_chunkBuf.AsSpan(_chunkPos, 4), BitConverter.SingleToInt32Bits(value));
                _chunkPos += 4;
            }

            public void WriteInt(int value)
            {
                if (_isAscii)
                {
                    WriteAsciiSeparator();
                    _lineLen += _owner.AsciiStream!.WriteInt(value);
                    return;
                }

                if (_chunkPos + 4 > _chunkCapacity)
                    FlushBinaryChunk();

                BinaryPrimitives.WriteInt32LittleEndian(_chunkBuf.AsSpan(_chunkPos, 4), value);
                _chunkPos += 4;
            }

            public void WriteLong(long value)
            {
                if (_isAscii)
                {
                    WriteAsciiSeparator();
                    _lineLen += _owner.AsciiStream!.WriteLong(value);
                    return;
                }

                if (_chunkPos + 8 > _chunkCapacity)
                    FlushBinaryChunk();

                BinaryPrimitives.WriteInt64LittleEndian(_chunkBuf.AsSpan(_chunkPos, 8), value);
                _chunkPos += 8;
            }

            public void WriteFlatVec3(float[]? data, int dataLen, int vertexIndex)
            {
                int off = vertexIndex * 3;
                if (data != null && off + 2 < dataLen)
                {
                    WriteDouble(SanitizeFinite(data[off]));
                    WriteDouble(SanitizeFinite(data[off + 1]));
                    WriteDouble(SanitizeFinite(data[off + 2]));
                }
                else
                {
                    WriteDouble(0.0);
                    WriteDouble(0.0);
                    WriteDouble(0.0);
                }
            }

            public void WriteLegacyVec3(Vector3 v)
            {
                WriteDouble(SanitizeFinite(v.X));
                WriteDouble(SanitizeFinite(v.Y));
                WriteDouble(SanitizeFinite(v.Z));
            }

            public void WriteFlatTangentXyz(float[]? tangents, int tanLen, int vertexIndex)
            {
                int off = vertexIndex * 4;
                if (tangents != null && off + 2 < tanLen)
                {
                    WriteDouble(SanitizeFinite(tangents[off]));
                    WriteDouble(SanitizeFinite(tangents[off + 1]));
                    WriteDouble(SanitizeFinite(tangents[off + 2]));
                }
                else
                {
                    WriteDouble(0.0);
                    WriteDouble(0.0);
                    WriteDouble(0.0);
                }
            }

            public void WriteLegacyTangentXyz(Vector4 t)
            {
                WriteDouble(SanitizeFinite(t.X));
                WriteDouble(SanitizeFinite(t.Y));
                WriteDouble(SanitizeFinite(t.Z));
            }

            public void WriteFlatBinormal(float[]? normals, int normLen, float[]? tangents, int tanLen, int vertexIndex)
            {
                int nOff = vertexIndex * 3;
                int tOff = vertexIndex * 4;
                float nx = 0f, ny = 0f, nz = 0f;
                if (normals != null && nOff + 2 < normLen)
                {
                    nx = normals[nOff];
                    ny = normals[nOff + 1];
                    nz = normals[nOff + 2];
                }
                float tx = 0f, ty = 0f, tz = 0f, twf = 0f;
                if (tangents != null && tOff + 3 < tanLen)
                {
                    tx = tangents[tOff];
                    ty = tangents[tOff + 1];
                    tz = tangents[tOff + 2];
                    twf = tangents[tOff + 3];
                }
                WriteBinormalComponents(nx, ny, nz, tx, ty, tz, twf);
            }

            public void WriteLegacyBinormal(ImportedVertex v)
            {
                var n = v.Normal;
                var t = v.Tangent;
                WriteBinormalComponents(n.X, n.Y, n.Z, t.X, t.Y, t.Z, t.W);
            }

            private void WriteBinormalComponents(float nx, float ny, float nz, float tx, float ty, float tz, float twf)
            {
                double tw = SanitizeFinite(twf);
                if (Math.Abs(tw) < 1e-6) tw = 1.0;
                double bx = ((double)ny * tz - (double)nz * ty) * tw;
                double by = ((double)nz * tx - (double)nx * tz) * tw;
                double bz = ((double)nx * ty - (double)ny * tx) * tw;
                WriteDouble(SanitizeFinite(bx));
                WriteDouble(SanitizeFinite(by));
                WriteDouble(SanitizeFinite(bz));
            }

            public void WriteFlatColor(float[]? colors, int colLen, int vertexIndex)
            {
                int off = vertexIndex * 4;
                if (colors != null && off + 3 < colLen)
                {
                    WriteDouble(SanitizeFinite(colors[off]));
                    WriteDouble(SanitizeFinite(colors[off + 1]));
                    WriteDouble(SanitizeFinite(colors[off + 2]));
                    WriteDouble(SanitizeFinite(colors[off + 3]));
                }
                else
                {
                    WriteDouble(0.0);
                    WriteDouble(0.0);
                    WriteDouble(0.0);
                    WriteDouble(0.0);
                }
            }

            public void WriteLegacyColor(Color c)
            {
                WriteDouble(SanitizeFinite(c.R));
                WriteDouble(SanitizeFinite(c.G));
                WriteDouble(SanitizeFinite(c.B));
                WriteDouble(SanitizeFinite(c.A));
            }

            private void WriteAsciiSeparator()
            {
                if (!_first)
                {
                    var a = _owner.AsciiStream!;
                    a.WriteByte((byte)',');
                    _lineLen++;
                    if (_lineLen >= AsciiArrayMaxLineLength)
                    {
                        a.WriteByte((byte)'\n');
                        _lineLen = 0;
                    }
                }
                _first = false;
            }

            private void FlushBinaryChunk()
            {
                if (_chunkPos <= 0)
                    return;

                var span = _chunkBuf.AsSpan(0, _chunkPos);
                if (_compressed)
                {
                    CompressChunk(span);
                }
                else
                {
                    _owner.BinaryStream!.Write(span);
                }
                _chunkPos = 0;
            }

            private void CompressChunk(ReadOnlySpan<byte> source)
            {
                var encoder = _zlibEncoder!;
                var bin = _owner.BinaryStream!;
                Span<byte> outSpan = _owner.GetZLibOutputBuffer().AsSpan(0, ZlibOutputChunkSize);

                ReadOnlySpan<byte> remaining = source;
                OperationStatus status;
                do
                {
                    status = encoder.Compress(remaining, outSpan, out int consumed, out int written, isFinalBlock: false);
                    if (written > 0)
                    {
                        bin.Write(outSpan.Slice(0, written));
                    }
                    remaining = remaining.Slice(consumed);
                    if (status == OperationStatus.InvalidData)
                    {
                        throw new InvalidDataException("ZLibEncoder returned InvalidData while compressing FBX array.");
                    }
                }
                while (!remaining.IsEmpty || status == OperationStatus.DestinationTooSmall);
            }

            private void FinishZLibStream()
            {
                var encoder = _zlibEncoder!;
                var bin = _owner.BinaryStream!;
                Span<byte> outSpan = _owner.GetZLibOutputBuffer().AsSpan(0, ZlibOutputChunkSize);

                while (true)
                {
                    OperationStatus status = encoder.Compress(ReadOnlySpan<byte>.Empty, outSpan, out _, out int written, isFinalBlock: true);
                    if (written > 0)
                    {
                        bin.Write(outSpan.Slice(0, written));
                    }
                    if (status == OperationStatus.Done)
                    {
                        break;
                    }
                    if (status != OperationStatus.DestinationTooSmall)
                    {
                        throw new InvalidDataException($"Unexpected ZLibEncoder finalization status: {status}.");
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;

                if (_isAscii)
                {
                    var a = _owner.AsciiStream!;
                    a.WriteByte((byte)'\n');
                    a.WriteTabs(_owner.CurrentIndent);
                    a.WriteAscii("}\n");
                    if (_owner.IsTopLevel)
                        a.WriteByte((byte)'\n');
                    return;
                }

                try
                {
                    if (_chunkPos > 0)
                        FlushBinaryChunk();
                    if (_compressed && _zlibEncoder != null)
                        FinishZLibStream();
                }
                finally
                {
                    if (_chunkBuf != null)
                    {
                        ArrayPool<byte>.Shared.Return(_chunkBuf);
                        _chunkBuf = null;
                    }
                    _zlibEncoder = null;
                }

                if (_compressed)
                {
                    long payloadEnd = _owner.BinaryStream!.Position;
                    int compressedLen = checked((int)(payloadEnd - _payloadStartPos));
                    _owner.PatchInt32(_compLenPatchPos, compressedLen);
                }

                long endPos = _owner.BinaryStream!.Position;
                _owner.PatchBinaryNodeHeader(_nodeStartPos, endPos, endPos - _propStartPos);
            }
        }
    }
}
