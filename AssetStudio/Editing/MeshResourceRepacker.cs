#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AssetStudio.Editing;

internal sealed record MeshVertexChannelLayout(
    int Index, byte Stream, byte Offset, byte Format, byte Dimension, byte DimensionFlags = 0);

internal sealed record MeshVertexStreamLayout(
    int Index, uint Offset, uint Stride, uint ChannelMask, ulong ByteSize);

internal sealed record MeshVertexLayout(
    uint VertexCount,
    IReadOnlyList<MeshVertexChannelLayout> Channels,
    IReadOnlyList<MeshVertexStreamLayout> Streams,
    int InlineDataSize,
    string StreamPath,
    long StreamOffset,
    uint StreamSize)
{
    internal static MeshVertexLayout From(Mesh mesh)
    {
        var vertexData = mesh.m_VertexData
            ?? throw new InvalidDataException("Mesh has no explicit m_VertexData layout.");
        var channels = vertexData.m_Channels
            .Select((c, i) => new MeshVertexChannelLayout(i, c.stream, c.offset, c.format, c.dimension, c.dimensionFlags))
            .ToArray();
        var streams = vertexData.m_Streams
            .Select((s, i) => new MeshVertexStreamLayout(i, s.offset, s.stride, s.channelMask,
                checked((ulong)vertexData.m_VertexCount * s.stride)))
            .ToArray();
        var layout = new MeshVertexLayout(
            vertexData.m_VertexCount,
            channels,
            streams,
            mesh.IsDataProcessed && mesh.m_StreamData is { size: > 0 } ? 0 :
                vertexData.m_DeferredDataOffset >= 0 ? vertexData.m_DeferredDataByteSize : vertexData.m_DataSize.Length,
            mesh.m_StreamData?.path ?? string.Empty,
            mesh.m_StreamData?.offset ?? 0,
            mesh.m_StreamData?.size ?? 0);
        layout.Validate(mesh.version);
        return layout;
    }

    internal void Validate(int[] version)
    {
        var occupied = new HashSet<(int Stream, int Offset)>();
        foreach (var channel in Channels.Where(c => c.Dimension > 0))
        {
            if (channel.Stream >= Streams.Count)
                throw new InvalidDataException($"Vertex channel {channel.Index} references missing stream {channel.Stream}.");
            if (channel.Dimension > 4 || channel.Index >= 32 || (Streams[channel.Stream].ChannelMask & (1u << channel.Index)) == 0)
                throw new InvalidDataException($"Invalid vertex channel {channel.Index} in stream {channel.Stream}.");
            uint formatSize;
            try
            {
                formatSize = MeshHelper.GetFormatSize(MeshHelper.ToVertexFormat(channel.Format, version));
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or OverflowException)
            {
                throw new InvalidDataException($"Vertex channel {channel.Index} has an invalid format {channel.Format}.", ex);
            }
            ulong end = checked((ulong)channel.Offset + (ulong)channel.Dimension * formatSize);
            if (end > Streams[channel.Stream].Stride)
                throw new InvalidDataException($"Vertex channel {channel.Index} exceeds stream {channel.Stream} stride.");
            for (int offset = channel.Offset; (ulong)offset < end; offset++)
                if (!occupied.Add((channel.Stream, offset)))
                    throw new InvalidDataException($"Vertex channel {channel.Index} overlaps a channel in stream {channel.Stream}.");
        }
        uint streamAlign = version is { Length: > 0 } && version[0] < 5 ? 4u : 16u;
        ulong required = 0;
        foreach (var s in Streams)
        {
            if (s.Stride > byte.MaxValue)
                throw new InvalidDataException($"Vertex stream {s.Index} stride {s.Stride} exceeds 255 bytes.");
            if (s.ByteSize == 0) continue;
            if (s.Offset < required || s.Offset % streamAlign != 0)
                throw new InvalidDataException($"Invalid vertex stream {s.Index} offset {s.Offset}.");
            required = checked((ulong)s.Offset + s.ByteSize);
        }
        if (string.IsNullOrEmpty(StreamPath) != (StreamSize == 0) || StreamOffset < 0 || (StreamSize == 0 && StreamOffset != 0))
            throw new InvalidDataException("Mesh has an inconsistent StreamingInfo descriptor.");
        if (StreamSize != 0 && InlineDataSize != 0)
            throw new InvalidDataException("Mesh contains both inline and streamed vertex data.");
        ulong size = StreamSize != 0 ? StreamSize : checked((ulong)InlineDataSize);
        if (size < required)
            throw new InvalidDataException($"Vertex payload ({size}) is smaller than the declared vertex streams ({required}).");
    }
}

// A UnityFS archive:/ URI names a mounted serialized file followed by a directory
// entry. The mount is not part of the physical node name.
internal sealed class MeshResourceArchive
{
    private readonly Stream _blocks;
    private readonly Dictionary<string, BundleFile.Node> _resources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _serializedEntries = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, byte[]>? _staged;
    internal readonly Dictionary<string, byte[]> Siblings = new(StringComparer.Ordinal);
    internal readonly List<UnityFsEntryMutation> Relocations = new();

