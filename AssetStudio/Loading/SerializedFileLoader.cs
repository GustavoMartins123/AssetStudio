using System;
using System.IO;
using System.Threading;
using AssetStudio.Containers;

namespace AssetStudio;

internal sealed class SerializedFileLoader(AssetsManager manager)
{
    private readonly ExternalFileResolver externals = new(manager);

    internal bool Load(FileReader reader, LoadContext context, bool embedded,
        string? originalPath = null, string? unityVersion = null)
    {
        // A loose file is unique by path, a bundle member by its internal name.
        var key = embedded ? reader.FileName : reader.FullPath;
        var registration = manager.Files.Reserve(key, context);
        if (registration == null)
        {
            reader.Dispose();
            manager.LogInfo(embedded ? $"Skipping {originalPath} ({reader.FileName})" : $"Skipping {reader.FullPath}");
            if (embedded && context.StrictInput)
                throw new InvalidDataException($"Duplicate serialized file name '{key}' in the input.");
            return false;
        }

        string? parsedVersion = unityVersion;
        SerializedFile? file = null;
        bool published = false;
        try
        {
            if (!embedded)
                manager.LogInfo($"Loading {reader.FullPath}");
            manager.ThrowIfCanceledOrSuperseded(context);
            file = new SerializedFile(reader, manager, context.StrictInput, limits: context.Limits,
                typeTreeStore: context.TypeTreeStore);
            if (!string.IsNullOrEmpty(originalPath))
                file.originalPath = originalPath;
            if (!string.IsNullOrEmpty(unityVersion)
                && (file.header.m_Version < SerializedFileFormatVersion.Unknown_7 || file.IsVersionStripped))
                file.SetVersion(unityVersion);

            parsedVersion = string.IsNullOrWhiteSpace(file.unityVersion) ? unityVersion : file.unityVersion;
            if (!context.StrictInput)
                manager.CheckStrippedVersion(file, context.CancellationToken, context.TypeTreeStore);
            parsedVersion = file.unityVersion;

            if (embedded && context.LazyBlockDecompression
                && file.reader?.BaseStream is SubStream { BaseStream: UnityFsBlockStream or RegisteredCodecBlockStream })
            {
                var coldReader = file.reader.Clone();
                file.reader.Dispose();
                file.reader = coldReader;
            }

            manager.Files.Publish(file, context);
            published = true;
            if (!embedded)
                externals.Enqueue(file, reader.FullPath, context);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            var suffix = embedded ? $" from {Path.GetFileName(originalPath)}" : string.Empty;
            context.ReportLoadError($"Error while reading assets file {reader.FullPath}{suffix}", error,
                filePath: originalPath ?? reader.FullPath, defaultStage: AssetOperationStage.Read,
                engineVersion: string.IsNullOrWhiteSpace(parsedVersion) ? null : parsedVersion,
                byteOffset: AssetsManager.TryGetReaderPosition(file?.reader ?? reader));
            if (context.StrictInput) throw;
            return false;
        }
        finally
        {
            manager.Files.EndRegistration(key, registration, published);
            if (!published)
            {
                file?.ClearMaterializedObjects();
                (file?.reader ?? reader).Dispose();
            }
        }
    }
}
