using System;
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
        private readonly Dictionary<string, object?> _values;

        public CriUtfRow(Dictionary<string, object?> values)
        {
            _values = values;
        }

        public IReadOnlyDictionary<string, object?> Values => _values;

        public bool ContainsColumn(string columnName) => _values.ContainsKey(columnName);

        public bool TryGetValue(string columnName, out object? value) => _values.TryGetValue(columnName, out value);

        public bool TryGetString(string columnName, out string value)
        {
            if (_values.TryGetValue(columnName, out var raw) && raw is string s)
            {
                value = s;
                return true;
            }

            value = string.Empty;
            return false;
        }

        public bool TryGetBytes(string columnName, out byte[] value)
        {
            if (_values.TryGetValue(columnName, out var raw) && raw is byte[] bytes)
            {
                value = bytes;
                return true;
            }

            value = Array.Empty<byte>();
            return false;
        }

        public bool TryGetUInt64(string columnName, out ulong value)
        {
            if (_values.TryGetValue(columnName, out var raw) && raw != null)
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
            if (_values.TryGetValue(columnName, out var raw) && raw != null)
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
            if (_values.TryGetValue(columnName, out var raw) && raw is float f)
            {
                value = f;
                return true;
            }

            value = 0f;
            return false;
        }

        public bool TryGetDouble(string columnName, out double value)
        {
            if (_values.TryGetValue(columnName, out var raw))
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
            string tableName = ReadNullTerminatedString(stringPool, tableNameOffset);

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
                    colName = ReadNullTerminatedString(stringPool, nameOffset);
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
                        effectiveLimits);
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

            var rows = new List<CriUtfRow>((int)rowCount);
            for (int r = 0; r < rowCount; r++)
            {
                int rowBase = rowsOffset + r * rowLength;
                var rowValues = new Dictionary<string, object?>(columnCount, StringComparer.OrdinalIgnoreCase);

                for (int c = 0; c < columnCount; c++)
                {
                    var col = columns[c];
                    object? value;

                    if ((col.Storage & CriUtfColumnStorage.PerRow) != 0)
                    {
                        int cellCursor = rowBase + col.RowOffset;
                        value = ReadTypedValue(
                            payload,
                            ref cellCursor,
                            rowBase + rowLength,
                            col.Type,
                            stringPool,
                            dataPool,
                            effectiveLimits);
                    }
                    else if ((col.Storage & CriUtfColumnStorage.Constant) != 0)
                    {
                        value = col.ConstantValue;
                    }
                    else
                    {
                        value = GetDefaultZeroValue(col.Type);
                    }

                    rowValues[col.Name] = value;
                }

                rows.Add(new CriUtfRow(rowValues));
            }

            return new CriUtfTable
            {
                TableName = tableName,
                EncodingVersion = encodingVersion,
                Columns = columns,
                Rows = rows
            };
        }

        private static object ReadTypedValue(
            ReadOnlySpan<byte> buffer,
            ref int cursor,
            int limitEnd,
            CriUtfColumnType type,
            ReadOnlySpan<byte> stringPool,
            ReadOnlySpan<byte> dataPool,
            ExternalResourceLimits limits)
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
                    return ReadNullTerminatedString(stringPool, strOffset);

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

                    return dataPool.Slice((int)blobOffset, (int)blobSize).ToArray();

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

        private static object GetDefaultZeroValue(CriUtfColumnType type) => type switch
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

        private static string ReadNullTerminatedString(ReadOnlySpan<byte> stringPool, uint offset)
        {
            if (offset >= (uint)stringPool.Length)
            {
                throw new InvalidDataException(
                    $"CRIWARE '@UTF' string offset ({offset}) is outside string pool ({stringPool.Length}).");
            }

            ReadOnlySpan<byte> slice = stringPool.Slice((int)offset);
            int nullIndex = slice.IndexOf((byte)0);
            if (nullIndex < 0)
            {
                nullIndex = slice.Length;
            }

            return nullIndex == 0 ? string.Empty : Encoding.UTF8.GetString(slice.Slice(0, nullIndex));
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
