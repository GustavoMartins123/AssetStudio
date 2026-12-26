using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Scheduling;

namespace AssetStudio;

internal sealed class ModelTextureQueue(ImageFormat imageFormat)
{
    internal List<ImportedTexture> Textures { get; set; } = new();

    private readonly Dictionary<Texture2D, string> textureNameDictionary = new Dictionary<Texture2D, string>();
    private readonly List<(Texture2D Texture, string Name, string MaterialName, string PropertyName, bool ForceNormalMapUnpack)> pendingTextures = new();
    private readonly HashSet<string> pendingTextureNames = new HashSet<string>(StringComparer.Ordinal);
    private readonly HashSet<string> _allocatedTextureNames = new HashSet<string>(StringComparer.Ordinal);

    internal string GetAssignedName(Texture2D texture) => textureNameDictionary[texture];

    internal void AddPrepared(ImportedTexture texture)
    {
        _allocatedTextureNames.Add(texture.Name);
        Textures.Add(texture);
    }

    internal string AddComposite(ImportedTexture texture, ExportBinaryBlobStore? store)
    {
        var allocatedName = AllocateUniqueName(texture.Name);
        _allocatedTextureNames.Add(allocatedName);
        if (store != null && texture.Data is { Length: >= DiskSpillTextureByteThreshold } bytes)
        {
            var (offset, length) = store.Append(bytes);
            Textures.Add(new ImportedTexture(store, offset, length, allocatedName));
        }
        else
        {
            if (!string.Equals(allocatedName, texture.Name, StringComparison.Ordinal))
            {
                texture.Name = allocatedName;
            }
            Textures.Add(texture);
        }
        return allocatedName;
    }

