using System;
using System.IO;

namespace AssetStudio;

internal static class WebContainerLoader
{
    internal static void Load(AssetContainerLoader traversal, FileReader reader, int containerDepth)
    {
        var manager = traversal.Manager;
        var context = traversal.Context;
        using var ownedReader = reader;
        manager.LogInfo("Loading " + reader.FullPath, context);
        WebFile? webFile = null;
        int handedOffCount = 0;
        try
        {
            ContainerStreamExtraction.EnsureContainerNestingDepth(containerDepth, reader.FullPath, context);
            traversal.ThrowIfCanceled();
            webFile = new WebFile(reader);
            var baseDir = Path.GetDirectoryName(reader.FullPath);
            for (int i = 0; i < webFile.fileList.Length; i++)
            {
                traversal.ThrowIfCanceled();
                var file = webFile.fileList[i];
                var dummyPath = AssetContainerLoader.BuildSafeContainerPath(baseDir, file.path);
                if (containerDepth > 1 && file.stream.CanSeek)
                {
                    context.AddNestedExtractedBytesOrThrow(file.stream.Length, dummyPath, AssetOperationStage.Read);
                }
                handedOffCount = i + 1;
                var subReader = AssetInputReader.OpenOwned(dummyPath, file.stream);
                switch (subReader.FileType)
                {
                    case FileType.AssetsFile:
                        manager.LoadAssetsFromMemory(subReader, context, reader.FullPath);
                        break;
                    case FileType.BundleFile:
                        BundleContainerLoader.Load(traversal, subReader, reader.FullPath, containerDepth + 1);
                        break;
                    case FileType.WebFile:
                        WebContainerLoader.Load(traversal, subReader, containerDepth + 1);
                        break;
                    case FileType.ZipFile:
                        ZipContainerLoader.Load(traversal, subReader, containerDepth + 1);
                        break;
                    case FileType.ResourceFile:
                        manager.RegisterResourceFileReader(subReader, context, reader.FullPath, file.fileName, file.path, subReader.FullPath);
                        break;
                    default:
                        subReader.Dispose();
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            DisposeRemainingEntries(webFile, handedOffCount);
            throw;
        }
        catch (Exception e)
        {
            long? byteOffset = AssetsManager.TryGetReaderPosition(reader);
            DisposeRemainingEntries(webFile, handedOffCount);
            context.ReportLoadError($"Error while reading web file {reader.FullPath}", e, filePath: reader.FullPath, defaultStage: AssetOperationStage.Read, byteOffset: byteOffset);
        }
    }

    private static void DisposeRemainingEntries(WebFile? webFile, int handedOffCount)
    {
        if (webFile?.fileList != null)
        {
            for (int i = handedOffCount; i < webFile.fileList.Length; i++)
            {
                webFile.fileList[i]?.stream?.Dispose();
            }
        }
    }
}
