#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.BatchExport;
using AssetStudio.SpecializedExport;

namespace AssetStudio
{
    public sealed record RectMetadata(float X, float Y, float Width, float Height);

    public sealed record Vector2Metadata(float X, float Y);

    public sealed record SpriteBorderMetadata(float Left, float Bottom, float Right, float Top);

    public sealed record SecondaryTextureMetadata(string Name, string? TextureName, long TexturePathId);

    public sealed class SpriteMetadataRecord
    {
        public string Name { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public RectMetadata Rect { get; set; } = new(0f, 0f, 0f, 0f);
        public RectMetadata TextureRect { get; set; } = new(0f, 0f, 0f, 0f);
        public Vector2Metadata TextureRectOffset { get; set; } = new(0f, 0f);
        public Vector2Metadata AtlasRectOffset { get; set; } = new(0f, 0f);
        public SpriteBorderMetadata Border { get; set; } = new(0f, 0f, 0f, 0f);
        public Vector2Metadata Pivot { get; set; } = new(0.5f, 0.5f);
        public float PixelsPerUnit { get; set; }
        public uint Extrude { get; set; }
        public bool IsPolygon { get; set; }
        public bool Packed { get; set; }
        public string PackingMode { get; set; } = string.Empty;
        public string PackingRotation { get; set; } = string.Empty;
        public string MeshType { get; set; } = string.Empty;
        public float DownscaleMultiplier { get; set; }
        public Vec4Data UvTransform { get; set; } = new(0f, 0f, 0f, 0f);
        public SpriteTextureReference? TextureReference { get; set; }
        public SpriteTextureReference? AlphaTextureReference { get; set; }
        public bool HasAlphaTexture { get; set; }
        public IReadOnlyList<SecondaryTextureMetadata> SecondaryTextures { get; set; } = Array.Empty<SecondaryTextureMetadata>();
        public IReadOnlyList<IReadOnlyList<Vec2Data>> PhysicsShapes { get; set; } = Array.Empty<IReadOnlyList<Vec2Data>>();
        public IReadOnlyList<IReadOnlyList<Vec2Data>> MeshPolygons { get; set; } = Array.Empty<IReadOnlyList<Vec2Data>>();
        public IReadOnlyList<SpriteBoneDescriptor> Bones { get; set; } = Array.Empty<SpriteBoneDescriptor>();
        public string? AtlasName { get; set; }
        public int? AtlasPageIndex { get; set; }
        public IReadOnlyList<string> AtlasTags { get; set; } = Array.Empty<string>();
        public int PhysicsShapeCount { get; set; }
        public int BoneCount { get; set; }
        public string? ExportedImageFile { get; set; }
        public string? ExportedImageSha256 { get; set; }
    }

    public sealed class SpriteAtlasManifest
    {
        public int SchemaVersion { get; set; } = 1;
        public string AtlasName { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public bool IsVariant { get; set; }
        public int PackedSpriteCount { get; set; }
        public int RenderDataCount { get; set; }
        public IReadOnlyList<float> ScaleVariants { get; set; } = Array.Empty<float>();
        public IReadOnlyList<SpriteAtlasPageDescriptor> AtlasPages { get; set; } = Array.Empty<SpriteAtlasPageDescriptor>();
        public List<SpriteMetadataRecord> Sprites { get; set; } = new();
    }

    public sealed class SpriteAtlasExportOptions
    {
        public ImageFormat ImageFormat { get; set; } = ImageFormat.Png;
        public bool PreserveOriginalRect { get; set; }
        public bool ApplyAlphaMask { get; set; } = true;
        public bool DrawBoundsAndNineSliceOverlay { get; set; }
        public bool ExportImages { get; set; } = true;
        public bool ExportManifestJson { get; set; } = true;
        public bool ExportCsv { get; set; }
        public bool ExportTexturePackerJson { get; set; }
        public bool ComputeImageChecksums { get; set; } = true;
        public int WebpQuality { get; set; } = 90;
        public bool WebpLossless { get; set; }
    }

