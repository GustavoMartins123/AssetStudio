#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AssetStudio.ExternalMiddleware.Auxiliary
{
    public enum SchemaBufferValueKind : byte
    {
        Bool = 0,
        Byte = 1,
        Int32 = 2,
        Int64 = 3,
        Float32 = 4,
        Float64 = 5,
        Enum = 6,
        String = 7,
        Bean = 8,
        Array = 9,
        Map = 10
    }

    public sealed class SchemaBufferDecodeOptions
    {
        public static SchemaBufferDecodeOptions Default { get; } = new();

        public bool Indented { get; init; } = true;
        public bool ResolveEnumNamesInBeans { get; init; } = false;
        public bool ResolveEnumNamesInMaps { get; init; } = true;
    }

    public sealed class SchemaBufferDecodeSummary
    {
        public string RootName { get; init; } = string.Empty;
        public SchemaBufferValueKind RootKind { get; init; }
        public int BeanTypeCount { get; init; }
        public int EnumTypeCount { get; init; }
        public long ValuesWritten { get; init; }
    }

    /// <summary>
    /// Keyless, zero-DOM streaming decoder for self-describing offset-table binary schema buffers.
    /// Reads the embedded Enum/Bean type registry and streams decoded JSON directly to a
    /// <see cref="Utf8JsonWriter"/> with strict bounds, nesting-depth, entry-count, and pointer-cycle guards
    /// so malformed or unrelated binary payloads fail closed without throwing.
    /// </summary>
    public static class SelfDescribingSchemaBufferDecoder
    {
        private const int HeaderSize = 12;
        private const int MaxStringBytes = 16 * 1024 * 1024;

        private sealed class EnumSchema
        {
            public int TypeHash { get; }
            public string Name { get; }
            public Dictionary<int, string> ValueToName { get; }

            public EnumSchema(int typeHash, string name, Dictionary<int, string> valueToName)
            {
                TypeHash = typeHash;
                Name = name;
                ValueToName = valueToName;
            }

            public string FormatValue(int rawValue) =>
                ValueToName.TryGetValue(rawValue, out string? name)
                    ? name
                    : rawValue.ToString(CultureInfo.InvariantCulture);
        }

        private readonly struct BeanFieldSchema
        {
            public readonly JsonEncodedText NameEncoded;
            public readonly SchemaBufferValueKind Kind;
            public readonly SchemaBufferValueKind SubKind1;
            public readonly SchemaBufferValueKind SubKind2;
            public readonly int TypeHash1;
            public readonly int TypeHash2;

            public BeanFieldSchema(
                JsonEncodedText nameEncoded,
                SchemaBufferValueKind kind,
                SchemaBufferValueKind subKind1,
                SchemaBufferValueKind subKind2,
                int typeHash1,
                int typeHash2)
            {
                NameEncoded = nameEncoded;
                Kind = kind;
                SubKind1 = subKind1;
                SubKind2 = subKind2;
                TypeHash1 = typeHash1;
                TypeHash2 = typeHash2;
            }
        }

        private sealed class BeanSchema
        {
            public int TypeHash { get; }
            public string Name { get; }
            public BeanFieldSchema[] Fields { get; }

            public BeanSchema(int typeHash, string name, BeanFieldSchema[] fields)
            {
                TypeHash = typeHash;
                Name = name;
                Fields = fields;
            }
        }

        private sealed class SchemaRegistry
        {
            public Dictionary<int, BeanSchema> Beans { get; } = new();
            public Dictionary<int, EnumSchema> Enums { get; } = new();
        }

        /// <summary>
        /// Performs a fast, zero-allocation header probe to determine whether <paramref name="data"/>
        /// matches the self-describing offset-table binary schema layout.
        /// </summary>
        public static bool CanDecode(ReadOnlySpan<byte> data)
        {
            if (data.Length < HeaderSize + 4)
            {
                return false;
            }

            int typeDefOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(0, 4));
            int rootDefOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4));
            int dataOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8, 4));

            if (typeDefOffset < HeaderSize || typeDefOffset > data.Length - 4)
            {
                return false;
            }

            if (rootDefOffset <= typeDefOffset || rootDefOffset >= data.Length)
            {
                return false;
            }

            if (dataOffset <= rootDefOffset || dataOffset > data.Length)
            {
                return false;
            }

            int typeCount = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(typeDefOffset, 4));
            if (typeCount < 0 || typeCount > (rootDefOffset - typeDefOffset - 4) / 4)
            {
                return false;
            }

            if (typeCount > 0)
            {
                int firstTagPos = typeDefOffset + 4;
                if (firstTagPos >= rootDefOffset)
                {
                    return false;
                }

                byte firstTag = data[firstTagPos];
                if (firstTag != (byte)SchemaBufferValueKind.Enum && firstTag != (byte)SchemaBufferValueKind.Bean)
                {
                    return false;
                }
            }

            byte rootKind = data[rootDefOffset];
            return rootKind is (byte)SchemaBufferValueKind.Bean
                or (byte)SchemaBufferValueKind.Map
                or (byte)SchemaBufferValueKind.Array;
        }

        /// <summary>
        /// Streams a self-describing binary schema buffer from <paramref name="input"/> and writes
        /// formatted UTF-8 JSON directly into <paramref name="outputUtf8Stream"/> using pooled scratch memory.
        /// </summary>
        public static bool TryDecodeStreamToJson(
            Stream input,
            Stream outputUtf8Stream,
            out SchemaBufferDecodeSummary? summary,
            out string? error,
            SchemaBufferDecodeOptions? options = null,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(outputUtf8Stream);
            limits ??= ExternalResourceLimits.Default;

            summary = null;
            error = null;

            if (!input.CanRead)
            {
                error = "Input stream is not readable.";
                return false;
            }

            if (input.CanSeek)
            {
                long remaining = input.Length - input.Position;
                if (remaining < HeaderSize + 4)
                {
                    error = $"Input stream too short ({remaining} bytes) for a schema buffer.";
                    return false;
                }

                if (remaining > int.MaxValue || (limits.MaxContainerSizeBytes > 0 && remaining > limits.MaxContainerSizeBytes))
                {
                    error = $"Schema buffer size ({remaining} bytes) exceeds limit.";
                    return false;
                }

                int len = (int)remaining;
                byte[] rented = ArrayPool<byte>.Shared.Rent(len);
                try
                {
                    int read = 0;
                    while (read < len)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int n = input.Read(rented, read, len - read);
                        if (n <= 0)
                        {
                            break;
                        }

                        read += n;
                    }

                    return TryDecodeToJson(
                        rented.AsSpan(0, read),
                        outputUtf8Stream,
                        out summary,
                        out error,
                        options,
                        limits,
                        cancellationToken);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            using var ms = new MemoryStream();
            byte[] copyBuf = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                long total = 0;
                int n;
                while ((n = input.Read(copyBuf, 0, copyBuf.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    total += n;
                    if (total > int.MaxValue || (limits.MaxContainerSizeBytes > 0 && total > limits.MaxContainerSizeBytes))
                    {
                        error = $"Schema buffer stream size ({total} bytes) exceeds limit.";
                        return false;
                    }

                    ms.Write(copyBuf, 0, n);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(copyBuf);
            }

            return TryDecodeToJson(
                ms.GetBuffer().AsSpan(0, (int)ms.Length),
                outputUtf8Stream,
                out summary,
                out error,
                options,
                limits,
                cancellationToken);
        }

        public static bool TryDecodeToJsonString(
            ReadOnlySpan<byte> data,
            out string? json,
            out SchemaBufferDecodeSummary? summary,
            out string? error,
            SchemaBufferDecodeOptions? options = null,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            if (!TryDecodeToJson(data, ms, out summary, out error, options, limits, cancellationToken))
            {
                json = null;
                return false;
            }

            json = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            return true;
        }

        /// <summary>
        /// Decodes a self-describing binary schema buffer directly into <paramref name="outputUtf8Stream"/>
        /// using <see cref="Utf8JsonWriter"/> without building an intermediate DOM tree.
        /// Fails closed (returns <c>false</c>) on malformed, cyclic, truncated, or unrelated inputs.
        /// </summary>
        public static bool TryDecodeToJson(
            ReadOnlySpan<byte> data,
            Stream outputUtf8Stream,
            out SchemaBufferDecodeSummary? summary,
            out string? error,
            SchemaBufferDecodeOptions? options = null,
            ExternalResourceLimits? limits = null,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(outputUtf8Stream);
            options ??= SchemaBufferDecodeOptions.Default;
            limits ??= ExternalResourceLimits.Default;

            summary = null;
            error = null;

            if (limits.MaxContainerSizeBytes > 0 && data.Length > limits.MaxContainerSizeBytes)
            {
                error = $"Schema buffer size ({data.Length} bytes) exceeds container size limit.";
                return false;
            }

            if (!CanDecode(data))
            {
                error = "Input does not have a valid self-describing schema buffer header.";
                return false;
            }

            int typeDefOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(0, 4));
            int rootDefOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(4, 4));
            int dataOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(8, 4));

            var registry = new SchemaRegistry();
            int pos = typeDefOffset;
            if (!TryParseTypeDefinitions(data.Slice(0, rootDefOffset), ref pos, rootDefOffset, registry, limits, cancellationToken, out error))
            {
                return false;
            }

            pos = rootDefOffset;
            ReadOnlySpan<byte> rootSection = data.Slice(0, dataOffset);
            if (!TryReadValueKind(rootSection, ref pos, out var rootKind)
                || !TryReadNullTerminatedUtf8String(rootSection, ref pos, out string rootName))
            {
                error = "Truncated root schema definition.";
                return false;
            }

            SchemaBufferValueKind rootSub1 = default;
            SchemaBufferValueKind rootSub2 = default;
            int rootHash1 = 0;
            int rootHash2 = 0;

            if (rootKind is SchemaBufferValueKind.Enum or SchemaBufferValueKind.Bean)
            {
                Align(ref pos, 4);
                if (!TryReadInt32(rootSection, ref pos, out rootHash1))
                {
                    error = "Truncated root type hash.";
                    return false;
                }
            }
            else if (rootKind == SchemaBufferValueKind.Array)
            {
                if (!TryReadValueKind(rootSection, ref pos, out rootSub1))
                {
                    error = "Truncated root array element type.";
                    return false;
                }

                if (rootSub1 is SchemaBufferValueKind.Enum or SchemaBufferValueKind.Bean)
                {
                    Align(ref pos, 4);
                    if (!TryReadInt32(rootSection, ref pos, out rootHash1))
                    {
                        error = "Truncated root array element type hash.";
                        return false;
                    }
                }
            }
            else if (rootKind == SchemaBufferValueKind.Map)
            {
                if (!TryReadValueKind(rootSection, ref pos, out rootSub1)
                    || !TryReadValueKind(rootSection, ref pos, out rootSub2))
                {
                    error = "Truncated root map key/value types.";
                    return false;
                }

                if (rootSub1 is SchemaBufferValueKind.Enum or SchemaBufferValueKind.Bean)
                {
                    Align(ref pos, 4);
                    if (!TryReadInt32(rootSection, ref pos, out rootHash1))
                    {
                        error = "Truncated root map key type hash.";
                        return false;
                    }
                }

                if (rootSub2 is SchemaBufferValueKind.Enum or SchemaBufferValueKind.Bean)
                {
                    Align(ref pos, 4);
                    if (!TryReadInt32(rootSection, ref pos, out rootHash2))
                    {
                        error = "Truncated root map value type hash.";
                        return false;
                    }
                }
            }
            else
            {
                error = $"Unsupported root schema kind '{rootKind}'.";
                return false;
            }

            int maxDepth = limits.MaxNestingDepth > 0 ? limits.MaxNestingDepth : ExternalResourceLimits.DefaultMaxNestingDepth;
            var activePointers = new HashSet<int>();
            long valuesWritten = 0;
            int dataPos = dataOffset;

            var writerOptions = new JsonWriterOptions
            {
                Indented = options.Indented,
                SkipValidation = false
            };

            long initialOutputPos = outputUtf8Stream.CanSeek ? outputUtf8Stream.Position : -1;
            bool ok;
            using (var writer = new Utf8JsonWriter(outputUtf8Stream, writerOptions))
            {
                if (rootKind == SchemaBufferValueKind.Bean)
                {
                    if (!registry.Beans.TryGetValue(rootHash1, out var rootBean))
                    {
                        error = $"Unknown root Bean type hash 0x{rootHash1:X8}.";
                        ok = false;
                    }
                    else
                    {
                        ok = TryWriteBean(
                            data,
                            ref dataPos,
                            rootBean,
                            isPointer: false,
                            registry,
                            options,
                            limits,
                            maxDepth,
                            depth: 0,
                            activePointers,
                            writer,
                            ref valuesWritten,
                            cancellationToken,
                            out error);
                    }
                }
                else if (rootKind == SchemaBufferValueKind.Map)
                {
                    ok = TryWriteMapEntries(
                        data,
                        ref dataPos,
                        rootSub1,
                        rootSub2,
                        rootHash2,
                        registry,
                        options,
                        limits,
                        maxDepth,
                        depth: 0,
                        activePointers,
                        writer,
                        ref valuesWritten,
                        cancellationToken,
                        out error);
                }
                else if (rootKind == SchemaBufferValueKind.Array)
                {
                    ok = TryWriteArray(
                        data,
                        ref dataPos,
                        rootSub1,
                        rootHash1,
                        registry,
                        options,
                        limits,
                        maxDepth,
                        depth: 0,
                        activePointers,
                        writer,
                        ref valuesWritten,
                        cancellationToken,
                        out error);
                }
                else
                {
                    error = $"Unsupported root schema kind '{rootKind}'.";
                    ok = false;
                }

                if (ok)
                {
                    writer.Flush();
                }
            }

            if (!ok)
            {
                if (initialOutputPos >= 0 && outputUtf8Stream.CanSeek)
                {
                    outputUtf8Stream.Position = initialOutputPos;
                    if (outputUtf8Stream.CanWrite)
                    {
                        try
                        {
                            outputUtf8Stream.SetLength(initialOutputPos);
                        }
                        catch
                        {
                            // Non-truncatable seekable stream
                        }
                    }
                }

                return false;
            }

            summary = new SchemaBufferDecodeSummary
            {
                RootName = rootName,
                RootKind = rootKind,
                BeanTypeCount = registry.Beans.Count,
                EnumTypeCount = registry.Enums.Count,
                ValuesWritten = valuesWritten
            };
            return true;
        }

        private static bool TryParseTypeDefinitions(
            ReadOnlySpan<byte> data,
            ref int pos,
            int sectionEnd,
            SchemaRegistry registry,
            ExternalResourceLimits limits,
            CancellationToken cancellationToken,
            out string? error)
        {
            error = null;
            if (!TryReadInt32(data, ref pos, out int count) || count < 0)
            {
                error = "Invalid type definition count.";
                return false;
            }

            if (limits.MaxEntryCount > 0 && count > limits.MaxEntryCount)
            {
                error = $"Type definition count ({count}) exceeds configured entry limit.";
                return false;
            }

            for (int t = 0; t < count; t++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (pos >= sectionEnd || !TryReadValueKind(data, ref pos, out var kind))
                {
                    error = $"Truncated type definition at index {t}.";
                    return false;
                }

                Align(ref pos, 4);
                if (kind == SchemaBufferValueKind.Enum)
                {
                    if (!TryReadInt32(data, ref pos, out int typeHash)
                        || !TryReadNullTerminatedUtf8String(data, ref pos, out string name))
                    {
                        error = $"Truncated Enum definition at index {t}.";
                        return false;
                    }

                    Align(ref pos, 4);
                    if (!TryReadInt32(data, ref pos, out int itemCount) || itemCount < 0)
                    {
                        error = $"Invalid Enum item count in '{name}'.";
                        return false;
                    }

                    if (limits.MaxEntryCount > 0 && itemCount > limits.MaxEntryCount)
                    {
                        error = $"Enum '{name}' item count ({itemCount}) exceeds entry limit.";
                        return false;
                    }

                    var map = new Dictionary<int, string>(Math.Min(itemCount, 1024));
                    for (int i = 0; i < itemCount; i++)
                    {
                        if (pos >= sectionEnd
                            || !TryReadNullTerminatedUtf8String(data, ref pos, out string itemName))
                        {
                            error = $"Truncated Enum item name in '{name}'.";
                            return false;
                        }

                        Align(ref pos, 4);
                        if (!TryReadInt32(data, ref pos, out int itemVal))
                        {
                            error = $"Truncated Enum item value in '{name}'.";
                            return false;
                        }

                        map[itemVal] = itemName;
                    }

                    registry.Enums[typeHash] = new EnumSchema(typeHash, name, map);
                }
                else if (kind == SchemaBufferValueKind.Bean)
                {
                    if (!TryReadInt32(data, ref pos, out int typeHash)
                        || !TryReadNullTerminatedUtf8String(data, ref pos, out string name))
                    {
                        error = $"Truncated Bean definition at index {t}.";
                        return false;
                    }

                    Align(ref pos, 4);
                    if (!TryReadInt32(data, ref pos, out int fieldCount) || fieldCount < 0)
                    {
                        error = $"Invalid Bean field count in '{name}'.";
                        return false;
                    }

                    if (limits.MaxEntryCount > 0 && fieldCount > limits.MaxEntryCount)
                    {
                        error = $"Bean '{name}' field count ({fieldCount}) exceeds entry limit.";
                        return false;
                    }

                    if (fieldCount > (sectionEnd - pos))
                    {
                        error = $"Bean '{name}' field count ({fieldCount}) exceeds remaining type definition bytes.";
                        return false;
                    }

                    var fields = new BeanFieldSchema[fieldCount];
                    for (int f = 0; f < fieldCount; f++)
                    {
                        if (pos >= sectionEnd
                            || !TryReadNullTerminatedUtf8String(data, ref pos, out string fieldName)
                            || !TryReadValueKind(data, ref pos, out var fieldKind))
                        {
                            error = $"Truncated Bean field metadata in '{name}'.";
                            return false;
                        }

                        SchemaBufferValueKind sub1 = default;
                        SchemaBufferValueKind sub2 = default;
                        int hash1 = 0;
                        int hash2 = 0;

                        if (fieldKind is SchemaBufferValueKind.Enum or SchemaBufferValueKind.Bean)
                        {
                            Align(ref pos, 4);
                            if (!TryReadInt32(data, ref pos, out hash1))
                            {
                                error = $"Truncated field type hash in '{name}.{fieldName}'.";
                                return false;
                            }
                        }
                        else if (fieldKind == SchemaBufferValueKind.Array)
                        {
                            if (!TryReadValueKind(data, ref pos, out sub1))
                            {
                                error = $"Truncated array element type in '{name}.{fieldName}'.";
                                return false;
                            }

                            if (sub1 is SchemaBufferValueKind.Enum or SchemaBufferValueKind.Bean)
                            {
                                Align(ref pos, 4);
                                if (!TryReadInt32(data, ref pos, out hash1))
                                {
                                    error = $"Truncated array element hash in '{name}.{fieldName}'.";
                                    return false;
                                }
                            }
                        }
                        else if (fieldKind == SchemaBufferValueKind.Map)
                        {
                            if (!TryReadValueKind(data, ref pos, out sub1)
                                || !TryReadValueKind(data, ref pos, out sub2))
                            {
                                error = $"Truncated map key/value types in '{name}.{fieldName}'.";
                                return false;
                            }

                            if (sub1 is SchemaBufferValueKind.Enum or SchemaBufferValueKind.Bean)
                            {
                                Align(ref pos, 4);
                                if (!TryReadInt32(data, ref pos, out hash1))
                                {
                                    error = $"Truncated map key hash in '{name}.{fieldName}'.";
                                    return false;
                                }
                            }

                            if (sub2 is SchemaBufferValueKind.Enum or SchemaBufferValueKind.Bean)
                            {
                                Align(ref pos, 4);
                                if (!TryReadInt32(data, ref pos, out hash2))
                                {
                                    error = $"Truncated map value hash in '{name}.{fieldName}'.";
                                    return false;
                                }
                            }
                        }

                        fields[f] = new BeanFieldSchema(
                            JsonEncodedText.Encode(fieldName),
                            fieldKind,
                            sub1,
                            sub2,
                            hash1,
                            hash2);
                    }

                    registry.Beans[typeHash] = new BeanSchema(typeHash, name, fields);
                }
                else
                {
                    error = $"Unexpected type definition kind '{kind}' at index {t}.";
                    return false;
                }
            }

            return true;
        }

        private static bool TryWriteBean(
            ReadOnlySpan<byte> data,
            ref int pos,
            BeanSchema bean,
            bool isPointer,
            SchemaRegistry registry,
            SchemaBufferDecodeOptions options,
            ExternalResourceLimits limits,
            int maxDepth,
            int depth,
            HashSet<int> activePointers,
            Utf8JsonWriter writer,
            ref long valuesWritten,
            CancellationToken cancellationToken,
            out string? error)
        {
            error = null;
            if (depth > maxDepth)
            {
                error = $"Schema buffer nesting depth exceeded maximum ({maxDepth}).";
                return false;
            }

            int savedPos = -1;
            int trackedOffset = -1;
            if (isPointer)
            {
                if (!TryReadInt32(data, ref pos, out int beanOffset))
                {
                    error = $"Truncated Bean pointer offset for '{bean.Name}'.";
                    return false;
                }

                if (beanOffset == -1)
                {
                    writer.WriteNullValue();
                    valuesWritten++;
                    return true;
                }

                if (beanOffset < 0 || beanOffset >= data.Length)
                {
                    error = $"Bean pointer offset {beanOffset} out of range for '{bean.Name}'.";
                    return false;
                }

                if (!activePointers.Add(beanOffset))
                {
                    error = $"Detected cyclic Bean pointer at offset {beanOffset} for '{bean.Name}'.";
                    return false;
                }

                trackedOffset = beanOffset;
                savedPos = pos;
                pos = beanOffset;
            }

            try
            {
                writer.WriteStartObject();
                valuesWritten++;

                var fields = bean.Fields;
                for (int i = 0; i < fields.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ref readonly var field = ref fields[i];
                    writer.WritePropertyName(field.NameEncoded);

                    switch (field.Kind)
                    {
                        case SchemaBufferValueKind.Bool:
                        {
                            if (!TryReadByte(data, ref pos, out byte b))
                            {
                                error = $"Truncated Bool field in '{bean.Name}'.";
                                return false;
                            }

                            writer.WriteBooleanValue(b != 0);
                            valuesWritten++;
                            if (i + 1 < fields.Length && fields[i + 1].Kind != SchemaBufferValueKind.Bool)
                            {
                                Align(ref pos, 4);
                            }

                            break;
                        }

                        case SchemaBufferValueKind.Byte:
                        {
                            if (!TryReadByte(data, ref pos, out byte b))
                            {
                                error = $"Truncated Byte field in '{bean.Name}'.";
                                return false;
                            }

                            writer.WriteNumberValue(b);
                            valuesWritten++;
                            if (i + 1 < fields.Length && fields[i + 1].Kind is not (SchemaBufferValueKind.Byte or SchemaBufferValueKind.Bool))
                            {
                                Align(ref pos, 4);
                            }

                            break;
                        }

                        case SchemaBufferValueKind.Int32:
                        {
                            if (!TryReadInt32(data, ref pos, out int v))
                            {
                                error = $"Truncated Int32 field in '{bean.Name}'.";
                                return false;
                            }

                            writer.WriteNumberValue(v);
                            valuesWritten++;
                            break;
                        }

                        case SchemaBufferValueKind.Enum:
                        {
                            if (!TryReadInt32(data, ref pos, out int v))
                            {
                                error = $"Truncated Enum field in '{bean.Name}'.";
                                return false;
                            }

                            if (options.ResolveEnumNamesInBeans && registry.Enums.TryGetValue(field.TypeHash1, out var enumSchema))
                            {
                                writer.WriteStringValue(enumSchema.FormatValue(v));
                            }
                            else
                            {
                                writer.WriteNumberValue(v);
                            }

                            valuesWritten++;
                            break;
                        }

                        case SchemaBufferValueKind.Int64:
                        {
                            Align(ref pos, 8);
                            if (!TryReadInt64(data, ref pos, out long v))
                            {
                                error = $"Truncated Int64 field in '{bean.Name}'.";
                                return false;
                            }

                            writer.WriteNumberValue(v);
                            valuesWritten++;
                            break;
                        }

                        case SchemaBufferValueKind.Float32:
                        {
                            if (!TryReadSingle(data, ref pos, out float v))
                            {
                                error = $"Truncated Float32 field in '{bean.Name}'.";
                                return false;
                            }

                            WriteSafeSingle(writer, v);
                            valuesWritten++;
                            break;
                        }

                        case SchemaBufferValueKind.Float64:
                        {
                            Align(ref pos, 8);
                            if (!TryReadDouble(data, ref pos, out double v))
                            {
                                error = $"Truncated Float64 field in '{bean.Name}'.";
                                return false;
                            }

                            WriteSafeDouble(writer, v);
                            valuesWritten++;
                            break;
                        }

                        case SchemaBufferValueKind.String:
                        {
                            if (!TryWriteStringAtOffset(data, ref pos, writer, out error))
                            {
                                return false;
                            }

                            valuesWritten++;
                            break;
                        }

                        case SchemaBufferValueKind.Bean:
                        {
                            if (!registry.Beans.TryGetValue(field.TypeHash1, out var nestedBean))
                            {
                                error = $"Unknown nested Bean type hash 0x{field.TypeHash1:X8}.";
                                return false;
                            }

                            if (!TryWriteBean(
                                    data,
                                    ref pos,
                                    nestedBean,
                                    isPointer: true,
                                    registry,
                                    options,
                                    limits,
                                    maxDepth,
                                    depth + 1,
                                    activePointers,
                                    writer,
                                    ref valuesWritten,
                                    cancellationToken,
                                    out error))
                            {
                                return false;
                            }

                            break;
                        }

                        case SchemaBufferValueKind.Array:
                        {
                            if (!TryReadInt32(data, ref pos, out int arrayOffset))
                            {
                                error = $"Truncated Array pointer offset in '{bean.Name}'.";
                                return false;
                            }

                            if (arrayOffset == -1)
                            {
                                writer.WriteNullValue();
                                valuesWritten++;
                                break;
                            }

                            if (arrayOffset < 0 || arrayOffset >= data.Length)
                            {
                                error = $"Array pointer offset {arrayOffset} out of range in '{bean.Name}'.";
                                return false;
                            }

                            if (!activePointers.Add(arrayOffset))
                            {
                                error = $"Detected cyclic Array pointer at offset {arrayOffset}.";
                                return false;
                            }

                            int arrayOrigin = pos;
                            pos = arrayOffset;
                            try
                            {
                                if (!TryWriteArray(
                                        data,
                                        ref pos,
                                        field.SubKind1,
                                        field.TypeHash1,
                                        registry,
                                        options,
                                        limits,
                                        maxDepth,
                                        depth + 1,
                                        activePointers,
                                        writer,
                                        ref valuesWritten,
                                        cancellationToken,
                                        out error))
                                {
                                    return false;
                                }
                            }
                            finally
                            {
                                activePointers.Remove(arrayOffset);
                                pos = arrayOrigin;
                            }

                            break;
                        }

                        case SchemaBufferValueKind.Map:
                        {
                            if (!TryReadInt32(data, ref pos, out int mapOffset))
                            {
                                error = $"Truncated Map pointer offset in '{bean.Name}'.";
                                return false;
                            }

                            if (mapOffset == -1)
                            {
                                writer.WriteNullValue();
                                valuesWritten++;
                                break;
                            }

                            if (mapOffset < 0 || mapOffset >= data.Length)
                            {
                                error = $"Map pointer offset {mapOffset} out of range in '{bean.Name}'.";
                                return false;
                            }

                            if (!activePointers.Add(mapOffset))
                            {
                                error = $"Detected cyclic Map pointer at offset {mapOffset}.";
                                return false;
                            }

                            int mapOrigin = pos;
                            pos = mapOffset;
                            try
                            {
                                if (!TryWriteMapEntries(
                                        data,
                                        ref pos,
                                        field.SubKind1,
                                        field.SubKind2,
                                        field.TypeHash2,
                                        registry,
                                        options,
                                        limits,
                                        maxDepth,
                                        depth + 1,
                                        activePointers,
                                        writer,
                                        ref valuesWritten,
                                        cancellationToken,
                                        out error))
                                {
                                    return false;
                                }
                            }
                            finally
                            {
                                activePointers.Remove(mapOffset);
                                pos = mapOrigin;
                            }

                            break;
                        }

                        default:
                            writer.WriteNullValue();
                            valuesWritten++;
                            break;
                    }
                }

                writer.WriteEndObject();
                return true;
            }
            finally
            {
                if (trackedOffset >= 0)
                {
                    activePointers.Remove(trackedOffset);
                }

                if (savedPos >= 0)
                {
                    pos = savedPos;
                }
            }
        }

        private static bool TryWriteArray(
            ReadOnlySpan<byte> data,
            ref int pos,
            SchemaBufferValueKind itemKind,
            int itemTypeHash,
            SchemaRegistry registry,
            SchemaBufferDecodeOptions options,
            ExternalResourceLimits limits,
            int maxDepth,
            int depth,
            HashSet<int> activePointers,
            Utf8JsonWriter writer,
            ref long valuesWritten,
            CancellationToken cancellationToken,
            out string? error)
        {
            error = null;
            if (depth > maxDepth)
            {
                error = $"Schema buffer array nesting depth exceeded maximum ({maxDepth}).";
                return false;
            }

            if (!TryReadInt32(data, ref pos, out int count) || count < 0)
            {
                error = "Invalid array element count.";
                return false;
            }

            if (limits.MaxEntryCount > 0 && count > limits.MaxEntryCount)
            {
                error = $"Array element count ({count}) exceeds configured entry limit.";
                return false;
            }

            int minElementBytes = itemKind is SchemaBufferValueKind.Bool or SchemaBufferValueKind.Byte ? 1 : 4;
            if ((long)count * minElementBytes > data.Length - pos)
            {
                error = $"Array element count ({count}) exceeds remaining buffer bounds.";
                return false;
            }

            BeanSchema? itemBean = null;
            if (itemKind == SchemaBufferValueKind.Bean && !registry.Beans.TryGetValue(itemTypeHash, out itemBean))
            {
                error = $"Unknown array element Bean hash 0x{itemTypeHash:X8}.";
                return false;
            }

            EnumSchema? itemEnum = null;
            if (itemKind == SchemaBufferValueKind.Enum && options.ResolveEnumNamesInBeans)
            {
                registry.Enums.TryGetValue(itemTypeHash, out itemEnum);
            }

            writer.WriteStartArray();
            valuesWritten++;

            for (int i = 0; i < count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (itemKind)
                {
                    case SchemaBufferValueKind.Bool:
                        if (!TryReadByte(data, ref pos, out byte bv))
                        {
                            error = "Truncated Bool array element.";
                            return false;
                        }

                        writer.WriteBooleanValue(bv != 0);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Byte:
                        if (!TryReadByte(data, ref pos, out byte ub))
                        {
                            error = "Truncated Byte array element.";
                            return false;
                        }

                        writer.WriteNumberValue(ub);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Int32:
                        if (!TryReadInt32(data, ref pos, out int iv))
                        {
                            error = "Truncated Int32 array element.";
                            return false;
                        }

                        writer.WriteNumberValue(iv);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Enum:
                        if (!TryReadInt32(data, ref pos, out int ev))
                        {
                            error = "Truncated Enum array element.";
                            return false;
                        }

                        if (itemEnum != null)
                        {
                            writer.WriteStringValue(itemEnum.FormatValue(ev));
                        }
                        else
                        {
                            writer.WriteNumberValue(ev);
                        }

                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Int64:
                        Align(ref pos, 8);
                        if (!TryReadInt64(data, ref pos, out long lv))
                        {
                            error = "Truncated Int64 array element.";
                            return false;
                        }

                        writer.WriteNumberValue(lv);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Float32:
                        if (!TryReadSingle(data, ref pos, out float fv))
                        {
                            error = "Truncated Float32 array element.";
                            return false;
                        }

                        WriteSafeSingle(writer, fv);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Float64:
                        Align(ref pos, 8);
                        if (!TryReadDouble(data, ref pos, out double dv))
                        {
                            error = "Truncated Float64 array element.";
                            return false;
                        }

                        WriteSafeDouble(writer, dv);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.String:
                        if (!TryWriteStringAtOffset(data, ref pos, writer, out error))
                        {
                            return false;
                        }

                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Bean:
                        if (!TryWriteBean(
                                data,
                                ref pos,
                                itemBean!,
                                isPointer: true,
                                registry,
                                options,
                                limits,
                                maxDepth,
                                depth + 1,
                                activePointers,
                                writer,
                                ref valuesWritten,
                                cancellationToken,
                                out error))
                        {
                            return false;
                        }

                        break;

                    default:
                        writer.WriteNullValue();
                        valuesWritten++;
                        break;
                }
            }

            writer.WriteEndArray();
            return true;
        }

        private static bool TryWriteMapEntries(
            ReadOnlySpan<byte> data,
            ref int pos,
            SchemaBufferValueKind keyKind,
            SchemaBufferValueKind valueKind,
            int valueTypeHash,
            SchemaRegistry registry,
            SchemaBufferDecodeOptions options,
            ExternalResourceLimits limits,
            int maxDepth,
            int depth,
            HashSet<int> activePointers,
            Utf8JsonWriter writer,
            ref long valuesWritten,
            CancellationToken cancellationToken,
            out string? error)
        {
            error = null;
            if (depth > maxDepth)
            {
                error = $"Schema buffer map nesting depth exceeded maximum ({maxDepth}).";
                return false;
            }

            if (!TryReadInt32(data, ref pos, out int kvCount) || kvCount < 0)
            {
                error = "Invalid map entry count.";
                return false;
            }

            if (limits.MaxEntryCount > 0 && kvCount > limits.MaxEntryCount)
            {
                error = $"Map entry count ({kvCount}) exceeds configured entry limit.";
                return false;
            }

            long hashTableBytes = (long)kvCount * 8L;
            if (hashTableBytes > data.Length - pos)
            {
                error = $"Map lookup table ({hashTableBytes} bytes) exceeds remaining buffer length.";
                return false;
            }

            pos += (int)hashTableBytes;

            BeanSchema? valBean = null;
            if (valueKind == SchemaBufferValueKind.Bean && !registry.Beans.TryGetValue(valueTypeHash, out valBean))
            {
                error = $"Unknown map value Bean hash 0x{valueTypeHash:X8}.";
                return false;
            }

            EnumSchema? valEnum = null;
            if (valueKind == SchemaBufferValueKind.Enum && options.ResolveEnumNamesInMaps)
            {
                if (!registry.Enums.TryGetValue(valueTypeHash, out valEnum))
                {
                    error = $"Unknown map value Enum hash 0x{valueTypeHash:X8}.";
                    return false;
                }
            }

            writer.WriteStartObject();
            valuesWritten++;

            for (int i = 0; i < kvCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!TryWriteMapKeyPropertyName(data, ref pos, keyKind, writer, out error))
                {
                    return false;
                }

                switch (valueKind)
                {
                    case SchemaBufferValueKind.Bool:
                        if (!TryReadByte(data, ref pos, out byte bv))
                        {
                            error = "Truncated Bool map value.";
                            return false;
                        }

                        writer.WriteBooleanValue(bv != 0);
                        Align(ref pos, 4);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Byte:
                        if (!TryReadByte(data, ref pos, out byte ub))
                        {
                            error = "Truncated Byte map value.";
                            return false;
                        }

                        writer.WriteNumberValue(ub);
                        Align(ref pos, 4);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Int32:
                        if (!TryReadInt32(data, ref pos, out int iv))
                        {
                            error = "Truncated Int32 map value.";
                            return false;
                        }

                        writer.WriteNumberValue(iv);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Int64:
                        Align(ref pos, 8);
                        if (!TryReadInt64(data, ref pos, out long lv))
                        {
                            error = "Truncated Int64 map value.";
                            return false;
                        }

                        writer.WriteNumberValue(lv);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Float32:
                        if (!TryReadSingle(data, ref pos, out float fv))
                        {
                            error = "Truncated Float32 map value.";
                            return false;
                        }

                        WriteSafeSingle(writer, fv);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Float64:
                        Align(ref pos, 8);
                        if (!TryReadDouble(data, ref pos, out double dv))
                        {
                            error = "Truncated Float64 map value.";
                            return false;
                        }

                        WriteSafeDouble(writer, dv);
                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.String:
                        if (!TryWriteStringAtOffset(data, ref pos, writer, out error))
                        {
                            return false;
                        }

                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Enum:
                        if (!TryReadInt32(data, ref pos, out int ev))
                        {
                            error = "Truncated Enum map value.";
                            return false;
                        }

                        if (valEnum != null)
                        {
                            writer.WriteStringValue(valEnum.FormatValue(ev));
                        }
                        else
                        {
                            writer.WriteNumberValue(ev);
                        }

                        valuesWritten++;
                        break;

                    case SchemaBufferValueKind.Bean:
                        if (!TryWriteBean(
                                data,
                                ref pos,
                                valBean!,
                                isPointer: true,
                                registry,
                                options,
                                limits,
                                maxDepth,
                                depth + 1,
                                activePointers,
                                writer,
                                ref valuesWritten,
                                cancellationToken,
                                out error))
                        {
                            return false;
                        }

                        break;

                    default:
                        writer.WriteNullValue();
                        valuesWritten++;
                        break;
                }
            }

            writer.WriteEndObject();
            return true;
        }

        private static bool TryWriteMapKeyPropertyName(
            ReadOnlySpan<byte> data,
            ref int pos,
            SchemaBufferValueKind keyKind,
            Utf8JsonWriter writer,
            out string? error)
        {
            error = null;
            switch (keyKind)
            {
                case SchemaBufferValueKind.String:
                    if (!TryReadStringSpanAtOffset(data, ref pos, out ReadOnlySpan<byte> utf8Key, out error))
                    {
                        return false;
                    }

                    WriteSafePropertyName(writer, utf8Key);
                    return true;

                case SchemaBufferValueKind.Int32:
                case SchemaBufferValueKind.Enum:
                    if (!TryReadInt32(data, ref pos, out int intKey))
                    {
                        error = "Truncated Int32 map key.";
                        return false;
                    }

                    Span<char> intChars = stackalloc char[16];
                    intKey.TryFormat(intChars, out int intWritten, default, CultureInfo.InvariantCulture);
                    writer.WritePropertyName(intChars.Slice(0, intWritten));
                    return true;

                case SchemaBufferValueKind.Int64:
                    Align(ref pos, 8);
                    if (!TryReadInt64(data, ref pos, out long longKey))
                    {
                        error = "Truncated Int64 map key.";
                        return false;
                    }

                    Span<char> longChars = stackalloc char[24];
                    longKey.TryFormat(longChars, out int longWritten, default, CultureInfo.InvariantCulture);
                    writer.WritePropertyName(longChars.Slice(0, longWritten));
                    return true;

                default:
                    error = $"Unsupported map key kind '{keyKind}'.";
                    return false;
            }
        }

        private static bool TryWriteStringAtOffset(
            ReadOnlySpan<byte> data,
            ref int pos,
            Utf8JsonWriter writer,
            out string? error)
        {
            if (!TryReadStringSpanAtOffset(data, ref pos, out ReadOnlySpan<byte> utf8Span, out error))
            {
                return false;
            }

            WriteSafeStringValue(writer, utf8Span);
            return true;
        }

        private static bool TryReadStringSpanAtOffset(
            ReadOnlySpan<byte> data,
            ref int pos,
            out ReadOnlySpan<byte> utf8Span,
            out string? error)
        {
            utf8Span = ReadOnlySpan<byte>.Empty;
            error = null;
            if (!TryReadInt32(data, ref pos, out int offset))
            {
                error = "Truncated string pointer offset.";
                return false;
            }

            if (offset == -1)
            {
                return true;
            }

            if (offset < 0 || offset >= data.Length)
            {
                error = $"String pointer offset {offset} is out of bounds.";
                return false;
            }

            ReadOnlySpan<byte> tail = data.Slice(offset, Math.Min(data.Length - offset, MaxStringBytes));
            int nul = tail.IndexOf((byte)0);
            if (nul < 0)
            {
                error = $"Unterminated string at offset {offset}.";
                return false;
            }

            utf8Span = tail.Slice(0, nul);
            return true;
        }

        private static void WriteSafeStringValue(Utf8JsonWriter writer, ReadOnlySpan<byte> utf8Bytes)
        {
            if (utf8Bytes.IsEmpty)
            {
                writer.WriteStringValue(ReadOnlySpan<byte>.Empty);
                return;
            }

            if (System.Text.Unicode.Utf8.IsValid(utf8Bytes))
            {
                writer.WriteStringValue(utf8Bytes);
            }
            else
            {
                writer.WriteStringValue(Encoding.UTF8.GetString(utf8Bytes));
            }
        }

        private static void WriteSafePropertyName(Utf8JsonWriter writer, ReadOnlySpan<byte> utf8Bytes)
        {
            if (utf8Bytes.IsEmpty)
            {
                writer.WritePropertyName(ReadOnlySpan<byte>.Empty);
                return;
            }

            if (System.Text.Unicode.Utf8.IsValid(utf8Bytes))
            {
                writer.WritePropertyName(utf8Bytes);
            }
            else
            {
                writer.WritePropertyName(Encoding.UTF8.GetString(utf8Bytes));
            }
        }

        private static void WriteSafeSingle(Utf8JsonWriter writer, float value)
        {
            if (float.IsFinite(value))
            {
                writer.WriteNumberValue(value);
            }
            else
            {
                writer.WriteNullValue();
            }
        }

        private static void WriteSafeDouble(Utf8JsonWriter writer, double value)
        {
            if (double.IsFinite(value))
            {
                writer.WriteNumberValue(value);
            }
            else
            {
                writer.WriteNullValue();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Align(ref int pos, int alignment)
        {
            int mask = alignment - 1;
            pos = (pos + mask) & ~mask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadByte(ReadOnlySpan<byte> data, ref int pos, out byte value)
        {
            if ((uint)pos >= (uint)data.Length)
            {
                value = 0;
                return false;
            }

            value = data[pos++];
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadValueKind(ReadOnlySpan<byte> data, ref int pos, out SchemaBufferValueKind kind)
        {
            if (!TryReadByte(data, ref pos, out byte raw) || raw > (byte)SchemaBufferValueKind.Map)
            {
                kind = default;
                return false;
            }

            kind = (SchemaBufferValueKind)raw;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadInt32(ReadOnlySpan<byte> data, ref int pos, out int value)
        {
            if (pos < 0 || pos > data.Length - 4)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(pos, 4));
            pos += 4;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadInt64(ReadOnlySpan<byte> data, ref int pos, out long value)
        {
            if (pos < 0 || pos > data.Length - 8)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadInt64LittleEndian(data.Slice(pos, 8));
            pos += 8;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadSingle(ReadOnlySpan<byte> data, ref int pos, out float value)
        {
            if (pos < 0 || pos > data.Length - 4)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(pos, 4));
            pos += 4;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryReadDouble(ReadOnlySpan<byte> data, ref int pos, out double value)
        {
            if (pos < 0 || pos > data.Length - 8)
            {
                value = 0;
                return false;
            }

            value = BinaryPrimitives.ReadDoubleLittleEndian(data.Slice(pos, 8));
            pos += 8;
            return true;
        }

        private static bool TryReadNullTerminatedUtf8String(ReadOnlySpan<byte> data, ref int pos, out string value)
        {
            value = string.Empty;
            if (pos < 0 || pos >= data.Length)
            {
                return false;
            }

            ReadOnlySpan<byte> tail = data.Slice(pos, Math.Min(data.Length - pos, MaxStringBytes));
            int nul = tail.IndexOf((byte)0);
            if (nul < 0)
            {
                return false;
            }

            value = nul == 0 ? string.Empty : Encoding.UTF8.GetString(tail.Slice(0, nul));
            pos += nul + 1;
            return true;
        }
    }
}
