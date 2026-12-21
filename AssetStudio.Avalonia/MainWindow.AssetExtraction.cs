using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.Export;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal static int GetExtractionThreadCount(int requestedDegreeOfParallelism = 0)
        => ExportPresetCoordinator.GetExtractionThreadCount(requestedDegreeOfParallelism);

    private Task ExtractFileCommandHandlerAsync()
        => ExportCoordinator.ExtractFileCommandAsync();

    private Task ExtractFolderCommandHandlerAsync()
        => ExportCoordinator.ExtractFolderCommandAsync();

    internal int ExtractFolder(string path, string savePath, CancellationToken cancellationToken = default)
        => ExportCoordinator.ExtractFolder(path, savePath, cancellationToken);

    internal static int ExtractFolderCore(
        string path,
        string savePath,
        Action<string>? statusUpdate = null,
        Action<int, int>? progressReport = null,
        int maxDegreeOfParallelism = 0,
        CancellationToken cancellationToken = default)
        => ExportCoordinator.ExtractFolderCore(path, savePath, statusUpdate, progressReport, maxDegreeOfParallelism, cancellationToken);

    internal int ExtractFiles(string[] fileNames, string savePath, CancellationToken cancellationToken = default)
        => ExportCoordinator.ExtractFiles(fileNames, savePath, cancellationToken);

    internal static int ExtractFilesCore(
        string[] fileNames,
        string savePath,
        Action<string>? statusUpdate = null,
        Action<int, int>? progressReport = null,
        int maxDegreeOfParallelism = 0,
        CancellationToken cancellationToken = default)
        => ExportCoordinator.ExtractFilesCore(fileNames, savePath, statusUpdate, progressReport, maxDegreeOfParallelism, cancellationToken);

    internal static int ExtractStreamFiles(
        string extractPath,
        StreamFile[] fileList,
        ConcurrentDictionary<string, byte>? reservedOutputPaths = null)
        => ExportCoordinator.ExtractStreamFiles(extractPath, fileList, reservedOutputPaths);
}