    public sealed class SpriteAtlasExportResult
    {
        public string AtlasName { get; init; } = string.Empty;
        public string OutputDirectory { get; init; } = string.Empty;
        public string? ManifestPath { get; init; }
        public string? CsvPath { get; init; }
        public string? TexturePackerJsonPath { get; init; }
        public int TotalSprites { get; init; }
        public int ExportedImages { get; init; }
        public int FailedImages { get; init; }
        public IReadOnlyList<string> ExportedFilePaths { get; init; } = Array.Empty<string>();
        public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
        public SpriteAtlasManifest Manifest { get; init; } = new();
    }

    public static class SpriteAtlasMetadataExporter
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private static readonly JsonSerializerOptions IndentedJsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        private static readonly JsonSerializerOptions CompactJsonOptions = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static SpriteMetadataRecord ExtractSpriteMetadata(Sprite sprite)
        {
            ArgumentNullException.ThrowIfNull(sprite);
            SpriteAtlas? resolvedAtlas = null;
            sprite.m_SpriteAtlas?.TryGet(out resolvedAtlas);
            return ExtractSpriteMetadataCore(sprite, resolvedAtlas);
        }

        private static SpriteMetadataRecord ExtractSpriteMetadataCore(Sprite sprite, SpriteAtlas? fallbackAtlas)
        {
            var structured = SpriteAtlasStructuredExporter.ExtractSprite(sprite, fallbackAtlas);
            return FromStructuredDescriptor(structured, sprite, fallbackAtlas);
        }

        private static SpriteMetadataRecord FromStructuredDescriptor(
            SpriteStructuredDescriptor structured,
            Sprite? sprite = null,
            SpriteAtlas? fallbackAtlas = null)
        {
            bool hasAlphaTexture = structured.AlphaTextureReference != null;
            if (!hasAlphaTexture && sprite != null)
            {
                SpriteAtlas? atlas = null;
                sprite.m_SpriteAtlas?.TryGet(out atlas);
                atlas ??= fallbackAtlas;
                SpriteAtlasData? atlasData = null;
                if (atlas?.m_RenderDataMap != null)
                {
                    atlas.m_RenderDataMap.TryGetValue(sprite.m_RenderDataKey, out atlasData);
                }
                hasAlphaTexture = HasAlphaMaskReference(
                    atlasData?.alphaTexture ?? sprite.m_RD?.alphaTexture,
                    atlasData?.secondaryTextures,
                    sprite.m_RD?.secondaryTextures);
            }
            else if (!hasAlphaTexture && structured.SecondaryTextures.Count > 0)
            {
                for (int i = 0; i < structured.SecondaryTextures.Count; i++)
                {
                    var sec = structured.SecondaryTextures[i];
                    if (SpriteHelper.IsSecondaryAlphaTextureName(sec.Name) && (sec.FileId != 0 || sec.PathId != 0))
                    {
                        hasAlphaTexture = true;
                        break;
                    }
                }
            }

            var secondaryList = new SecondaryTextureMetadata[structured.SecondaryTextures.Count];
            for (int i = 0; i < structured.SecondaryTextures.Count; i++)
            {
                var s = structured.SecondaryTextures[i];
                secondaryList[i] = new SecondaryTextureMetadata(s.Name, s.TextureName, s.PathId);
            }

            return new SpriteMetadataRecord
            {
                Name = structured.Name,
                PathId = structured.PathId,
                SourceFile = structured.SourceFile,
                Rect = new RectMetadata(structured.Rect.X, structured.Rect.Y, structured.Rect.Width, structured.Rect.Height),
                TextureRect = new RectMetadata(structured.TextureRect.X, structured.TextureRect.Y, structured.TextureRect.Width, structured.TextureRect.Height),
                TextureRectOffset = new Vector2Metadata(structured.TextureRectOffset.X, structured.TextureRectOffset.Y),
                AtlasRectOffset = new Vector2Metadata(structured.AtlasRectOffset.X, structured.AtlasRectOffset.Y),
                Border = new SpriteBorderMetadata(structured.Border.Left, structured.Border.Bottom, structured.Border.Right, structured.Border.Top),
                Pivot = new Vector2Metadata(structured.Pivot.X, structured.Pivot.Y),
                PixelsPerUnit = structured.PixelsPerUnit,
                Extrude = structured.Extrude,
                IsPolygon = structured.IsPolygon,
                Packed = structured.Packing.Packed,
                PackingMode = structured.Packing.PackingMode,
                PackingRotation = structured.Packing.PackingRotation,
                MeshType = structured.Packing.MeshType,
                DownscaleMultiplier = structured.DownscaleMultiplier,
                UvTransform = structured.UvTransform,
                TextureReference = structured.TextureReference,
                AlphaTextureReference = structured.AlphaTextureReference,
                HasAlphaTexture = hasAlphaTexture,
                SecondaryTextures = secondaryList,
                PhysicsShapes = structured.PhysicsShapes,
                MeshPolygons = structured.MeshPolygons,
                Bones = structured.Bones,
                AtlasName = structured.AtlasName,
                AtlasPageIndex = structured.AtlasPageIndex,
                AtlasTags = structured.AtlasTags,
                PhysicsShapeCount = structured.PhysicsShapes.Count,
                BoneCount = structured.Bones.Count,
                ExportedImageFile = structured.ExportedImageFile,
                ExportedImageSha256 = structured.ExportedImageSha256
            };
        }

