#nullable enable
using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AssetStudio
{
    /// <summary>
    /// Formal fidelity classification for an intermediate material, property, or texture binding.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MaterialFidelityLevel
    {
        Faithful = 0,
        Approximate = 1,
        Unsupported = 2
    }

    /// <summary>
    /// Target Unity render pipeline profile inferred for a material and its shader.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MaterialPipelineProfile
    {
        BuiltIn = 0,
        Urp = 1,
        Hdrp = 2,
        Custom = 3,
        Unknown = 4
    }

    /// <summary>
    /// Serialized value kind of a Unity material property.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MaterialPropertyValueKind
    {
        Texture = 0,
        Color = 1,
        Float = 2,
        Int = 3,
        Vector = 4,
        Unknown = 5
    }

    /// <summary>
    /// Dimensionality / asset kind of a bound Unity texture.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum MaterialTextureKind
    {
        Texture2D = 0,
        Texture2DArray = 1,
        Cubemap = 2,
        Texture3D = 3,
        Unknown = 4
    }

    /// <summary>
    /// Complete, renderer-agnostic snapshot of a material's effective shader pipeline render state
    /// (blend, depth, culling, color mask, stencil, render queue, render type, and active keywords).
    /// </summary>
    public sealed class ShaderRenderState
    {
        public string BlendSrc { get; init; } = "One";
        public string BlendDst { get; init; } = "Zero";
        public string BlendSrcAlpha { get; init; } = "One";
        public string BlendDstAlpha { get; init; } = "Zero";
        public string BlendOp { get; init; } = "Add";
        public string BlendOpAlpha { get; init; } = "Add";
        public bool IsBlendEnabled { get; init; }
        public bool AlphaToMask { get; init; }

        public bool ZWrite { get; init; } = true;
        public string ZTest { get; init; } = "LEqual";
        public bool ZClip { get; init; } = true;
        public string CullMode { get; init; } = "Back";
        public float OffsetFactor { get; init; }
        public int OffsetUnits { get; init; }
        public int ColorMask { get; init; } = 15;

        public int StencilRef { get; init; }
        public int StencilReadMask { get; init; } = 255;
        public int StencilWriteMask { get; init; } = 255;
        public string StencilComp { get; init; } = "Always";
        public string StencilPass { get; init; } = "Keep";
        public string StencilFail { get; init; } = "Keep";
        public string StencilZFail { get; init; } = "Keep";
        public bool HasActiveStencil { get; init; }

        public int RenderQueue { get; init; } = 2000;
        public string RenderType { get; init; } = "Opaque";
        public IReadOnlyList<string> ShaderKeywords { get; init; } = Array.Empty<string>();
        public bool IsTransparent { get; init; }
        public bool IsAlphaClipped { get; init; }
        public string StateSource { get; init; } = "Default";
    }

    /// <summary>
    /// Lossless record of a single material property (standard or unknown/custom).
    /// </summary>
    public sealed class MaterialPropertyRecord
    {
        public string Name { get; init; } = string.Empty;
        public MaterialPropertyValueKind ValueKind { get; init; } = MaterialPropertyValueKind.Unknown;
        public string FormattedValue { get; init; } = string.Empty;
        public float[] NumericValues { get; init; } = Array.Empty<float>();
        public string? MappedPbrSlot { get; init; }
        public MaterialFidelityLevel Fidelity { get; init; } = MaterialFidelityLevel.Unsupported;
        public bool IsUnknownProperty { get; init; }
        public string? Notes { get; init; }
    }

    /// <summary>
    /// Complete metadata for a texture binding slot on a material, including color space,
    /// normal-map swizzle, HDR status, mipmap count, dimensionality, and UV transform.
    /// </summary>
    public sealed class MaterialTextureSlotRecord
    {
        public string PropertyName { get; init; } = string.Empty;
        public string? MappedSlot { get; init; }
        public string TextureName { get; init; } = string.Empty;
        public string SourceFile { get; init; } = string.Empty;
        public long PathId { get; init; }
        public MaterialTextureKind TextureKind { get; init; } = MaterialTextureKind.Unknown;
        public string TextureFormatName { get; init; } = string.Empty;
        public int Width { get; init; }
        public int Height { get; init; }
        public int DepthOrSlices { get; init; } = 1;
        public bool IsLinear { get; init; }
        public bool IsSrgb { get; init; }
        public bool IsHdr { get; init; }
        public bool IsNormalMap { get; init; }
        public string SwizzleHint { get; init; } = "None";
        public int MipCount { get; init; }
        public float[] Scale { get; init; } = new[] { 1f, 1f };
        public float[] Offset { get; init; } = new[] { 0f, 0f };
        public int UvChannel { get; init; }
        public MaterialSamplerSettings? Sampler { get; init; }
        public MaterialFidelityLevel Fidelity { get; init; } = MaterialFidelityLevel.Unsupported;
        public bool IsUnknownSlot { get; init; }
        public string? Notes { get; init; }
    }

    /// <summary>
    /// Versioned, deterministic intermediate material representation usable across preview,
    /// inspection, glTF/FBX export, and Unity project reconstruction pipelines.
    /// </summary>
    public sealed class IntermediateMaterialDocument
    {
        public const int CurrentSchemaVersion = 1;

        private static readonly JsonSerializerOptions IndentedJsonOptions = CreateJsonOptions(writeIndented: true);
        private static readonly JsonSerializerOptions CompactJsonOptions = CreateJsonOptions(writeIndented: false);

        public int SchemaVersion { get; init; } = CurrentSchemaVersion;
        public string MaterialName { get; init; } = string.Empty;
        public string SourceFile { get; init; } = string.Empty;
        public long PathId { get; init; }
        public string ShaderName { get; init; } = string.Empty;
        public string ShaderSubFamily { get; init; } = string.Empty;
        public MaterialPipelineProfile PipelineProfile { get; init; } = MaterialPipelineProfile.Unknown;
        public MaterialFidelityLevel OverallFidelity { get; init; } = MaterialFidelityLevel.Unsupported;
        public ShaderRenderState RenderState { get; init; } = new();
        public IReadOnlyList<MaterialPropertyRecord> StandardProperties { get; init; } = Array.Empty<MaterialPropertyRecord>();
        public IReadOnlyList<MaterialPropertyRecord> UnknownProperties { get; init; } = Array.Empty<MaterialPropertyRecord>();
        public IReadOnlyList<MaterialTextureSlotRecord> TextureSlots { get; init; } = Array.Empty<MaterialTextureSlotRecord>();
        public IReadOnlyList<string> Diagnostics { get; init; } = Array.Empty<string>();
        public MaterialConversionDiagnostic? ConversionDiagnostic { get; init; }

        [JsonIgnore]
        public ReconstructedMaterial? Reconstructed { get; init; }

        /// <summary>
        /// Serializes this document to deterministic UTF-8 JSON with stable property ordering.
        /// </summary>
        public string ToDeterministicJson(bool indented = true)
        {
            return JsonSerializer.Serialize(this, indented ? IndentedJsonOptions : CompactJsonOptions);
        }

        private static JsonSerializerOptions CreateJsonOptions(bool writeIndented) => new()
        {
            WriteIndented = writeIndented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            NumberHandling = JsonNumberHandling.Strict,
            Converters = { new JsonStringEnumConverter() }
        };
    }
}