    internal MeshResourceArchive(BundleFile bundle, string entry,
        IReadOnlyDictionary<string, byte[]>? workingEntries)
    {
        _blocks = bundle.BlocksStream ?? throw new InvalidDataException("UnityFS block stream is unavailable.");
        _staged = workingEntries;
        foreach (var node in bundle.DirectoryNodes)
        {
            bool isSerialized = UnityFsEditEntries.IsSerializedNode(bundle, node);
            if (isSerialized) _serializedEntries.Add(node.path);
            if (node.path == entry) continue;
            if (!isSerialized)
            {
                if (node.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                    _resources.Add(node.path, node);
                continue;
            }
            byte[]? staged = null;
            workingEntries?.TryGetValue(node.path, out staged);
            if (staged != null)
            {
                if (staged.AsSpan().IndexOf(".resS"u8) >= 0)
                    Siblings.Add(node.path, staged);
            }
            else
            {
                using var nodeStream = new SubStream(_blocks, node.offset, node.size, leaveOpen: true);
                if (MeshResourceRepacker.StreamContainsBytes(nodeStream, ".resS"u8))
                    Siblings.Add(node.path, UnityFsEditEntries.Read(bundle, node));
            }
        }
    }

    internal byte[]? Resolve(string name)
    {
        if (_serializedEntries.Contains(name))
            throw new InvalidDataException($"Resource '{name}' conflicts with a serialized UnityFS entry.");
        bool Conflicts(string key) => key != name &&
            string.Equals(Path.GetFileName(key), Path.GetFileName(name), StringComparison.OrdinalIgnoreCase);
        if (_resources.Keys.Any(Conflicts) || _staged?.Keys.Any(Conflicts) == true)
            throw new InvalidDataException($"Ambiguous or mismatched UnityFS .resS node for '{name}'.");
        if (_staged != null && _staged.TryGetValue(name, out var staged)) return staged;
        if (_resources.TryGetValue(name, out var node))
        {
            if (node.size > Array.MaxLength)
                throw new NotSupportedException($"Resource '{name}' exceeds the editing size limit.");
            var bytes = new byte[checked((int)node.size)];
            _blocks.Position = node.offset;
            _blocks.ReadExactly(bytes);
            return bytes;
        }
        return null;
    }
}

internal sealed record StagedMeshSidecar(string EntryPath, string? StagedFilePath, bool RemovesUnusedResource)
{
    internal UnityFsStreamEntryMutation ToMutation(uint? flagsIfAdded = null) =>
        RemovesUnusedResource
            ? UnityFsStreamEntryMutation.RemoveUnusedResource(EntryPath)
            : UnityFsStreamEntryMutation.FromFile(EntryPath, StagedFilePath!, flagsIfAdded);
}

internal sealed class MeshStreamingResourceArchive
{
    private readonly Dictionary<string, BundleFile.Node> _allNodesByPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BundleFile.Node> _resourceNodesByPath = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BundleFile.Node> _resources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _serializedEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _bundleNodeHasResS = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Path, bool HasResS)> _stagedSiblingScanCache = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, string>? _stagedFiles;

    internal Stream BlocksStream { get; }
    internal readonly Dictionary<string, BundleFile.Node> SiblingNodes = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, string> StagedSiblings = new(StringComparer.Ordinal);
    internal readonly List<StagedMeshSidecar> Relocations = new();

    internal MeshStreamingResourceArchive(BundleFile bundle, string? entry,
        IReadOnlyDictionary<string, string>? workingEntryFiles = null,
        IReadOnlySet<string>? removedResources = null)
    {
        BlocksStream = bundle.BlocksStream ?? throw new InvalidDataException("UnityFS block stream is unavailable.");

        foreach (var node in bundle.DirectoryNodes)
        {
            _allNodesByPath[node.path] = node;
            if (UnityFsEditEntries.IsSerializedNode(bundle, node))
            {
                _serializedEntries.Add(node.path);
            }
            else if (node.path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
            {
                _resourceNodesByPath.Add(node.path, node);
            }
        }

        RefreshState(entry, workingEntryFiles, removedResources);
    }

    internal void RefreshState(
        string? currentEntry,
        IReadOnlyDictionary<string, string>? workingEntryFiles,
        IReadOnlySet<string>? removedResources)
    {
        _stagedFiles = workingEntryFiles;
        _resources.Clear();
        foreach (var (path, node) in _resourceNodesByPath)
        {
            if (removedResources == null || !removedResources.Contains(path))
            {
                _resources.Add(path, node);
            }
        }

        SiblingNodes.Clear();
        StagedSiblings.Clear();

        foreach (string entryPath in _serializedEntries)
        {
            if (entryPath == currentEntry)
            {
                continue;
            }

            if (workingEntryFiles != null && workingEntryFiles.TryGetValue(entryPath, out string? stagedPath))
            {
                if (!_stagedSiblingScanCache.TryGetValue(entryPath, out var cached)
                    || !string.Equals(cached.Path, stagedPath, SafePathValidator.PathComparison))
                {
                    using var fs = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
                    cached = (stagedPath, MeshResourceRepacker.StreamContainsBytes(fs, ".resS"u8));
                    _stagedSiblingScanCache[entryPath] = cached;
                }
                if (cached.HasResS)
                {
                    StagedSiblings.Add(entryPath, stagedPath);
                }
            }
            else
            {
                if (!_bundleNodeHasResS.TryGetValue(entryPath, out bool hasResS))
                {
                    var node = _allNodesByPath[entryPath];
                    using var nodeStream = new SubStream(BlocksStream, node.offset, node.size, leaveOpen: true);
                    hasResS = MeshResourceRepacker.StreamContainsBytes(nodeStream, ".resS"u8);
                    _bundleNodeHasResS[entryPath] = hasResS;
                }
                if (hasResS)
                {
                    SiblingNodes.Add(entryPath, _allNodesByPath[entryPath]);
                }
            }
        }
    }

    internal bool TryResolveResource(string name, out string? stagedFilePath, out BundleFile.Node? bundleNode)
    {
        if (_serializedEntries.Contains(name))
            throw new InvalidDataException($"Resource '{name}' conflicts with a serialized UnityFS entry.");
        bool Conflicts(string key) => key != name &&
            string.Equals(Path.GetFileName(key), Path.GetFileName(name), StringComparison.OrdinalIgnoreCase);
        if (_resources.Keys.Any(Conflicts) || _stagedFiles?.Keys.Any(Conflicts) == true)
            throw new InvalidDataException($"Ambiguous or mismatched UnityFS .resS node for '{name}'.");

        if (_stagedFiles != null && _stagedFiles.TryGetValue(name, out string? staged))
        {
            stagedFilePath = staged;
            bundleNode = null;
            return true;
        }
        if (_resources.TryGetValue(name, out var node))
        {
            stagedFilePath = null;
            bundleNode = node;
            return true;
        }

        stagedFilePath = null;
        bundleNode = null;
        return false;
    }
}

internal sealed class MeshStreamingResourcePlan(string? entryName, uint size, string path)
{
    internal string? EntryName { get; } = entryName;
    internal uint Size { get; } = size;
    internal string Path { get; } = path;
    internal ulong Offset { get; set; }
    internal readonly List<StagedMeshSidecar> Sidecars = new();
    internal readonly List<MeshResourceMove> Moves = new();

    internal void ApplyRelocationsToFile(string editedSerializedPath) =>
        MeshResourceRepacker.ApplyRelocationsToFile(editedSerializedPath, Moves);
}

internal sealed class MeshResourcePlan(string? entryName, uint size, string path)
{
    internal string? EntryName { get; } = entryName;
    internal uint Size { get; } = size;
    internal string Path { get; } = path;
    internal ulong Offset { get; set; }
    internal readonly List<UnityFsEntryMutation> Sidecars = new();

