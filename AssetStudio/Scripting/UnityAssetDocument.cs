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
        (UnityHeaderProbe.TryProbeUnityBundleSignature(header, out var signatureKind, out _, out _)
            && signatureKind is UnityBundleSignatureKind.UnityFS or UnityBundleSignatureKind.UnityWeb or UnityBundleSignatureKind.UnityRaw)
        || UnityHeaderProbe.IsSerializedFileHeader(header, length);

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
            bool supported = file.header.m_Version switch
            {
                SerializedFileFormatVersion.SharedTypeTrees => major >= 7000,
                SerializedFileFormatVersion.SharedTypeTreesFormat26 => major == 6000 && minor >= 7,
                // Unity 7000+ requires SharedTypeTrees (format 27+); formats 22/23 accept 2019..2023 and all 6000.x..6999.x versions.
                SerializedFileFormatVersion.LargeFilesSupport or SerializedFileFormatVersion.ExtractableTypeTree =>
                    major is >= 2019 and <= 2023 or (>= 6000 and < 7000),
                >= SerializedFileFormatVersion.Unknown_7 and <= SerializedFileFormatVersion.StoresTypeDependencies =>
                    major is 3 or 4 or 5 || major is >= 2017 and <= 2020,
                SerializedFileFormatVersion.Unknown_2 or SerializedFileFormatVersion.Unknown_3
                    or SerializedFileFormatVersion.Unknown_5 or SerializedFileFormatVersion.Unknown_6 =>
                    major is 0 or 1 or 2 || (major == 3 && minor == 0),
                _ => false
            };
            if (file.IsTuanjie
                || !supported
                || (file.header.m_Version >= SerializedFileFormatVersion.Unknown_7 && !file.HasStandardReleaseVersion))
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
        var dump = file.DumpObject(info, requireComplete: true);
        return new AssetInspection(Describe(file, info), dump);
    }

    public long Export(AssetId id, AssetExportFormat format, Stream destination, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();
        var (file, info) = Find(id);
        switch (format)
        {
            case AssetExportFormat.SerializedBytes:
                file.WriteRawObject(info, destination, cancellationToken);
                return info.byteSize;
            case AssetExportFormat.TextAssetContent when info.classID == (int)ClassIDType.TextAsset:
            {
                using var reader = file.reader.Clone();
                var objectReader = new ObjectReader(reader, file, info);
                var data = new TextAsset(objectReader).m_Script;
                if (objectReader.Position != info.byteStart + info.byteSize)
                    throw new InvalidDataException($"TextAsset did not consume the declared object size for {id}.");
                cancellationToken.ThrowIfCancellationRequested();
                destination.Write(data);
                return data.Length;
            }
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
