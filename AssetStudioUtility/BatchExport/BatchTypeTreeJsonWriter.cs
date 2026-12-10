using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace AssetStudio.BatchExport;

internal static class BatchTypeTreeJsonWriter
{
    private const int FlushIntervalBytes = 64 * 1024;
    private const int Base64SegmentBytes = 48 * 1024;

    internal static void Write(
        Stream stream,
        OrderedDictionary data,
        CancellationToken cancellationToken,
        long maxExpansionBytes)
    {
        var output = new JsonOutput(cancellationToken, maxExpansionBytes);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        output.WriteValue(writer, data, depth: 0);
        writer.Flush();
        cancellationToken.ThrowIfCancellationRequested();
    }

    private sealed class JsonOutput
    {
        private readonly CancellationToken _cancellationToken;
        private readonly long _maxExpansionBytes;
        private long _remainingExpansionBytes;

        public JsonOutput(CancellationToken cancellationToken, long maxExpansionBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(maxExpansionBytes);
            _cancellationToken = cancellationToken;
            _maxExpansionBytes = maxExpansionBytes;
            _remainingExpansionBytes = maxExpansionBytes;
        }

        public void WriteValue(Utf8JsonWriter writer, object? value, int depth, bool expandingCollection = false)
        {
            Checkpoint(writer);
            if (depth > 64)
            {
                if (expandingCollection || value is TypeTreeZeroByteCollection)
                    throw new InvalidDataException("TypeTree collection expansion exceeds the JSON nesting limit of 64.");

                writer.WriteNullValue();
                return;
            }

            if (value == null)
            {
                writer.WriteNullValue();
                return;
            }

            switch (value)
            {
                case string s:
                    writer.WriteStringValue(s);
                    break;
                case bool b:
                    writer.WriteBooleanValue(b);
                    break;
                case sbyte v:
                    writer.WriteNumberValue(v);
                    break;
                case byte v:
                    writer.WriteNumberValue(v);
                    break;
                case short v:
                    writer.WriteNumberValue(v);
                    break;
                case ushort v:
                    writer.WriteNumberValue(v);
                    break;
                case int v:
                    writer.WriteNumberValue(v);
                    break;
                case uint v:
                    writer.WriteNumberValue(v);
                    break;
                case long v:
                    writer.WriteNumberValue(v);
                    break;
                case ulong v:
                    writer.WriteNumberValue(v);
                    break;
                case float v:
                    if (float.IsFinite(v)) writer.WriteNumberValue(v); else writer.WriteNullValue();
                    break;
                case double v:
                    if (double.IsFinite(v)) writer.WriteNumberValue(v); else writer.WriteNullValue();
                    break;
                case decimal v:
                    writer.WriteNumberValue(v);
                    break;
                case byte[] bytes:
                    WriteBase64(writer, bytes);
                    break;
                case IDictionary dict:
                    writer.WriteStartObject();
                    foreach (DictionaryEntry entry in dict)
                    {
                        string key = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                        writer.WritePropertyName(key);
                        WriteValue(writer, entry.Value, depth + 1, expandingCollection);
                    }
                    writer.WriteEndObject();
                    break;
                case KeyValuePair<object, object> pair when expandingCollection:
                    writer.WriteStartObject();
                    writer.WritePropertyName("Key");
                    WriteValue(writer, pair.Key, depth + 1, expandingCollection);
                    writer.WritePropertyName("Value");
                    WriteValue(writer, pair.Value, depth + 1, expandingCollection);
                    writer.WriteEndObject();
                    break;
                case TypeTreeZeroByteCollection collection:
                    WriteCollection(writer, collection, depth);
                    break;
                case IEnumerable enumerable:
                    writer.WriteStartArray();
                    foreach (var item in enumerable)
                    {
                        WriteValue(writer, item, depth + 1, expandingCollection);
                    }
                    writer.WriteEndArray();
                    break;
                default:
                    writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
            }
        }

        private void WriteCollection(Utf8JsonWriter writer, TypeTreeZeroByteCollection collection, int depth)
        {
            // The brackets, separators and at least one byte per value are mandatory.
            CheckBudget(2L * collection.Count + 1);
            long start = GetBytesWritten(writer);
            writer.WriteStartArray();
            for (int index = 0; index < collection.Count; index++)
            {
                WriteValue(writer, collection.Element, depth + 1, expandingCollection: true);
                CheckBudget(GetBytesWritten(writer) - start);
            }
            writer.WriteEndArray();
            long bytesWritten = GetBytesWritten(writer) - start;
            CheckBudget(bytesWritten);
            _remainingExpansionBytes -= bytesWritten;
        }

        private void WriteBase64(Utf8JsonWriter writer, ReadOnlySpan<byte> bytes)
        {
            while (bytes.Length > Base64SegmentBytes)
            {
                writer.WriteBase64StringSegment(bytes[..Base64SegmentBytes], isFinalSegment: false);
                bytes = bytes[Base64SegmentBytes..];
                Checkpoint(writer);
            }
            writer.WriteBase64StringSegment(bytes, isFinalSegment: true);
        }

        private void Checkpoint(Utf8JsonWriter writer)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (writer.BytesPending >= FlushIntervalBytes)
                writer.Flush();
        }

        private void CheckBudget(long neededBytes)
        {
            if (neededBytes > _remainingExpansionBytes)
                throw new InvalidDataException($"TypeTree collection expansion exceeds the JSON output budget of {_maxExpansionBytes} UTF-8 bytes.");
        }

        private static long GetBytesWritten(Utf8JsonWriter writer) => writer.BytesCommitted + writer.BytesPending;
    }
}
