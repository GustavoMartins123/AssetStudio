#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio;

public readonly record struct AssetContainerReference(PPtr<Object> Pointer, string Path, bool IsPrimary);

internal readonly record struct AssetContainerOrigin(int KeyOriginId, string OriginalPath);

public readonly record struct AssetContainerPath(string Path, byte Priority)
{
    public bool IsPreferredTo(byte currentPriority, string? currentPath) =>
        Priority > currentPriority
        || (Priority == currentPriority && string.CompareOrdinal(Path, currentPath) > 0);
}

public sealed class AssetContainerProjection
{
    private static readonly StringComparison SourcePathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly Func<string, IEnumerable<AssetContainerOrigin>> _findOrigins;
    private readonly Dictionary<(SerializedFile File, int FileId), int> _externalOrigins = new();
    private SerializedFile? _localFile;
    private int _localOriginId;

    public AssetContainerProjection(IEnumerable<SerializedFile> files)
    {
        var origins = files.ToLookup(
            file => AssetIndexArena.NormalizeSerializedFileName(file.fileName),
            file => new AssetContainerOrigin(AssetHandleOrigin.Intern(file).KeyOriginId, file.originalPath ?? file.fullName),
            StringComparer.OrdinalIgnoreCase);
        _findOrigins = name => origins[name];
    }

    internal AssetContainerProjection(AssetIndexArena arena)
    {
        _findOrigins = arena.GetContainerOrigins;
    }

    public bool TryResolve(AssetContainerReference reference, out AssetHandleKey key, out AssetContainerPath container)
    {
        var pointer = reference.Pointer;
        var file = pointer.OwnerFile;
        key = default;
        container = default;
        if (file == null)
        {
            return false;
        }

        int originId;
        if (pointer.m_FileID == 0)
        {
            if (!ReferenceEquals(file, _localFile))
            {
                _localFile = file;
                _localOriginId = AssetHandleOrigin.Intern(file).KeyOriginId;
            }
            originId = _localOriginId;
        }
        else
        {
            var externalKey = (file, pointer.m_FileID);
            if (!_externalOrigins.TryGetValue(externalKey, out originId))
            {
                originId = ResolveExternalOrigin(file, pointer.m_FileID);
                _externalOrigins.Add(externalKey, originId);
            }
        }

        if (originId <= 0)
        {
            return false;
        }

        key = new AssetHandleKey(originId, pointer.m_PathID);
        byte priority = (byte)(1 + (reference.IsPrimary ? 2 : 0) + (pointer.m_FileID == 0 ? 1 : 0));
        container = new AssetContainerPath(reference.Path, priority);
        return true;
    }

    private int ResolveExternalOrigin(SerializedFile owner, int fileId)
    {
        if (fileId < 1 || owner.m_Externals == null || fileId > owner.m_Externals.Count)
        {
            return 0;
        }

        var external = owner.m_Externals[fileId - 1];
        var name = AssetIndexArena.NormalizeSerializedFileName(external.fileName);
        if (name.Length == 0)
        {
            return 0;
        }

        var explicitPath = owner.GetStandaloneExternalPath(external);
        if (explicitPath == null && Path.IsPathFullyQualified(external.pathName))
        {
            explicitPath = Path.GetFullPath(external.pathName);
        }

        int namedOrigin = 0;
        int scopedOrigin = 0;
        string scopedPath = explicitPath ?? owner.originalPath ?? owner.fullName;
        foreach (var origin in _findOrigins(name))
        {
            namedOrigin = AddOrigin(namedOrigin, origin.KeyOriginId);
            if (string.Equals(origin.OriginalPath, scopedPath, SourcePathComparison))
            {
                scopedOrigin = AddOrigin(scopedOrigin, origin.KeyOriginId);
            }
        }

        return explicitPath != null || scopedOrigin != 0 ? scopedOrigin : namedOrigin;
    }

    private static int AddOrigin(int selected, int candidate) =>
        selected == 0 || selected == candidate ? candidate : -1;

    public static IEnumerable<AssetContainerReference> CollectReferences(Object? source)
    {
        if (source is ResourceManager { m_Container: { } resources })
        {
            foreach (var (path, pointer) in resources)
            {
                if (!string.IsNullOrEmpty(path) && pointer != null && !pointer.IsNull)
                {
                    yield return new AssetContainerReference(pointer, path, IsPrimary: true);
                }
            }
            yield break;
        }

        if (source is not AssetBundle { m_Container: { } assets } bundle)
        {
            yield break;
        }

        var preloadTable = bundle.m_PreloadTable;
        foreach (var (path, info) in assets)
        {
            if (info == null || string.IsNullOrEmpty(path))
            {
                continue;
            }

            var primary = info.asset;
            if (primary != null && !primary.IsNull)
            {
                yield return new AssetContainerReference(primary, path, IsPrimary: true);
            }

            int start = info.preloadIndex;
            if (preloadTable == null || start < 0 || start >= preloadTable.Length || info.preloadSize <= 0)
            {
                continue;
            }

            long end = Math.Min((long)start + info.preloadSize, preloadTable.Length);
            for (int i = start; i < end; i++)
            {
                var pointer = preloadTable[i];
                if (pointer != null && !pointer.IsNull
                    && (primary == null || pointer.m_FileID != primary.m_FileID || pointer.m_PathID != primary.m_PathID))
                {
                    yield return new AssetContainerReference(pointer, path, IsPrimary: false);
                }
            }
        }
    }
}
