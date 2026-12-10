using Newtonsoft.Json;
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio;

internal static class TypeTreeJsonWriter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Writes indented JSON and limits the total UTF-8 bytes emitted by compact collections.
    /// The caller owns the text writer.
    /// </summary>
    public static void Write(
        TextWriter output,
        object data,
        CancellationToken cancellationToken = default,
        long maxExpansionBytes = MemoryBudgetPolicy.DefaultMaxExportMemoryBytes)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfNegative(maxExpansionBytes);
        cancellationToken.ThrowIfCancellationRequested();

        var budgetedOutput = new CollectionBudgetWriter(output, cancellationToken, maxExpansionBytes);
        var serializer = JsonSerializer.CreateDefault();
        serializer.Formatting = Formatting.Indented;
        serializer.Converters.Insert(0, new CompactCollectionConverter(budgetedOutput));

        using var writer = new JsonTextWriter(budgetedOutput)
        {
            CloseOutput = false,
            AutoCompleteOnClose = false
        };
        serializer.Serialize(writer, data);
        cancellationToken.ThrowIfCancellationRequested();
    }

    public static void Write(Stream stream, object data, CancellationToken cancellationToken, long maxExpansionBytes)
    {
        using var output = new StreamWriter(stream, Utf8NoBom, leaveOpen: true);
        Write(output, data, cancellationToken, maxExpansionBytes);
    }

    public static void WriteFile(
        string path,
        object data,
        CancellationToken cancellationToken = default,
        long maxExpansionBytes = MemoryBudgetPolicy.DefaultMaxExportMemoryBytes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SafePathValidator.ValidateWritableOutputFilePath(path);
        string fullPath = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(fullPath)!;
        Directory.CreateDirectory(directory);
        string tempPath = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");

        bool created = false;
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var output = new StreamWriter(stream, Utf8NoBom);
                Write(output, data, cancellationToken, maxExpansionBytes);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, fullPath, overwrite: true);
            created = false;
        }
        finally
        {
            if (created)
                AssetExportHelper.TryDeletePartialExport(tempPath);
        }
    }

    private sealed class CompactCollectionConverter(CollectionBudgetWriter output) : JsonConverter<TypeTreeZeroByteCollection>
    {
        public override bool CanRead => false;

        public override void WriteJson(JsonWriter writer, TypeTreeZeroByteCollection? value, JsonSerializer serializer)
        {
            if (value == null)
            {
                writer.WriteNull();
                return;
            }

            output.BeginCollection(value.Count);
            try
            {
                writer.WriteStartArray();
                for (int index = 0; index < value.Count; index++)
                    serializer.Serialize(writer, value.Element);
                writer.WriteEndArray();
            }
            finally
            {
                output.EndCollection();
            }
        }

        public override TypeTreeZeroByteCollection ReadJson(
            JsonReader reader,
            Type objectType,
            TypeTreeZeroByteCollection? existingValue,
            bool hasExistingValue,
            JsonSerializer serializer) => throw new NotSupportedException();
    }

    private sealed class CollectionBudgetWriter : TextWriter
    {
        private readonly TextWriter _output;
        private readonly CancellationToken _cancellationToken;
        private readonly long _maxExpansionBytes;
        private long _remainingExpansionBytes;
        private int _collectionDepth;
        private bool _pendingHighSurrogate;

        public CollectionBudgetWriter(TextWriter output, CancellationToken cancellationToken, long maxExpansionBytes)
            : base(CultureInfo.InvariantCulture)
        {
            _output = output;
            _cancellationToken = cancellationToken;
            _maxExpansionBytes = maxExpansionBytes;
            _remainingExpansionBytes = maxExpansionBytes;
            NewLine = output.NewLine;
        }

        public override Encoding Encoding => _output.Encoding;

        public void BeginCollection(int count)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            // The brackets, separators and at least one byte per value are mandatory.
            CheckBudget(2L * count + 1);
            _collectionDepth++;
        }

        public void EndCollection() => _collectionDepth--;

        public override void Write(char value)
        {
            CheckWrite(new ReadOnlySpan<char>(in value));
            _output.Write(value);
        }

        public override void Write(string? value)
        {
            CheckWrite(value.AsSpan());
            _output.Write(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            CheckWrite(buffer.AsSpan(index, count));
            _output.Write(buffer, index, count);
        }

        public override void Write(ReadOnlySpan<char> buffer)
        {
            CheckWrite(buffer);
            _output.Write(buffer);
        }

        private void CheckWrite(ReadOnlySpan<char> text)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_collectionDepth == 0 || text.IsEmpty)
                return;

            int byteCount = 0;
            if (_pendingHighSurrogate)
            {
                // The underlying UTF-8 encoder can join a surrogate pair across writes.
                if (char.IsLowSurrogate(text[0]))
                {
                    byteCount = 4;
                    text = text[1..];
                }
                else
                {
                    byteCount = 3;
                }
            }

            _pendingHighSurrogate = !text.IsEmpty && char.IsHighSurrogate(text[^1]);
            if (_pendingHighSurrogate)
                text = text[..^1];

            long totalBytes = (long)byteCount + Utf8NoBom.GetByteCount(text);
            CheckBudget(totalBytes);
            _remainingExpansionBytes -= totalBytes;
        }

        private void CheckBudget(long neededBytes)
        {
            if (neededBytes > _remainingExpansionBytes)
                throw new InvalidDataException($"TypeTree collection expansion exceeds the JSON output budget of {_maxExpansionBytes} UTF-8 bytes.");
        }
    }
}
