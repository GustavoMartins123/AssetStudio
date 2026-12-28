#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio;

public enum UiCanvasRenderMode
{
    ScreenSpaceOverlay = 0,
    ScreenSpaceCamera = 1,
    WorldSpace = 2
}

public enum UiScaleMode
{
    ConstantPixelSize = 0,
    ScaleWithScreenSize = 1,
    ConstantPhysicalSize = 2
}

public enum UiGraphicKind
{
    Unknown = 0,
    Image = 1,
    RawImage = 2,
    LegacyText = 3,
    TextMeshPro = 4,
    Mask = 5
}

public readonly record struct UiRect(float X, float Y, float Width, float Height)
{
    [JsonIgnore]
    public float Right => X + Width;

    [JsonIgnore]
    public float Bottom => Y + Height;
}

public sealed class UiRectTransformData
{
    public Vector2 AnchorMin { get; set; } = new(0.5f, 0.5f);
    public Vector2 AnchorMax { get; set; } = new(0.5f, 0.5f);
    public Vector2 AnchoredPosition { get; set; } = Vector2.Zero;
    public Vector2 SizeDelta { get; set; } = new(100f, 100f);
    public Vector2 Pivot { get; set; } = new(0.5f, 0.5f);
    public Vector2 LocalScale { get; set; } = new(1f, 1f);
    public float LocalRotationZ { get; set; }
    public UiRect ComputedScreenRect { get; set; }
}

public sealed class UiCanvasSettings
{
    public UiCanvasRenderMode RenderMode { get; set; } = UiCanvasRenderMode.ScreenSpaceOverlay;
    public int CameraFileId { get; set; }
    public long CameraPathId { get; set; }
    public float PlaneDistance { get; set; } = 100f;
    public int SortingLayerId { get; set; }
    public int SortOrder { get; set; }
    public int TargetDisplay { get; set; }
    public bool PixelPerfect { get; set; }
    public bool OverrideSorting { get; set; }
    public int AdditionalShaderChannelsFlag { get; set; } = 25;
    public UiScaleMode ScaleMode { get; set; } = UiScaleMode.ConstantPixelSize;
    public float ReferenceResolutionX { get; set; } = 800f;
    public float ReferenceResolutionY { get; set; } = 600f;
    public float ScaleFactor { get; set; } = 1f;
    public UiScreenMatchMode ScreenMatchMode { get; set; } = UiScreenMatchMode.MatchWidthOrHeight;
    public float MatchWidthOrHeight { get; set; }
    public UiPhysicalUnit PhysicalUnit { get; set; } = UiPhysicalUnit.Points;
    public float FallbackScreenDpi { get; set; } = 96f;
    public float DefaultSpriteDpi { get; set; } = 96f;
    public float ScreenDpi { get; set; } = 96f;
    public float ReferencePixelsPerUnit { get; set; } = 100f;
}

public sealed class UiTextMeshProData
{
    public string Text { get; set; } = string.Empty;
    public float FontSize { get; set; } = 36f;
    public Color ColorRgba { get; set; } = new(1f, 1f, 1f, 1f);
    public string Alignment { get; set; } = "TopLeft";
    public bool EnableWordWrapping { get; set; } = true;
    public bool RichText { get; set; } = true;
    public string OverflowMode { get; set; } = "Overflow";
    public string? FontAssetName { get; set; }
    public long FontAssetPathId { get; set; }
    public bool IsTextMeshPro { get; set; } = true;
}

public sealed class UiGraphicData
{
    public UiGraphicKind GraphicKind { get; set; } = UiGraphicKind.Unknown;
    public Color ColorRgba { get; set; } = new(1f, 1f, 1f, 1f);
    public string? SpriteName { get; set; }
    public long SpritePathId { get; set; }
    public bool RaycastTarget { get; set; } = true;
    public bool PreserveAspect { get; set; }
}

public sealed class UiHierarchyNode
{
    public string Name { get; set; } = string.Empty;
    public long GameObjectPathId { get; set; }
    public UiRectTransformData RectTransform { get; set; } = new();
    public UiCanvasSettings? CanvasSettings { get; set; }
    public UiTextMeshProData? TextData { get; set; }
    public UiGraphicData? GraphicData { get; set; }
    public List<UiHierarchyNode> Children { get; set; } = new();
    public bool IsActive { get; set; } = true;
    public long DeterministicFileId { get; set; }

