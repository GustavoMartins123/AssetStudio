using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal sealed class LazyAssetIndexer(AssetsManager manager)
{
    internal sealed record Batch(SerializedFile File, bool Attach, StagedAssetNames Names,
        List<AssetContainerReference>? Containers, AssetBundle? Bundle, BuildSettings? Settings, bool HasGameObjects)
        : IDisposable
    {
        // Bundle and BuildSettings borrow the scan stream until the worker finishes notifying its consumer.
        internal FileReader? MetadataReader { get; set; }

        public void Dispose()
        {
            Names.Dispose();
            MetadataReader?.Dispose();
            MetadataReader = null;
        }
    }

    internal async Task<Batch?> ScanAsync(SerializedFile assetsFile, LoadContext context, bool highPriority,
        Action? progress, bool collectMetadata = false)
    {
        await manager.YieldForUserInteractionIfNeededAsync(highPriority, context.CancellationToken).ConfigureAwait(false);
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
            var batch = await ScanObjectsAsync(assetsFile, reader, context, highPriority, progress, collectMetadata, keepFile).ConfigureAwait(false);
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
        var names = new StagedAssetNames();
        List<AssetContainerReference>? localContainers = null;
        AssetBundle? parsedAssetBundle = null;
        BuildSettings? parsedBuildSettings = null;
        bool hasGameObjects = false;
        var scratch = new ObjectInfo();
        ObjectReader? reusableObjectReader = null;

        try
        {
            for (int objectIndex = 0; objectIndex < assetsFile.m_Objects.Count; objectIndex++)
            {
                if ((objectIndex & 0x3f) == 0)
                {
                    await manager.YieldForUserInteractionIfNeededAsync(highPriority, context.CancellationToken).ConfigureAwait(false);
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
                var type = ClassIDTypeHelper.FromClassId(objectInfo.classID);
                if (type == ClassIDType.GameObject || type == ClassIDType.SceneAsset)
                {
                    hasGameObjects = true;
                }

                if (type == ClassIDType.AssetBundle || type == ClassIDType.ResourceManager)
                {
                    string? name = null;
                    if (collectMetadata)
                    {
                        var objectReader = new ObjectReader(localReader, assetsFile, objectInfo);
                        try
                        {
                            var obj = CreateObjectFromReader(objectReader);
                            if (obj is AssetBundle bundle)
                            {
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
                    else
                    {
                        if (reusableObjectReader == null)
                        {
                            reusableObjectReader = new ObjectReader(localReader, assetsFile, objectInfo);
                        }
                        else
                        {
                            reusableObjectReader.Reset(localReader, assetsFile, objectInfo);
                        }

                        try
                        {
                            if (!SerializedFile.TryReadContainerReferencesSelective(reusableObjectReader, out name, ref localContainers))
                            {
                                var obj = CreateObjectFromReader(reusableObjectReader);
                                if (obj is AssetBundle bundle)
                                {
                                    name = bundle.m_Name;
                                }
                                else if (obj is ResourceManager)
                                {
                                    name = "ResourceManager";
                                }
                                localContainers ??= new List<AssetContainerReference>();
                                localContainers.AddRange(AssetContainerProjection.CollectReferences(obj));
                            }
                        }
                        catch
                        {
                            // The object header is still indexable if its optional name cannot be read.
                        }
                    }
                    names.Append(name.AsSpan());
                }
                else if (type == ClassIDType.BuildSettings && collectMetadata)
                {
                    var objectReader = new ObjectReader(localReader, assetsFile, objectInfo);
                    try
                    {
                        parsedBuildSettings = new BuildSettings(objectReader);
                    }
                    catch
                    {
                        // Ignore malformed BuildSettings during lazy indexing
                    }
                    names.AppendUtf8(ReadOnlySpan<byte>.Empty);
                }
                else
                {
                    if (reusableObjectReader == null)
                    {
                        reusableObjectReader = new ObjectReader(localReader, assetsFile, objectInfo);
                    }
                    else
                    {
                        reusableObjectReader.Reset(localReader, assetsFile, objectInfo);
                    }

                    if (!AssetHandle.TryReadObjectNameUtf8(reusableObjectReader, names))
                    {
                        names.AppendUtf8(ReadOnlySpan<byte>.Empty);
                    }
                }

                progress?.Invoke();
                context.CancellationToken.ThrowIfCancellationRequested();
            }

            return new Batch(assetsFile, keepFile, names, localContainers, parsedAssetBundle,
                parsedBuildSettings, hasGameObjects);
        }
        catch
        {
            names.Dispose();
            throw;
        }
    }

    internal void Publish(IReadOnlyList<Batch?> batches, LoadContext context)
    {
        try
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
                        int count = batch.Names.Count;
                        manager.ProjectIndex.Arena.ReserveSourceRows(count);
                        for (int i = 0; i < count; i++)
                        {
                            var info = batch.File.m_Objects.ReadForIndex(i, scratch);
                            manager.ProjectIndex.Arena.AddCanonicalRecord(
                                origin, info.m_PathID, ClassIDTypeHelper.FromClassId(info.classID),
                                info.byteStart, info.byteSize, batch.Names.Take(), batch.Attach ? batch.File : null);
                        }
                    }

                    // Local names take precedence. External PPtrs may refer to a later member of the same bundle.
                    List<AssetContainerReference>? localRefs = null;
                    foreach (var batch in batches)
                    {
                        if (batch?.Containers is { Count: > 0 } references)
                        {
                            localRefs ??= new List<AssetContainerReference>();
                            localRefs.Clear();
                            int write = 0;
                            for (int i = 0; i < references.Count; i++)
                            {
                                var r = references[i];
                                if (r.Pointer.m_FileID == 0)
                                {
                                    localRefs.Add(r);
                                }
                                else
                                {
                                    references[write++] = r;
                                }
                            }
                            if (localRefs.Count > 0)
                            {
                                manager.ApplyIndexedAssetContainers(localRefs);
                                references.RemoveRange(write, references.Count - write);
                            }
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
        finally
        {
            foreach (var batch in batches)
            {
                batch?.Names.Dispose();
            }
        }
    }
}
