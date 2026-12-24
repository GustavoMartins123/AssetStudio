using System;
using System.IO;

namespace AssetStudio;

/// <summary>Owns the temporary ASCII object stream or binary writer until the document is finalized.</summary>
internal sealed class FbxDocumentOutput(string exportPath, Func<string, string>? stagePath) : IDisposable
{
    private FileStream? tempObjects;
    private FbxStreamWriter? writer;
    private string? createdPath;
    private bool completed;

    internal string? TempObjectsPath { get; private set; }

    internal FbxStreamWriter OpenAsciiObjects(int version)
    {
        string tempDir = AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requireFreeSpace: false);
        Directory.CreateDirectory(tempDir);
        TempObjectsPath = Path.Combine(tempDir, $"as_fbx_objects_{Guid.NewGuid():N}.tmp");
        tempObjects = new FileStream(TempObjectsPath, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, FbxStreamWriter.StreamBufferSize, FileOptions.DeleteOnClose);
        writer = FbxStreamWriter.CreateAscii(tempObjects, version, baseIndent: 1, leaveOpen: true);
        return writer;
    }

    internal FileStream FinishAsciiObjects()
    {
        writer!.Flush();
        writer.Dispose();
        writer = null;
        return tempObjects!;
    }

    internal FileStream CreateDocument()
    {
        var path = stagePath?.Invoke(exportPath) ?? exportPath;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read,
            bufferSize: 4096, FileOptions.SequentialScan);
        createdPath = path;
        return stream;
    }

    internal FbxStreamWriter OpenBinary(int version, bool use64Bit)
    {
        var stream = CreateDocument();
        try
        {
            writer = FbxStreamWriter.CreateBinary(stream, version, use64Bit, leaveOpen: false);
            return writer;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    internal void Complete() => completed = true;

    public void Dispose()
    {
        try { writer?.Dispose(); } catch { }
        try { tempObjects?.Dispose(); } catch { }
        if (tempObjects != null && TempObjectsPath != null)
            AssetExportHelper.TryDeletePartialExport(TempObjectsPath);

        // A staged export belongs to the batch transaction, which performs its own rollback.
        if (!completed && stagePath == null && createdPath != null)
            AssetExportHelper.TryDeletePartialExport(createdPath);
    }
}
