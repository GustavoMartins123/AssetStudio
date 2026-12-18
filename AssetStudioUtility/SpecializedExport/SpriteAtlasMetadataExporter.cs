#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace AssetStudio.SpecializedExport
{
    public sealed record Rect2DData(float X, float Y, float Width, float Height);

    public sealed record Vec2Data(float X, float Y);

    public sealed record Vec3Data(float X, float Y, float Z);

    public sealed record Vec4Data(float X, float Y, float Z, float W);

    public sealed record SpriteBorderData(float Left, float Bottom, float Right, float Top);

    public sealed record SpritePackingData(
        bool Packed,
        string PackingMode,
        string PackingRotation,
        string MeshType);

    public sealed record SpriteTextureReference(
        int FileId,
        long PathId,
        string? Name,
        int? Width,
        int? Height,
        string? Format);

    public sealed record SecondaryTextureReference(
        string Name,
        int FileId,
        long PathId,
        string? TextureName);

    public sealed record SpriteBoneDescriptor(
        string Name,
        int ParentId,
        float Length,
        Vec3Data Position,
        Vec4Data Rotation);

    public sealed record SpriteAtlasPageDescriptor(
        int PageIndex,
        int? Width,
        int? Height,
        string? Format,
        SpriteTextureReference Texture,
        int SpriteCount);

    public sealed class SpriteStructuredDescriptor
    {
        public string Name { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public Rect2DData Rect { get; set; } = new(0f, 0f, 0f, 0f);
        public Rect2DData TextureRect { get; set; } = new(0f, 0f, 0f, 0f);
        public Vec2Data TextureRectOffset { get; set; } = new(0f, 0f);
        public Vec2Data AtlasRectOffset { get; set; } = new(0f, 0f);
        public Vec2Data Pivot { get; set; } = new(0.5f, 0.5f);
        public SpriteBorderData Border { get; set; } = new(0f, 0f, 0f, 0f);
        public float PixelsPerUnit { get; set; }
        public uint Extrude { get; set; }
        public bool IsPolygon { get; set; }
        public float DownscaleMultiplier { get; set; }
        public Vec4Data UvTransform { get; set; } = new(0f, 0f, 0f, 0f);
        public SpritePackingData Packing { get; set; } = new(false, string.Empty, string.Empty, string.Empty);
        public SpriteTextureReference? TextureReference { get; set; }
        public SpriteTextureReference? AlphaTextureReference { get; set; }
        public IReadOnlyList<SecondaryTextureReference> SecondaryTextures { get; set; } = Array.Empty<SecondaryTextureReference>();
        public IReadOnlyList<IReadOnlyList<Vec2Data>> PhysicsShapes { get; set; } = Array.Empty<IReadOnlyList<Vec2Data>>();
        public IReadOnlyList<IReadOnlyList<Vec2Data>> MeshPolygons { get; set; } = Array.Empty<IReadOnlyList<Vec2Data>>();
        public IReadOnlyList<SpriteBoneDescriptor> Bones { get; set; } = Array.Empty<SpriteBoneDescriptor>();
        public IReadOnlyList<string> AtlasTags { get; set; } = Array.Empty<string>();
        public string? AtlasName { get; set; }
        public int? AtlasPageIndex { get; set; }
        public string? ExportedImageFile { get; set; }
        public string? ExportedImageSha256 { get; set; }
    }

    public sealed class SpriteAtlasStructuredDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public string AtlasName { get; set; } = string.Empty;
        public long PathId { get; set; }
        public string SourceFile { get; set; } = string.Empty;
        public bool IsVariant { get; set; }
        public int PackedSpriteCount { get; set; }
        public int RenderDataCount { get; set; }
        public IReadOnlyList<float> ScaleVariants { get; set; } = Array.Empty<float>();
        public IReadOnlyList<SpriteTextureReference> AtlasTextures { get; set; } = Array.Empty<SpriteTextureReference>();
        public IReadOnlyList<SpriteAtlasPageDescriptor> AtlasPages { get; set; } = Array.Empty<SpriteAtlasPageDescriptor>();
        public IReadOnlyList<SpriteStructuredDescriptor> Sprites { get; set; } = Array.Empty<SpriteStructuredDescriptor>();
    }

    public static class SpriteAtlasStructuredExporter
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        public static SpriteStructuredDescriptor ExtractSprite(Sprite sprite, SpriteAtlas? fallbackAtlas = null)
        {
            ArgumentNullException.ThrowIfNull(sprite);

            SpriteAtlas? atlas = null;
            if (sprite.m_SpriteAtlas != null)
            {
                sprite.m_SpriteAtlas.TryGet(out atlas);
            }
            atlas ??= fallbackAtlas;

            SpriteAtlasData? atlasData = null;
            if (atlas?.m_RenderDataMap != null)
            {
                atlas.m_RenderDataMap.TryGetValue(sprite.m_RenderDataKey, out atlasData);
            }

            Rectf? texRect = atlasData?.textureRect ?? sprite.m_RD?.textureRect;
            Vector2 texRectOffset = atlasData != null ? atlasData.textureRectOffset : (sprite.m_RD?.textureRectOffset ?? Vector2.Zero);
            Vector2 atlasRectOffset = atlasData != null ? atlasData.atlasRectOffset : (sprite.m_RD?.atlasRectOffset ?? Vector2.Zero);
            float downscale = atlasData != null ? atlasData.downscaleMultiplier : (sprite.m_RD?.downscaleMultiplier ?? 1f);
            Vector4 uvTransform = atlasData != null ? atlasData.uvTransform : (sprite.m_RD?.uvTransform ?? Vector4.Zero);
            SpriteSettings? settings = atlasData?.settingsRaw ?? sprite.m_RD?.settingsRaw;

            var textureRef = BuildTextureReference(atlasData?.texture ?? sprite.m_RD?.texture);
            var alphaRef = BuildTextureReference(atlasData?.alphaTexture ?? sprite.m_RD?.alphaTexture);

            var secondarySource = (atlasData?.secondaryTextures != null && atlasData.secondaryTextures.Length > 0)
                ? atlasData.secondaryTextures
                : sprite.m_RD?.secondaryTextures;
            var secondaryList = new List<SecondaryTextureReference>();
            if (secondarySource != null)
            {
                for (int i = 0; i < secondarySource.Length; i++)
                {
                    var sec = secondarySource[i];
                    if (sec == null)
                    {
                        continue;
                    }

                    string? secTexName = null;
                    int fileId = 0;
                    long pathId = 0;
                    if (sec.texture != null)
                    {
                        fileId = sec.texture.m_FileID;
                        pathId = sec.texture.m_PathID;
                        if (sec.texture.TryGet(out var resolvedTex) && resolvedTex != null)
                        {
                            secTexName = resolvedTex.m_Name;
                        }
                    }

                    secondaryList.Add(new SecondaryTextureReference(
                        sec.name ?? string.Empty,
                        fileId,
                        pathId,
                        secTexName));
                }
                secondaryList.Sort(static (a, b) =>
                {
                    int cmp = string.CompareOrdinal(a.Name, b.Name);
                    return cmp != 0 ? cmp : a.PathId.CompareTo(b.PathId);
                });
            }

            var physicsShapes = new List<IReadOnlyList<Vec2Data>>();
            if (sprite.m_PhysicsShape != null)
            {
                for (int i = 0; i < sprite.m_PhysicsShape.Length; i++)
                {
                    var shape = sprite.m_PhysicsShape[i];
                    if (shape == null || shape.Length == 0)
                    {
                        continue;
                    }

                    var ring = new Vec2Data[shape.Length];
                    for (int j = 0; j < shape.Length; j++)
                    {
                        ring[j] = new Vec2Data(SafeFloat(shape[j].X), SafeFloat(shape[j].Y));
                    }
                    physicsShapes.Add(ring);
                }
            }

            var meshPolygons = new List<IReadOnlyList<Vec2Data>>();
            if (sprite.m_RD != null)
            {
                var triangles = SpriteHelper.GetTriangles(sprite.m_RD, sprite.version);
                if (triangles != null)
                {
                    for (int i = 0; i < triangles.Length; i++)
                    {
                        var tri = triangles[i];
                        if (tri == null || tri.Length == 0)
                        {
                            continue;
                        }

                        var poly = new Vec2Data[tri.Length];
                        for (int j = 0; j < tri.Length; j++)
                        {
                            poly[j] = new Vec2Data(SafeFloat(tri[j].X), SafeFloat(tri[j].Y));
                        }
                        meshPolygons.Add(poly);
                    }
                }
            }

            var bones = new List<SpriteBoneDescriptor>();
            if (sprite.m_Bones != null)
            {
                for (int i = 0; i < sprite.m_Bones.Length; i++)
                {
                    var b = sprite.m_Bones[i];
                    if (b == null)
                    {
                        continue;
                    }

                    bones.Add(new SpriteBoneDescriptor(
                        b.name ?? string.Empty,
                        b.parentId,
                        SafeFloat(b.length),
                        new Vec3Data(SafeFloat(b.position.X), SafeFloat(b.position.Y), SafeFloat(b.position.Z)),
                        new Vec4Data(SafeFloat(b.rotation.X), SafeFloat(b.rotation.Y), SafeFloat(b.rotation.Z), SafeFloat(b.rotation.W))));
                }
            }

            var tags = new List<string>();
            if (sprite.m_AtlasTags != null)
            {
                for (int i = 0; i < sprite.m_AtlasTags.Length; i++)
                {
                    if (!string.IsNullOrEmpty(sprite.m_AtlasTags[i]))
                    {
                        tags.Add(sprite.m_AtlasTags[i]);
                    }
                }
                tags.Sort(StringComparer.Ordinal);
            }

            return new SpriteStructuredDescriptor
            {
                Name = sprite.m_Name ?? string.Empty,
                PathId = sprite.m_PathID,
                SourceFile = sprite.assetsFile?.fileName ?? string.Empty,
                Rect = sprite.m_Rect != null
                    ? new Rect2DData(SafeFloat(sprite.m_Rect.x), SafeFloat(sprite.m_Rect.y), SafeFloat(sprite.m_Rect.width), SafeFloat(sprite.m_Rect.height))
                    : new Rect2DData(0f, 0f, 0f, 0f),
                TextureRect = texRect != null
                    ? new Rect2DData(SafeFloat(texRect.x), SafeFloat(texRect.y), SafeFloat(texRect.width), SafeFloat(texRect.height))
                    : new Rect2DData(0f, 0f, 0f, 0f),
                TextureRectOffset = new Vec2Data(SafeFloat(texRectOffset.X), SafeFloat(texRectOffset.Y)),
                AtlasRectOffset = new Vec2Data(SafeFloat(atlasRectOffset.X), SafeFloat(atlasRectOffset.Y)),
                Pivot = new Vec2Data(SafeFloat(sprite.m_Pivot.X, 0.5f), SafeFloat(sprite.m_Pivot.Y, 0.5f)),
                Border = new SpriteBorderData(SafeFloat(sprite.m_Border.X), SafeFloat(sprite.m_Border.Y), SafeFloat(sprite.m_Border.Z), SafeFloat(sprite.m_Border.W)),
                PixelsPerUnit = SafeFloat(sprite.m_PixelsToUnits),
                Extrude = sprite.m_Extrude,
                IsPolygon = sprite.m_IsPolygon,
                DownscaleMultiplier = SafeFloat(downscale, 1f),
                UvTransform = new Vec4Data(SafeFloat(uvTransform.X), SafeFloat(uvTransform.Y), SafeFloat(uvTransform.Z), SafeFloat(uvTransform.W)),
                Packing = new SpritePackingData(
                    Packed: settings != null && settings.packed != 0,
                    PackingMode: settings != null ? settings.packingMode.ToString() : SpritePackingMode.Rectangle.ToString(),
                    PackingRotation: settings != null ? settings.packingRotation.ToString() : SpritePackingRotation.None.ToString(),
                    MeshType: settings != null ? settings.meshType.ToString() : SpriteMeshType.FullRect.ToString()),
                TextureReference = textureRef,
                AlphaTextureReference = alphaRef,
                SecondaryTextures = secondaryList,
                PhysicsShapes = physicsShapes,
                MeshPolygons = meshPolygons,
                Bones = bones,
                AtlasTags = tags,
                AtlasName = atlas?.m_Name
            };
        }

        public static SpriteAtlasStructuredDocument ExtractAtlas(SpriteAtlas atlas, IReadOnlyList<Sprite>? resolvedSprites = null)
        {
            ArgumentNullException.ThrowIfNull(atlas);

            var sprites = new List<SpriteStructuredDescriptor>();
            var textureByKey = new Dictionary<(int FileId, long PathId), SpriteTextureReference>();
            var scaleSet = new SortedSet<float>();

            if (atlas.m_RenderDataMap != null)
            {
                foreach (var entry in atlas.m_RenderDataMap.Values)
                {
                    if (entry == null)
                    {
                        continue;
                    }

                    if (float.IsFinite(entry.downscaleMultiplier) && entry.downscaleMultiplier > 0f)
                    {
                        scaleSet.Add(entry.downscaleMultiplier);
                    }

                    if (entry.texture != null)
                    {
                        var texRef = BuildTextureReference(entry.texture);
                        if (texRef != null && (texRef.FileId != 0 || texRef.PathId != 0))
                        {
                            textureByKey[(texRef.FileId, texRef.PathId)] = texRef;
                        }
                    }
                }
            }

            var seen = new HashSet<Sprite>(ReferenceEqualityComparer.Instance);
            if (resolvedSprites != null)
            {
                for (int i = 0; i < resolvedSprites.Count; i++)
                {
                    var sprite = resolvedSprites[i];
                    if (sprite != null && seen.Add(sprite))
                    {
                        AddSpriteToCollection(sprite, atlas, sprites, textureByKey, scaleSet);
                    }
                }
            }
            else if (atlas.m_PackedSprites != null)
            {
                for (int i = 0; i < atlas.m_PackedSprites.Length; i++)
                {
                    var pptr = atlas.m_PackedSprites[i];
                    if (pptr != null && pptr.TryGet(out var sprite) && sprite != null && seen.Add(sprite))
                    {
                        AddSpriteToCollection(sprite, atlas, sprites, textureByKey, scaleSet);
                    }
                }
            }

            sprites.Sort(static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.Name, b.Name);
                return cmp != 0 ? cmp : a.PathId.CompareTo(b.PathId);
            });

            var atlasTextures = new List<SpriteTextureReference>(textureByKey.Values);
            atlasTextures.Sort(static (a, b) =>
            {
                int cmp = a.FileId.CompareTo(b.FileId);
                return cmp != 0 ? cmp : a.PathId.CompareTo(b.PathId);
            });

            var pageIndexByKey = new Dictionary<(int FileId, long PathId), int>(atlasTextures.Count);
            var pageSpriteCounts = new int[atlasTextures.Count];
            for (int i = 0; i < atlasTextures.Count; i++)
            {
                pageIndexByKey[(atlasTextures[i].FileId, atlasTextures[i].PathId)] = i;
            }

            for (int i = 0; i < sprites.Count; i++)
            {
                var tex = sprites[i].TextureReference;
                if (tex != null && pageIndexByKey.TryGetValue((tex.FileId, tex.PathId), out int pageIdx))
                {
                    sprites[i].AtlasPageIndex = pageIdx;
                    pageSpriteCounts[pageIdx]++;
                }
            }

            var atlasPages = new List<SpriteAtlasPageDescriptor>(atlasTextures.Count);
            for (int i = 0; i < atlasTextures.Count; i++)
            {
                var tex = atlasTextures[i];
                atlasPages.Add(new SpriteAtlasPageDescriptor(
                    PageIndex: i,
                    Width: tex.Width,
                    Height: tex.Height,
                    Format: tex.Format,
                    Texture: tex,
                    SpriteCount: pageSpriteCounts[i]));
            }

            if (scaleSet.Count == 0)
            {
                scaleSet.Add(1f);
            }

            return new SpriteAtlasStructuredDocument
            {
                SchemaVersion = 1,
                AtlasName = atlas.m_Name ?? string.Empty,
                PathId = atlas.m_PathID,
                SourceFile = atlas.assetsFile?.fileName ?? string.Empty,
                IsVariant = atlas.m_IsVariant,
                PackedSpriteCount = atlas.m_PackedSprites?.Length ?? sprites.Count,
                RenderDataCount = atlas.m_RenderDataMap?.Count ?? 0,
                ScaleVariants = scaleSet.ToArray(),
                AtlasTextures = atlasTextures,
                AtlasPages = atlasPages,
                Sprites = sprites
            };
        }

        private static void AddSpriteToCollection(
            Sprite sprite,
            SpriteAtlas atlas,
            List<SpriteStructuredDescriptor> sprites,
            Dictionary<(int FileId, long PathId), SpriteTextureReference> textureByKey,
            SortedSet<float> scaleSet)
        {
            var descriptor = ExtractSprite(sprite, atlas);
            sprites.Add(descriptor);
            if (float.IsFinite(descriptor.DownscaleMultiplier) && descriptor.DownscaleMultiplier > 0f)
            {
                scaleSet.Add(descriptor.DownscaleMultiplier);
            }
            if (descriptor.TextureReference != null && (descriptor.TextureReference.FileId != 0 || descriptor.TextureReference.PathId != 0))
            {
                textureByKey[(descriptor.TextureReference.FileId, descriptor.TextureReference.PathId)] = descriptor.TextureReference;
            }
        }

        public static string SerializeToJson(SpriteAtlasStructuredDocument document, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(document);
            return SpecializedExportJson.NormalizeNewLines(
                JsonSerializer.Serialize(document, indented ? SpecializedExportJson.Indented : SpecializedExportJson.Compact));
        }

        public static string SerializeToJson(SpriteStructuredDescriptor descriptor, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            return SpecializedExportJson.NormalizeNewLines(
                JsonSerializer.Serialize(descriptor, indented ? SpecializedExportJson.Indented : SpecializedExportJson.Compact));
        }

        public static void WriteAtlasJson(Stream stream, SpriteAtlasStructuredDocument document, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(document);
            JsonSerializer.Serialize(stream, document, indented ? SpecializedExportJson.Indented : SpecializedExportJson.Compact);
        }

        public static void WriteSpriteJson(Stream stream, SpriteStructuredDescriptor descriptor, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(descriptor);
            JsonSerializer.Serialize(stream, descriptor, indented ? SpecializedExportJson.Indented : SpecializedExportJson.Compact);
        }

        public static void WriteAtlasCsv(TextWriter writer, SpriteAtlasStructuredDocument document)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(document);
            WriteSpritesCsv(writer, document.Sprites);
        }

        public static void WriteSpritesCsv(TextWriter writer, IReadOnlyList<SpriteStructuredDescriptor> sprites)
        {
            ArgumentNullException.ThrowIfNull(writer);
            ArgumentNullException.ThrowIfNull(sprites);

            writer.Write("name,pathId,sourceFile,atlasName,pageIndex,rectX,rectY,rectW,rectH,texRectX,texRectY,texRectW,texRectH,pivotX,pivotY,borderL,borderB,borderR,borderT,pixelsPerUnit,extrude,isPolygon,downscaleMultiplier,packed,packingMode,packingRotation,meshType,textureName,textureWidth,textureHeight,textureFormat,hasAlphaTexture,secondaryTextureCount,physicsShapeCount,meshPolygonCount,boneCount,exportedImageFile,exportedImageSha256\n");

            for (int i = 0; i < sprites.Count; i++)
            {
                var s = sprites[i];
                WriteCsvCell(writer, s.Name); writer.Write(',');
                writer.Write(s.PathId.ToString(CultureInfo.InvariantCulture)); writer.Write(',');
                WriteCsvCell(writer, s.SourceFile); writer.Write(',');
                WriteCsvCell(writer, s.AtlasName ?? string.Empty); writer.Write(',');
                writer.Write(s.AtlasPageIndex.HasValue ? s.AtlasPageIndex.Value.ToString(CultureInfo.InvariantCulture) : string.Empty); writer.Write(',');
                WriteFloat(writer, s.Rect.X); writer.Write(',');
                WriteFloat(writer, s.Rect.Y); writer.Write(',');
                WriteFloat(writer, s.Rect.Width); writer.Write(',');
                WriteFloat(writer, s.Rect.Height); writer.Write(',');
                WriteFloat(writer, s.TextureRect.X); writer.Write(',');
                WriteFloat(writer, s.TextureRect.Y); writer.Write(',');
                WriteFloat(writer, s.TextureRect.Width); writer.Write(',');
                WriteFloat(writer, s.TextureRect.Height); writer.Write(',');
                WriteFloat(writer, s.Pivot.X); writer.Write(',');
                WriteFloat(writer, s.Pivot.Y); writer.Write(',');
                WriteFloat(writer, s.Border.Left); writer.Write(',');
                WriteFloat(writer, s.Border.Bottom); writer.Write(',');
                WriteFloat(writer, s.Border.Right); writer.Write(',');
                WriteFloat(writer, s.Border.Top); writer.Write(',');
                WriteFloat(writer, s.PixelsPerUnit); writer.Write(',');
                writer.Write(s.Extrude.ToString(CultureInfo.InvariantCulture)); writer.Write(',');
                writer.Write(s.IsPolygon ? "true" : "false"); writer.Write(',');
                WriteFloat(writer, s.DownscaleMultiplier); writer.Write(',');
                writer.Write(s.Packing.Packed ? "true" : "false"); writer.Write(',');
                WriteCsvCell(writer, s.Packing.PackingMode); writer.Write(',');
                WriteCsvCell(writer, s.Packing.PackingRotation); writer.Write(',');
                WriteCsvCell(writer, s.Packing.MeshType); writer.Write(',');
                WriteCsvCell(writer, s.TextureReference?.Name ?? string.Empty); writer.Write(',');
                writer.Write(s.TextureReference?.Width?.ToString(CultureInfo.InvariantCulture) ?? string.Empty); writer.Write(',');
                writer.Write(s.TextureReference?.Height?.ToString(CultureInfo.InvariantCulture) ?? string.Empty); writer.Write(',');
                WriteCsvCell(writer, s.TextureReference?.Format ?? string.Empty); writer.Write(',');
                writer.Write(s.AlphaTextureReference != null ? "true" : "false"); writer.Write(',');
                writer.Write(s.SecondaryTextures.Count.ToString(CultureInfo.InvariantCulture)); writer.Write(',');
                writer.Write(s.PhysicsShapes.Count.ToString(CultureInfo.InvariantCulture)); writer.Write(',');
                writer.Write(s.MeshPolygons.Count.ToString(CultureInfo.InvariantCulture)); writer.Write(',');
                writer.Write(s.Bones.Count.ToString(CultureInfo.InvariantCulture)); writer.Write(',');
                WriteCsvCell(writer, s.ExportedImageFile ?? string.Empty); writer.Write(',');
                WriteCsvCell(writer, s.ExportedImageSha256 ?? string.Empty);
                writer.Write('\n');
            }
        }

        /// <summary>
        /// Streams a TexturePacker-compatible JSON Hash atlas descriptor directly to <paramref name="stream"/>.
        /// </summary>
        public static void WriteTexturePackerJsonHash(
            Stream stream,
            SpriteAtlasStructuredDocument document,
            bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(stream);
            ArgumentNullException.ThrowIfNull(document);

            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = indented });
            json.WriteStartObject();
            json.WritePropertyName("frames");
            json.WriteStartObject();

            var usedKeys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < document.Sprites.Count; i++)
            {
                var sp = document.Sprites[i];
                string baseKey = !string.IsNullOrWhiteSpace(sp.ExportedImageFile)
                    ? sp.ExportedImageFile!
                    : (!string.IsNullOrWhiteSpace(sp.Name) ? sp.Name : $"sprite_{sp.PathId}");
                string frameKey = baseKey;
                if (!usedKeys.Add(frameKey))
                {
                    frameKey = $"{baseKey}#{sp.PathId}";
                    int dup = 2;
                    while (!usedKeys.Add(frameKey))
                    {
                        frameKey = $"{baseKey}#{sp.PathId}_{dup}";
                        dup++;
                    }
                }

                bool rotated = !string.IsNullOrEmpty(sp.Packing.PackingRotation)
                    && !string.Equals(sp.Packing.PackingRotation, SpritePackingRotation.None.ToString(), StringComparison.OrdinalIgnoreCase);
                bool trimmed = MathF.Abs(sp.Rect.Width - sp.TextureRect.Width) > 0.01f
                    || MathF.Abs(sp.Rect.Height - sp.TextureRect.Height) > 0.01f
                    || MathF.Abs(sp.TextureRectOffset.X) > 0.01f
                    || MathF.Abs(sp.TextureRectOffset.Y) > 0.01f;

                json.WritePropertyName(frameKey);
                json.WriteStartObject();

                json.WritePropertyName("frame");
                json.WriteStartObject();
                json.WriteNumber("x", SafeFloat(sp.TextureRect.X));
                json.WriteNumber("y", SafeFloat(sp.TextureRect.Y));
                json.WriteNumber("w", SafeFloat(sp.TextureRect.Width));
                json.WriteNumber("h", SafeFloat(sp.TextureRect.Height));
                json.WriteEndObject();

                json.WriteBoolean("rotated", rotated);
                json.WriteBoolean("trimmed", trimmed);

                json.WritePropertyName("spriteSourceSize");
                json.WriteStartObject();
                json.WriteNumber("x", SafeFloat(sp.TextureRectOffset.X));
                json.WriteNumber("y", SafeFloat(sp.TextureRectOffset.Y));
                json.WriteNumber("w", SafeFloat(sp.TextureRect.Width));
                json.WriteNumber("h", SafeFloat(sp.TextureRect.Height));
                json.WriteEndObject();

                json.WritePropertyName("sourceSize");
                json.WriteStartObject();
                json.WriteNumber("w", SafeFloat(sp.Rect.Width));
                json.WriteNumber("h", SafeFloat(sp.Rect.Height));
                json.WriteEndObject();

                json.WritePropertyName("pivot");
                json.WriteStartObject();
                json.WriteNumber("x", SafeFloat(sp.Pivot.X, 0.5f));
                json.WriteNumber("y", SafeFloat(sp.Pivot.Y, 0.5f));
                json.WriteEndObject();

                json.WritePropertyName("borders");
                json.WriteStartObject();
                json.WriteNumber("left", SafeFloat(sp.Border.Left));
                json.WriteNumber("bottom", SafeFloat(sp.Border.Bottom));
                json.WriteNumber("right", SafeFloat(sp.Border.Right));
                json.WriteNumber("top", SafeFloat(sp.Border.Top));
                json.WriteEndObject();

                if (sp.AtlasPageIndex.HasValue)
                {
                    json.WriteNumber("pageIndex", sp.AtlasPageIndex.Value);
                }

                json.WriteEndObject();
            }

            json.WriteEndObject(); // frames

            var primaryTex = document.AtlasTextures.Count > 0 ? document.AtlasTextures[0] : null;
            float primaryScale = document.ScaleVariants.Count > 0 ? document.ScaleVariants[0] : 1f;

            json.WritePropertyName("meta");
            json.WriteStartObject();
            json.WriteString("app", "AssetStudio");
            json.WriteString("version", ExportBuildIdentity.Resolve(typeof(SpriteAtlasStructuredExporter).Assembly).DisplayVersion);
            json.WriteString("atlasName", document.AtlasName);
            json.WriteString("image", primaryTex?.Name ?? document.AtlasName);
            json.WriteString("format", primaryTex?.Format ?? "RGBA32");
            json.WritePropertyName("size");
            json.WriteStartObject();
            json.WriteNumber("w", primaryTex?.Width ?? 0);
            json.WriteNumber("h", primaryTex?.Height ?? 0);
            json.WriteEndObject();
            json.WriteString("scale", primaryScale.ToString("0.####", CultureInfo.InvariantCulture));
            json.WriteBoolean("isVariant", document.IsVariant);
            json.WriteNumber("pageCount", document.AtlasPages.Count);
            json.WriteEndObject(); // meta

            json.WriteEndObject();
            json.Flush();
        }

        public static string ExportAtlasJson(SpriteAtlas atlas, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(atlas);
            var doc = ExtractAtlas(atlas);
            return ExportAtlasJson(doc, outputPath, indented);
        }

        public static string ExportAtlasJson(SpriteAtlasStructuredDocument document, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(document);
            return WriteAtomicFile(outputPath, stream => WriteAtlasJson(stream, document, indented));
        }

        public static string ExportSpriteJson(Sprite sprite, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(sprite);
            var descriptor = ExtractSprite(sprite);
            return ExportSpriteJson(descriptor, outputPath, indented);
        }

        public static string ExportSpriteJson(SpriteStructuredDescriptor descriptor, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            return WriteAtomicFile(outputPath, stream => WriteSpriteJson(stream, descriptor, indented));
        }

        public static string ExportAtlasCsv(SpriteAtlas atlas, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(atlas);
            var doc = ExtractAtlas(atlas);
            return ExportAtlasCsv(doc, outputPath);
        }

        public static string ExportAtlasCsv(SpriteAtlasStructuredDocument document, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(document);
            return WriteAtomicFile(outputPath, stream =>
            {
                using var sw = new StreamWriter(stream, Utf8NoBom, 64 * 1024, leaveOpen: true) { NewLine = "\n" };
                WriteAtlasCsv(sw, document);
                sw.Flush();
            });
        }

        public static string ExportTexturePackerJsonHash(SpriteAtlas atlas, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(atlas);
            var doc = ExtractAtlas(atlas);
            return ExportTexturePackerJsonHash(doc, outputPath, indented);
        }

        public static string ExportTexturePackerJsonHash(SpriteAtlasStructuredDocument document, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(document);
            return WriteAtomicFile(outputPath, stream => WriteTexturePackerJsonHash(stream, document, indented));
        }

        private static string WriteAtomicFile(string outputPath, Action<Stream> writeAction)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                throw new ArgumentException("Output path cannot be empty.", nameof(outputPath));
            }

            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string tmpPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    writeAction(fs);
                    fs.Flush();
                }

                File.Move(tmpPath, fullPath, overwrite: true);
                return fullPath;
            }
            catch
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        File.Delete(tmpPath);
                    }
                }
                catch
                {
                }
                throw;
            }
        }

        private static void WriteFloat(TextWriter writer, float value)
        {
            writer.Write(SafeFloat(value).ToString("0.######", CultureInfo.InvariantCulture));
        }

        private static void WriteCsvCell(TextWriter writer, string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return;
            }

            bool needsQuotes = value.IndexOfAny([',', '"', '\r', '\n']) >= 0;
            if (!needsQuotes)
            {
                writer.Write(value);
                return;
            }

            writer.Write('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '"')
                {
                    writer.Write("\"\"");
                }
                else
                {
                    writer.Write(c);
                }
            }
            writer.Write('"');
        }

        private static float SafeFloat(float value, float fallback = 0f) =>
            float.IsFinite(value) ? value : fallback;

        private static SpriteTextureReference? BuildTextureReference(PPtr<Texture2D>? pptr)
        {
            if (pptr == null || (pptr.m_FileID == 0 && pptr.m_PathID == 0))
            {
                return null;
            }

            if (pptr.TryGet(out var tex) && tex != null)
            {
                return new SpriteTextureReference(
                    pptr.m_FileID,
                    pptr.m_PathID,
                    tex.m_Name,
                    tex.m_Width,
                    tex.m_Height,
                    tex.m_TextureFormat.ToString());
            }

            return new SpriteTextureReference(
                pptr.m_FileID,
                pptr.m_PathID,
                null,
                null,
                null,
                null);
        }
    }
}