        public static SpriteAtlasManifest ExtractSpriteAtlasManifest(
            SpriteAtlas atlas,
            IReadOnlyList<Sprite>? resolvedSprites = null)
        {
            ArgumentNullException.ThrowIfNull(atlas);

            var structuredDoc = SpriteAtlasStructuredExporter.ExtractAtlas(atlas, resolvedSprites);
            var sprites = CollectSprites(atlas, resolvedSprites);
            var spriteByPathId = new Dictionary<long, Sprite>(sprites.Count);
            for (int i = 0; i < sprites.Count; i++)
            {
                spriteByPathId.TryAdd(sprites[i].m_PathID, sprites[i]);
            }

            var records = new List<SpriteMetadataRecord>(structuredDoc.Sprites.Count);
            for (int i = 0; i < structuredDoc.Sprites.Count; i++)
            {
                var sd = structuredDoc.Sprites[i];
                spriteByPathId.TryGetValue(sd.PathId, out var spriteObj);
                records.Add(FromStructuredDescriptor(sd, spriteObj, atlas));
            }

            return new SpriteAtlasManifest
            {
                SchemaVersion = structuredDoc.SchemaVersion,
                AtlasName = structuredDoc.AtlasName,
                PathId = structuredDoc.PathId,
                SourceFile = structuredDoc.SourceFile,
                IsVariant = structuredDoc.IsVariant,
                PackedSpriteCount = structuredDoc.PackedSpriteCount,
                RenderDataCount = structuredDoc.RenderDataCount,
                ScaleVariants = structuredDoc.ScaleVariants,
                AtlasPages = structuredDoc.AtlasPages,
                Sprites = records
            };
        }

        public static string SerializeManifestJson(SpriteAtlasManifest manifest, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(manifest);
            return JsonSerializer.Serialize(manifest, indented ? IndentedJsonOptions : CompactJsonOptions);
        }

        public static SpriteAtlasExportResult ExportSpriteAtlasBatch(
            SpriteAtlas atlas,
            string outputDirectory,
            SpriteAtlasExportOptions? options = null,
            IReadOnlyList<Sprite>? resolvedSprites = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(atlas);
            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                throw new ArgumentException("Output directory cannot be empty.", nameof(outputDirectory));
            }

            options ??= new SpriteAtlasExportOptions();
            string fullOutputDir = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullOutputDir);

            string rawAtlasName = string.IsNullOrWhiteSpace(atlas.m_Name)
                ? $"SpriteAtlas_{atlas.m_PathID}"
                : atlas.m_Name;
            string safeAtlasName = TextureMipmapService.SanitizeFileNameStrict(rawAtlasName, $"SpriteAtlas_{atlas.m_PathID}");

            var sprites = CollectSprites(atlas, resolvedSprites);
            var structuredDoc = SpriteAtlasStructuredExporter.ExtractAtlas(atlas, sprites);
            var structuredByPathId = new Dictionary<long, SpriteStructuredDescriptor>(structuredDoc.Sprites.Count);
            for (int i = 0; i < structuredDoc.Sprites.Count; i++)
            {
                structuredByPathId.TryAdd(structuredDoc.Sprites[i].PathId, structuredDoc.Sprites[i]);
            }

