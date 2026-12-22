using System;
using System.IO;
using System.Linq;

namespace AssetStudio;

internal sealed class AssetContainerLoader
{
    internal AssetsManager Manager { get; }
    internal LoadContext Context { get; }
    internal ContainerExtractionBudget? Budget { get; }

    internal long InMemoryLimit =>
        Manager.MemoryBudget?.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression)
        ?? MemoryBudgetPolicy.Default.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Decompression);

    // All children of one root share a budget. Concurrent roots keep independent budgets
    // even when they participate in the same project load.
    private AssetContainerLoader(AssetsManager manager, LoadContext context, ContainerExtractionBudget? budget)
    {
        Manager = manager;
        Context = context;
        Budget = budget;
    }

    internal static void LoadFile(AssetsManager manager, string fullName, LoadContext context)
    {
        manager.ThrowIfCanceledOrSuperseded(context);
        LoadFile(manager, AssetInputReader.Open(fullName), context);
    }

    internal static void LoadFile(AssetsManager manager, FileReader reader, LoadContext context)
    {
        ContainerExtractionBudget? budget;
        try
        {
            budget = ContainerExtractionBudget.For(reader);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
        new AssetContainerLoader(manager, context, budget).Dispatch(reader, containerDepth: 0);
    }

    internal void ThrowIfCanceled() => Manager.ThrowIfCanceledOrSuperseded(Context);

    internal static string BuildSafeContainerPath(string? baseDirectory, string? entryPath)
    {
        var baseDir = baseDirectory ?? string.Empty;
        var safeSegments = (entryPath ?? string.Empty)
            .Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(seg => seg != "." && seg != ".." && !seg.Contains(':'))
            .ToArray();
        if (safeSegments.Length == 0)
        {
            return Path.Combine(baseDir, "unnamed");
        }

        return Path.Combine(baseDir, Path.Combine(safeSegments));
    }

    internal void Dispatch(FileReader reader, int containerDepth)
    {
        if (Manager.IsCanceledOrSuperseded(Context))
        {
            reader.Dispose();
            ThrowIfCanceled();
        }

        switch (reader.FileType)
        {
            case FileType.AssetsFile:
                Manager.LoadAssetsFile(reader, Context);
                break;
            case FileType.BundleFile:
                BundleContainerLoader.Load(this, reader, originalPath: null, containerDepth + 1);
                break;
            case FileType.WebFile:
                WebContainerLoader.Load(this, reader, containerDepth + 1);
                break;
            case FileType.GZipFile:
            case FileType.BrotliFile:
                LoadCompressed(reader, reader.FileType == FileType.BrotliFile, containerDepth + 1);
                break;
            case FileType.ZipFile:
                ZipContainerLoader.Load(this, reader, containerDepth + 1);
                break;
            default:
                HandleUnsupported(reader, containerDepth);
                break;
        }
    }

    private void LoadCompressed(FileReader reader, bool isBrotli, int depth)
    {
        FileReader decompressed;
        try
        {
            using var input = reader;
            ContainerStreamExtraction.EnsureContainerNestingDepth(depth, reader.FullPath, Context);
            ThrowIfCanceled();
            decompressed = ContainerStreamExtraction.DecompressContainerStream(
                reader, isBrotli, Budget, InMemoryLimit, Context, ThrowIfCanceled);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var format = isBrotli ? "Brotli" : "GZip";
            Context.ReportLoadError($"Error while decompressing {format} stream {reader.FullPath}", ex,
                filePath: reader.FullPath, defaultStage: AssetOperationStage.Decompression);
            return;
        }
        Dispatch(decompressed, depth);
    }

    private void HandleUnsupported(FileReader reader, int containerDepth)
    {
        var fullPath = reader.FullPath;
        var fileName = reader.FileName;
        reader.Dispose();
        if (Context.ReportFailures && fullPath == Context.ExplicitInput)
            throw new NotSupportedException($"Unrecognized Unity input '{fullPath}'.");
        if (Context.TrackExplicitUnsupportedFiles
            && containerDepth == 0
            && (Context.ExplicitInputPaths == null || Context.ExplicitInputPaths.Contains(fullPath))
            && !(Context.AllowCompanionResourceFiles && AssetsManager.IsKnownResourceFileName(fileName)))
        {
            Context.AddDiagnostic(new AssetDiagnostic(
                AssetDiagnosticCode.FormatUnsupported,
                AssetOperationStage.Read,
                AssetDiagnosticSeverity.Error,
                $"Unrecognized or unsupported Unity input format '{fileName}'.",
                FilePath: fullPath,
                ByteOffset: 0));
        }
    }
}
