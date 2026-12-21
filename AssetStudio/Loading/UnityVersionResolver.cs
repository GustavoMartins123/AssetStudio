using System;
using System.IO;
using System.Threading;
using static AssetStudio.UnityBinaryVersionReader;

namespace AssetStudio;

internal sealed class UnityVersionResolver(AssetsManager manager, Action<string> logInfo, Action<string> logWarning)
{
    // Clear may run while a file is being probed. An in-flight scan only owns its original cache.
    private sealed class Session
    {
        internal string? Version;
    }

    private Session session = new();

    internal void Reset() => Interlocked.Exchange(ref session, new Session());

    internal void CheckStrippedVersion(SerializedFile assetsFile, CancellationToken cancellationToken = default, TypeTreeStore? typeTreeStore = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var specifiedVersion = manager.SpecifyUnityVersion?.Trim();
        if (!string.IsNullOrEmpty(specifiedVersion))
        {
            assetsFile.SetVersion(specifiedVersion);
            return;
        }
        if (!assetsFile.IsVersionStripped)
            return;

        var sourcePath = string.IsNullOrEmpty(assetsFile.originalPath) ? assetsFile.fullName : assetsFile.originalPath;
        var version = InferVersion(sourcePath, cancellationToken, typeTreeStore ?? manager.TypeTreeStore);
        if (string.IsNullOrEmpty(version))
            throw new Exception("The Unity version has been stripped and could not be inferred from globalgamemanagers, data.unity3d, or UnityPlayer.dll; please set the version in the options");

        assetsFile.SetVersion(version);
    }

    private string InferVersion(string sourcePath, CancellationToken token, TypeTreeStore store)
    {
        var current = Volatile.Read(ref session);
        lock (current)
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(store, manager.TypeTreeStore))
                throw new OperationCanceledException(token);
            if (current.Version != null)
                return current.Version;

            var projectRoot = manager.ProjectRoot;
            foreach (var directory in UnityVersionSearch.DataDirectories(projectRoot, sourcePath, token))
            {
                token.ThrowIfCancellationRequested();
                var version = TryReadUnityVersionFromDataDirectory(directory, token, store);
                if (!string.IsNullOrEmpty(version))
                    return Remember(version, directory);
            }

            foreach (var directory in UnityVersionSearch.PlayerDirectories(projectRoot, sourcePath, token))
            {
                token.ThrowIfCancellationRequested();
                var version = UnityVersionSearch.ReadPlayerForDirectory(directory, token);
                if (!string.IsNullOrEmpty(version))
                    return Remember(version, directory);
            }

            return "";
        }

        string Remember(string version, string directory)
        {
            token.ThrowIfCancellationRequested();
            current.Version = version;
            logInfo($"Inferred Unity version {version} from {directory}");
            return version;
        }
    }

    private string TryReadUnityVersionFromDataDirectory(string dataDirectory, CancellationToken token, TypeTreeStore store)
    {
        var version = TryReadUnityVersionFromSerializedFile(Path.Combine(dataDirectory, "globalgamemanagers"), store);
        if (!string.IsNullOrEmpty(version))
        {
            return version;
        }

        version = TryReadUnityVersionFromBundleFile(Path.Combine(dataDirectory, "data.unity3d"));
        if (!string.IsNullOrEmpty(version))
        {
            return version;
        }

        return UnityVersionSearch.ReadPlayerForDataDirectory(dataDirectory, token);
    }

    private string TryReadUnityVersionFromSerializedFile(string path, TypeTreeStore store)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return "";
        }

        try
        {
            using (var reader = AssetInputReader.Open(path))
            {
                if (reader.FileType != FileType.AssetsFile)
                {
                    return "";
                }

                var assetsFile = new SerializedFile(reader, manager, requireKnownFormat: false, typeTreeStore: store);
                if (!assetsFile.IsVersionStripped && IsConcreteUnityVersion(assetsFile.unityVersion))
                {
                    return assetsFile.unityVersion.Trim();
                }
            }
        }
        catch (Exception ex)
        {
            logWarning($"Could not infer Unity version from {path}: {ex.Message}");
        }

        return "";
    }

    private string TryReadUnityVersionFromBundleFile(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return "";
        }

        try
        {
            using (var reader = AssetInputReader.Open(path))
            {
                if (reader.FileType != FileType.BundleFile)
                {
                    return "";
                }

                reader.Position = 0;
                _ = reader.ReadStringToNull(); // signature
                _ = reader.ReadUInt32();       // version
                var unityVersion = reader.ReadStringToNull();
                var unityRevision = reader.ReadStringToNull();
                if (IsConcreteUnityVersion(unityRevision))
                {
                    return unityRevision.Trim();
                }
                if (IsConcreteUnityVersion(unityVersion))
                {
                    return unityVersion.Trim();
                }
            }
        }
        catch (Exception ex)
        {
            logWarning($"Could not infer Unity version from {path}: {ex.Message}");
        }

        return "";
    }
}
