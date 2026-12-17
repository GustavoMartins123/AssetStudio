using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AssetStudio.ExternalMiddleware.Criware
{
    public enum CriUtfColumnType : byte
    {
        Byte = 0x00,
        SByte = 0x01,
        UInt16 = 0x02,
        Int16 = 0x03,
        UInt32 = 0x04,
        Int32 = 0x05,
        UInt64 = 0x06,
        Int64 = 0x07,
        Single = 0x08,
        Double = 0x09,
        String = 0x0A,
        Data = 0x0B
    }

    [Flags]
    public enum CriUtfColumnStorage : byte
    {
        Zero = 0x00,
        HasName = 0x10,
        Constant = 0x20,
        PerRow = 0x40
    }

    public sealed class CriUtfColumn
    {
        public string Name { get; init; } = string.Empty;
        public CriUtfColumnType Type { get; init; }
        public CriUtfColumnStorage Storage { get; init; }
        public object? ConstantValue { get; init; }
        public int RowOffset { get; init; }
    }

    public sealed class CriUtfRow
    {
        private readonly Dictionary<string, object?>? _values;
        private readonly CriUtfRowSchema? _schema;
        private readonly object?[] _perRowValues = Array.Empty<object?>();
        private IReadOnlyDictionary<string, object?>? _materialized;

        public CriUtfRow(Dictionary<string, object?> values)
        {
            _values = values;
        }

        /// <summary>
        /// Creates a row that stores only its per-row cells and shares constant/zero column values through
        /// <paramref name="schema"/>, so a table with many rows and many non-per-row columns does not multiply
        /// memory by rows x columns.
        /// </summary>
        internal CriUtfRow(CriUtfRowSchema schema, object?[] perRowValues)
        {
            _schema = schema;
            _perRowValues = perRowValues;
        }

        public IReadOnlyDictionary<string, object?> Values => _values ?? (_materialized ??= Materialize());

        public bool ContainsColumn(string columnName) =>
            _values != null ? _values.ContainsKey(columnName) : _schema!.Slots.ContainsKey(columnName);

        public bool TryGetValue(string columnName, out object? value)
        {
            if (_values != null)
            {
                return _values.TryGetValue(columnName, out value);
            }

            if (_schema!.Slots.TryGetValue(columnName, out var slot))
            {
                value = slot.PerRowIndex >= 0 ? _perRowValues[slot.PerRowIndex] : slot.SharedValue;
                return true;
            }

            value = null;
            return false;
        }

        private IReadOnlyDictionary<string, object?> Materialize()
        {
            var schema = _schema!;
            var dict = new Dictionary<string, object?>(schema.OrderedNames.Length, StringComparer.OrdinalIgnoreCase);
            foreach (string name in schema.OrderedNames)
            {
                var slot = schema.Slots[name];
                dict[name] = slot.PerRowIndex >= 0 ? _perRowValues[slot.PerRowIndex] : slot.SharedValue;
            }

            return dict;
        }

        public bool TryGetString(string columnName, out string value)
        {
            if (TryGetValue(columnName, out var raw) && raw is string s)
            {
                value = s;
                return true;
            }

            value = string.Empty;
            return false;
        }

        public bool TryGetBytes(string columnName, out byte[] value)
        {
            if (TryGetValue(columnName, out var raw) && raw is byte[] bytes)
            {
                value = bytes;
                return true;
            }

            value = Array.Empty<byte>();
            return false;
        }

        public bool TryGetUInt64(string columnName, out ulong value)
        {
            if (TryGetValue(columnName, out var raw) && raw != null)
            {
                switch (raw)
                {
                    case byte b:
                        value = b;
                        return true;
                    case sbyte sb when sb >= 0:
                        value = (ulong)sb;
                        return true;
                    case ushort us:
                        value = us;
                        return true;
                    case short s when s >= 0:
                        value = (ulong)s;
                        return true;
                    case uint ui:
                        value = ui;
                        return true;
                    case int i when i >= 0:
                        value = (ulong)i;
                        return true;
                    case ulong ul:
                        value = ul;
                        return true;
                    case long l when l >= 0:
                        value = (ulong)l;
                        return true;
                }
            }

            value = 0;
            return false;
        }

        public bool TryGetInt64(string columnName, out long value)
        {
            if (TryGetValue(columnName, out var raw) && raw != null)
            {
                switch (raw)
                {
                    case byte b:
                        value = b;
                        return true;
                    case sbyte sb:
                        value = sb;
                        return true;
                    case ushort us:
                        value = us;
                        return true;
                    case short s:
                        value = s;
                        return true;
                    case uint ui:
                        value = ui;
                        return true;
                    case int i:
                        value = i;
                        return true;
                    case long l:
                        value = l;
                        return true;
                    case ulong ul when ul <= long.MaxValue:
                        value = (long)ul;
                        return true;
                }
            }

            value = 0;
            return false;
        }

        public bool TryGetUInt32(string columnName, out uint value)
        {
            if (TryGetUInt64(columnName, out ulong u) && u <= uint.MaxValue)
            {
                value = (uint)u;
                return true;
            }

            value = 0;
            return false;
        }

        public bool TryGetInt32(string columnName, out int value)
        {
            if (TryGetInt64(columnName, out long l) && l >= int.MinValue && l <= int.MaxValue)
            {
                value = (int)l;
                return true;
            }

            value = 0;
            return false;
        }

        public bool TryGetUInt16(string columnName, out ushort value)
        {
            if (TryGetUInt64(columnName, out ulong u) && u <= ushort.MaxValue)
            {
                value = (ushort)u;
                return true;
            }

            value = 0;
            return false;
        }

        public bool TryGetByte(string columnName, out byte value)
        {
            if (TryGetUInt64(columnName, out ulong u) && u <= byte.MaxValue)
            {
                value = (byte)u;
                return true;
            }

            value = 0;
            return false;
        }

        public bool TryGetSingle(string columnName, out float value)
        {
            if (TryGetValue(columnName, out var raw) && raw is float f)
            {
                value = f;
                return true;
            }

            value = 0f;
            return false;
        }

        public bool TryGetDouble(string columnName, out double value)
        {
            if (TryGetValue(columnName, out var raw))
            {
                if (raw is double d)
                {
                    value = d;
                    return true;
                }

                if (raw is float f)
                {
                    value = f;
                    return true;
                }
            }

            value = 0d;
            return false;
        }
    }

    /// <summary>
    /// Column-name lookup shared by every row of one table: per-row columns map to an index in the row's
    /// own cell array, constant/zero columns map to a single shared value. Duplicate names keep the last
    /// column, matching dictionary assignment order.
    /// </summary>
    internal sealed class CriUtfRowSchema
    {
        public CriUtfRowSchema(IReadOnlyList<CriUtfColumn> columns, out int perRowCount)
        {
            Slots = new Dictionary<string, (int PerRowIndex, object? SharedValue)>(columns.Count, StringComparer.OrdinalIgnoreCase);
            var orderedNames = new List<string>(columns.Count);
            perRowCount = 0;
            foreach (var col in columns)
            {
                (int PerRowIndex, object? SharedValue) slot;
                if ((col.Storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    slot = (perRowCount++, null);
                }
                else if ((col.Storage & CriUtfColumnStorage.Constant) != 0)
                {
                    slot = (-1, col.ConstantValue);
                }
                else
                {
                    if (Enum.IsDefined(col.Type))
                    {
                        slot = (-1, CriUtfTableReader.GetDefaultZeroValue(col.Type));
                    }
                    else
                    {
                        InvalidZeroColumnType ??= col.Type;
                        slot = (-1, null);
                    }
                }

                if (!Slots.ContainsKey(col.Name))
                {
                    orderedNames.Add(col.Name);
                }

                Slots[col.Name] = slot;
            }

            OrderedNames = orderedNames.ToArray();
        }

        public Dictionary<string, (int PerRowIndex, object? SharedValue)> Slots { get; }

        public string[] OrderedNames { get; }

        public CriUtfColumnType? InvalidZeroColumnType { get; }
    }

    public sealed class CriUtfTable
    {
        public string TableName { get; init; } = string.Empty;
        public ushort EncodingVersion { get; init; }
        public IReadOnlyList<CriUtfColumn> Columns { get; init; } = Array.Empty<CriUtfColumn>();
        public IReadOnlyList<CriUtfRow> Rows { get; init; } = Array.Empty<CriUtfRow>();
    }

    public static class CriUtfTableReader
    {
        public const int MinimumTableSize = 32;

        public static bool IsUtfTable(ReadOnlySpan<byte> data)
        {
            return data.Length >= 8
                && data[0] == (byte)'@'
                && data[1] == (byte)'U'
                && data[2] == (byte)'T'
                && data[3] == (byte)'F';
        }

        public static CriUtfTable Read(
            ReadOnlySpan<byte> data,
            ExternalResourceLimits? limits = null,
            int currentDepth = 0)
        {
            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            effectiveLimits.EnsureWithinNestingLimit(currentDepth, "CRIWARE @UTF table");
            effectiveLimits.EnsureWithinSizeLimit(data.Length, "CRIWARE @UTF buffer");

            if (!IsUtfTable(data))
            {
                throw new InvalidDataException("Input data does not start with a valid CRIWARE '@UTF' signature.");
            }

            if (data.Length < MinimumTableSize)
            {
                throw new InvalidDataException("CRIWARE '@UTF' header is truncated.");
            }

            uint tableSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
            if (tableSize < 24 || (long)tableSize + 8 > data.Length)
            {
                throw new InvalidDataException(
                    $"CRIWARE '@UTF' declared table size ({tableSize}) is invalid for buffer length ({data.Length}).");
            }

            effectiveLimits.EnsureWithinSizeLimit(tableSize, "CRIWARE @UTF table");

            ReadOnlySpan<byte> payload = data.Slice(8, (int)tableSize);
            ushort encodingVersion = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(0, 2));
            ushort rowsOffset = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2));
            uint stringsOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
            uint dataOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4));
            uint tableNameOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4));
            ushort columnCount = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(16, 2));
            ushort rowLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(18, 2));
            uint rowCount = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4));

            effectiveLimits.EnsureWithinEntryLimit(columnCount, "CRIWARE @UTF columns");
            effectiveLimits.EnsureWithinEntryLimit(rowCount, "CRIWARE @UTF rows");
            if (rowCount > int.MaxValue)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' row count ({rowCount}) is not representable.");
            }

            if (rowsOffset < 24 || rowsOffset > payload.Length)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' rows offset ({rowsOffset}) is out of bounds.");
            }

            if (stringsOffset > (uint)payload.Length)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' strings offset ({stringsOffset}) is out of bounds.");
            }

            if (dataOffset > (uint)payload.Length)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' data offset ({dataOffset}) is out of bounds.");
            }

            long rowsEnd = (long)rowsOffset + (long)rowCount * rowLength;
            if (rowsEnd > payload.Length)
            {
                throw new InvalidDataException(
                    $"CRIWARE '@UTF' rows region ({rowsOffset}..{rowsEnd}) exceeds table payload length ({payload.Length}).");
            }

            ReadOnlySpan<byte> stringPool = payload.Slice((int)stringsOffset);
            ReadOnlySpan<byte> dataPool = payload.Slice((int)dataOffset);
            var cache = new CellCache(payload.Length);
            string tableName = ReadNullTerminatedString(stringPool, tableNameOffset, cache);

            var columns = new List<CriUtfColumn>(columnCount);
            int schemaCursor = 24;
            int rowCursor = 0;

            for (int c = 0; c < columnCount; c++)
            {
                if (schemaCursor >= rowsOffset)
                {
                    throw new InvalidDataException("CRIWARE '@UTF' schema section is truncated.");
                }

                byte flags = payload[schemaCursor++];
                var colType = (CriUtfColumnType)(flags & 0x0F);
                var storage = (CriUtfColumnStorage)(flags & 0xF0);

                string colName = string.Empty;
                if ((storage & CriUtfColumnStorage.HasName) != 0)
                {
                    EnsureRange(schemaCursor, 4, rowsOffset, "column name offset");
                    uint nameOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(schemaCursor, 4));
                    schemaCursor += 4;
                    colName = ReadNullTerminatedString(stringPool, nameOffset, cache);
                }

                if (string.IsNullOrEmpty(colName))
                {
                    colName = $"Column_{c}";
                }

                object? constantValue = null;
                if ((storage & CriUtfColumnStorage.Constant) != 0)
                {
                    constantValue = ReadTypedValue(
                        payload,
                        ref schemaCursor,
                        rowsOffset,
                        colType,
                        stringPool,
                        dataPool,
                        effectiveLimits,
                        cache);
                }

                int colRowOffset = -1;
                if ((storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    int wireSize = GetWireSize(colType);
                    if (rowCursor + wireSize > rowLength)
                    {
                        throw new InvalidDataException(
                            $"CRIWARE '@UTF' per-row column '{colName}' exceeds row length ({rowLength}).");
                    }

                    colRowOffset = rowCursor;
                    rowCursor += wireSize;
                }

                columns.Add(new CriUtfColumn
                {
                    Name = colName,
                    Type = colType,
                    Storage = storage,
                    ConstantValue = constantValue,
                    RowOffset = colRowOffset
                });
            }

            var rows = new List<CriUtfRow>(rowLength > 0 ? (int)rowCount : (int)Math.Min(rowCount, 4096u));
            var schema = new CriUtfRowSchema(columns, out int perRowCount);
            if (rowCount > 0 && schema.InvalidZeroColumnType is CriUtfColumnType invalidType)
            {
                throw new InvalidDataException($"Unsupported CRIWARE '@UTF' column type 0x{(byte)invalidType:X2}.");
            }
            var perRowColumns = new CriUtfColumn[perRowCount];
            for (int c = 0, p = 0; c < columnCount; c++)
            {
                if ((columns[c].Storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    perRowColumns[p++] = columns[c];
                }
            }

            for (int r = 0; r < rowCount; r++)
            {
                int rowBase = rowsOffset + r * rowLength;
                object?[] cells = perRowCount == 0 ? Array.Empty<object?>() : new object?[perRowCount];

                for (int p = 0; p < perRowCount; p++)
                {
                    var col = perRowColumns[p];
                    int cellCursor = rowBase + col.RowOffset;
                    cells[p] = ReadTypedValue(
                        payload,
                        ref cellCursor,
                        rowBase + rowLength,
                        col.Type,
                        stringPool,
                        dataPool,
                        effectiveLimits,
                        cache);
                }

                rows.Add(new CriUtfRow(schema, cells));
            }

            return new CriUtfTable
            {
                TableName = tableName,
                EncodingVersion = encodingVersion,
                Columns = columns,
                Rows = rows
            };
        }

        public static bool TryGetBlobRange(
            ReadOnlySpan<byte> data,
            string columnName,
            int rowIndex,
            out long fileOffset,
            out long length)
        {
            fileOffset = -1;
            length = 0;

            if (string.IsNullOrEmpty(columnName) || rowIndex < 0 || !IsUtfTable(data) || data.Length < MinimumTableSize)
            {
                return false;
            }

            uint tableSize = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
            if (tableSize < 24 || (long)tableSize + 8 > data.Length)
            {
                return false;
            }

            ReadOnlySpan<byte> payload = data.Slice(8, (int)tableSize);
            ushort rowsOffset = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(2, 2));
            uint stringsOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
            uint dataOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4));
            ushort columnCount = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(16, 2));
            ushort rowLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(18, 2));
            uint rowCount = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4));

            if (rowIndex >= rowCount
                || rowsOffset < 24
                || rowsOffset > payload.Length
                || stringsOffset > (uint)payload.Length
                || dataOffset > (uint)payload.Length
                || (long)rowsOffset + (long)rowCount * rowLength > payload.Length)
            {
                return false;
            }

            ReadOnlySpan<byte> stringPool = payload.Slice((int)stringsOffset);
            long dataPoolLength = payload.Length - dataOffset;
            var cache = new CellCache(payload.Length);
            int schemaCursor = 24;
            int rowCursor = 0;

            for (int c = 0; c < columnCount; c++)
            {
                if (schemaCursor >= rowsOffset)
                {
                    return false;
                }

                byte flags = payload[schemaCursor++];
                var colType = (CriUtfColumnType)(flags & 0x0F);
                var storage = (CriUtfColumnStorage)(flags & 0xF0);

                string colName = string.Empty;
                if ((storage & CriUtfColumnStorage.HasName) != 0)
                {
                    if (schemaCursor + 4 > rowsOffset)
                    {
                        return false;
                    }

                    uint nameOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(schemaCursor, 4));
                    schemaCursor += 4;
                    if (nameOffset >= (uint)stringPool.Length)
                    {
                        return false;
                    }

                    colName = ReadNullTerminatedString(stringPool, nameOffset, cache);
                }

                if (string.IsNullOrEmpty(colName))
                {
                    colName = $"Column_{c}";
                }

                int constantOffset = -1;
                if ((storage & CriUtfColumnStorage.Constant) != 0)
                {
                    int wireSize = TryGetWireSize(colType);
                    if (wireSize <= 0 || schemaCursor + wireSize > rowsOffset)
                    {
                        return false;
                    }

                    constantOffset = schemaCursor;
                    schemaCursor += wireSize;
                }

                int colRowOffset = -1;
                if ((storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    int wireSize = TryGetWireSize(colType);
                    if (wireSize <= 0 || rowCursor + wireSize > rowLength)
                    {
                        return false;
                    }

                    colRowOffset = rowCursor;
                    rowCursor += wireSize;
                }

                if (!colName.Equals(columnName, StringComparison.OrdinalIgnoreCase) || colType != CriUtfColumnType.Data)
                {
                    continue;
                }

                uint blobOffset;
                uint blobSize;
                if ((storage & CriUtfColumnStorage.PerRow) != 0)
                {
                    int cellPos = rowsOffset + rowIndex * rowLength + colRowOffset;
                    if (cellPos + 8 > payload.Length)
                    {
                        return false;
                    }

                    blobOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(cellPos, 4));
                    blobSize = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(cellPos + 4, 4));
                }
                else if ((storage & CriUtfColumnStorage.Constant) != 0 && constantOffset >= 0)
                {
                    blobOffset = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(constantOffset, 4));
                    blobSize = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(constantOffset + 4, 4));
                }
                else
                {
                    fileOffset = 8L + dataOffset;
                    length = 0;
                    return true;
                }

                if ((long)blobOffset + blobSize > dataPoolLength)
                {
                    return false;
                }

                fileOffset = 8L + dataOffset + blobOffset;
                length = blobSize;
                return true;
            }

            return false;
        }

        public static CriUtfTable Read(
            Stream stream,
            ExternalResourceLimits? limits = null,
            IReadOnlySet<string>? skipBlobColumns = null,
            IDictionary<string, (long FileOffset, long Length)>? capturedBlobRanges = null,
            int currentDepth = 0)
        {
            ArgumentNullException.ThrowIfNull(stream);
            if (!stream.CanSeek)
            {
                throw new ArgumentException("CRIWARE '@UTF' streaming parser requires a seekable stream.", nameof(stream));
            }

            var effectiveLimits = limits ?? ExternalResourceLimits.Default;
            effectiveLimits.EnsureWithinNestingLimit(currentDepth, "CRIWARE @UTF table");

            long baseOffset = stream.Position;
            long available = stream.Length - baseOffset;
            effectiveLimits.EnsureWithinSizeLimit(available, "CRIWARE @UTF stream");

            if (available < MinimumTableSize)
            {
                throw new InvalidDataException("CRIWARE '@UTF' header is truncated.");
            }

            Span<byte> header = stackalloc byte[MinimumTableSize];
            if (!TryReadExact(stream, header))
            {
                throw new InvalidDataException("CRIWARE '@UTF' header is truncated.");
            }

            if (!IsUtfTable(header))
            {
                throw new InvalidDataException("Input data does not start with a valid CRIWARE '@UTF' signature.");
            }

            uint tableSize = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
            if (tableSize < 24 || (long)tableSize + 8 > available)
            {
                throw new InvalidDataException(
                    $"CRIWARE '@UTF' declared table size ({tableSize}) is invalid for stream length ({available}).");
            }

            effectiveLimits.EnsureWithinSizeLimit(tableSize, "CRIWARE @UTF table");

            ReadOnlySpan<byte> payloadHeader = header.Slice(8, 24);
            ushort encodingVersion = BinaryPrimitives.ReadUInt16BigEndian(payloadHeader.Slice(0, 2));
            ushort rowsOffset = BinaryPrimitives.ReadUInt16BigEndian(payloadHeader.Slice(2, 2));
            uint stringsOffset = BinaryPrimitives.ReadUInt32BigEndian(payloadHeader.Slice(4, 4));
            uint dataOffset = BinaryPrimitives.ReadUInt32BigEndian(payloadHeader.Slice(8, 4));
            uint tableNameOffset = BinaryPrimitives.ReadUInt32BigEndian(payloadHeader.Slice(12, 4));
            ushort columnCount = BinaryPrimitives.ReadUInt16BigEndian(payloadHeader.Slice(16, 2));
            ushort rowLength = BinaryPrimitives.ReadUInt16BigEndian(payloadHeader.Slice(18, 2));
            uint rowCount = BinaryPrimitives.ReadUInt32BigEndian(payloadHeader.Slice(20, 4));

            effectiveLimits.EnsureWithinEntryLimit(columnCount, "CRIWARE @UTF columns");
            effectiveLimits.EnsureWithinEntryLimit(rowCount, "CRIWARE @UTF rows");
            if (rowCount > int.MaxValue)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' row count ({rowCount}) is not representable.");
            }

            if (rowsOffset < 24 || rowsOffset > tableSize)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' rows offset ({rowsOffset}) is out of bounds.");
            }

            if (stringsOffset > tableSize)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' strings offset ({stringsOffset}) is out of bounds.");
            }

            if (dataOffset > tableSize)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' data offset ({dataOffset}) is out of bounds.");
            }

            long rowsEnd = (long)rowsOffset + (long)rowCount * rowLength;
            if (rowsEnd > tableSize || rowsEnd > int.MaxValue)
            {
                throw new InvalidDataException(
                    $"CRIWARE '@UTF' rows region ({rowsOffset}..{rowsEnd}) exceeds table payload length ({tableSize}).");
            }

            long payloadStart = baseOffset + 8L;
            long dataPoolLength = tableSize - dataOffset;
            long stringRegionEnd = stringsOffset < dataOffset ? dataOffset : tableSize;
            long stringRegionLengthLong = stringRegionEnd - stringsOffset;
            if (stringRegionLengthLong < 0 || stringRegionLengthLong > int.MaxValue)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' string pool length ({stringRegionLengthLong}) is not representable.");
            }

            int rowsRegionLength = (int)rowsEnd;
            int stringRegionLength = (int)stringRegionLengthLong;

            byte[]? rentedRows = rowsRegionLength > 0 ? ArrayPool<byte>.Shared.Rent(rowsRegionLength) : null;
            byte[]? rentedStrings = stringRegionLength > 0 ? ArrayPool<byte>.Shared.Rent(stringRegionLength) : null;

            try
            {
                if (rowsRegionLength > 0)
                {
                    stream.Seek(payloadStart, SeekOrigin.Begin);
                    if (!TryReadExact(stream, rentedRows!.AsSpan(0, rowsRegionLength)))
                    {
                        throw new InvalidDataException("CRIWARE '@UTF' schema/rows region is truncated.");
                    }
                }

                if (stringRegionLength > 0)
                {
                    stream.Seek(payloadStart + stringsOffset, SeekOrigin.Begin);
                    if (!TryReadExact(stream, rentedStrings!.AsSpan(0, stringRegionLength)))
                    {
                        throw new InvalidDataException("CRIWARE '@UTF' string pool region is truncated.");
                    }
                }

                ReadOnlySpan<byte> rowsBuffer = rowsRegionLength > 0 ? rentedRows!.AsSpan(0, rowsRegionLength) : ReadOnlySpan<byte>.Empty;
                ReadOnlySpan<byte> stringPool = stringRegionLength > 0 ? rentedStrings!.AsSpan(0, stringRegionLength) : ReadOnlySpan<byte>.Empty;
                long fullStringPoolLength = tableSize - stringsOffset;
                var cache = new CellCache((int)Math.Min(tableSize, int.MaxValue));

                string tableName = ReadNullTerminatedStringFromStream(
                    stream,
                    payloadStart + stringsOffset,
                    fullStringPoolLength,
                    stringPool,
                    tableNameOffset,
                    cache);

                var columns = new List<CriUtfColumn>(columnCount);
                int schemaCursor = 24;
                int rowCursor = 0;

                for (int c = 0; c < columnCount; c++)
                {
                    if (schemaCursor >= rowsOffset)
                    {
                        throw new InvalidDataException("CRIWARE '@UTF' schema section is truncated.");
                    }

                    byte flags = rowsBuffer[schemaCursor++];
                    var colType = (CriUtfColumnType)(flags & 0x0F);
                    var storage = (CriUtfColumnStorage)(flags & 0xF0);

                    string colName = string.Empty;
                    if ((storage & CriUtfColumnStorage.HasName) != 0)
                    {
                        EnsureRange(schemaCursor, 4, rowsOffset, "column name offset");
                        uint nameOffset = BinaryPrimitives.ReadUInt32BigEndian(rowsBuffer.Slice(schemaCursor, 4));
                        schemaCursor += 4;
                        colName = ReadNullTerminatedStringFromStream(
                            stream,
                            payloadStart + stringsOffset,
                            fullStringPoolLength,
                            stringPool,
                            nameOffset,
                            cache);
                    }

                    if (string.IsNullOrEmpty(colName))
                    {
                        colName = $"Column_{c}";
                    }

                    object? constantValue = null;
                    if ((storage & CriUtfColumnStorage.Constant) != 0)
                    {
                        constantValue = ReadTypedValueFromStream(
                            rowsBuffer,
                            ref schemaCursor,
                            rowsOffset,
                            colName,
                            colType,
                            rowIndex: 0,
                            stream,
                            payloadStart + stringsOffset,
                            fullStringPoolLength,
                            stringPool,
                            payloadStart + dataOffset,
                            dataPoolLength,
                            effectiveLimits,
                            skipBlobColumns,
                            capturedBlobRanges,
                            cache);
                    }

                    int colRowOffset = -1;
                    if ((storage & CriUtfColumnStorage.PerRow) != 0)
                    {
                        int wireSize = GetWireSize(colType);
                        if (rowCursor + wireSize > rowLength)
                        {
                            throw new InvalidDataException(
                                $"CRIWARE '@UTF' per-row column '{colName}' exceeds row length ({rowLength}).");
                        }

                        colRowOffset = rowCursor;
                        rowCursor += wireSize;
                    }

                    columns.Add(new CriUtfColumn
                    {
                        Name = colName,
                        Type = colType,
                        Storage = storage,
                        ConstantValue = constantValue,
                        RowOffset = colRowOffset
                    });
                }

                var rows = new List<CriUtfRow>(rowLength > 0 ? (int)rowCount : (int)Math.Min(rowCount, 4096u));
                var schema = new CriUtfRowSchema(columns, out int perRowCount);
                if (rowCount > 0 && schema.InvalidZeroColumnType is CriUtfColumnType invalidType)
                {
                    throw new InvalidDataException($"Unsupported CRIWARE '@UTF' column type 0x{(byte)invalidType:X2}.");
                }

                var perRowColumns = new CriUtfColumn[perRowCount];
                for (int c = 0, p = 0; c < columnCount; c++)
                {
                    if ((columns[c].Storage & CriUtfColumnStorage.PerRow) != 0)
                    {
                        perRowColumns[p++] = columns[c];
                    }
                }

                for (int r = 0; r < rowCount; r++)
                {
                    int rowBase = rowsOffset + r * rowLength;
                    object?[] cells = perRowCount == 0 ? Array.Empty<object?>() : new object?[perRowCount];

                    for (int p = 0; p < perRowCount; p++)
                    {
                        var col = perRowColumns[p];
                        int cellCursor = rowBase + col.RowOffset;
                        cells[p] = ReadTypedValueFromStream(
                            rowsBuffer,
                            ref cellCursor,
                            rowBase + rowLength,
                            col.Name,
                            col.Type,
                            r,
                            stream,
                            payloadStart + stringsOffset,
                            fullStringPoolLength,
                            stringPool,
                            payloadStart + dataOffset,
                            dataPoolLength,
                            effectiveLimits,
                            skipBlobColumns,
                            capturedBlobRanges,
                            cache);
                    }

                    rows.Add(new CriUtfRow(schema, cells));
                }

                return new CriUtfTable
                {
                    TableName = tableName,
                    EncodingVersion = encodingVersion,
                    Columns = columns,
                    Rows = rows
                };
            }
            finally
            {
                if (rentedRows != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedRows);
                }

                if (rentedStrings != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedStrings);
                }
            }
        }

        private static object ReadTypedValueFromStream(
            ReadOnlySpan<byte> buffer,
            ref int cursor,
            int limitEnd,
            string columnName,
            CriUtfColumnType type,
            int rowIndex,
            Stream stream,
            long stringPoolFileOffset,
            long fullStringPoolLength,
            ReadOnlySpan<byte> stringPoolBuffer,
            long dataPoolFileOffset,
            long dataPoolLength,
            ExternalResourceLimits limits,
            IReadOnlySet<string>? skipBlobColumns,
            IDictionary<string, (long FileOffset, long Length)>? capturedBlobRanges,
            CellCache cache)
        {
            switch (type)
            {
                case CriUtfColumnType.String:
                {
                    EnsureRange(cursor, 4, limitEnd, "string offset");
                    uint strOffset = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(cursor, 4));
                    cursor += 4;
                    return ReadNullTerminatedStringFromStream(
                        stream,
                        stringPoolFileOffset,
                        fullStringPoolLength,
                        stringPoolBuffer,
                        strOffset,
                        cache);
                }

                case CriUtfColumnType.Data:
                {
                    EnsureRange(cursor, 8, limitEnd, "data descriptor");
                    uint blobOffset = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(cursor, 4));
                    uint blobSize = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(cursor + 4, 4));
                    cursor += 8;
                    if (blobSize == 0)
                    {
                        if (capturedBlobRanges != null && rowIndex == 0 && !capturedBlobRanges.ContainsKey(columnName))
                        {
                            capturedBlobRanges[columnName] = (dataPoolFileOffset + blobOffset, 0L);
                        }

                        return Array.Empty<byte>();
                    }

                    if ((long)blobOffset + blobSize > dataPoolLength)
                    {
                        throw new InvalidDataException(
                            $"CRIWARE '@UTF' binary cell ({blobOffset}+{blobSize}) exceeds data pool length ({dataPoolLength}).");
                    }

                    long blobFileOffset = dataPoolFileOffset + blobOffset;
                    if (capturedBlobRanges != null && rowIndex == 0 && !capturedBlobRanges.ContainsKey(columnName))
                    {
                        capturedBlobRanges[columnName] = (blobFileOffset, blobSize);
                    }

                    if (skipBlobColumns != null && skipBlobColumns.Contains(columnName))
                    {
                        return Array.Empty<byte>();
                    }

                    limits.EnsureWithinSizeLimit(blobSize, "CRIWARE @UTF binary cell");

                    ulong blobKey = ((ulong)blobOffset << 32) | blobSize;
                    if (!cache.Blobs.TryGetValue(blobKey, out byte[]? blob))
                    {
                        if (blobSize > int.MaxValue)
                        {
                            throw new InvalidDataException($"CRIWARE '@UTF' binary cell size ({blobSize}) exceeds maximum managed array size.");
                        }

                        blob = new byte[(int)blobSize];
                        stream.Seek(blobFileOffset, SeekOrigin.Begin);
                        if (!TryReadExact(stream, blob))
                        {
                            throw new InvalidDataException("CRIWARE '@UTF' binary cell is truncated.");
                        }

                        cache.Blobs[blobKey] = blob;
                    }

                    return blob;
                }

                default:
                    return ReadTypedValue(
                        buffer,
                        ref cursor,
                        limitEnd,
                        type,
                        stringPoolBuffer,
                        ReadOnlySpan<byte>.Empty,
                        limits,
                        cache);
            }
        }

        private static string ReadNullTerminatedStringFromStream(
            Stream stream,
            long stringPoolFileOffset,
            long fullStringPoolLength,
            ReadOnlySpan<byte> stringPoolBuffer,
            uint offset,
            CellCache cache)
        {
            if (offset >= (ulong)fullStringPoolLength)
            {
                throw new InvalidDataException(
                    $"CRIWARE '@UTF' string offset ({offset}) is outside string pool ({fullStringPoolLength}).");
            }

            if (cache.Strings.TryGetValue(offset, out string? cached))
            {
                return cached;
            }

            if (offset < (uint)stringPoolBuffer.Length)
            {
                ReadOnlySpan<byte> slice = stringPoolBuffer.Slice((int)offset);
                int nullIndex = slice.IndexOf((byte)0);
                if (nullIndex >= 0 || stringPoolBuffer.Length == fullStringPoolLength)
                {
                    if (nullIndex < 0)
                    {
                        nullIndex = slice.Length;
                    }

                    cache.DecodedStringBytes += nullIndex;
                    if (cache.DecodedStringBytes > cache.DecodedStringBudget)
                    {
                        throw new InvalidDataException(
                            $"CRIWARE '@UTF' string references decode to more than {cache.DecodedStringBudget} bytes from a {fullStringPoolLength}-byte string pool (overlapping unterminated strings).");
                    }

                    string value = nullIndex == 0 ? string.Empty : Encoding.UTF8.GetString(slice.Slice(0, nullIndex));
                    cache.Strings[offset] = value;
                    return value;
                }
            }

            long remaining = fullStringPoolLength - offset;
            long maxRead = Math.Min(remaining, Math.Max(0L, cache.DecodedStringBudget - cache.DecodedStringBytes) + 1);
            using var ms = new MemoryStream();
            stream.Seek(stringPoolFileOffset + offset, SeekOrigin.Begin);
            byte[] chunk = ArrayPool<byte>.Shared.Rent(256);
            try
            {
                long readSoFar = 0;
                while (readSoFar < maxRead)
                {
                    int toRead = (int)Math.Min(chunk.Length, maxRead - readSoFar);
                    int n = stream.Read(chunk, 0, toRead);
                    if (n <= 0)
                    {
                        break;
                    }

                    int nul = Array.IndexOf(chunk, (byte)0, 0, n);
                    if (nul >= 0)
                    {
                        ms.Write(chunk, 0, nul);
                        readSoFar += nul;
                        break;
                    }

                    ms.Write(chunk, 0, n);
                    readSoFar += n;
                }

                cache.DecodedStringBytes += ms.Length;
                if (cache.DecodedStringBytes > cache.DecodedStringBudget)
                {
                    throw new InvalidDataException(
                        $"CRIWARE '@UTF' string references decode to more than {cache.DecodedStringBudget} bytes from a {fullStringPoolLength}-byte string pool (overlapping unterminated strings).");
                }

                string value = ms.Length == 0
                    ? string.Empty
                    : Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                cache.Strings[offset] = value;
                return value;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunk);
            }
        }

        private static bool TryReadExact(Stream stream, Span<byte> destination)
        {
            int offset = 0;
            while (offset < destination.Length)
            {
                int read = stream.Read(destination.Slice(offset));
                if (read <= 0)
                {
                    return false;
                }

                offset += read;
            }

            return true;
        }

        private static int TryGetWireSize(CriUtfColumnType type) => type switch
        {
            CriUtfColumnType.Byte or CriUtfColumnType.SByte => 1,
            CriUtfColumnType.UInt16 or CriUtfColumnType.Int16 => 2,
            CriUtfColumnType.UInt32 or CriUtfColumnType.Int32 or CriUtfColumnType.Single or CriUtfColumnType.String => 4,
            CriUtfColumnType.UInt64 or CriUtfColumnType.Int64 or CriUtfColumnType.Double or CriUtfColumnType.Data => 8,
            _ => -1
        };

        private static object ReadTypedValue(
            ReadOnlySpan<byte> buffer,
            ref int cursor,
            int limitEnd,
            CriUtfColumnType type,
            ReadOnlySpan<byte> stringPool,
            ReadOnlySpan<byte> dataPool,
            ExternalResourceLimits limits,
            CellCache cache)
        {
            switch (type)
            {
                case CriUtfColumnType.Byte:
                    EnsureRange(cursor, 1, limitEnd, "byte");
                    return buffer[cursor++];

                case CriUtfColumnType.SByte:
                    EnsureRange(cursor, 1, limitEnd, "sbyte");
                    return unchecked((sbyte)buffer[cursor++]);

                case CriUtfColumnType.UInt16:
                    EnsureRange(cursor, 2, limitEnd, "uint16");
                    ushort u16 = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(cursor, 2));
                    cursor += 2;
                    return u16;

                case CriUtfColumnType.Int16:
                    EnsureRange(cursor, 2, limitEnd, "int16");
                    short i16 = BinaryPrimitives.ReadInt16BigEndian(buffer.Slice(cursor, 2));
                    cursor += 2;
                    return i16;

                case CriUtfColumnType.UInt32:
                    EnsureRange(cursor, 4, limitEnd, "uint32");
                    uint u32 = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(cursor, 4));
                    cursor += 4;
                    return u32;

                case CriUtfColumnType.Int32:
                    EnsureRange(cursor, 4, limitEnd, "int32");
                    int i32 = BinaryPrimitives.ReadInt32BigEndian(buffer.Slice(cursor, 4));
                    cursor += 4;
                    return i32;

                case CriUtfColumnType.UInt64:
                    EnsureRange(cursor, 8, limitEnd, "uint64");
                    ulong u64 = BinaryPrimitives.ReadUInt64BigEndian(buffer.Slice(cursor, 8));
                    cursor += 8;
                    return u64;

                case CriUtfColumnType.Int64:
                    EnsureRange(cursor, 8, limitEnd, "int64");
                    long i64 = BinaryPrimitives.ReadInt64BigEndian(buffer.Slice(cursor, 8));
                    cursor += 8;
                    return i64;

                case CriUtfColumnType.Single:
                    EnsureRange(cursor, 4, limitEnd, "float32");
                    float f32 = BinaryPrimitives.ReadSingleBigEndian(buffer.Slice(cursor, 4));
                    cursor += 4;
                    return f32;

                case CriUtfColumnType.Double:
                    EnsureRange(cursor, 8, limitEnd, "float64");
                    double f64 = BinaryPrimitives.ReadDoubleBigEndian(buffer.Slice(cursor, 8));
                    cursor += 8;
                    return f64;

                case CriUtfColumnType.String:
                    EnsureRange(cursor, 4, limitEnd, "string offset");
                    uint strOffset = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(cursor, 4));
                    cursor += 4;
                    return ReadNullTerminatedString(stringPool, strOffset, cache);

                case CriUtfColumnType.Data:
                    EnsureRange(cursor, 8, limitEnd, "data descriptor");
                    uint blobOffset = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(cursor, 4));
                    uint blobSize = BinaryPrimitives.ReadUInt32BigEndian(buffer.Slice(cursor + 4, 4));
                    cursor += 8;
                    if (blobSize == 0)
                    {
                        return Array.Empty<byte>();
                    }

                    limits.EnsureWithinSizeLimit(blobSize, "CRIWARE @UTF binary cell");

                    if ((long)blobOffset + blobSize > dataPool.Length)
                    {
                        throw new InvalidDataException(
                            $"CRIWARE '@UTF' binary cell ({blobOffset}+{blobSize}) exceeds data pool length ({dataPool.Length}).");
                    }

                    // Rows that reference the same blob share one copy instead of duplicating it per row.
                    ulong blobKey = ((ulong)blobOffset << 32) | blobSize;
                    if (!cache.Blobs.TryGetValue(blobKey, out byte[]? blob))
                    {
                        blob = dataPool.Slice((int)blobOffset, (int)blobSize).ToArray();
                        cache.Blobs[blobKey] = blob;
                    }

                    return blob;

                default:
                    throw new InvalidDataException($"Unsupported CRIWARE '@UTF' column type 0x{(byte)type:X2}.");
            }
        }

        private static int GetWireSize(CriUtfColumnType type) => type switch
        {
            CriUtfColumnType.Byte or CriUtfColumnType.SByte => 1,
            CriUtfColumnType.UInt16 or CriUtfColumnType.Int16 => 2,
            CriUtfColumnType.UInt32 or CriUtfColumnType.Int32 or CriUtfColumnType.Single or CriUtfColumnType.String => 4,
            CriUtfColumnType.UInt64 or CriUtfColumnType.Int64 or CriUtfColumnType.Double or CriUtfColumnType.Data => 8,
            _ => throw new InvalidDataException($"Unsupported CRIWARE '@UTF' column type 0x{(byte)type:X2}.")
        };

        internal static object GetDefaultZeroValue(CriUtfColumnType type) => type switch
        {
            CriUtfColumnType.Byte => (byte)0,
            CriUtfColumnType.SByte => (sbyte)0,
            CriUtfColumnType.UInt16 => (ushort)0,
            CriUtfColumnType.Int16 => (short)0,
            CriUtfColumnType.UInt32 => 0u,
            CriUtfColumnType.Int32 => 0,
            CriUtfColumnType.UInt64 => 0ul,
            CriUtfColumnType.Int64 => 0L,
            CriUtfColumnType.Single => 0f,
            CriUtfColumnType.Double => 0d,
            CriUtfColumnType.String => string.Empty,
            CriUtfColumnType.Data => Array.Empty<byte>(),
            _ => throw new InvalidDataException($"Unsupported CRIWARE '@UTF' column type 0x{(byte)type:X2}.")
        };

        private static string ReadNullTerminatedString(ReadOnlySpan<byte> stringPool, uint offset, CellCache cache)
        {
            if (offset >= (uint)stringPool.Length)
            {
                throw new InvalidDataException(
                    $"CRIWARE '@UTF' string offset ({offset}) is outside string pool ({stringPool.Length}).");
            }

            if (cache.Strings.TryGetValue(offset, out string? cached))
            {
                return cached;
            }

            ReadOnlySpan<byte> slice = stringPool.Slice((int)offset);
            int nullIndex = slice.IndexOf((byte)0);
            if (nullIndex < 0)
            {
                nullIndex = slice.Length;
            }

            // Distinct offsets into one long unterminated run would otherwise decode overlapping suffixes
            // quadratically; real string pools decode to roughly their own size, far below this budget.
            cache.DecodedStringBytes += nullIndex;
            if (cache.DecodedStringBytes > cache.DecodedStringBudget)
            {
                throw new InvalidDataException(
                    $"CRIWARE '@UTF' string references decode to more than {cache.DecodedStringBudget} bytes from a {stringPool.Length}-byte string pool (overlapping unterminated strings).");
            }

            string value = nullIndex == 0 ? string.Empty : Encoding.UTF8.GetString(slice.Slice(0, nullIndex));
            cache.Strings[offset] = value;
            return value;
        }

        /// <summary>
        /// Per-table cache of decoded string and blob cells, keyed by pool offset, so repeated references
        /// share one instance and cannot amplify a small table into a huge allocation.
        /// </summary>
        private sealed class CellCache
        {
            public CellCache(int payloadLength)
            {
                DecodedStringBudget = Math.Max(1L << 20, 32L * payloadLength);
            }

            public Dictionary<uint, string> Strings { get; } = new();

            public Dictionary<ulong, byte[]> Blobs { get; } = new();

            public long DecodedStringBytes { get; set; }

            public long DecodedStringBudget { get; }
        }

        private static void EnsureRange(int cursor, int count, int limitEnd, string fieldName)
        {
            if (cursor < 0 || cursor + count > limitEnd)
            {
                throw new InvalidDataException($"CRIWARE '@UTF' truncated while reading {fieldName}.");
            }
        }
    }
}
