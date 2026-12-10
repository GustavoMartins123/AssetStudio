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
        private static readonly object Sync = new();

        public static string GetPath(string dbPath) => dbPath + ".unreadable.json";

        public static IReadOnlyList<UnreadableFileRecord> Load(string dbPath)
        {
            var path = GetPath(dbPath);
            // Windows can reject replacement while the destination has a reader open.
            lock (Sync)
            {
                try
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    return JsonSerializer.Deserialize<List<UnreadableFileRecord>>(stream, SerializerOptions)
                        ?? throw new JsonException("Unreadable file history must contain a JSON array.");
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return Array.Empty<UnreadableFileRecord>();
                }
            }
        }

        public static void Save(string dbPath, IReadOnlyList<UnreadableFileRecord> records)
        {
            ArgumentNullException.ThrowIfNull(records);
            if (records.Count == 0)
            {
                Delete(dbPath);
                return;
            }

            var path = GetPath(dbPath);
            var tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream)
                {
                    JsonSerializer.Serialize(stream, records, SerializerOptions);
                }

                lock (Sync)
                {
                    File.Move(tempPath, path, overwrite: true);
                }
            }
            catch
            {
                TryDeleteTemporaryFile(tempPath);
                throw;
            }
        }

        public static void Delete(string dbPath)
        {
            lock (Sync)
            {
                try
                {
                    File.Delete(GetPath(dbPath));
                }
                catch (DirectoryNotFoundException)
                {
                }
            }
        }

        private static void TryDeleteTemporaryFile(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep the original persistence exception.
            }
        }
    }
}
