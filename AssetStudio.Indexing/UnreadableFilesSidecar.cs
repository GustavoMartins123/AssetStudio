using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AssetStudio.Indexing
{
    public sealed record UnreadableFileRecord(
        string Path,
        string Code,
        string Message,
        string SourcePath,
        long SourceSize,
        long SourceLastWriteUtcTicks);

    public static class UnreadableFilesSidecar
    {
        private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = false };

        public static string GetPath(string dbPath) => dbPath + ".unreadable.json";

        public static IReadOnlyList<UnreadableFileRecord> Load(string dbPath)
        {
            var path = GetPath(dbPath);
            try
            {
                if (!File.Exists(path))
                {
                    return Array.Empty<UnreadableFileRecord>();
                }

                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return JsonSerializer.Deserialize<List<UnreadableFileRecord>>(stream, SerializerOptions)
                    ?? (IReadOnlyList<UnreadableFileRecord>)Array.Empty<UnreadableFileRecord>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                return Array.Empty<UnreadableFileRecord>();
            }
        }

        public static void Save(string dbPath, IReadOnlyList<UnreadableFileRecord> records)
        {
            var path = GetPath(dbPath);
            if (records == null || records.Count == 0)
            {
                Delete(dbPath);
                return;
            }

            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, records, SerializerOptions);
                }

                File.Move(tempPath, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                TryDelete(tempPath);
            }
        }

        public static void Delete(string dbPath)
        {
            TryDelete(GetPath(dbPath));
        }

        private static void TryDelete(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
