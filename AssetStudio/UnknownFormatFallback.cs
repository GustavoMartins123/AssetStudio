#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio
{
    /// <summary>
    /// Conservative classification for serialized containers and asset objects during inspection or fallback reads.
    /// </summary>
    public enum AssetReadClassification
    {
        Supported = 0,
        VersionIncompatible = 1,
        UndecodedType = 2,
        CorruptData = 3
    }

    /// <summary>
    /// Bounded, non-inventive inspection result for a serialized object or unread trailing byte slice.
    /// </summary>
    public sealed class RawObjectInspectionResult
    {
        public long PathId { get; init; }
        public int ClassId { get; init; }
        public ClassIDType Type { get; init; }
        public string EngineVersion { get; init; } = string.Empty;
        public SerializedFileFormatVersion FormatVersion { get; init; }
        public long ByteStart { get; init; }
        public uint ByteSize { get; init; }
        public long ConsumedBytes { get; init; }
        public long SliceOffset { get; init; }
        public long SliceLength { get; init; }
        public bool HasTrailingUnknownBytes { get; init; }
        public AssetReadClassification Classification { get; init; }
        public string DiagnosticReason { get; init; } = string.Empty;
        public bool HasTypeTree { get; init; }
        public IReadOnlyDictionary<string, object?>? ParsedTypeTreeFields { get; init; }

        [JsonIgnore]
        public byte[] PreviewBytes { get; init; } = Array.Empty<byte>();

        public string HexPreview { get; init; } = string.Empty;
        public string Base64Preview { get; init; } = string.Empty;
        public int MaxPreviewBytes { get; init; }
        public bool IsTruncatedPreview { get; init; }

        public string ToSummaryString()
        {
            var sb = new StringBuilder();
            sb.Append("Object PathID=");
            sb.Append(PathId.ToString(CultureInfo.InvariantCulture));
            sb.Append(" ClassID=");
            sb.Append(ClassId.ToString(CultureInfo.InvariantCulture));
            sb.Append(" (");
            sb.Append(Type);
            sb.Append(") [");
            sb.Append(Classification);
            sb.Append("] Unity=");
            sb.Append(string.IsNullOrEmpty(EngineVersion) ? "unknown" : EngineVersion);
            sb.Append(" Range=[");
            sb.Append(ByteStart.ToString(CultureInfo.InvariantCulture));
            sb.Append("..");
            sb.Append((ByteStart + ByteSize).ToString(CultureInfo.InvariantCulture));
            sb.Append("] (");
            sb.Append(ByteSize.ToString(CultureInfo.InvariantCulture));
            sb.Append(" bytes)");
            if (HasTrailingUnknownBytes)
            {
                sb.Append(" Trailing=[");
                sb.Append(SliceOffset.ToString(CultureInfo.InvariantCulture));
                sb.Append(", ");
                sb.Append(SliceLength.ToString(CultureInfo.InvariantCulture));
                sb.Append(" bytes]");
            }
            sb.Append(" Preview=");
            sb.Append(PreviewBytes.Length.ToString(CultureInfo.InvariantCulture));
            sb.Append('/');
            sb.Append(SliceLength.ToString(CultureInfo.InvariantCulture));
            sb.Append(IsTruncatedPreview ? " (truncated)" : " (complete)");
            if (!string.IsNullOrEmpty(DiagnosticReason))
            {
                sb.Append(" : ");
                sb.Append(DiagnosticReason);
            }
            return sb.ToString();
        }

        public string ToJson(bool indented = true)
            => JsonSerializer.Serialize(this, TypeTreeSchemaDiff.GetJsonOptions(indented));
    }

    /// <summary>
    /// Provides conservative version classification and bounded raw-byte inspection for unknown formats,
    /// unrecognized Unity classes, and unread trailing bytes without inventing decoded field values.
    /// </summary>
    public static class UnknownFormatFallback
    {
        public const int DefaultMaxPreviewBytes = 256;
        private const int MaxTypeTreeInspectionBytes = 64 * 1024 * 1024;
        private const int MaxObjectGraphDepth = 32;

        private static readonly HashSet<ClassIDType> NativelyDecodedClasses = new()
        {
            ClassIDType.Animation,
            ClassIDType.AnimationClip,
            ClassIDType.Animator,
            ClassIDType.AnimatorController,
            ClassIDType.AnimatorOverrideController,
            ClassIDType.AssetBundle,
            ClassIDType.AudioClip,
            ClassIDType.Avatar,
            ClassIDType.BuildSettings,
            ClassIDType.Camera,
            ClassIDType.Font,
            ClassIDType.GameObject,
            ClassIDType.Light,
            ClassIDType.LightmapSettings,
            ClassIDType.LightProbes,
            ClassIDType.LODGroup,
            ClassIDType.Material,
            ClassIDType.Mesh,
            ClassIDType.MeshFilter,
            ClassIDType.MeshRenderer,
            ClassIDType.MonoBehaviour,
            ClassIDType.MonoScript,
            ClassIDType.MovieTexture,
            ClassIDType.PlayerSettings,
            ClassIDType.RectTransform,
            ClassIDType.ReflectionProbe,
            ClassIDType.RenderSettings,
            ClassIDType.Shader,
            ClassIDType.SkinnedMeshRenderer,
            ClassIDType.Sprite,
            ClassIDType.SpriteAtlas,
            ClassIDType.Terrain,
            ClassIDType.TerrainData,
            ClassIDType.TerrainLayer,
            ClassIDType.TextAsset,
            ClassIDType.Texture2D,
            ClassIDType.Texture2DArray,
            ClassIDType.Texture3D,
            ClassIDType.Cubemap,
            ClassIDType.Transform,
            ClassIDType.VideoClip,
            ClassIDType.VideoPlayer,
            ClassIDType.ResourceManager
        };

        /// <summary>
        /// Returns true when AssetStudio provides a dedicated binary decoder for <paramref name="type"/>.
        /// </summary>
        public static bool IsNativelyDecodedClass(ClassIDType type) => NativelyDecodedClasses.Contains(type);

        /// <summary>
        /// Classifies a raw 32-bit <see cref="SerializedFile"/> format version field, separating supported formats,
        /// plausible newer/unsupported Unity format versions, and corrupt garbage values.
        /// </summary>
        public static AssetReadClassification ClassifyFormatVersion(uint rawVersion)
            => SerializedFile.ClassifyFormatVersion(rawVersion);

        /// <summary>
        /// Classifies a raw 32-bit <see cref="SerializedFile"/> format version and provides a diagnostic explanation.
        /// </summary>
        public static bool TryClassifyFormatVersion(
            uint rawVersion,
            out AssetReadClassification classification,
            out string diagnosticReason)
            => SerializedFile.TryClassifyFormatVersion(rawVersion, out classification, out diagnosticReason);

        /// <summary>
        /// Conservatively classifies raw <see cref="SerializedFile"/> header bytes before full deserialization.
        /// </summary>
        public static AssetReadClassification ClassifySerializedFileHeader(
            ReadOnlySpan<byte> headerBytes,
            long totalStreamLength,
            out uint rawFormatVersion,
            out string diagnosticReason)
        {
            rawFormatVersion = 0;
            if (headerBytes.Length < 20)
            {
                diagnosticReason = $"Header is truncated ({headerBytes.Length} bytes; at least 20 bytes required).";
                return AssetReadClassification.CorruptData;
            }

            rawFormatVersion = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(8, 4));
            TryClassifyFormatVersion(rawFormatVersion, out var versionClass, out diagnosticReason);
            if (versionClass != AssetReadClassification.Supported)
            {
                return versionClass;
            }

            uint metadataSize;
            long fileSize;
            long dataOffset;
            if (rawFormatVersion >= (uint)SerializedFileFormatVersion.LargeFilesSupport)
            {
                if (headerBytes.Length < 48)
                {
                    diagnosticReason = $"Format {rawFormatVersion} extended header is truncated ({headerBytes.Length} bytes; 48 bytes required).";
                    return AssetReadClassification.CorruptData;
                }

                metadataSize = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(20, 4));
                fileSize = BinaryPrimitives.ReadInt64BigEndian(headerBytes.Slice(24, 8));
                dataOffset = BinaryPrimitives.ReadInt64BigEndian(headerBytes.Slice(32, 8));
            }
            else
            {
                metadataSize = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(0, 4));
                fileSize = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(4, 4));
                dataOffset = BinaryPrimitives.ReadUInt32BigEndian(headerBytes.Slice(12, 4));
            }

            if (metadataSize == 0 || fileSize <= 0 || dataOffset < 0 || dataOffset > fileSize)
            {
                diagnosticReason = $"Header bounds are invalid (metadataSize={metadataSize}, fileSize={fileSize}, dataOffset={dataOffset}).";
                return AssetReadClassification.CorruptData;
            }

            if (totalStreamLength >= 0 && (dataOffset > totalStreamLength || fileSize > totalStreamLength))
            {
                diagnosticReason = $"Header declares fileSize={fileSize} and dataOffset={dataOffset}, exceeding stream length {totalStreamLength}.";
                return AssetReadClassification.CorruptData;
            }

            return AssetReadClassification.Supported;
        }

        /// <summary>
        /// Safely inspects a serialized object without allocating its full payload into RAM or inventing decoded values.
        /// </summary>
        public static RawObjectInspectionResult InspectObject(
            SerializedFile serializedFile,
            ObjectInfo info,
            int maxPreviewBytes = DefaultMaxPreviewBytes,
            bool includeTypeTreeFields = true)
        {
            ArgumentNullException.ThrowIfNull(serializedFile);
            ArgumentNullException.ThrowIfNull(info);

            return InspectObjectCore(
                serializedFile,
                serializedFile.reader,
                info,
                maxPreviewBytes,
                includeTypeTreeFields);
        }

        /// <summary>
        /// Safely inspects an object via an existing <see cref="ObjectReader"/> without advancing its stream position
        /// or allocating the full object payload into RAM.
        /// </summary>
        public static RawObjectInspectionResult InspectObject(
            ObjectReader reader,
            ObjectInfo? info = null,
            int maxPreviewBytes = DefaultMaxPreviewBytes,
            bool includeTypeTreeFields = true)
        {
            ArgumentNullException.ThrowIfNull(reader);

            var resolvedInfo = info ?? new ObjectInfo
            {
                m_PathID = reader.m_PathID,
                byteStart = reader.byteStart,
                byteSize = reader.byteSize,
                classID = reader.serializedType?.classID ?? (int)reader.type,
                serializedType = reader.serializedType
            };

            return InspectObjectCore(
                reader.assetsFile,
                reader,
                resolvedInfo,
                maxPreviewBytes,
                includeTypeTreeFields);
        }

        /// <summary>
        /// Inspects any unread bytes remaining between <see cref="EndianBinaryReader.Position"/> and the end of
        /// <paramref name="info"/> after a partial or conservative binary read, preserving the exact trailing slice
        /// without discarding bytes or inventing decoded values.
        /// </summary>
        public static RawObjectInspectionResult InspectTrailingUnknownBytes(
            ObjectReader reader,
            ObjectInfo info,
            int maxPreviewBytes = DefaultMaxPreviewBytes)
        {
            ArgumentNullException.ThrowIfNull(reader);
            ArgumentNullException.ThrowIfNull(info);
            if (maxPreviewBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPreviewBytes), "Preview byte cap must be non-negative.");
            }

            var assetsFile = reader.assetsFile;
            var stream = reader.BaseStream;
            var classType = ClassIDTypeHelper.FromClassId(info.classID);
            long currentPos = reader.Position;
            long objectStart = info.byteStart;
            long objectEnd = unchecked(objectStart + info.byteSize);
            bool hasTypeTree = info.serializedType?.m_Type?.m_Nodes is { Count: > 0 };

            if (objectStart < 0 || objectEnd < objectStart)
            {
                return BuildResult(
                    info,
                    classType,
                    assetsFile,
                    consumedBytes: 0,
                    sliceOffset: currentPos,
                    sliceLength: 0,
                    hasTrailingUnknownBytes: false,
                    classification: AssetReadClassification.CorruptData,
                    diagnosticReason: $"Object {info.m_PathID} has invalid byte range [{objectStart}, {objectEnd}).",
                    hasTypeTree: hasTypeTree,
                    parsedFields: null,
                    previewBytes: Array.Empty<byte>(),
                    maxPreviewBytes: maxPreviewBytes,
                    isTruncatedPreview: false);
            }

            if (currentPos < objectStart || currentPos > objectEnd)
            {
                return BuildResult(
                    info,
                    classType,
                    assetsFile,
                    consumedBytes: currentPos - objectStart,
                    sliceOffset: currentPos,
                    sliceLength: 0,
                    hasTrailingUnknownBytes: false,
                    classification: AssetReadClassification.CorruptData,
                    diagnosticReason: $"Reader position {currentPos} is outside object range [{objectStart}, {objectEnd}).",
                    hasTypeTree: hasTypeTree,
                    parsedFields: null,
                    previewBytes: Array.Empty<byte>(),
                    maxPreviewBytes: maxPreviewBytes,
                    isTruncatedPreview: false);
            }

            long consumed = currentPos - objectStart;
            long trailingLength = objectEnd - currentPos;

            if (trailingLength == 0)
            {
                return BuildResult(
                    info,
                    classType,
                    assetsFile,
                    consumedBytes: consumed,
                    sliceOffset: currentPos,
                    sliceLength: 0,
                    hasTrailingUnknownBytes: false,
                    classification: AssetReadClassification.Supported,
                    diagnosticReason: "No trailing unknown bytes remain after binary read.",
                    hasTypeTree: hasTypeTree,
                    parsedFields: null,
                    previewBytes: Array.Empty<byte>(),
                    maxPreviewBytes: maxPreviewBytes,
                    isTruncatedPreview: false);
            }

            long availableInStream = stream.CanSeek
                ? Math.Max(0L, stream.Length - currentPos)
                : trailingLength;
            bool truncatedInStream = stream.CanSeek && trailingLength > availableInStream;
            long readableLength = Math.Min(trailingLength, availableInStream);

            byte[] preview = ReadBoundedSlicePreservingPosition(stream, currentPos, readableLength, maxPreviewBytes);
            bool isTruncatedPreview = trailingLength > preview.Length;

            AssetReadClassification classification = truncatedInStream
                ? AssetReadClassification.CorruptData
                : AssetReadClassification.UndecodedType;

            string reason = truncatedInStream
                ? $"Declared {trailingLength.ToString(CultureInfo.InvariantCulture)} trailing bytes at offset {currentPos.ToString(CultureInfo.InvariantCulture)}, but only {availableInStream.ToString(CultureInfo.InvariantCulture)} bytes remain in stream."
                : $"Preserved {trailingLength.ToString(CultureInfo.InvariantCulture)} trailing unread bytes at offset {currentPos.ToString(CultureInfo.InvariantCulture)} after consuming {consumed.ToString(CultureInfo.InvariantCulture)} of {info.byteSize.ToString(CultureInfo.InvariantCulture)} bytes.";

            return BuildResult(
                info,
                classType,
                assetsFile,
                consumedBytes: consumed,
                sliceOffset: currentPos,
                sliceLength: trailingLength,
                hasTrailingUnknownBytes: true,
                classification: classification,
                diagnosticReason: reason,
                hasTypeTree: hasTypeTree,
                parsedFields: null,
                previewBytes: preview,
                maxPreviewBytes: maxPreviewBytes,
                isTruncatedPreview: isTruncatedPreview);
        }

        private static RawObjectInspectionResult InspectObjectCore(
            SerializedFile serializedFile,
            EndianBinaryReader sourceReader,
            ObjectInfo info,
            int maxPreviewBytes,
            bool includeTypeTreeFields)
        {
            if (maxPreviewBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxPreviewBytes), "Preview byte cap must be non-negative.");
            }

            var stream = sourceReader.BaseStream;
            var classType = ClassIDTypeHelper.FromClassId(info.classID);
            var typeTree = info.serializedType?.m_Type;
            bool hasTypeTree = typeTree?.m_Nodes is { Count: > 0 };
            long byteStart = info.byteStart;
            long byteSize = info.byteSize;
            long byteEnd = unchecked(byteStart + byteSize);

            if (byteStart < 0 || byteEnd < byteStart)
            {
                return BuildResult(
                    info,
                    classType,
                    serializedFile,
                    consumedBytes: 0,
                    sliceOffset: byteStart,
                    sliceLength: byteSize,
                    hasTrailingUnknownBytes: false,
                    classification: AssetReadClassification.CorruptData,
                    diagnosticReason: $"Object {info.m_PathID} has invalid byte range [{byteStart}, {byteEnd}).",
                    hasTypeTree: hasTypeTree,
                    parsedFields: null,
                    previewBytes: Array.Empty<byte>(),
                    maxPreviewBytes: maxPreviewBytes,
                    isTruncatedPreview: byteSize > 0);
            }

            bool exceedsStream = stream.CanSeek && (byteStart > stream.Length || byteSize > stream.Length - byteStart);
            long availableInStream = !stream.CanSeek
                ? byteSize
                : (byteStart >= stream.Length ? 0L : Math.Min(byteSize, stream.Length - byteStart));

            byte[] preview = availableInStream > 0
                ? ReadBoundedSlicePreservingPosition(stream, byteStart, availableInStream, maxPreviewBytes)
                : Array.Empty<byte>();
            bool isTruncatedPreview = byteSize > preview.Length;

            if (exceedsStream)
            {
                return BuildResult(
                    info,
                    classType,
                    serializedFile,
                    consumedBytes: 0,
                    sliceOffset: byteStart,
                    sliceLength: byteSize,
                    hasTrailingUnknownBytes: false,
                    classification: AssetReadClassification.CorruptData,
                    diagnosticReason: $"Object {info.m_PathID} range [{byteStart}..{byteEnd}) exceeds stream length {stream.Length}.",
                    hasTypeTree: hasTypeTree,
                    parsedFields: null,
                    previewBytes: preview,
                    maxPreviewBytes: maxPreviewBytes,
                    isTruncatedPreview: isTruncatedPreview);
            }

            IReadOnlyDictionary<string, object?>? parsedFields = null;
            string? typeTreeError = null;
            if (includeTypeTreeFields && hasTypeTree && byteSize <= MaxTypeTreeInspectionBytes)
            {
                long savedPos = stream.CanSeek ? stream.Position : -1;
                try
                {
                    var objReader = new ObjectReader(sourceReader, serializedFile, info);
                    objReader.Reset();
                    var rawDict = TypeTreeHelper.ReadType(typeTree!, objReader);
                    parsedFields = ConvertOrderedDictionary(rawDict, depth: 0);
                }
                catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException or NotSupportedException or OverflowException)
                {
                    parsedFields = null;
                    typeTreeError = ex.Message;
                }
                finally
                {
                    if (stream.CanSeek && savedPos >= 0)
                    {
                        stream.Position = savedPos;
                    }
                }
            }

            if (typeTreeError != null)
            {
                return BuildResult(
                    info,
                    classType,
                    serializedFile,
                    consumedBytes: 0,
                    sliceOffset: byteStart,
                    sliceLength: byteSize,
                    hasTrailingUnknownBytes: false,
                    classification: AssetReadClassification.CorruptData,
                    diagnosticReason: $"TypeTree inspection failed conservatively: {typeTreeError}",
                    hasTypeTree: hasTypeTree,
                    parsedFields: null,
                    previewBytes: preview,
                    maxPreviewBytes: maxPreviewBytes,
                    isTruncatedPreview: isTruncatedPreview);
            }

            bool isKnownClass = classType != ClassIDType.UnknownType;
            bool isNativelyDecoded = isKnownClass && IsNativelyDecodedClass(classType);

            AssetReadClassification classification;
            string reason;
            if (isNativelyDecoded)
            {
                classification = AssetReadClassification.Supported;
                reason = hasTypeTree
                    ? $"Natively supported class {classType} with embedded TypeTree."
                    : $"Natively supported class {classType} (binary reader available).";
            }
            else if (!isKnownClass)
            {
                classification = AssetReadClassification.UndecodedType;
                reason = hasTypeTree
                    ? $"Unrecognized ClassID {info.classID} has no native decoder; preserved raw byte slice alongside parsed TypeTree fields."
                    : $"Unrecognized ClassID {info.classID} has no native decoder and no embedded TypeTree; preserved raw byte slice only.";
            }
            else
            {
                classification = AssetReadClassification.UndecodedType;
                reason = hasTypeTree
                    ? $"Known Unity class {classType} (ClassID {info.classID}) has no dedicated native decoder; preserved raw byte slice alongside parsed TypeTree fields."
                    : $"Known Unity class {classType} (ClassID {info.classID}) has no dedicated native decoder and no embedded TypeTree; preserved raw byte slice only.";
            }

            return BuildResult(
                info,
                classType,
                serializedFile,
                consumedBytes: 0,
                sliceOffset: byteStart,
                sliceLength: byteSize,
                hasTrailingUnknownBytes: false,
                classification: classification,
                diagnosticReason: reason,
                hasTypeTree: hasTypeTree,
                parsedFields: parsedFields,
                previewBytes: preview,
                maxPreviewBytes: maxPreviewBytes,
                isTruncatedPreview: isTruncatedPreview);
        }

        private static byte[] ReadBoundedSlicePreservingPosition(
            Stream stream,
            long offset,
            long availableLength,
            int maxPreviewBytes)
        {
            if (maxPreviewBytes <= 0 || availableLength <= 0)
            {
                return Array.Empty<byte>();
            }

            int toRead = (int)Math.Min(maxPreviewBytes, availableLength);
            long savedPosition = stream.CanSeek ? stream.Position : -1;
            try
            {
                if (stream.CanSeek)
                {
                    stream.Position = offset;
                }

                var buffer = new byte[toRead];
                int totalRead = 0;
                while (totalRead < toRead)
                {
                    int read = stream.Read(buffer, totalRead, toRead - totalRead);
                    if (read <= 0)
                    {
                        break;
                    }
                    totalRead += read;
                }

                if (totalRead == 0)
                {
                    return Array.Empty<byte>();
                }
                if (totalRead < toRead)
                {
                    Array.Resize(ref buffer, totalRead);
                }
                return buffer;
            }
            finally
            {
                if (stream.CanSeek && savedPosition >= 0)
                {
                    stream.Position = savedPosition;
                }
            }
        }

        private static RawObjectInspectionResult BuildResult(
            ObjectInfo info,
            ClassIDType classType,
            SerializedFile serializedFile,
            long consumedBytes,
            long sliceOffset,
            long sliceLength,
            bool hasTrailingUnknownBytes,
            AssetReadClassification classification,
            string diagnosticReason,
            bool hasTypeTree,
            IReadOnlyDictionary<string, object?>? parsedFields,
            byte[] previewBytes,
            int maxPreviewBytes,
            bool isTruncatedPreview)
        {
            return new RawObjectInspectionResult
            {
                PathId = info.m_PathID,
                ClassId = info.classID,
                Type = classType,
                EngineVersion = serializedFile.unityVersion ?? string.Empty,
                FormatVersion = serializedFile.header?.m_Version ?? 0,
                ByteStart = info.byteStart,
                ByteSize = info.byteSize,
                ConsumedBytes = consumedBytes,
                SliceOffset = sliceOffset,
                SliceLength = sliceLength,
                HasTrailingUnknownBytes = hasTrailingUnknownBytes,
                Classification = classification,
                DiagnosticReason = diagnosticReason,
                HasTypeTree = hasTypeTree,
                ParsedTypeTreeFields = parsedFields,
                PreviewBytes = previewBytes,
                HexPreview = previewBytes.Length == 0 ? string.Empty : Convert.ToHexStringLower(previewBytes),
                Base64Preview = previewBytes.Length == 0 ? string.Empty : Convert.ToBase64String(previewBytes),
                MaxPreviewBytes = maxPreviewBytes,
                IsTruncatedPreview = isTruncatedPreview
            };
        }

        private static IReadOnlyDictionary<string, object?> ConvertOrderedDictionary(OrderedDictionary source, int depth)
        {
            var result = new Dictionary<string, object?>(source.Count, StringComparer.Ordinal);
            foreach (DictionaryEntry entry in source)
            {
                string key = entry.Key?.ToString() ?? string.Empty;
                result[key] = ConvertValueForSerialization(entry.Value, depth + 1);
            }
            return result;
        }

        private static object? ConvertValueForSerialization(object? value, int depth)
        {
            if (value == null)
            {
                return null;
            }
            if (depth > MaxObjectGraphDepth)
            {
                return value.ToString();
            }

            switch (value)
            {
                case OrderedDictionary od:
                    return ConvertOrderedDictionary(od, depth);
                case byte[] bytes:
                    return Convert.ToBase64String(bytes);
                case IList list:
                    {
                        var items = new List<object?>(list.Count);
                        for (int i = 0; i < list.Count; i++)
                        {
                            items.Add(ConvertValueForSerialization(list[i], depth + 1));
                        }
                        return items;
                    }
                case KeyValuePair<object, object> pair:
                    return new Dictionary<string, object?>(2, StringComparer.Ordinal)
                    {
                        ["key"] = ConvertValueForSerialization(pair.Key, depth + 1),
                        ["value"] = ConvertValueForSerialization(pair.Value, depth + 1)
                    };
                default:
                    return value;
            }
        }
    }
}