    private string AllocateUniqueName(string requestedName)
    {
        if (!IsTextureNameAllocated(requestedName))
        {
            return requestedName;
        }

        var ext = Path.GetExtension(requestedName);
        var stem = ext.Length > 0 ? requestedName[..^ext.Length] : requestedName;
        for (int i = 1; ; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!IsTextureNameAllocated(candidate))
            {
                return candidate;
            }
        }
    }

    internal bool IsTextureNameAllocated(string name)
    {
        return pendingTextureNames.Contains(name)
            || _allocatedTextureNames.Contains(name)
            || ImportedHelpers.FindTexture(name, Textures) != null;
    }

    internal void Enqueue(Texture2D m_Texture2D, string name, string materialName, string propertyName, bool forceNormalMapUnpack = false)
    {
        if (IsTextureNameAllocated(name))
        {
            return;
        }

        pendingTextureNames.Add(name);
        pendingTextures.Add((m_Texture2D, name, materialName, propertyName, forceNormalMapUnpack));
    }

    private const int DiskSpillTextureByteThreshold = 64 * 1024;

    internal void Flush(ExportBinaryBlobStore? store)
    {
        if (pendingTextures.Count == 0)
        {
            return;
        }

        var items = new List<(Texture2D Texture, string Name, string MaterialName, string PropertyName, bool ForceNormalMapUnpack)>(pendingTextures);
        pendingTextures.Clear();
        pendingTextureNames.Clear();

        // Process textures in hardware-scaled batches to keep decoded unmanaged SKBitmaps
        // and reusable encoded streams bounded without multi-GB unmanaged/LOH spikes.
        int batchSize = Math.Max(1, Environment.ProcessorCount / 2);
        var decodedBatch = new List<(string Name, string MaterialName, string PropertyName, SkiaSharp.SKBitmap Bitmap)>(batchSize);
        var reusableStreams = new System.IO.MemoryStream[batchSize];
        var encodedOk = new bool[batchSize];
        var bitmapDisposed = new bool[batchSize];
        for (int s = 0; s < batchSize; s++)
        {
            reusableStreams[s] = new System.IO.MemoryStream(65536);
        }

        try
        {
            for (int batchStart = 0; batchStart < items.Count; batchStart += batchSize)
            {
                int batchEnd = Math.Min(batchStart + batchSize, items.Count);
                decodedBatch.Clear();
                Array.Clear(bitmapDisposed, 0, bitmapDisposed.Length);

                // Decode sequentially so shared asset/resS streams stay thread-safe.
                for (int i = batchStart; i < batchEnd; i++)
                {
                    var item = items[i];
                    SkiaSharp.SKBitmap? bitmap;
                    try
                    {
                        var format = item.Texture.m_TextureFormat;
                        if (item.ForceNormalMapUnpack
                            && format is TextureFormat.BC5 or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED)
                        {
                            bitmap = item.Texture.ConvertToImage(flip: true, unpackNormalMap: true, forceNormalMapUnpack: true);
                        }
                        else if (item.ForceNormalMapUnpack && NormalMapReconstruction.IsAstcFormat(format))
                        {
                            bitmap = item.Texture.ConvertToImage(flip: true, unpackNormalMap: false);
                            if (bitmap != null && bitmap.ColorType == SkiaSharp.SKColorType.Bgra8888 && bitmap.Width > 0 && bitmap.Height > 0)
                            {
                                var pixels = bitmap.GetWritablePixelSpan();
                                int rowBytes = bitmap.RowBytes;
                                int rowSpanBytes = checked(bitmap.Width * 4);
                                long totalBytes = (long)rowSpanBytes * bitmap.Height;
                                if (totalBytes > 0 && totalBytes <= int.MaxValue)
                                {
                                    if (rowBytes == rowSpanBytes && pixels.Length >= (int)totalBytes)
                                    {
                                        Texture2DConverter.UnpackNormalMapBgra32(
                                            pixels.Slice(0, (int)totalBytes),
                                            format,
                                            isNormalMap: true,
                                            forceUnpack: false);
                                    }
                                    else if (rowBytes > rowSpanBytes)
                                    {
                                        byte[] scratch = BigArrayPool<byte>.Shared.Rent((int)totalBytes);
                                        try
                                        {
                                            var contiguous = scratch.AsSpan(0, (int)totalBytes);
                                            for (int y = 0; y < bitmap.Height; y++)
                                            {
                                                pixels.Slice(y * rowBytes, rowSpanBytes).CopyTo(contiguous.Slice(y * rowSpanBytes, rowSpanBytes));
                                            }
                                            if (Texture2DConverter.UnpackNormalMapBgra32(contiguous, format, isNormalMap: true, forceUnpack: false))
                                            {
                                                for (int y = 0; y < bitmap.Height; y++)
                                                {
                                                    contiguous.Slice(y * rowSpanBytes, rowSpanBytes).CopyTo(pixels.Slice(y * rowBytes, rowSpanBytes));
                                                }
                                            }
                                        }
                                        finally
                                        {
                                            BigArrayPool<byte>.Shared.Return(scratch);
                                        }
                                    }
                                }
                                GC.KeepAlive(bitmap);
                            }
                        }
                        else
                        {
                            bitmap = item.Texture.ConvertToImage(flip: true, unpackNormalMap: true, forceNormalMapUnpack: false);
                        }
                    }
                    catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException)
                    {
                        Logger.Warning($"Unable to decode texture {item.Texture.m_Name} for material {item.MaterialName}, property {item.PropertyName}: native texture decoder unavailable ({ex.GetType().Name}).");
                        continue;
                    }

                    if (bitmap == null)
                    {
                        Logger.Warning($"Unable to convert texture {item.Texture.m_Name} for material {item.MaterialName}, property {item.PropertyName}.");
                        continue;
                    }

                    decodedBatch.Add((item.Name, item.MaterialName, item.PropertyName, bitmap));
                }

                int decodedCount = decodedBatch.Count;
                if (decodedCount == 0)
                {
                    continue;
                }

                Array.Clear(encodedOk, 0, decodedCount);

                void EncodeTexture(int i)
                {
                    var entry = decodedBatch[i];
                    try
                    {
                        var ms = reusableStreams[i];
                        ms.SetLength(0);
                        entry.Bitmap.WriteToStream(ms, imageFormat);
                        encodedOk[i] = ms.Length > 0;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warning($"Unable to encode texture {entry.Name} for material {entry.MaterialName}, property {entry.PropertyName}: {ex.Message}");
                    }
                    finally
                    {
                        entry.Bitmap.Dispose();
                        Volatile.Write(ref bitmapDisposed[i], true);
                    }
                }

                if (decodedCount == 1)
                {
                    EncodeTexture(0);
                }
                else
                {
                    int encodeDop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                        WorkloadKind.Background,
                        WorkloadPriority.Background,
                        decodedCount);
                    if (encodeDop <= 1)
                    {
                        for (int i = 0; i < decodedCount; i++)
                        {
                            EncodeTexture(i);
                        }
                    }
                    else
                    {
                        Parallel.For(0, decodedCount, new ParallelOptions { MaxDegreeOfParallelism = encodeDop }, EncodeTexture);
                    }
                }

                // Append encoded textures in deterministic order (spilling to temp blob store when enabled).
                for (int i = 0; i < decodedCount; i++)
                {
                    if (!encodedOk[i])
                    {
                        continue;
                    }

                    var stream = reusableStreams[i];
                    var texName = decodedBatch[i].Name;
                    if (store != null && stream.Length >= DiskSpillTextureByteThreshold)
                    {
                        var (offset, length) = store.AppendFromMemoryStream(stream);
                        Textures.Add(new ImportedTexture(store, offset, length, texName));
                    }
                    else
                    {
                        Textures.Add(new ImportedTexture(stream, texName));
                    }
                    _allocatedTextureNames.Add(texName);
                    if (stream.Capacity > 4 * 1024 * 1024)
                    {
                        stream.Dispose();
                        reusableStreams[i] = new MemoryStream(65536);
                    }
                    else
                    {
                        stream.SetLength(0);
                    }
                }

                if (store != null && SceneExportPlan.TryRelieveMemoryPressureIfNeeded())
                {
                    SkiaSharp.SKGraphics.PurgeAllCaches();
                }
            }
        }
        finally
        {
            for (int i = 0; i < decodedBatch.Count; i++)
            {
                if (!Volatile.Read(ref bitmapDisposed[i]))
                {
                    decodedBatch[i].Bitmap.Dispose();
                }
            }
            for (int s = 0; s < reusableStreams.Length; s++)
            {
                reusableStreams[s].Dispose();
            }
            SkiaSharp.SKGraphics.PurgeAllCaches();
        }
    }

    internal string AllocateName(Texture2D m_Texture2D)
    {
        var ext = $".{imageFormat.ToString().ToLower()}";
        if (textureNameDictionary.TryGetValue(m_Texture2D, out var textureName))
        {
            return textureName;
        }

        if (IsTextureNameAllocated(m_Texture2D.m_Name + ext))
        {
            for (int i = 1; ; i++)
            {
                var name = m_Texture2D.m_Name + $" ({i}){ext}";
                if (!IsTextureNameAllocated(name))
                {
                    textureNameDictionary.Add(m_Texture2D, name);
                    return name;
                }
            }
        }

        var defaultName = m_Texture2D.m_Name + ext;
        textureNameDictionary.Add(m_Texture2D, defaultName);
        return defaultName;
    }
}
