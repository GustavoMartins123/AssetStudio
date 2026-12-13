#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace AssetStudio.Scripting.V1;

/// <summary>
/// Explicit opt-in format adapter for Tuanjie engine bundles and serialized files.
/// Kept completely isolated from <see cref="AssetSource.Unity"/> so standard Unity probing is never affected.
/// </summary>
public sealed class TuanjieAssetAdapter : IAssetFormatAdapter
{
    public static IAssetFormatAdapter Instance { get; } = new TuanjieAssetAdapter();

    public string Id => "tuanjie";

    public bool Matches(ReadOnlySpan<byte> header, long length)
    {
        if (TryReadUnityFsRevision(header, out var revision))
        {
            return TuanjieDetector.DetectVariant(revision) == EngineVariant.Tuanjie;
        }

        if (TryReadSerializedVersion(header, length, out var version))
        {
            return TuanjieDetector.DetectVariant(version) == EngineVariant.Tuanjie;
        }

        return false;
    }

    public IAssetDocument Open(string path, Stream source, CancellationToken cancellationToken)
    {
        var manager = new AssetsManager { AutoLoadCatalogDependencies = false, AutoLoadExternalDependencies = false };
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reader = FileReader.OpenPlain(path, source);
            manager.LoadScriptingInput(reader);
            return new TuanjieAssetDocument(manager, cancellationToken);
        }
        catch
        {
            manager.Clear(resetSharedState: false);
            throw;
        }
    }

    private static bool TryReadUnityFsRevision(ReadOnlySpan<byte> header, out string revision)
    {
        revision = string.Empty;
        ReadOnlySpan<byte> sig = header.StartsWith("UnityFS\0"u8)
            ? "UnityFS\0"u8
            : (header.StartsWith("TuanjieWeb\0"u8) ? "TuanjieWeb\0"u8 : ReadOnlySpan<byte>.Empty);
        if (sig.IsEmpty || header.Length < sig.Length + 6)
        {
            return false;
        }

        int pos = sig.Length + 4; // skip uint32 version
        if (!TryReadAsciiNullTerminated(header, ref pos, out _)) // unityVersion ("5.x.x")
        {
            return false;
        }

        return TryReadAsciiNullTerminated(header, ref pos, out revision);
    }

    private static bool TryReadSerializedVersion(ReadOnlySpan<byte> header, long length, out string version)
    {
        version = string.Empty;
        if (!UnityHeaderProbe.IsSerializedFileHeader(header, length) || header.Length < 24)
        {
            return false;
        }

        uint formatVersion = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));
        if (SerializedFile.ClassifyFormatVersion(formatVersion) != AssetReadClassification.Supported)
        {
            return false;
        }
        int versionOffset = formatVersion >= (uint)SerializedFileFormatVersion.LargeFilesSupport ? 48 : 20;
        if (versionOffset >= header.Length)
        {
            return false;
        }

        int pos = versionOffset;
        return TryReadAsciiNullTerminated(header, ref pos, out version);
    }

    private static bool TryReadAsciiNullTerminated(ReadOnlySpan<byte> buffer, ref int pos, out string value)
    {
        value = string.Empty;
        if (pos < 0 || pos >= buffer.Length)
        {
            return false;
        }

        int nullOffset = buffer.Slice(pos).IndexOf((byte)0);
        if (nullOffset < 0 || nullOffset > 128)
        {
            return false;
        }

        value = Encoding.ASCII.GetString(buffer.Slice(pos, nullOffset));
        pos += nullOffset + 1;
        return true;
    }

    private sealed class TuanjieAssetDocument : IAssetDocument
    {
        private readonly AssetsManager manager;
        private readonly SortedDictionary<string, SerializedFile> files = new(StringComparer.Ordinal);
        private bool disposed;

        public TuanjieAssetDocument(AssetsManager manager, CancellationToken cancellationToken)
        {
            this.manager = manager;
            foreach (var file in manager.assetsFileList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!file.IsTuanjie || !TuanjieDetector.TryParseTuanjieVersion(file.unityVersion, out var parsed) || !parsed!.IsSupported)
                {
                    throw new NotSupportedException($"Input is not a supported Tuanjie engine version ('{file.unityVersion}').");
                }

                if (file.ObjectInfoDic.Count != file.m_Objects.Count)
                {
                    throw new InvalidDataException($"Duplicate object PathID in '{file.fileName}'.");
                }

                foreach (var info in file.m_Objects)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (info.byteStart < file.header.m_DataOffset || info.byteStart > file.reader.BaseStream.Length - info.byteSize)
                    {
                        throw new InvalidDataException($"Invalid byte range for '{file.fileName}' PathID {info.m_PathID}.");
                    }
                }

                if (!files.TryAdd(file.fileName, file))
                {
                    throw new InvalidDataException($"Duplicate serialized file entry '{file.fileName}' in Tuanjie archive.");
                }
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
                {
                    throw new InvalidDataException($"TypeTree did not consume the declared object size for {id}.");
                }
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
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                    return info.byteSize;
                case AssetExportFormat.TextAssetContent when info.classID == (int)ClassIDType.TextAsset:
                    var objectReader = new ObjectReader(reader, file, info);
                    var data = new TextAsset(objectReader).m_Script;
                    if (objectReader.Position != info.byteStart + info.byteSize)
                    {
                        throw new InvalidDataException($"TextAsset did not consume the declared object size for {id}.");
                    }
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
            {
                throw new KeyNotFoundException($"Unknown asset {id}.");
            }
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
}