            var manifest = new SpriteAtlasManifest
            {
                SchemaVersion = structuredDoc.SchemaVersion,
                AtlasName = atlas.m_Name ?? string.Empty,
                PathId = atlas.m_PathID,
                SourceFile = atlas.assetsFile?.fileName ?? string.Empty,
                IsVariant = atlas.m_IsVariant,
                PackedSpriteCount = atlas.m_PackedSprites?.Length ?? sprites.Count,
                RenderDataCount = atlas.m_RenderDataMap?.Count ?? 0,
                ScaleVariants = structuredDoc.ScaleVariants,
                AtlasPages = structuredDoc.AtlasPages,
                Sprites = new List<SpriteMetadataRecord>(sprites.Count)
            };

            var extractionOptions = new SpriteExtractionOptions
            {
                PreserveOriginalRect = options.PreserveOriginalRect,
                ApplyAlphaMask = options.ApplyAlphaMask,
                DrawBoundsAndNineSliceOverlay = options.DrawBoundsAndNineSliceOverlay
            };

            string imageExt = options.ImageFormat.GetFileExtension();
            var usedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var exportedFilePaths = new List<string>(sprites.Count);
            var warnings = new List<string>();
            int exportedImages = 0;
            int failedImages = 0;

            for (int i = 0; i < sprites.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var sprite = sprites[i];
                if (!structuredByPathId.TryGetValue(sprite.m_PathID, out var structuredDesc))
                {
                    structuredDesc = SpriteAtlasStructuredExporter.ExtractSprite(sprite, atlas);
                }

                var record = FromStructuredDescriptor(structuredDesc, sprite, atlas);

                if (options.ExportImages)
                {
                    try
                    {
                        using var bitmap = sprite.GetImage(extractionOptions);
                        if (bitmap != null)
                        {
                            string baseName = TextureMipmapService.SanitizeFileNameStrict(
                                sprite.m_Name,
                                $"Sprite_{sprite.m_PathID}_{i}");
                            string fileName = AllocateUniqueFileName(baseName, imageExt, sprite.m_PathID, usedFileNames);
                            string targetPath = TextureMipmapService.CombineConfinedPath(fullOutputDir, fileName);

                            string tmpPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                            string? imageSha256 = null;
                            try
                            {
                                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                                {
                                    if (options.ComputeImageChecksums)
                                    {
                                        using var hashingStream = new HashingWriteStream(fs, leaveOpen: true);
                                        bitmap.WriteToStream(hashingStream, options.ImageFormat, options.WebpQuality, options.WebpLossless);
                                        hashingStream.Flush();
                                        imageSha256 = hashingStream.CompleteHashHex();
                                    }
                                    else
                                    {
                                        bitmap.WriteToStream(fs, options.ImageFormat, options.WebpQuality, options.WebpLossless);
                                    }

                                    fs.Flush();
                                }

                                File.Move(tmpPath, targetPath, overwrite: true);
                            }
                            catch
                            {
                                TryDeleteFile(tmpPath);
                                throw;
                            }

                            string exportedFileName = Path.GetFileName(targetPath);
                            record.ExportedImageFile = exportedFileName;
                            record.ExportedImageSha256 = imageSha256;
                            structuredDesc.ExportedImageFile = exportedFileName;
                            structuredDesc.ExportedImageSha256 = imageSha256;
                            exportedFilePaths.Add(targetPath);
                            exportedImages++;
                        }
                        else
                        {
                            failedImages++;
                            warnings.Add($"Failed to decode sprite '{sprite.m_Name}' (PathID {sprite.m_PathID}).");
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        failedImages++;
                        warnings.Add($"Error exporting sprite '{sprite.m_Name}' (PathID {sprite.m_PathID}): {ex.Message}");
                    }
                }

                manifest.Sprites.Add(record);
            }

            string? manifestPath = null;
            if (options.ExportManifestJson)
            {
                string manifestFileName = TextureMipmapService.SanitizeFileNameStrict(
                    $"{safeAtlasName}_manifest.json",
                    "sprite_atlas_manifest.json");
                manifestPath = TextureMipmapService.CombineConfinedPath(fullOutputDir, manifestFileName);
                WriteAtomicStream(manifestPath, fs => JsonSerializer.Serialize(fs, manifest, IndentedJsonOptions));
            }

            string? csvPath = null;
            if (options.ExportCsv)
            {
                string csvFileName = TextureMipmapService.SanitizeFileNameStrict(
                    $"{safeAtlasName}_sprites.csv",
                    "sprite_atlas_sprites.csv");
                csvPath = TextureMipmapService.CombineConfinedPath(fullOutputDir, csvFileName);
                SpriteAtlasStructuredExporter.ExportAtlasCsv(structuredDoc, csvPath);
            }

            string? tpJsonPath = null;
            if (options.ExportTexturePackerJson)
            {
                string tpFileName = TextureMipmapService.SanitizeFileNameStrict(
                    $"{safeAtlasName}.tp.json",
                    "sprite_atlas.tp.json");
                tpJsonPath = TextureMipmapService.CombineConfinedPath(fullOutputDir, tpFileName);
                SpriteAtlasStructuredExporter.ExportTexturePackerJsonHash(structuredDoc, tpJsonPath, indented: true);
            }

            return new SpriteAtlasExportResult
            {
                AtlasName = rawAtlasName,
                OutputDirectory = fullOutputDir,
                ManifestPath = manifestPath,
                CsvPath = csvPath,
                TexturePackerJsonPath = tpJsonPath,
                TotalSprites = sprites.Count,
                ExportedImages = exportedImages,
                FailedImages = failedImages,
                ExportedFilePaths = exportedFilePaths,
                Warnings = warnings,
                Manifest = manifest
            };
        }

