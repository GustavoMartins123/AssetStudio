using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio.Scripting.V1;

internal sealed class UnityAssetAdapter : IAssetFormatAdapter
{
    public string Id => "unity";

    public bool Matches(ReadOnlySpan<byte> header, long length) =>
        header.StartsWith("UnityFS\0"u8) || UnityHeaderProbe.IsSerializedFileHeader(header, length);

    public IAssetDocument Open(string path, Stream source, CancellationToken cancellationToken)
    {
        var manager = new AssetsManager { AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reader = FileReader.OpenPlain(path, source);
            manager.LoadScriptingInput(reader);
            return new UnityAssetDocument(manager, cancellationToken);
        }
        catch
        {
            manager.Clear(resetSharedState: false);
            throw;
        }
    }
}

internal sealed class UnityAssetDocument : IAssetDocument
{
    private readonly AssetsManager manager;
    private readonly SortedDictionary<string, SerializedFile> files = new(StringComparer.Ordinal);
    private bool disposed;

    internal UnityAssetDocument(AssetsManager manager, CancellationToken cancellationToken)
    {
        this.manager = manager;
        foreach (var file in manager.assetsFileList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var major = file.version[0];
            var minor = file.version[1];
            if (!(major == 3 && minor >= 4 || major is 4 or 5 || major is >= 2017 and <= 2023
                || major == 6000 && minor <= 5) || !file.HasStandardReleaseVersion)
                throw new NotSupportedException($"Unsupported Unity engine version '{file.unityVersion}'.");

            if (file.ObjectInfoDic.Count != file.m_Objects.Count)
                throw new InvalidDataException($"Duplicate object PathID in '{file.fileName}'.");
            foreach (var info in file.m_Objects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (info.byteStart < file.header.m_DataOffset || info.byteStart > file.reader.BaseStream.Length - info.byteSize)
                    throw new InvalidDataException($"Invalid byte range for '{file.fileName}' PathID {info.m_PathID}.");
            }
            files.Add(file.fileName, file);
        }
    }

    public IEnumerable<AssetInfo> List(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var file in files.Values)
        {
            foreach (var info in file.m_Objects)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                cancellationToken.ThrowIfCancellationRequested();
                yield return Describe(file, info);
            }
        }
    }

    public AssetInspection Inspect(AssetId id)
    {
        var (file, info) = Find(id);
        string? dump = null;
        if (info.serializedType?.m_Type is { } tree)
        {
            using var reader = file.reader.Clone();
            var obj = new ObjectReader(reader, file, info);
            dump = TypeTreeHelper.ReadTypeString(tree, obj);
            if (obj.Position != info.byteStart + info.byteSize)
                throw new InvalidDataException($"TypeTree did not consume the declared object size for {id}.");
        }
        return new AssetInspection(Describe(file, info), dump);
    }

    public long Export(AssetId id, AssetExportFormat format, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        var (file, info) = Find(id);
        using var reader = file.reader.Clone();
        switch (format)
        {
            case AssetExportFormat.SerializedBytes:
                reader.Position = info.byteStart;
                var buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    long remaining = info.byteSize;
                    while (remaining > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int count = (int)Math.Min(buffer.Length, remaining);
                        reader.BaseStream.ReadExactly(buffer, 0, count);
                        destination.Write(buffer, 0, count);
                        remaining -= count;
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                return info.byteSize;
            case AssetExportFormat.TextAssetContent when info.classID == (int)ClassIDType.TextAsset:
                var objectReader = new ObjectReader(reader, file, info);
                var data = new TextAsset(objectReader).m_Script;
                if (objectReader.Position != info.byteStart + info.byteSize)
                    throw new InvalidDataException($"TextAsset did not consume the declared object size for {id}.");
                cancellationToken.ThrowIfCancellationRequested();
                destination.Write(data);
                return data.Length;
            default:
                throw new NotSupportedException($"Export format '{format}' is unsupported for class {info.classID}.");
        }
    }

    private (SerializedFile File, ObjectInfo Object) Find(AssetId id)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!files.TryGetValue(id.SerializedFile, out var file) || !file.ObjectInfoDic.TryGetValue(id.PathId, out var info))
            throw new KeyNotFoundException($"Unknown asset {id}.");
        return (file, info);
    }

    private static AssetInfo Describe(SerializedFile file, ObjectInfo info) =>
        new(new AssetId(file.fileName, info.m_PathID), info.classID, file.unityVersion, info.byteSize);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        manager.Clear(resetSharedState: false);
    }
}
