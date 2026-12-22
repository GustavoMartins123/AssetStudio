using System.IO;
using AssetStudio.Containers;

namespace AssetStudio;

internal static class AssetInputReader
{
    internal static FileReader Open(string path)
    {
        if (ArchiveContainerReader.TrySplitVirtualPath(path, out _, out _)
            && ChunkedCatalogVfsRegistry.TryOpenVirtualEntry(path, out var stream, out _))
        {
            return OpenOwned(path, stream);
        }
        return OpenOwned(path, new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 4096,
            Options = FileOptions.SequentialScan
        }));
    }

    // The caller transfers ownership even when a header or a decryption provider throws.
    internal static FileReader OpenOwned(string path, Stream stream, bool plain = false)
    {
        try
        {
            return plain ? FileReader.OpenPlain(path, stream) : new FileReader(path, stream);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