        private static void WriteAtomicStream(string fullPath, Action<Stream> writeAction)
        {
            string tmpPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    writeAction(fs);
                    fs.Flush();
                }

                File.Move(tmpPath, fullPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tmpPath);
                throw;
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private static List<Sprite> CollectSprites(SpriteAtlas atlas, IReadOnlyList<Sprite>? resolvedSprites)
        {
            var result = new List<Sprite>();
            var seen = new HashSet<Sprite>(ReferenceEqualityComparer.Instance);

            if (resolvedSprites != null)
            {
                for (int i = 0; i < resolvedSprites.Count; i++)
                {
                    var sprite = resolvedSprites[i];
                    if (sprite != null && seen.Add(sprite))
                    {
                        result.Add(sprite);
                    }
                }
                return result;
            }

            if (atlas.m_PackedSprites != null)
            {
                for (int i = 0; i < atlas.m_PackedSprites.Length; i++)
                {
                    var pptr = atlas.m_PackedSprites[i];
                    if (pptr != null && pptr.TryGet(out var sprite) && sprite != null && seen.Add(sprite))
                    {
                        result.Add(sprite);
                    }
                }
            }

            return result;
        }

        private static string AllocateUniqueFileName(
            string safeBaseName,
            string extension,
            long pathId,
            HashSet<string> usedFileNames)
        {
            string candidate = safeBaseName + extension;
            if (usedFileNames.Add(candidate))
            {
                return candidate;
            }

            candidate = $"{safeBaseName}_{pathId}{extension}";
            if (usedFileNames.Add(candidate))
            {
                return candidate;
            }

            int suffix = 2;
            while (true)
            {
                candidate = $"{safeBaseName}_{pathId}_{suffix}{extension}";
                if (usedFileNames.Add(candidate))
                {
                    return candidate;
                }
                suffix++;
            }
        }

        private static bool HasAlphaMaskReference(
            PPtr<Texture2D>? directAlphaPtr,
            SecondarySpriteTexture[]? primarySecondary,
            SecondarySpriteTexture[]? fallbackSecondary)
        {
            if (directAlphaPtr != null && !directAlphaPtr.IsNull)
            {
                return true;
            }

            return HasSecondaryAlphaEntry(primarySecondary) || HasSecondaryAlphaEntry(fallbackSecondary);
        }

        private static bool HasSecondaryAlphaEntry(SecondarySpriteTexture[]? secondaryTextures)
        {
            if (secondaryTextures == null)
            {
                return false;
            }

            for (int i = 0; i < secondaryTextures.Length; i++)
            {
                var entry = secondaryTextures[i];
                if (entry != null
                    && SpriteHelper.IsSecondaryAlphaTextureName(entry.name)
                    && entry.texture != null
                    && !entry.texture.IsNull)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