    [JsonIgnore]
    public bool HasCanvasRenderer { get; set; }

    [JsonIgnore]
    public bool HasButton { get; set; }

    [JsonIgnore]
    public string? SerializedFileName { get; set; }
}

public sealed class UiCanvasDocument
{
    private static readonly JsonSerializerOptions IndentedJsonOptions = CreateJsonOptions(indented: true);
    private static readonly JsonSerializerOptions CompactJsonOptions = CreateJsonOptions(indented: false);

    public int SchemaVersion { get; init; } = 1;
    public string RootName { get; set; } = string.Empty;
    public UiCanvasSettings CanvasSettings { get; set; } = new();
    public float PreviewViewportWidth { get; set; } = 1920f;
    public float PreviewViewportHeight { get; set; } = 1080f;
    public List<UiHierarchyNode> RootNodes { get; set; } = new();
    public int TotalNodeCount { get; set; }
    public int TextMeshProCount { get; set; }
    public List<string> Diagnostics { get; set; } = new();

    public string ToDeterministicJson(bool indented = true)
    {
        var options = indented ? IndentedJsonOptions : CompactJsonOptions;
        return JsonSerializer.Serialize(this, options).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static JsonSerializerOptions CreateJsonOptions(bool indented)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = indented,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.Converters.Add(new DeterministicFloatJsonConverter());
        options.Converters.Add(new DeterministicVector2JsonConverter());
        options.Converters.Add(new DeterministicColorJsonConverter());
        return options;
    }

    private static float NormalizeFloat(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value))
        {
            return 0f;
        }

        return value == 0f ? 0f : MathF.Round(value, 4, MidpointRounding.AwayFromZero);
    }

    private sealed class DeterministicFloatJsonConverter : JsonConverter<float>
    {
        public override float Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            return reader.GetSingle();
        }

        public override void Write(Utf8JsonWriter writer, float value, JsonSerializerOptions options)
        {
            writer.WriteNumberValue(NormalizeFloat(value));
        }
    }

    private sealed class DeterministicVector2JsonConverter : JsonConverter<Vector2>
    {
        public override Vector2 Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            float x = 0f;
            float y = 0f;
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException("Expected object for Vector2.");
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    return new Vector2(x, y);
                }

                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    var name = reader.GetString();
                    reader.Read();
                    if (string.Equals(name, "x", StringComparison.OrdinalIgnoreCase))
                    {
                        x = reader.GetSingle();
                    }
                    else if (string.Equals(name, "y", StringComparison.OrdinalIgnoreCase))
                    {
                        y = reader.GetSingle();
                    }
                }
            }

            return new Vector2(x, y);
        }

        public override void Write(Utf8JsonWriter writer, Vector2 value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteNumber("x", NormalizeFloat(value.X));
            writer.WriteNumber("y", NormalizeFloat(value.Y));
            writer.WriteEndObject();
        }
    }

    private sealed class DeterministicColorJsonConverter : JsonConverter<Color>
    {
        public override Color Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            float r = 1f;
            float g = 1f;
            float b = 1f;
            float a = 1f;
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw new JsonException("Expected object for Color.");
            }

            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    return new Color(r, g, b, a);
                }

                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    var name = reader.GetString();
                    reader.Read();
                    if (string.Equals(name, "r", StringComparison.OrdinalIgnoreCase))
                    {
                        r = reader.GetSingle();
                    }
                    else if (string.Equals(name, "g", StringComparison.OrdinalIgnoreCase))
                    {
                        g = reader.GetSingle();
                    }
                    else if (string.Equals(name, "b", StringComparison.OrdinalIgnoreCase))
                    {
                        b = reader.GetSingle();
                    }
                    else if (string.Equals(name, "a", StringComparison.OrdinalIgnoreCase))
                    {
                        a = reader.GetSingle();
                    }
                }
            }

            return new Color(r, g, b, a);
        }

        public override void Write(Utf8JsonWriter writer, Color value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteNumber("r", NormalizeFloat(value.R));
            writer.WriteNumber("g", NormalizeFloat(value.G));
            writer.WriteNumber("b", NormalizeFloat(value.B));
            writer.WriteNumber("a", NormalizeFloat(value.A));
            writer.WriteEndObject();
        }
    }
}
