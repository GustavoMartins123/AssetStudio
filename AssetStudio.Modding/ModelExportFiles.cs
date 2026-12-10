using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio.Modding;

internal sealed class ModelExportFiles : IDisposable
{
    private readonly string _directory;
    private readonly string _stagingDirectory;
    private readonly Dictionary<string, string> _staged = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private bool _keepBackups;

    internal ModelExportFiles(string directory)
    {
        _directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        _stagingDirectory = Path.Combine(_directory, $".assetstudio-model-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_stagingDirectory);
    }

    internal string Stage(string path)
    {
        var destination = Path.GetFullPath(path);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(_directory, Path.GetDirectoryName(destination), comparison))
        {
            throw new InvalidDataException($"Model output '{destination}' is outside its export directory.");
        }

        var staged = Path.Combine(_stagingDirectory, Path.GetFileName(destination));
        _staged[destination] = staged;
        return staged;
    }

    internal void Publish(IReadOnlyList<string> models, bool overwriteModels)
    {
        var primaryPaths = new HashSet<string>(_staged.Comparer);
        foreach (var model in models)
        {
            primaryPaths.Add(Path.GetFullPath(model));
        }

        var moved = new List<(string Destination, string? Backup)>();
        try
        {
            foreach (var destination in _staged.Keys)
            {
                SafePathValidator.ValidateWritableOutputFilePath(destination);
            }
            foreach (var (destination, staged) in _staged)
            {
                if (primaryPaths.Contains(destination))
                {
                    continue;
                }

                bool isMeta = destination.EndsWith(".meta", StringComparison.OrdinalIgnoreCase);
                if (!isMeta || !File.Exists(destination))
                {
                    PublishFile(destination, staged, overwrite: !isMeta);
                }
            }

            foreach (var destination in primaryPaths)
            {
                PublishFile(destination, _staged[destination], overwriteModels);
            }
        }
        catch
        {
            try
            {
                for (int i = moved.Count - 1; i >= 0; i--)
                {
                    var (destination, backup) = moved[i];
                    if (backup != null)
                    {
                        File.Move(backup, destination, overwrite: true);
                    }
                    else
                    {
                        File.Delete(destination);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _keepBackups = true;
                Logger.Error($"Could not restore model output files. Recovery files are in '{_stagingDirectory}'.", ex);
            }
            throw;
        }

        void PublishFile(string destination, string staged, bool overwrite)
        {
            if (overwrite && File.Exists(destination))
            {
                var backup = Path.Combine(_stagingDirectory, Path.GetRandomFileName());
                try
                {
                    File.Replace(staged, destination, backup, ignoreMetadataErrors: true);
                }
                catch
                {
                    if (File.Exists(backup))
                    {
                        moved.Add((destination, backup));
                    }
                    throw;
                }
                moved.Add((destination, backup));
            }
            else
            {
                File.Move(staged, destination);
                moved.Add((destination, null));
            }
        }
    }

    public void Dispose()
    {
        if (_keepBackups)
        {
            return;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(_stagingDirectory))
            {
                File.Delete(file);
            }
            Directory.Delete(_stagingDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Logger.Error($"Could not remove temporary model output files from '{_stagingDirectory}'.", ex);
        }
    }
}
