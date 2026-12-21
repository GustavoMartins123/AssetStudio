using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal sealed class LazyAssetIndexer(AssetsManager manager)
{
    internal sealed record Batch(SerializedFile File, bool Attach, string?[] Names, int Count,
        List<AssetContainerReference>? Containers, AssetBundle? Bundle, BuildSettings? Settings, bool HasGameObjects)
        : IDisposable
    {
        // Bundle and BuildSettings borrow the scan stream until the worker finishes notifying its consumer.
        internal FileReader? MetadataReader { get; set; }

        public void Dispose()
        {
            MetadataReader?.Dispose();
            MetadataReader = null;
        }
    }

    internal async Task<Batch?> ScanAsync(SerializedFile assetsFile, LoadContext context, bool highPriority,
        Action? progress, bool collectMetadata = false)
    {
        await manager.YieldForUserInteractionIfNeededAsync(highPriority, context.CancellationToken);
        manager.ThrowIfCanceledOrSuperseded(context);
        bool keepFile = !context.IsolateStreams || manager.ShouldKeepFileCallback?.Invoke(assetsFile.fileName) == true;
        lock (manager.loadLock)
        {
            manager.ThrowIfCanceledOrSuperseded(context);
            if (manager.ProjectIndex.Arena.TryBindCachedSourceFile(assetsFile, attachSourceFile: keepFile, AssetInputDiscovery.IsSameAssetSource))
                return null;
        }

        FileReader? reader = assetsFile.reader.Clone();
        try
        {
            var batch = await ScanObjectsAsync(assetsFile, reader, context, highPriority, progress, collectMetadata, keepFile);
            if (batch.Bundle != null || batch.Settings != null)
            {
                batch.MetadataReader = reader;
                reader = null;
            }
            return batch;
        }
        finally
        {
            reader?.Dispose();
        }
    }

    private async Task<Batch> ScanObjectsAsync(SerializedFile assetsFile, FileReader localReader,
        LoadContext context, bool highPriority, Action? progress, bool collectMetadata, bool keepFile)
    {
        var names = new string?[assetsFile.m_Objects.Count];
        int count = 0;
        List<AssetContainerReference>? localContainers = null;
        AssetBundle? parsedAssetBundle = null;
        BuildSettings? parsedBuildSettings = null;
        bool hasGameObjects = false;
        var scratch = new ObjectInfo();

        for (int objectIndex = 0; objectIndex < assetsFile.m_Objects.Count; objectIndex++)
        {
            if ((objectIndex & 0x3f) == 0)
            {
                await manager.YieldForUserInteractionIfNeededAsync(highPriority, context.CancellationToken);
                manager.ThrowIfCanceledOrSuperseded(context);
            }

            if (manager.EffectiveShouldStopLoading)
            {
                break;
            }

            if ((objectIndex & 0xff) == 0)
            {
                manager.ThrowIfMemoryPressureTooHighForInstance("reading assets (lazy)");
            }

            if (manager.EffectiveShouldStopLoading)
            {
                break;
            }

            var objectInfo = assetsFile.m_Objects.ReadForIndex(objectIndex, scratch);
            var objectReader = new ObjectReader(localReader, assetsFile, objectInfo);
            var type = ClassIDTypeHelper.FromClassId(objectInfo.classID);
            if (type == ClassIDType.GameObject || type == ClassIDType.SceneAsset)
            {
                hasGameObjects = true;
            }

            string? name = null;
            if (type == ClassIDType.AssetBundle || type == ClassIDType.ResourceManager)
            {
                try
                {
                    var obj = CreateObjectFromReader(objectReader);
                    if (obj is AssetBundle bundle)
                    {
                        if (collectMetadata)
                            parsedAssetBundle = bundle;
                        name = bundle.m_Name;
                    }
                    else if (obj is ResourceManager)
                    {
                        name = "ResourceManager";
                    }
                    localContainers ??= new List<AssetContainerReference>();
                    localContainers.AddRange(AssetContainerProjection.CollectReferences(obj));
                }
                catch
                {
                    // The object header is still indexable if its optional name cannot be read.
                }
            }
            else if (type == ClassIDType.BuildSettings && collectMetadata)
            {
                try
                {
                    parsedBuildSettings = new BuildSettings(objectReader);
                }
                catch
                {
                    // Ignore malformed BuildSettings during lazy indexing
                }
            }
            else
            {
                name = AssetHandle.TryReadObjectName(objectReader);
            }

            names[count++] = name;
            progress?.Invoke();
            context.CancellationToken.ThrowIfCancellationRequested();
        }
        return new Batch(assetsFile, keepFile, names, count, localContainers, parsedAssetBundle,
            parsedBuildSettings, hasGameObjects);
    }

    internal void Publish(IReadOnlyList<Batch?> batches, LoadContext context)
    {
        // Cancellation and session changes can occur while waiting for either lock.
        // Accept the batch only after acquiring both, immediately before the first write.
        lock (manager.loadLock)
        {
            manager.ThrowIfCanceledOrSuperseded(context);
            manager.ProjectIndex.Arena.PublishBatch(() =>
            {
                manager.ThrowIfCanceledOrSuperseded(context);
                var scratch = new ObjectInfo();
                foreach (var batch in batches)
                {
                    if (batch == null)
                        continue;
                    var origin = AssetHandleOrigin.Intern(batch.File);
                    for (int i = 0; i < batch.Count; i++)
                    {
                        var info = batch.File.m_Objects.ReadForIndex(i, scratch);
                        AddLazyIndexedRecord(origin, info, ClassIDTypeHelper.FromClassId(info.classID),
                            batch.Names[i], batch.Attach ? batch.File : null);
                        batch.Names[i] = null;
                    }
                }

                // Local names take precedence. External PPtrs may refer to a later member of the same bundle.
                foreach (var batch in batches)
                {
                    if (batch?.Containers is { Count: > 0 } references)
                    {
                        manager.ApplyIndexedAssetContainers(references.Where(static r => r.Pointer.m_FileID == 0));
                        references.RemoveAll(static r => r.Pointer.m_FileID == 0);
                    }
                }
                foreach (var batch in batches)
                {
                    if (batch?.Containers is { Count: > 0 } references)
                        manager.ApplyIndexedAssetContainers(references);
                }
            });
        }
    }

    private void AddLazyIndexedRecord(
        AssetHandleOrigin fileOrigin,
        ObjectInfo objectInfo,
        ClassIDType type,
        string? name,
        SerializedFile? sourceFile)
    {
        if (!string.IsNullOrEmpty(name))
        {
            manager.ProjectIndex.Arena.AddCanonicalRecord(
                fileOrigin,
                objectInfo.m_PathID,
                type,
                objectInfo.byteStart,
                objectInfo.byteSize,
                name.AsSpan(),
                sourceFile);
            return;
        }

        Span<char> unnamedBuf = stackalloc char[128];
        if (unnamedBuf.TryWrite($"Unnamed_{type}_{objectInfo.m_PathID}", out int charsWritten))
        {
            manager.ProjectIndex.Arena.AddCanonicalRecord(
                fileOrigin,
                objectInfo.m_PathID,
                type,
                objectInfo.byteStart,
                objectInfo.byteSize,
                unnamedBuf.Slice(0, charsWritten),
                sourceFile);
        }
        else
        {
            string fallback = $"Unnamed_{type}_{objectInfo.m_PathID}";
            manager.ProjectIndex.Arena.AddCanonicalRecord(
                fileOrigin,
                objectInfo.m_PathID,
                type,
                objectInfo.byteStart,
                objectInfo.byteSize,
                fallback.AsSpan(),
                sourceFile);
        }
    }
}