    // The object splicer may have moved the owning object. Keep field offsets
    // relative to each object and re-read its table entry after splicing.
    internal readonly List<MeshResourceMove> Moves = new();

    internal void ApplyRelocations(byte[] editedSerialized) => ApplyRelocations(editedSerialized, Moves);

    internal static void ApplyRelocations(byte[] editedSerialized, List<MeshResourceMove> moves)
    {
        if (moves.Count == 0) return;
        using var scope = SerializedFileObjectPatcher.OpenAndValidate(
            editedSerialized,
            moves[0].PathId,
            ClassIDType.UnknownType,
            allowBigEndian: MeshResourceRepacker.AllowBigEndianForHeader(editedSerialized));
        bool isBigEndian = scope.Context.SerializedFile.header.m_Endianess != 0;
        foreach (var move in moves)
        {
            var owner = scope.Context.SerializedFile.ObjectInfoDic[move.PathId];
            if (move.Field < 0 || move.Width is not (4 or 8) || move.Field + (long)move.Width > owner.byteSize)
                throw new InvalidDataException($"Offset field outside PathID {move.PathId}.");
            var field = editedSerialized.AsSpan(checked((int)owner.byteStart + move.Field), move.Width);
            long original = move.Width == 8
                ? (isBigEndian ? BinaryPrimitives.ReadInt64BigEndian(field) : BinaryPrimitives.ReadInt64LittleEndian(field))
                : (isBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(field) : BinaryPrimitives.ReadUInt32LittleEndian(field));
            if (original != move.Before)
                throw new InvalidDataException($"The stream descriptor for PathID {move.PathId} changed before relocation.");
            if (move.Width == 8) EndianWriteHelper.WriteInt64(field, move.After, isBigEndian);
            else EndianWriteHelper.WriteUInt32(field, checked((uint)move.After), isBigEndian);
        }
    }
}

internal readonly record struct MeshResourceMove(long PathId, int Field, int Width, long Before, long After);

internal static class MeshResourceRepacker
{
    private sealed record Reference(string? Sibling, long PathId, int Field, int Width, long Offset, uint Size);

    internal static MeshResourceArchive BundleResolver(BundleFile bundle, string serializedEntryName,
        IReadOnlyDictionary<string, byte[]>? workingEntries = null) =>
        new(bundle, serializedEntryName, workingEntries);

    internal static MeshStreamingResourceArchive BundleStreamResolver(BundleFile bundle, string? serializedEntryName,
        IReadOnlyDictionary<string, string>? workingEntryFiles = null,
        IReadOnlySet<string>? removedResources = null) =>
        new(bundle, serializedEntryName, workingEntryFiles, removedResources);

