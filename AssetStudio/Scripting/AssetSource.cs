using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio.Scripting.V1;

public readonly record struct AssetId(string SerializedFile, long PathId);
public sealed record AssetInfo(AssetId Id, int ClassId, string UnityVersion, long ByteSize);
public sealed record AssetInspection(AssetInfo Asset, string? TypeTreeDump);
public enum AssetExportFormat { SerializedBytes, TextAssetContent }

public interface IAssetDocument : IDisposable
{
    IEnumerable<AssetInfo> List(CancellationToken cancellationToken = default);
    AssetInspection Inspect(AssetId id);
    long Export(AssetId id, AssetExportFormat format, Stream destination, CancellationToken cancellationToken = default);
}

/// <summary>A trusted adapter implemented against version 1 of the scripting contract.</summary>
public interface IAssetFormatAdapter
{
    string Id { get; }
    bool Matches(ReadOnlySpan<byte> header, long length);
    /// <summary>The returned document owns the read-only stream. The host closes it if Open throws.</summary>
    IAssetDocument Open(string path, Stream source, CancellationToken cancellationToken);
}

public static class AssetSource
{
    public static IAssetFormatAdapter Unity { get; } = new UnityAssetAdapter();

    public static IAssetDocument Open(string path, CancellationToken cancellationToken = default)
        => Open(path, new[] { Unity }, cancellationToken);

    /// <summary>Probes exactly the supplied adapters. A match must be unique.</summary>
    public static IAssetDocument Open(string path, IReadOnlyList<IAssetFormatAdapter> adapters,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        cancellationToken.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            Span<byte> header = stackalloc byte[(int)Math.Min(256, stream.Length)];
            stream.ReadExactly(header);
            stream.Position = 0;
            IAssetFormatAdapter? selected = null;
            foreach (var adapter in adapters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!adapter.Matches(header, stream.Length)) continue;
                if (selected != null)
                    throw new InvalidDataException($"Ambiguous format: '{selected.Id}' and '{adapter.Id}' match.");
                selected = adapter;
            }
            if (selected == null) throw new NotSupportedException("No supplied adapter recognizes the input.");
            return selected.Open(path, stream, cancellationToken);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }
}
