using System;
using System.Collections.Generic;
using System.IO;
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
        public IReadOnlyList<SpriteTextureReference> AtlasTextures { get; set; } = Array.Empty<SpriteTextureReference>();
        public IReadOnlyList<SpriteStructuredDescriptor> Sprites { get; set; } = Array.Empty<SpriteStructuredDescriptor>();
    }

    public static class SpriteAtlasStructuredExporter
    {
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
                        ring[j] = new Vec2Data(shape[j].X, shape[j].Y);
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
                            poly[j] = new Vec2Data(tri[j].X, tri[j].Y);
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
                        b.length,
                        new Vec3Data(b.position.X, b.position.Y, b.position.Z),
                        new Vec4Data(b.rotation.X, b.rotation.Y, b.rotation.Z, b.rotation.W)));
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
                    ? new Rect2DData(sprite.m_Rect.x, sprite.m_Rect.y, sprite.m_Rect.width, sprite.m_Rect.height)
                    : new Rect2DData(0f, 0f, 0f, 0f),
                TextureRect = texRect != null
                    ? new Rect2DData(texRect.x, texRect.y, texRect.width, texRect.height)
                    : new Rect2DData(0f, 0f, 0f, 0f),
                TextureRectOffset = new Vec2Data(texRectOffset.X, texRectOffset.Y),
                AtlasRectOffset = new Vec2Data(atlasRectOffset.X, atlasRectOffset.Y),
                Pivot = new Vec2Data(sprite.m_Pivot.X, sprite.m_Pivot.Y),
                Border = new SpriteBorderData(sprite.m_Border.X, sprite.m_Border.Y, sprite.m_Border.Z, sprite.m_Border.W),
                PixelsPerUnit = sprite.m_PixelsToUnits,
                Extrude = sprite.m_Extrude,
                IsPolygon = sprite.m_IsPolygon,
                DownscaleMultiplier = downscale,
                UvTransform = new Vec4Data(uvTransform.X, uvTransform.Y, uvTransform.Z, uvTransform.W),
                Packing = new SpritePackingData(
                    Packed: settings != null && settings.packed == 1,
                    PackingMode: settings != null ? settings.packingMode.ToString() : string.Empty,
                    PackingRotation: settings != null ? settings.packingRotation.ToString() : string.Empty,
                    MeshType: settings != null ? settings.meshType.ToString() : string.Empty),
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

        public static SpriteAtlasStructuredDocument ExtractAtlas(SpriteAtlas atlas)
        {
            ArgumentNullException.ThrowIfNull(atlas);

            var sprites = new List<SpriteStructuredDescriptor>();
            var textureByKey = new Dictionary<(int FileId, long PathId), SpriteTextureReference>();

            if (atlas.m_RenderDataMap != null)
            {
                foreach (var entry in atlas.m_RenderDataMap.Values)
                {
                    if (entry?.texture != null)
                    {
                        var texRef = BuildTextureReference(entry.texture);
                        if (texRef != null && (texRef.FileId != 0 || texRef.PathId != 0))
                        {
                            textureByKey[(texRef.FileId, texRef.PathId)] = texRef;
                        }
                    }
                }
            }

            if (atlas.m_PackedSprites != null)
            {
                for (int i = 0; i < atlas.m_PackedSprites.Length; i++)
                {
                    var pptr = atlas.m_PackedSprites[i];
                    if (pptr != null && pptr.TryGet(out var sprite) && sprite != null)
                    {
                        var descriptor = ExtractSprite(sprite, atlas);
                        sprites.Add(descriptor);
                        if (descriptor.TextureReference != null && (descriptor.TextureReference.FileId != 0 || descriptor.TextureReference.PathId != 0))
                        {
                            textureByKey[(descriptor.TextureReference.FileId, descriptor.TextureReference.PathId)] = descriptor.TextureReference;
                        }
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

            return new SpriteAtlasStructuredDocument
            {
                SchemaVersion = 1,
                AtlasName = atlas.m_Name ?? string.Empty,
                PathId = atlas.m_PathID,
                SourceFile = atlas.assetsFile?.fileName ?? string.Empty,
                IsVariant = atlas.m_IsVariant,
                PackedSpriteCount = atlas.m_PackedSprites?.Length ?? 0,
                RenderDataCount = atlas.m_RenderDataMap?.Count ?? 0,
                AtlasTextures = atlasTextures,
                Sprites = sprites
            };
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

        public static string ExportAtlasJson(SpriteAtlas atlas, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(atlas);
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var doc = ExtractAtlas(atlas);
            string json = SerializeToJson(doc, indented);
            File.WriteAllText(fullPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return fullPath;
        }

        public static string ExportSpriteJson(Sprite sprite, string outputPath, bool indented = true)
        {
            ArgumentNullException.ThrowIfNull(sprite);
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var descriptor = ExtractSprite(sprite);
            string json = SerializeToJson(descriptor, indented);
            File.WriteAllText(fullPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return fullPath;
        }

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