    internal static MeshStreamingResourcePlan PlanStreaming(
        SerializedFileStreamObjectContext context,
        Mesh mesh,
        string? bundleEntryName,
        string? requestedName,
        string defaultName,
        Func<string, string?> resolveStandaloneSourcePath,
        byte[]? vertices,
        string stagingDirectory,
        MeshStreamingResourceArchive? archive = null,
        TypeTreeStore? schemas = null)
    {
        var layout = MeshVertexLayout.From(mesh);
        bool existing = layout.StreamSize != 0;
        if (!existing && vertices == null) return new(null, 0, string.Empty);
        if (vertices is { Length: 0 }) throw new InvalidDataException("Streamed vertex payload cannot be empty.");

        string prefix = bundleEntryName == null ? string.Empty : $"archive:/{bundleEntryName}/";
        if (existing && !layout.StreamPath.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException($"Mesh stream '{layout.StreamPath}' is not mounted under '{prefix}'.");
        string? source = existing ? layout.StreamPath[prefix.Length..] : null;
        string? destination = vertices == null ? null : requestedName ?? source ?? defaultName;
        if (source != null) ValidateName(source, bundleEntryName);
        if (destination != null) ValidateName(destination, bundleEntryName);
        if (source != destination && string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Resource names differing only by case are ambiguous.");

        Directory.CreateDirectory(stagingDirectory);
        var plan = new MeshStreamingResourcePlan(destination, (uint)(vertices?.Length ?? 0),
            destination == null ? string.Empty : prefix + destination);
        var siblingMoves = new Dictionary<string, List<MeshResourceMove>>(StringComparer.Ordinal);
        int stageSeq = 0;

        if (source != null && source != destination)
            CompactStreaming(source, layout.StreamPath, layout, null);
        if (destination != null)
            CompactStreaming(destination, plan.Path, source == destination ? layout : null, vertices);

        foreach (var (key, moves) in siblingMoves)
        {
            string stagedSiblingPath = Path.Combine(stagingDirectory, $"reloc_sib_{stageSeq++}.assets");
            if (archive!.StagedSiblings.TryGetValue(key, out string? existingStaged))
            {
                CopyFilePooled(existingStaged, stagedSiblingPath);
            }
            else
            {
                var node = archive.SiblingNodes[key];
                using var srcStream = new SubStream(archive.BlocksStream, node.offset, node.size, leaveOpen: true);
                using var dstFs = new FileStream(stagedSiblingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
                StreamCopyHelper.CopyPooled(srcStream, dstFs);
            }
            ApplyRelocationsToFile(stagedSiblingPath, moves);
            archive.Relocations.Add(new StagedMeshSidecar(key, stagedSiblingPath, RemovesUnusedResource: false));
        }

        return plan;

        void CompactStreaming(string name, string path, MeshVertexLayout? previous, byte[]? replacement)
        {
            string? sourceFilePath = null;
            BundleFile.Node? sourceBundleNode = null;
            long? origLength = null;

            if (archive != null)
            {
                if (archive.TryResolveResource(name, out string? stagedRes, out BundleFile.Node? bundleRes))
                {
                    sourceFilePath = stagedRes;
                    sourceBundleNode = bundleRes;
                    origLength = stagedRes != null ? new FileInfo(stagedRes).Length : bundleRes!.size;
                }
            }
            else
            {
                sourceFilePath = resolveStandaloneSourcePath(name);
                if (sourceFilePath != null && File.Exists(sourceFilePath))
                {
                    origLength = new FileInfo(sourceFilePath).Length;
                }
                else
                {
                    sourceFilePath = null;
                }
            }

            if (previous != null) ValidateRangeLength(previous.StreamOffset, previous.StreamSize, origLength, path);

            var references = new List<Reference>();
            CollectReferencesStream(context.FileStream, context.SerializedFile, name, path, sibling: null, skipMesh: mesh.m_PathID, references, schemas);
            if (archive != null)
            {
                byte[] entryBytes = Encoding.UTF8.GetBytes(name);
                foreach (var (key, stagedPath) in archive.StagedSiblings)
                {
                    using var sibFs = new FileStream(stagedPath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
                    if (!StreamContainsBytes(sibFs, entryBytes)) continue;
                    sibFs.Position = 0;
                    using var sub = new SubStream(sibFs, 0, sibFs.Length, leaveOpen: true);
                    using var reader = FileReader.OpenPlain(key, sub);
                    var file = new SerializedFile(reader, context.SerializedFile.assetsManager, requireKnownFormat: true);
                    CollectReferencesStream(sibFs, file, name, path, key, null, references, schemas);
                }
                foreach (var (key, node) in archive.SiblingNodes)
                {
                    using var scanStream = new SubStream(archive.BlocksStream, node.offset, node.size, leaveOpen: true);
                    if (!StreamContainsBytes(scanStream, entryBytes)) continue;
                    using var sfStream = new SubStream(archive.BlocksStream, node.offset, node.size, leaveOpen: true);
                    using var reader = FileReader.OpenPlain(key, sfStream);
                    var file = new SerializedFile(reader, context.SerializedFile.assetsManager, requireKnownFormat: true);
                    using var objStream = new SubStream(archive.BlocksStream, node.offset, node.size, leaveOpen: true);
                    CollectReferencesStream(objStream, file, name, path, key, null, references, schemas);
                }
            }

            var profile = UnityFormatProfile.FromSerializedFile(context.SerializedFile);
            bool preserveOffsets = EditFormatCapabilities.UsesSharedTypeTrees(context.SerializedFile.header.m_Version);
            PackSidecarStreaming(
                name,
                path,
                bundleEntryName,
                previous,
                replacement,
                sourceFilePath,
                sourceBundleNode,
                archive?.BlocksStream,
                origLength,
                references,
                plan,
                siblingMoves,
                preserveOffsets,
                profile.MaxStreamingInfoOffset,
                stagingDirectory,
                ref stageSeq);
        }
    }

    internal static MeshResourcePlan Plan(SerializedObjectContext context, Mesh mesh, string? bundleEntryName,
        string? requestedName, string defaultName, Func<string, byte[]?> resolve, byte[]? vertices,
        MeshResourceArchive? archive = null, TypeTreeStore? schemas = null)
    {
        var layout = MeshVertexLayout.From(mesh);
        bool existing = layout.StreamSize != 0;
        if (!existing && vertices == null) return new(null, 0, string.Empty);
        if (vertices is { Length: 0 }) throw new InvalidDataException("Streamed vertex payload cannot be empty.");

        string prefix = bundleEntryName == null ? string.Empty : $"archive:/{bundleEntryName}/";
        if (existing && !layout.StreamPath.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException($"Mesh stream '{layout.StreamPath}' is not mounted under '{prefix}'.");
        string? source = existing ? layout.StreamPath[prefix.Length..] : null;
        string? destination = vertices == null ? null : requestedName ?? source ?? defaultName;
        if (source != null) ValidateName(source, bundleEntryName);
        if (destination != null) ValidateName(destination, bundleEntryName);
        if (source != destination && string.Equals(source, destination, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Resource names differing only by case are ambiguous.");

        var plan = new MeshResourcePlan(destination, (uint)(vertices?.Length ?? 0),
            destination == null ? string.Empty : prefix + destination);
        // Both inventories must refer to the same pre-edit CAB bytes. In particular,
        // a sibling may own ranges in both files and must only be rewritten once.
        var siblingMoves = new Dictionary<string, List<MeshResourceMove>>(StringComparer.Ordinal);
        if (source != null && source != destination)
            Compact(source, layout.StreamPath, layout, null);
        if (destination != null)
            Compact(destination, plan.Path, source == destination ? layout : null, vertices);
        foreach (var (key, moves) in siblingMoves)
        {
            byte[] copy = archive!.Siblings[key].ToArray();
            MeshResourcePlan.ApplyRelocations(copy, moves);
            archive.Relocations.Add(new(key, copy));
        }
        return plan;

        void Compact(string name, string path, MeshVertexLayout? previous, byte[]? replacement)
        {
            byte[]? original = resolve(name);
            if (previous != null) ValidateRange(previous.StreamOffset, previous.StreamSize, original, path);
            var references = new List<Reference>();
            CollectReferences(context.FileBytes, context.SerializedFile, name, path, null, mesh.m_PathID, references, schemas);
            if (archive != null)
            {
                var entryBytes = Encoding.UTF8.GetBytes(name);
                foreach (var (key, bytes) in archive.Siblings)
                {
                    if (bytes.AsSpan().IndexOf(entryBytes) < 0) continue;
                    using var reader = FileReader.OpenPlain(key, new ReadOnlyMemoryStream(bytes));
                    var file = new SerializedFile(reader, context.SerializedFile.assetsManager, requireKnownFormat: true);
                    CollectReferences(bytes, file, name, path, key, null, references, schemas);
                }
            }
            var profile = UnityFormatProfile.FromSerializedFile(context.SerializedFile);
            PackSidecar(name, path, previous, replacement, original, references, plan, siblingMoves,
                preserveOffsets: EditFormatCapabilities.UsesSharedTypeTrees(context.SerializedFile.header.m_Version),
                maxOffset: profile.MaxStreamingInfoOffset);
        }
    }

    private static void ValidateName(string name, string? bundleEntryName)
    {
        if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(name)) || !name.EndsWith(".resS", StringComparison.Ordinal)
            || name.IndexOfAny([':', '\\']) >= 0 || name.Any(char.IsControl)
            || name.Split('/').Any(part => part is "" or "." or "..")
            || (bundleEntryName == null && name.Contains('/')))
            throw new InvalidDataException($"Invalid .resS entry '{name}'.");
    }

    private static void PackSidecarStreaming(
        string name,
        string path,
        string? bundleEntryName,
        MeshVertexLayout? layout,
        byte[]? vertices,
        string? sourceFilePath,
        BundleFile.Node? sourceBundleNode,
        Stream? bundleBlocksStream,
        long? originalLength,
        List<Reference> references,
        MeshStreamingResourcePlan result,
        Dictionary<string, List<MeshResourceMove>> siblingPlans,
        bool preserveOffsets,
        long maxOffset,
        string stagingDirectory,
        ref int stageSeq)
    {
        var live = references.GroupBy(r => (r.Offset, r.Size)).OrderBy(g => g.Key.Offset).ToArray();
        long previousEnd = 0;
        foreach (var group in live)
        {
            var (offset, size) = group.Key;
            ValidateRangeLength(offset, size, originalLength, path);
            if (offset < previousEnd || (layout != null && offset < layout.StreamOffset + layout.StreamSize && layout.StreamOffset < offset + size
                && (offset != layout.StreamOffset || size != layout.StreamSize)))
                throw new InvalidDataException($"Partially overlapping ranges in '{path}'.");
            previousEnd = offset + size;
        }

        // Preserve existing ranges and any external owners untouched: ALWAYS append aligned to 16 bytes,
        // never overwriting layout.StreamOffset in-place.
        if (preserveOffsets && originalLength.HasValue)
        {
            string? effectiveSourcePath = sourceFilePath;
            if (effectiveSourcePath == null)
            {
                if (vertices == null && bundleEntryName != null)
                {
                    // Existing bundle sidecar stays unmodified in place.
                    return;
                }

                effectiveSourcePath = Path.Combine(stagingDirectory, $"orig_{stageSeq++}.resS");
                using var nodeIn = new SubStream(bundleBlocksStream!, sourceBundleNode!.offset, sourceBundleNode.size, leaveOpen: true);
                using var nodeOut = new FileStream(effectiveSourcePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
                StreamCopyHelper.CopyPooled(nodeIn, nodeOut);
            }

            if (vertices == null)
            {
                string preservedOutPath = Path.Combine(stagingDirectory, $"sidecar_{stageSeq++}.resS");
                CopyFilePooled(effectiveSourcePath, preservedOutPath);
                result.Sidecars.Add(new StagedMeshSidecar(name, preservedOutPath, RemovesUnusedResource: false));
                return;
            }

            string appendedOutPath = Path.Combine(stagingDirectory, $"sidecar_{stageSeq++}.resS");
            var patchResult = ExternalResourceStreamPatcher.PatchResource(
                ExternalResourcePatchRequest.FromBytes(
                    sourceResourcePath: effectiveSourcePath,
                    outputResourcePath: appendedOutPath,
                    payloadBytes: vertices,
                    assetKind: ExternalResourceAssetKind.Mesh,
                    writeMode: ExternalResourceWriteMode.AppendAligned,
                    alignment: 16,
                    descriptorPath: path,
                    bundleEntryName: bundleEntryName,
                    overwriteOutput: true,
                    maxOffset: maxOffset),
                maxOffset: maxOffset);
            result.Offset = checked((ulong)patchResult.Descriptor.Offset);
            result.Sidecars.Add(new StagedMeshSidecar(name, patchResult.OutputResourcePath, RemovesUnusedResource: false));
            return;
        }

        if (live.Length == 0 && vertices == null)
        {
            result.Sidecars.Add(new StagedMeshSidecar(name, null, RemovesUnusedResource: true));
            return;
        }

        if (live.Length == 0 && vertices != null)
        {
            string freshOutPath = Path.Combine(stagingDirectory, $"sidecar_{stageSeq++}.resS");
            var patchResult = ExternalResourceStreamPatcher.PatchResource(
                ExternalResourcePatchRequest.FromBytes(
                    sourceResourcePath: null,
                    outputResourcePath: freshOutPath,
                    payloadBytes: vertices,
                    assetKind: ExternalResourceAssetKind.Mesh,
                    writeMode: ExternalResourceWriteMode.AppendAligned,
                    alignment: 16,
                    descriptorPath: path,
                    bundleEntryName: bundleEntryName,
                    overwriteOutput: true,
                    maxOffset: maxOffset),
                maxOffset: maxOffset);
            result.Offset = checked((ulong)patchResult.Descriptor.Offset);
            result.Sidecars.Add(new StagedMeshSidecar(name, patchResult.OutputResourcePath, RemovesUnusedResource: false));
            return;
        }

        // Stream live slices into a compacted staging file, recording any offset relocations.
        string compactedPath = Path.Combine(stagingDirectory, $"compact_{stageSeq++}.resS");
        using (Stream sourceStream = sourceFilePath != null
            ? new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan)
            : new SubStream(bundleBlocksStream!, sourceBundleNode!.offset, sourceBundleNode.size, leaveOpen: true))
        using (var compactFs = new FileStream(compactedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan))
        {
            long cursor = 0;
            foreach (var group in live)
            {
                var (offset, size) = group.Key;
                long alignedCursor = SerializedFileObjectPatcher.Align64(cursor, 16);
                if (alignedCursor > maxOffset)
                    throw new OverflowException($"Compacted .resS offset ({alignedCursor}) exceeds maximum representable offset ({maxOffset}).");
                long pad = alignedCursor - cursor;
                if (pad > 0)
                {
                    EndianWriteHelper.WriteZeroBytes(compactFs, pad);
                    cursor = alignedCursor;
                }

                sourceStream.Position = offset;
                StreamCopyHelper.CopyExactPooled(sourceStream, compactFs, size);

                if (cursor != offset)
                {
                    foreach (var reference in group)
                    {
                        var owner = result.Moves;
                        if (reference.Sibling is { } sibling && !siblingPlans.TryGetValue(sibling, out owner))
                            siblingPlans[sibling] = owner = new();
                        owner.Add(new(reference.PathId, reference.Field, reference.Width, offset, cursor));
                    }
                }
                cursor = checked(cursor + size);
            }
            compactFs.Flush(flushToDisk: true);
        }

        if (vertices != null)
        {
            string finalOutPath = Path.Combine(stagingDirectory, $"sidecar_{stageSeq++}.resS");
            var patchResult = ExternalResourceStreamPatcher.PatchResource(
                ExternalResourcePatchRequest.FromBytes(
                    sourceResourcePath: compactedPath,
                    outputResourcePath: finalOutPath,
                    payloadBytes: vertices,
                    assetKind: ExternalResourceAssetKind.Mesh,
                    writeMode: ExternalResourceWriteMode.AppendAligned,
                    alignment: 16,
                    descriptorPath: path,
                    bundleEntryName: bundleEntryName,
                    overwriteOutput: true,
                    maxOffset: maxOffset),
                maxOffset: maxOffset);
            result.Offset = checked((ulong)patchResult.Descriptor.Offset);
            result.Sidecars.Add(new StagedMeshSidecar(name, patchResult.OutputResourcePath, RemovesUnusedResource: false));
        }
        else
        {
            result.Sidecars.Add(new StagedMeshSidecar(name, compactedPath, RemovesUnusedResource: false));
        }
    }

    private static void PackSidecar(string name, string path, MeshVertexLayout? layout, byte[]? vertices,
        byte[]? original, List<Reference> references, MeshResourcePlan result,
        Dictionary<string, List<MeshResourceMove>> siblingPlans, bool preserveOffsets, long maxOffset)
    {
        // Identical ranges can be shared. Keep a single copy, in original order.
        // A partial overlap is ambiguous and must not be silently reinterpreted.
        var live = references.GroupBy(r => (r.Offset, r.Size)).OrderBy(g => g.Key.Offset).ToArray();
        long length = 0, previousEnd = 0;
        foreach (var group in live)
        {
            var (offset, size) = group.Key;
            ValidateRange(offset, size, original, path);
            if (offset < previousEnd || (layout != null && offset < layout.StreamOffset + layout.StreamSize && layout.StreamOffset < offset + size
                && (offset != layout.StreamOffset || size != layout.StreamSize)))
                throw new InvalidDataException($"Partially overlapping ranges in '{path}'.");
            previousEnd = offset + size;
            length = checked(SerializedFileObjectPatcher.Align64(length, 16) + size);
        }
        // Shared trees can describe owners in other files. Keep their ranges and any opaque
        // bytes at the same offsets by always appending cleanly aligned to 16 bytes, never
        // overwriting layout.StreamOffset in-place.
        if (preserveOffsets && original != null)
        {
            if (vertices == null)
            {
                result.Sidecars.Add(new(name, original));
                return;
            }
            long offset = SerializedFileObjectPatcher.Align64(original.LongLength, 16);
            if (offset > maxOffset)
                throw new OverflowException($"Mesh .resS offset ({offset}) exceeds maximum representable offset ({maxOffset}).");
            long size = checked(offset + vertices.Length);
            if (size > Array.MaxLength)
                throw new NotSupportedException("Mesh resource cannot fit in a single byte array.");
            var preserved = new byte[(int)size];
            original.CopyTo(preserved, 0);
            vertices.CopyTo(preserved, checked((int)offset));
            result.Offset = (ulong)offset;
            result.Sidecars.Add(new(name, preserved));
            return;
        }
        long start = vertices == null ? 0 : SerializedFileObjectPatcher.Align64(length, 16);
        if (vertices != null)
        {
            if (start > maxOffset)
                throw new OverflowException($"Mesh .resS offset ({start}) exceeds maximum representable offset ({maxOffset}).");
            length = checked(start + vertices.Length);
        }
        if (length > Array.MaxLength)
            throw new NotSupportedException("Updated .resS sidecar exceeds the editing size limit.");
        if (length == 0)
        {
            result.Sidecars.Add(UnityFsEntryMutation.RemoveUnusedResource(name));
            return;
        }

        var bytesOut = new byte[(int)length];
        int cursor = 0;
        foreach (var group in live)
        {
            var (offset, size) = group.Key;
            cursor = checked((int)SerializedFileObjectPatcher.Align64(cursor, 16));
            if (cursor > maxOffset)
                throw new OverflowException($"Compacted .resS offset ({cursor}) exceeds maximum representable offset ({maxOffset}).");
            original!.AsSpan((int)offset, (int)size).CopyTo(bytesOut.AsSpan(cursor));
            if (cursor != offset)
            {
                foreach (var reference in group)
                {
                    var owner = result.Moves;
                    if (reference.Sibling is { } sibling && !siblingPlans.TryGetValue(sibling, out owner))
                        siblingPlans[sibling] = owner = new();
                    owner.Add(new(reference.PathId, reference.Field, reference.Width, offset, cursor));
                }
            }
            cursor += (int)size;
        }
        if (vertices != null)
        {
            vertices.CopyTo(bytesOut, (int)start);
            result.Offset = (ulong)start;
        }
        result.Sidecars.Add(new(name, bytesOut, FlagsIfAdded: 0u));
    }

    internal static void ApplyRelocationsToFile(string cabPath, List<MeshResourceMove> moves)
    {
        if (moves.Count == 0) return;

        using var fs = new FileStream(cabPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None, StreamCopyHelper.DefaultBufferSize, FileOptions.RandomAccess);
        var manager = new AssetsManager();
        try
        {
            SerializedFile sf;
            using (var sub = new SubStream(fs, 0, fs.Length, leaveOpen: true))
            using (var reader = FileReader.OpenPlain(cabPath, sub))
            {
                sf = new SerializedFile(reader, manager, requireKnownFormat: true);
            }

            bool isBigEndian = sf.header.m_Endianess != 0;
            if (isBigEndian && !EditFormatCapabilities.SupportsBigEndianSerializedFile(sf.header.m_Version))
            {
                throw new NotSupportedException($"Unsupported big-endian serialized file format {(uint)sf.header.m_Version} for resource relocation.");
            }

            Span<byte> fieldBuf = stackalloc byte[8];
            foreach (var move in moves)
            {
                if (!sf.ObjectInfoDic.TryGetValue(move.PathId, out var owner))
                    throw new InvalidDataException($"Relocation owner PathID {move.PathId} was not found.");
                if (move.Field < 0 || move.Width is not (4 or 8) || move.Field + (long)move.Width > owner.byteSize)
                    throw new InvalidDataException($"Offset field outside PathID {move.PathId}.");

                long absPos = checked(owner.byteStart + move.Field);
                fs.Position = absPos;
                fs.ReadExactly(fieldBuf[..move.Width]);
                long original = move.Width == 8
                    ? (isBigEndian ? BinaryPrimitives.ReadInt64BigEndian(fieldBuf) : BinaryPrimitives.ReadInt64LittleEndian(fieldBuf))
                    : (isBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(fieldBuf) : BinaryPrimitives.ReadUInt32LittleEndian(fieldBuf));
                if (original != move.Before)
                    throw new InvalidDataException($"The stream descriptor for PathID {move.PathId} changed before relocation.");

                if (move.Width == 8) EndianWriteHelper.WriteInt64(fieldBuf, move.After, isBigEndian);
                else EndianWriteHelper.WriteUInt32(fieldBuf, checked((uint)move.After), isBigEndian);
                fs.Position = absPos;
                fs.Write(fieldBuf[..move.Width]);
            }
            fs.Flush(flushToDisk: true);
        }
        finally
        {
            manager.Clear(resetSharedState: false);
        }
    }

    internal static bool AllowBigEndianForHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < 12) return false;
        var format = (SerializedFileFormatVersion)BinaryPrimitives.ReadUInt32BigEndian(header[8..]);
        return EditFormatCapabilities.SupportsBigEndianSerializedFile(format);
    }

    internal static bool StreamContainsBytes(Stream stream, ReadOnlySpan<byte> needle) =>
        StreamRangeContainsBytes(stream, 0, stream.Length, needle);

    internal static bool StreamRangeContainsBytes(Stream stream, long start, long length, ReadOnlySpan<byte> needle)
    {
        if (needle.IsEmpty) return true;
        if (length < needle.Length) return false;

        int overlap = needle.Length - 1;
        int chunkSize = Math.Max(StreamCopyHelper.DefaultBufferSize, checked(needle.Length * 2));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            stream.Position = start;
            long remaining = length;
            int carry = 0;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length - carry, remaining);
                int read = stream.Read(buffer, carry, toRead);
                if (read <= 0)
                    throw new EndOfStreamException("Unexpected end of stream while scanning for resource references.");

                int total = carry + read;
                if (buffer.AsSpan(0, total).IndexOf(needle) >= 0)
                    return true;

                remaining -= read;
                if (remaining > 0 && overlap > 0)
                {
                    int keep = Math.Min(overlap, total);
                    buffer.AsSpan(total - keep, keep).CopyTo(buffer.AsSpan(0, keep));
                    carry = keep;
                }
                else
                {
                    carry = 0;
                }
            }
            return false;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void CopyFilePooled(string sourcePath, string destinationPath)
    {
        using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
        using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, StreamCopyHelper.DefaultBufferSize, FileOptions.SequentialScan);
        StreamCopyHelper.CopyPooled(src, dst);
        dst.Flush(flushToDisk: true);
    }

    private static void ValidateRange(long offset, uint size, byte[]? source, string path) =>
        ValidateRangeLength(offset, size, source?.LongLength, path);

    private static void ValidateRangeLength(long offset, uint size, long? sourceLength, string path)
    {
        if (!sourceLength.HasValue || offset < 0 || size == 0 || offset > sourceLength.Value - size)
            throw new InvalidDataException($"Missing or invalid .resS range {offset}+{size} in '{path}'.");
    }

    private static void CollectReferences(byte[] bytes, SerializedFile file, string entry, string path, string? sibling,
        long? skipMesh, List<Reference> output, TypeTreeStore? schemas)
    {
        using var ms = new ReadOnlyMemoryStream(bytes);
        CollectReferencesStream(ms, file, entry, path, sibling, skipMesh, output, schemas);
    }

    private static void CollectReferencesStream(Stream cabStream, SerializedFile file, string entry, string path, string? sibling,
        long? skipMesh, List<Reference> output, TypeTreeStore? schemas)
    {
        bool isBigEndian = file.header.m_Endianess != 0;
        if (isBigEndian && !EditFormatCapabilities.SupportsBigEndianSerializedFile(file.header.m_Version))
            throw new NotSupportedException($"Unsupported big-endian serialized file format {(uint)file.header.m_Version} for resource relocation.");

        EndianType endian = isBigEndian ? EndianType.BigEndian : EndianType.LittleEndian;
        var entryBytes = Encoding.UTF8.GetBytes(entry);
        foreach (var info in file.m_Objects)
        {
            if (info.m_PathID == skipMesh) continue;
            // This is only a prefilter. A string occurrence never authorizes a write.
            if (!StreamRangeContainsBytes(cabStream, info.byteStart, info.byteSize, entryBytes)) continue;

            byte[] data = new byte[checked((int)info.byteSize)];
            cabStream.Position = info.byteStart;
            cabStream.ReadExactly(data);

            var localInfo = new ObjectInfo
            {
                byteStart = 0,
                byteSize = info.byteSize,
                typeID = info.typeID,
                classID = info.classID,
                isDestroyed = info.isDestroyed,
                stripped = info.stripped,
                m_PathID = info.m_PathID,
                serializedType = info.serializedType
            };

            using var objMs = new ReadOnlyMemoryStream(data);
            using var fr = FileReader.OpenPlain("resource-owner.assets", objMs);
            fr.Endian = endian;
            var reader = new ObjectReader(fr, file, localInfo);
            reader.Reset();
            // Omit the Unity version from GetExactTypeTree: a merely similar native
            // schema cannot authorize writes to a stripped object's byte offsets.
            var tree = info.serializedType?.m_Type ?? schemas?.GetExactTypeTree(info.serializedType);
            if (tree?.m_Nodes is { Count: > 0 } nodes)
            {
                if (!nodes.Any(n => n.m_Type is "StreamingInfo" or "ManagedReferencesRegistry"
                    || (reader.HasSharedTypeTrees && (n.m_TypeFlags & 0x10) != 0))) continue;
                TypeTreeHelper.VisitFields(tree, reader, (fields, next, input, index) =>
                {
                    if (fields[index].m_Type != "StreamingInfo") return false;
                    var (stream, field, width) = ReadDescriptor(fields, next, input, index);
                    if (MatchesResource(stream.path, entry, path, sibling))
                        output.Add(new(sibling, info.m_PathID, field, width, stream.offset, stream.size));
                    return true;
                });
                if (reader.Position != localInfo.byteSize)
                    throw new InvalidDataException($"Resource schema did not consume PathID {info.m_PathID} exactly.");
                continue;
            }
            // Built-in Unity classes that never own a .resS StreamingInfo may
            // still contain the resource filename literally in names or metadata.
            var classId = (ClassIDType)info.classID;
            if (IsBuiltInNonStreamingResSClass(classId)) continue;
            StreamingInfo? stream = classId switch
            {
                ClassIDType.Texture2D or ClassIDType.Cubemap => new Texture2D(reader).m_StreamData,
                ClassIDType.Texture2DArray or ClassIDType.CubemapArray => new Texture2DArray(reader).m_StreamData,
                ClassIDType.Texture3D => new Texture3D(reader).m_StreamData,
                ClassIDType.Mesh => new Mesh(reader).m_StreamData,
                ClassIDType.AnimationClip => new AnimationClip(reader).m_StreamingInfo,
                _ => null
            };
            if (stream == null)
                throw new InvalidDataException($"No binary reader or exact TypeTree for stripped .resS owner PathID {info.m_PathID} (class {info.classID}).");
            if (MatchesResource(stream.path, entry, path, sibling))
                AddBinaryReference(stream, info, file, data, sibling, output);
        }
    }

    private static bool IsBuiltInNonStreamingResSClass(ClassIDType classId) => classId is
        ClassIDType.TextAsset
        or ClassIDType.AssetBundle
        or ClassIDType.AssetBundleManifest
        or ClassIDType.ResourceManager
        or ClassIDType.PreloadData
        or ClassIDType.GameObject
        or ClassIDType.Transform
        or ClassIDType.RectTransform
        or ClassIDType.Material
        or ClassIDType.Shader
        or ClassIDType.ComputeShader
        or ClassIDType.MonoScript
        or ClassIDType.MeshFilter
        or ClassIDType.MeshRenderer
        or ClassIDType.SkinnedMeshRenderer
        or ClassIDType.PrefabInstance
        or ClassIDType.Animator
        or ClassIDType.AnimatorController
        or ClassIDType.Avatar
        or ClassIDType.Sprite
        or ClassIDType.Font
        or ClassIDType.PlayerSettings
        or ClassIDType.BuildSettings
        or ClassIDType.LightmapSettings
        or ClassIDType.RenderSettings
        or ClassIDType.TagManager
        or ClassIDType.GraphicsSettings
        or ClassIDType.QualitySettings
        or ClassIDType.PhysicsManager
        or ClassIDType.InputManager
        or ClassIDType.AudioClip
        or ClassIDType.VideoClip;

    private static (StreamingInfo Stream, int Field, int Width) ReadDescriptor(
        List<TypeTreeNode> nodes, int[] next, ObjectReader reader, int index)
    {
        var stream = new StreamingInfo();
        int field = -1, width = 0;
        bool size = false, path = false;
        for (int i = index + 1; i < next[index]; i++)
        {
            var node = nodes[i];
            switch (node.m_Name)
            {
                case "offset":
                    width = node.m_Type switch
                    {
                        "UInt64" or "unsigned long long" or "SInt64" or "long long" or "FileSize" => 8,
                        "UInt32" or "unsigned int" or "SInt32" or "int" => 4,
                        _ => throw new InvalidDataException("Unknown StreamingInfo offset type.")
                    };
                    if (field >= 0 || reader.RemainingBytes < width)
                        throw new InvalidDataException("Invalid StreamingInfo offset field.");
                    field = checked((int)(reader.Position - reader.byteStart));
                    if (!TypeTreeHelper.TryReadInt64(nodes, next, reader, ref i, out stream.offset))
                        throw new InvalidDataException("Invalid StreamingInfo offset.");
                    break;
                case "size":
                    if (size || node.m_Type is not ("UInt32" or "unsigned int" or "SInt32" or "int")
                        || reader.RemainingBytes < 4 || !TypeTreeHelper.TryReadUInt32(nodes, next, reader, ref i, out stream.size))
                        throw new InvalidDataException("Invalid StreamingInfo size.");
                    size = true;
                    break;
                case "path":
                    if (path || node.m_Type != "string" || reader.RemainingBytes < 4)
                        throw new InvalidDataException("Invalid StreamingInfo path.");
                    int count = reader.ReadInt32();
                    if (count < 0 || count > reader.RemainingBytes)
                        throw new InvalidDataException("Invalid StreamingInfo path length.");
                    stream.path = StrictUtf8.GetString(reader.ReadBytes(count));
                    reader.AlignStream();
                    i = next[i] - 1;
                    path = true;
                    break;
                default:
                    TypeTreeHelper.SkipNode(nodes, next, reader, ref i);
                    break;
            }
        }
        if ((nodes[index].m_MetaFlag & 0x4000) != 0) reader.AlignStream();
        if (field < 0 || !size || !path || reader.Position > reader.byteStart + reader.byteSize)
            throw new InvalidDataException($"Incomplete StreamingInfo in PathID {reader.m_PathID}.");
        return (stream, field, width);
    }

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static bool MatchesResource(string actual, string entry, string path, string? sibling)
    {
        if (actual == path || (sibling != null && actual == $"archive:/{sibling}/{entry}")) return true;
        if (actual.EndsWith("/" + entry, StringComparison.OrdinalIgnoreCase)
            || string.Equals(actual, entry, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unexpected .resS mount '{actual}' for '{path}'.");
        return false;
    }

    private static void AddBinaryReference(StreamingInfo stream, ObjectInfo owner, SerializedFile file, ReadOnlySpan<byte> data,
        string? sibling, List<Reference> output)
    {
        // Bind the decoded descriptor to its exact bytes before recording a relocation.
        bool isBigEndian = file.header.m_Endianess != 0;
        int width = file.EffectiveVersion[0] >= 2020 ? 8 : 4;
        byte[] pathBytes = Encoding.UTF8.GetBytes(stream.path);
        byte[] descriptor = new byte[width + 8 + pathBytes.Length];
        if (width == 8) EndianWriteHelper.WriteInt64(descriptor, stream.offset, isBigEndian);
        else EndianWriteHelper.WriteUInt32(descriptor, checked((uint)stream.offset), isBigEndian);
        EndianWriteHelper.WriteUInt32(descriptor.AsSpan(width), stream.size, isBigEndian);
        EndianWriteHelper.WriteInt32(descriptor.AsSpan(width + 4), pathBytes.Length, isBigEndian);
        pathBytes.CopyTo(descriptor, width + 8);
        int field = data.IndexOf(descriptor);
        if (field < 0 || field % 4 != 0 || field != data.LastIndexOf(descriptor))
            throw new InvalidDataException($"Cannot bind an unambiguous StreamingInfo for PathID {owner.m_PathID}.");
        output.Add(new(sibling, owner.m_PathID, field, width, stream.offset, stream.size));
    }
}
