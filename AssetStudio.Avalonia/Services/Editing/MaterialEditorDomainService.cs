#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Editing;
using UnityColor = AssetStudio.Color;

namespace AssetStudio.Avalonia.Services.Editing;

public sealed record MaterialShaderPropertyClassification(
    string? Description,
    bool IsInternal,
    bool IsStale);

public sealed record MaterialCatalogColorEntry(
    string PropertyName,
    UnityColor InitialColor,
    MaterialShaderPropertyClassification Classification);

public sealed record MaterialCatalogScalarEntry(
    string PropertyName,
    bool IsInt,
    float InitialFloat,
    int InitialInt,
    MaterialShaderPropertyClassification Classification);

public sealed record MaterialCatalogTextureEntry(
    string PropertyName,
    int FileId,
    long PathId,
    Vector2 Scale,
    Vector2 Offset,
    MaterialShaderPropertyClassification Classification);

public sealed record MaterialSnapshotCatalog(
    IReadOnlyList<MaterialCatalogColorEntry> Colors,
    IReadOnlyList<MaterialCatalogScalarEntry> Scalars,
    IReadOnlyList<MaterialCatalogTextureEntry> Textures,
    IReadOnlyList<string> Keywords,
    int InternalOrUnusedPropertyCount,
    bool DefaultShowEmptyTextureSlots);

public readonly record struct TextureSlotValidationResult(
    bool IsValid,
    int FileId,
    long PathId,
    float ScaleX,
    float ScaleY,
    float OffsetX,
    float OffsetY,
    string? ErrorMessage);

public readonly record struct RenderStateValidationResult(
    bool IsValid,
    int CustomRenderQueue,
    int ShaderFileId,
    long ShaderPathId,
    string? ErrorMessage);

public readonly record struct HydratedTextureChoiceFields(
    MaterialTextureChoice? MatchedChoice,
    string ResolvedTextureName,
    byte[]? ThumbnailPngBytes,
    string? DimensionsText,
    string? SourceFileLabel);

public sealed record MaterialEditorChangeSummary(
    int PendingChangeCount,
    bool HasMaterialPropertyChanges,
    bool HasPendingLocalImageReplacements,
    bool HasValidationErrors,
    string ValidationSummaryText,
    string SummaryText);

public sealed class MaterialEditorDomainService
{
    public const float MaxHdrChannel = 10f;
    public const int MaxVisiblePickerEntries = 200;
    public const int ReplacementThumbnailMaxDimension = 72;

    private static readonly HashSet<string> CommonNormalizedFloatProps = new(StringComparer.OrdinalIgnoreCase)
    {
        "_Metallic",
        "_Smoothness",
        "_Glossiness",
        "_GlossMapScale",
        "_Cutoff",
        "_BumpScale",
        "_OcclusionStrength",
        "_DetailNormalMapScale",
        "_Roughness",
        "_Alpha",
        "_Opacity",
        "_Parallax",
        "_SpecHighlights",
        "_GlossyReflections",
        "_WorkflowMode",
        "_Surface",
        "_Blend"
    };

    public static MaterialEditorDomainService Default { get; } = new();

    public MaterialEditorSnapshot CreateSnapshot(Material material, string? displayNameOverride = null)
    {
        ArgumentNullException.ThrowIfNull(material);

        var sheet = material.m_SavedProperties ?? new UnityPropertySheet();
        string name = !string.IsNullOrWhiteSpace(displayNameOverride)
            ? displayNameOverride.Trim()
            : (!string.IsNullOrWhiteSpace(material.m_Name) ? material.m_Name : $"Material #{material.m_PathID}");

        var colors = (sheet.m_Colors ?? Array.Empty<KeyValuePair<string, UnityColor>>()).ToArray();
        var floats = (sheet.m_Floats ?? Array.Empty<KeyValuePair<string, float>>()).ToArray();
        var ints = (sheet.m_Ints ?? Array.Empty<KeyValuePair<string, int>>()).ToArray();
        var textures = (sheet.m_TexEnvs ?? Array.Empty<KeyValuePair<string, UnityTexEnv>>())
            .Select(static kv => new MaterialEditorTextureSnapshot(
                kv.Key,
                kv.Value?.m_Texture?.m_FileID ?? 0,
                kv.Value?.m_Texture?.m_PathID ?? 0,
                kv.Value?.m_Scale ?? new Vector2(1f, 1f),
                kv.Value?.m_Offset ?? Vector2.Zero))
            .ToArray();
        var keywords = (material.m_ValidKeywords ?? Array.Empty<string>())
            .Where(static k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        string shaderName = string.Empty;
        ShaderPropertyMetadata? shaderMetadata = null;
        ShaderCompositeClassification? compositeClassification = null;
        try
        {
            var shader = ShaderPropertyMetadata.ResolveMaterialShader(material);
            if (shader != null)
            {
                shaderName = !string.IsNullOrWhiteSpace(shader.m_ParsedForm?.m_Name)
                    ? shader.m_ParsedForm.m_Name
                    : (shader.m_Name ?? string.Empty);
                shaderMetadata = ShaderPropertyMetadata.GetOrCreate(shader);
                compositeClassification = shaderMetadata?.ClassifyComposite(material);
            }
        }
        catch
        {
            shaderName = string.Empty;
            shaderMetadata = null;
            compositeClassification = null;
        }

        return new MaterialEditorSnapshot(
            MaterialName: name,
            PathId: material.m_PathID,
            Colors: colors,
            Floats: floats,
            Ints: ints,
            Textures: textures,
            ValidKeywords: keywords,
            ShaderFileId: material.m_Shader?.m_FileID ?? 0,
            ShaderPathId: material.m_Shader?.m_PathID ?? 0,
            CustomRenderQueue: material.m_CustomRenderQueue,
            EnableInstancingVariants: material.m_EnableInstancingVariants,
            DoubleSidedGI: material.m_DoubleSidedGI,
            ShaderName: shaderName,
            ShaderMetadata: shaderMetadata,
            CompositeClassification: compositeClassification);
    }

    public MaterialShaderPropertyClassification ClassifyValueProperty(
        ShaderPropertyMetadata? shaderMetadata,
        string propertyName)
    {
        ShaderPropertyDescriptor? desc = null;
        bool hasDesc = shaderMetadata != null && shaderMetadata.TryGetDescriptor(propertyName, out desc) && desc != null;
        bool isInternal = hasDesc && desc!.IsHiddenInInspector;
        bool isStale = shaderMetadata != null && shaderMetadata.IsStaleUndeclaredProperty(propertyName);
        return new MaterialShaderPropertyClassification(
            Description: hasDesc ? desc!.Description : null,
            IsInternal: isInternal,
            IsStale: isStale);
    }

    public MaterialShaderPropertyClassification ClassifyTextureSlot(
        ShaderPropertyMetadata? shaderMetadata,
        string propertyName)
    {
        ShaderPropertyDescriptor? desc = null;
        bool hasDesc = shaderMetadata != null && shaderMetadata.TryGetDescriptor(propertyName, out desc) && desc != null;
        bool isInternal = (hasDesc && (desc!.IsNonModifiableTexture || desc.IsHiddenInInspector || desc.IsPerRendererData))
            || ShaderPropertyMetadata.IsGeneratedInternalPropertyName(propertyName);
        bool isStale = shaderMetadata != null && shaderMetadata.IsStaleUndeclaredProperty(propertyName);
        return new MaterialShaderPropertyClassification(
            Description: hasDesc ? desc!.Description : null,
            IsInternal: isInternal,
            IsStale: isStale);
    }

    public MaterialSnapshotCatalog BuildSnapshotCatalog(MaterialEditorSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var shaderMeta = snapshot.ShaderMetadata;
        int internalOrUnusedCount = 0;

        var colors = new List<MaterialCatalogColorEntry>(snapshot.Colors.Count);
        foreach (var kv in snapshot.Colors)
        {
            var classification = ClassifyValueProperty(shaderMeta, kv.Key);
            if (classification.IsInternal || classification.IsStale)
            {
                internalOrUnusedCount++;
            }
            colors.Add(new MaterialCatalogColorEntry(kv.Key, kv.Value, classification));
        }

        var scalars = new List<MaterialCatalogScalarEntry>(snapshot.Floats.Count + snapshot.Ints.Count);
        foreach (var kv in snapshot.Floats)
        {
            var classification = ClassifyValueProperty(shaderMeta, kv.Key);
            if (classification.IsInternal || classification.IsStale)
            {
                internalOrUnusedCount++;
            }
            scalars.Add(new MaterialCatalogScalarEntry(kv.Key, IsInt: false, InitialFloat: kv.Value, InitialInt: 0, classification));
        }
        foreach (var kv in snapshot.Ints)
        {
            var classification = ClassifyValueProperty(shaderMeta, kv.Key);
            if (classification.IsInternal || classification.IsStale)
            {
                internalOrUnusedCount++;
            }
            scalars.Add(new MaterialCatalogScalarEntry(kv.Key, IsInt: true, InitialFloat: 0f, InitialInt: kv.Value, classification));
        }

        var textures = new List<MaterialCatalogTextureEntry>(snapshot.Textures.Count);
        bool hasVisibleAssignedSlot = false;
        foreach (var tex in snapshot.Textures)
        {
            var classification = ClassifyTextureSlot(shaderMeta, tex.PropertyName);
            if (classification.IsInternal || classification.IsStale)
            {
                internalOrUnusedCount++;
            }
            else if (tex.FileId != 0 || tex.PathId != 0)
            {
                hasVisibleAssignedSlot = true;
            }
            textures.Add(new MaterialCatalogTextureEntry(
                tex.PropertyName,
                tex.FileId,
                tex.PathId,
                tex.Scale,
                tex.Offset,
                classification));
        }

        return new MaterialSnapshotCatalog(
            Colors: colors,
            Scalars: scalars,
            Textures: textures,
            Keywords: snapshot.ValidKeywords,
            InternalOrUnusedPropertyCount: internalOrUnusedCount,
            DefaultShowEmptyTextureSlots: !hasVisibleAssignedSlot);
    }

    public string FormatPropertyDisplayLabel(string propertyName, string shaderDescription)
    {
        return !string.IsNullOrWhiteSpace(shaderDescription)
            && !string.Equals(shaderDescription, propertyName, StringComparison.OrdinalIgnoreCase)
                ? $"{shaderDescription} ({propertyName})"
                : propertyName;
    }

    public string FormatPropertyStatusBadge(
        bool isRemoved,
        bool isAdded,
        bool isModified,
        bool isInternal,
        bool isStale,
        bool hasLocalReplacementImage = false)
    {
        if (isRemoved)
        {
            return isAdded ? "Discarded" : "Removed";
        }
        if (hasLocalReplacementImage)
        {
            return "Local Image";
        }
        if (isAdded)
        {
            return "Added";
        }
        if (isModified)
        {
            return "Modified";
        }
        if (isInternal)
        {
            return "Internal";
        }
        if (isStale)
        {
            return "Unused";
        }
        return string.Empty;
    }

    public string FormatTextureChoiceCompactSubtitle(
        string? sourceFileLabel,
        string? dimensionsText,
        string idSummary)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(sourceFileLabel))
        {
            parts.Add(sourceFileLabel.Trim());
        }
        if (!string.IsNullOrWhiteSpace(dimensionsText))
        {
            parts.Add(dimensionsText.Trim());
        }
        parts.Add(idSummary);
        return string.Join(" · ", parts);
    }

    public bool TryParseColorChannel(string text, out float value)
    {
        if (float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && float.IsFinite(value)
            && value >= 0f
            && value <= MaxHdrChannel)
        {
            return true;
        }

        value = 0f;
        return false;
    }

    public bool TryParseColorHex(string text, out float r, out float g, out float b, out float a)
    {
        r = g = b = 0f;
        a = 1f;
        string trimmed = text.Trim();
        if (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length != 6 && trimmed.Length != 8)
        {
            return false;
        }

        if (!byte.TryParse(trimmed.AsSpan(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte rb)
            || !byte.TryParse(trimmed.AsSpan(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte gb)
            || !byte.TryParse(trimmed.AsSpan(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte bb))
        {
            return false;
        }

        byte ab = 255;
        if (trimmed.Length == 8
            && !byte.TryParse(trimmed.AsSpan(6, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ab))
        {
            return false;
        }

        r = rb / 255f;
        g = gb / 255f;
        b = bb / 255f;
        a = ab / 255f;
        return true;
    }

    public UnityColor ClampColor(UnityColor c) => new(
        ClampColorChannel(c.R),
        ClampColorChannel(c.G),
        ClampColorChannel(c.B),
        ClampColorChannel(c.A));

    public float ClampColorChannel(float value) =>
        float.IsFinite(value) ? Math.Clamp(value, 0f, MaxHdrChannel) : 0f;

    public byte ChannelToByte(float channel) =>
        (byte)Math.Clamp((int)Math.Round(Math.Clamp(channel, 0f, 1f) * 255f, MidpointRounding.AwayFromZero), 0, 255);

    public PreviewRgbaColor ToPreviewColor(float r, float g, float b, float a) =>
        new(ChannelToByte(a), ChannelToByte(r), ChannelToByte(g), ChannelToByte(b));

    public string FormatColorHex(float r, float g, float b, float a) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"#{ChannelToByte(r):X2}{ChannelToByte(g):X2}{ChannelToByte(b):X2}{ChannelToByte(a):X2}");

    public string FormatCompactFloat(float value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);

    public string FormatInvalidColorChannelError(string propertyName, string channelLabel) =>
        $"Color '{propertyName}' channel {channelLabel}: expected finite number in [0, 10].";

    public string FormatInvalidColorHexError(string propertyName, string hexText) =>
        $"Color '{propertyName}': invalid hex '{hexText}' (expected #RRGGBB or #RRGGBBAA).";

    public string? ValidateColorTextFields(
        string propertyName,
        string rText,
        string gText,
        string bText,
        string aText,
        string hexText)
    {
        if (!TryParseColorChannel(rText, out _))
        {
            return FormatInvalidColorChannelError(propertyName, "R");
        }
        if (!TryParseColorChannel(gText, out _))
        {
            return FormatInvalidColorChannelError(propertyName, "G");
        }
        if (!TryParseColorChannel(bText, out _))
        {
            return FormatInvalidColorChannelError(propertyName, "B");
        }
        if (!TryParseColorChannel(aText, out _))
        {
            return FormatInvalidColorChannelError(propertyName, "A");
        }
        if (!TryParseColorHex(hexText, out _, out _, out _, out _))
        {
            return FormatInvalidColorHexError(propertyName, hexText);
        }

        return null;
    }

    public float SanitizeFiniteFloat(float value) =>
        float.IsFinite(value) ? value : 0f;

    public bool TryParseFiniteFloat(string text, out float value)
    {
        if (float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            && float.IsFinite(value))
        {
            return true;
        }

        value = 0f;
        return false;
    }

    public bool FloatBitEqual(float a, float b) =>
        BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

    public bool ShouldShowNormalizedSlider(string propertyName, float initialValue) =>
        (initialValue >= 0f && initialValue <= 1f) || CommonNormalizedFloatProps.Contains(propertyName);

    public bool TryValidateScalarText(
        string propertyName,
        bool isInt,
        string valueText,
        out int parsedInt,
        out float parsedFloat,
        out string? validationError)
    {
        parsedInt = 0;
        parsedFloat = 0f;
        string trimmed = valueText.Trim();

        if (isInt)
        {
            if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt))
            {
                validationError = null;
                return true;
            }

            validationError = $"Int '{propertyName}': invalid 32-bit integer '{valueText}'.";
            return false;
        }

        if (float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedFloat)
            && float.IsFinite(parsedFloat))
        {
            validationError = null;
            return true;
        }

        parsedFloat = 0f;
        validationError = $"Float '{propertyName}': invalid finite number '{valueText}'.";
        return false;
    }

    public MaterialTextureChoice? FindMatchingTextureChoice(
        IReadOnlyList<MaterialTextureChoice> availableTextures,
        int fileId,
        long pathId)
    {
        if (pathId == 0 && fileId == 0)
        {
            return null;
        }

        for (int i = 0; i < availableTextures.Count; i++)
        {
            var choice = availableTextures[i];
            if (choice.FileId == fileId && choice.PathId == pathId)
            {
                return choice;
            }
        }

        return null;
    }

    public string ComputeResolvedTextureName(int fileId, long pathId, MaterialTextureChoice? matched)
    {
        if (matched != null)
        {
            return matched.DisplayName;
        }

        if (fileId == 0 && pathId == 0)
        {
            return "None (empty slot)";
        }

        return string.Create(CultureInfo.InvariantCulture, $"Custom PPtr (FileID {fileId}, PathID {pathId})");
    }

    public bool MatchesTexturePickerQuery(MaterialTextureChoice choice, string query)
    {
        if (choice.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(choice.SourceFileLabel)
            && choice.SourceFileLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (!string.IsNullOrWhiteSpace(choice.SerializedFileName)
            && choice.SerializedFileName.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (choice.PathId.ToString(CultureInfo.InvariantCulture).Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (choice.FileId.ToString(CultureInfo.InvariantCulture).Equals(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public List<MaterialTextureChoice> FilterTexturePickerChoices(
        IReadOnlyList<MaterialTextureChoice> availableTextures,
        string searchText,
        int maxVisible = MaxVisiblePickerEntries)
    {
        int capacity = Math.Min(availableTextures.Count, Math.Max(0, maxVisible));
        var results = new List<MaterialTextureChoice>(capacity);
        string query = (searchText ?? string.Empty).Trim();

        for (int i = 0; i < availableTextures.Count && results.Count < maxVisible; i++)
        {
            var choice = availableTextures[i];
            if (query.Length > 0 && !MatchesTexturePickerQuery(choice, query))
            {
                continue;
            }

            results.Add(choice);
        }

        return results;
    }

    public HydratedTextureChoiceFields ResolveSelectionFromIdTexts(
        IReadOnlyList<MaterialTextureChoice> availableTextures,
        string fileIdText,
        string pathIdText)
    {
        if (int.TryParse(fileIdText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fId)
            && long.TryParse(pathIdText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long pId))
        {
            var matched = FindMatchingTextureChoice(availableTextures, fId, pId);
            return new HydratedTextureChoiceFields(
                MatchedChoice: matched,
                ResolvedTextureName: ComputeResolvedTextureName(fId, pId, matched),
                ThumbnailPngBytes: matched?.ThumbnailPngBytes,
                DimensionsText: matched?.DimensionsText,
                SourceFileLabel: matched?.SourceFileLabel);
        }

        return new HydratedTextureChoiceFields(
            MatchedChoice: null,
            ResolvedTextureName: "(Invalid PPtr)",
            ThumbnailPngBytes: null,
            DimensionsText: null,
            SourceFileLabel: null);
    }

    public TextureSlotValidationResult ValidateTextureSlotFields(
        string propertyName,
        string fileIdText,
        string pathIdText,
        string scaleXText,
        string scaleYText,
        string offsetXText,
        string offsetYText)
    {
        var inv = CultureInfo.InvariantCulture;
        if (!int.TryParse(fileIdText.Trim(), NumberStyles.Integer, inv, out int fId) || fId < 0)
        {
            return new TextureSlotValidationResult(
                false, 0, 0, 0, 0, 0, 0,
                $"Texture '{propertyName}': FileID must be a non-negative 32-bit integer.");
        }
        if (!long.TryParse(pathIdText.Trim(), NumberStyles.Integer, inv, out long pId))
        {
            return new TextureSlotValidationResult(
                false, 0, 0, 0, 0, 0, 0,
                $"Texture '{propertyName}': PathID must be a 64-bit integer.");
        }
        if (!TryParseFiniteFloat(scaleXText, out float sx))
        {
            return new TextureSlotValidationResult(
                false, 0, 0, 0, 0, 0, 0,
                $"Texture '{propertyName}': Scale X must be a finite number.");
        }
        if (!TryParseFiniteFloat(scaleYText, out float sy))
        {
            return new TextureSlotValidationResult(
                false, 0, 0, 0, 0, 0, 0,
                $"Texture '{propertyName}': Scale Y must be a finite number.");
        }
        if (!TryParseFiniteFloat(offsetXText, out float ox))
        {
            return new TextureSlotValidationResult(
                false, 0, 0, 0, 0, 0, 0,
                $"Texture '{propertyName}': Offset X must be a finite number.");
        }
        if (!TryParseFiniteFloat(offsetYText, out float oy))
        {
            return new TextureSlotValidationResult(
                false, 0, 0, 0, 0, 0, 0,
                $"Texture '{propertyName}': Offset Y must be a finite number.");
        }

        return new TextureSlotValidationResult(true, fId, pId, sx, sy, ox, oy, null);
    }

    public string FormatTextureDimensions(int width, int height) =>
        string.Create(CultureInfo.InvariantCulture, $"{width}×{height}");

    public string FormatTextureMetadataSummary(
        bool isAssigned,
        string sourceFileDisplay,
        string dimensionsDisplay,
        int fileId,
        long pathId)
    {
        if (!isAssigned)
        {
            return "Empty texture slot";
        }

        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(sourceFileDisplay))
        {
            parts.Add(sourceFileDisplay);
        }
        if (!string.IsNullOrWhiteSpace(dimensionsDisplay))
        {
            parts.Add(dimensionsDisplay);
        }
        if (parts.Count == 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"FileID {fileId} · PathID {pathId}"));
        }
        return string.Join(" · ", parts);
    }

    public string FormatLocalReplacementSummary(string? pendingLocalImagePath, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(pendingLocalImagePath))
        {
            return string.Empty;
        }

        string fileName = Path.GetFileName(pendingLocalImagePath) ?? pendingLocalImagePath;
        return width > 0 && height > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Local: {fileName} ({width}×{height})")
            : $"Local: {fileName}";
    }

    public MaterialTexturePatch? BuildTexturePatchIfChanged(
        string propertyName,
        bool isRemoved,
        bool hasValidationError,
        bool isAdded,
        int originalFileId,
        long originalPathId,
        Vector2 originalScale,
        Vector2 originalOffset,
        int currentFileId,
        long currentPathId,
        Vector2 currentScale,
        Vector2 currentOffset)
    {
        if (isRemoved || hasValidationError)
        {
            return null;
        }

        if (isAdded)
        {
            return new MaterialTexturePatch(
                propertyName,
                FileId: currentFileId,
                PathId: currentPathId,
                Scale: currentScale,
                Offset: currentOffset);
        }

        bool fileChanged = currentFileId != originalFileId;
        bool pathChanged = currentPathId != originalPathId;
        bool scaleChanged = !FloatBitEqual(currentScale.X, originalScale.X)
            || !FloatBitEqual(currentScale.Y, originalScale.Y);
        bool offsetChanged = !FloatBitEqual(currentOffset.X, originalOffset.X)
            || !FloatBitEqual(currentOffset.Y, originalOffset.Y);

        if (!fileChanged && !pathChanged && !scaleChanged && !offsetChanged)
        {
            return null;
        }

        return new MaterialTexturePatch(
            propertyName,
            FileId: (fileChanged || pathChanged) ? currentFileId : null,
            PathId: (fileChanged || pathChanged) ? currentPathId : null,
            Scale: scaleChanged ? currentScale : null,
            Offset: offsetChanged ? currentOffset : null);
    }

    public bool TryMergeHydratedTextureChoice(
        IList<MaterialTextureChoice> availableTextures,
        int fileId,
        long pathId,
        byte[]? thumbnailPngBytes,
        string? dimensionsText,
        string? sourceFileLabel,
        string? displayName)
    {
        if (pathId == 0)
        {
            return false;
        }

        for (int i = 0; i < availableTextures.Count; i++)
        {
            var existing = availableTextures[i];
            if (existing.FileId == fileId && existing.PathId == pathId)
            {
                string nextDisplayName = !string.IsNullOrWhiteSpace(displayName)
                    && (existing.DisplayName.StartsWith("Texture2D #", StringComparison.Ordinal)
                        || existing.DisplayName.StartsWith("Custom PPtr", StringComparison.Ordinal))
                    ? displayName.Trim()
                    : existing.DisplayName;

                availableTextures[i] = existing with
                {
                    DisplayName = nextDisplayName,
                    ThumbnailPngBytes = thumbnailPngBytes is { Length: > 0 } ? thumbnailPngBytes : existing.ThumbnailPngBytes,
                    DimensionsText = !string.IsNullOrWhiteSpace(dimensionsText) ? dimensionsText.Trim() : existing.DimensionsText,
                    SourceFileLabel = !string.IsNullOrWhiteSpace(sourceFileLabel) ? sourceFileLabel.Trim() : existing.SourceFileLabel
                };
                return true;
            }
        }

        return false;
    }

    public void CoalesceHydratedMetadata(
        ref byte[]? hydratedThumbnailPng,
        ref string? hydratedDimensionsText,
        ref string? hydratedSourceFileLabel,
        byte[]? incomingThumbnailPng,
        string? incomingDimensionsText,
        string? incomingSourceFileLabel,
        MaterialTextureChoice? fallbackChoice)
    {
        if (incomingThumbnailPng is { Length: > 0 })
        {
            hydratedThumbnailPng = incomingThumbnailPng;
        }
        else if (hydratedThumbnailPng == null && fallbackChoice != null && fallbackChoice.ThumbnailPngBytes is { Length: > 0 })
        {
            hydratedThumbnailPng = fallbackChoice.ThumbnailPngBytes;
        }

        if (!string.IsNullOrWhiteSpace(incomingDimensionsText))
        {
            hydratedDimensionsText = incomingDimensionsText.Trim();
        }
        else if (string.IsNullOrWhiteSpace(hydratedDimensionsText) && fallbackChoice != null && !string.IsNullOrWhiteSpace(fallbackChoice.DimensionsText))
        {
            hydratedDimensionsText = fallbackChoice.DimensionsText;
        }

        if (!string.IsNullOrWhiteSpace(incomingSourceFileLabel))
        {
            hydratedSourceFileLabel = incomingSourceFileLabel.Trim();
        }
        else if (string.IsNullOrWhiteSpace(hydratedSourceFileLabel) && fallbackChoice != null && !string.IsNullOrWhiteSpace(fallbackChoice.SourceFileLabel))
        {
            hydratedSourceFileLabel = fallbackChoice.SourceFileLabel;
        }
    }

    public RenderStateValidationResult ValidateRenderStateFields(
        string customRenderQueueText,
        string shaderFileIdText,
        string shaderPathIdText)
    {
        var inv = CultureInfo.InvariantCulture;
        if (!int.TryParse(customRenderQueueText.Trim(), NumberStyles.Integer, inv, out int rq))
        {
            return new RenderStateValidationResult(false, 0, 0, 0, "Custom Render Queue must be a valid 32-bit integer.");
        }
        if (!int.TryParse(shaderFileIdText.Trim(), NumberStyles.Integer, inv, out int sf) || sf < 0)
        {
            return new RenderStateValidationResult(false, 0, 0, 0, "Shader FileID must be a non-negative 32-bit integer.");
        }
        if (!long.TryParse(shaderPathIdText.Trim(), NumberStyles.Integer, inv, out long sp))
        {
            return new RenderStateValidationResult(false, 0, 0, 0, "Shader PathID must be a valid 64-bit integer.");
        }

        return new RenderStateValidationResult(true, rq, sf, sp, null);
    }

    public bool CanAddPropertyName(string rawName, IEnumerable<string> existingNames)
    {
        string name = (rawName ?? string.Empty).Trim();
        return name.Length > 0
            && !existingNames.Any(existing => string.Equals(existing, name, StringComparison.Ordinal));
    }

    public bool TryParseNewScalar(
        string rawName,
        bool isInt,
        string rawValueText,
        IEnumerable<MaterialScalarRowViewModel> existingScalars,
        out string trimmedName,
        out int parsedInt,
        out float parsedFloat)
    {
        trimmedName = (rawName ?? string.Empty).Trim();
        parsedInt = 0;
        parsedFloat = 0f;

        if (trimmedName.Length == 0)
        {
            return false;
        }

        string candidateName = trimmedName;
        if (existingScalars.Any(r => r.IsInt == isInt && string.Equals(r.PropertyName, candidateName, StringComparison.Ordinal)))
        {
            return false;
        }

        string val = (rawValueText ?? string.Empty).Trim();
        if (isInt)
        {
            return int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedInt);
        }

        if (float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedFloat)
            && float.IsFinite(parsedFloat))
        {
            return true;
        }

        parsedFloat = 0f;
        return false;
    }

    public bool TryNormalizeKeywordForAdd(string rawKeyword, out string trimmedKeyword)
    {
        trimmedKeyword = (rawKeyword ?? string.Empty).Trim();
        return trimmedKeyword.Length > 0 && !trimmedKeyword.Any(char.IsWhiteSpace);
    }

    public bool IsValidSpecKeyword(string? keyword) =>
        !string.IsNullOrWhiteSpace(keyword) && !keyword.Any(char.IsWhiteSpace);

    public List<MaterialColorRowViewModel> FilterColors(
        IEnumerable<MaterialColorRowViewModel> colors,
        string searchText,
        bool showModifiedOnly,
        bool showInternalAndUnused)
    {
        string q = (searchText ?? string.Empty).Trim();
        var filtered = new List<MaterialColorRowViewModel>();

        foreach (var row in colors)
        {
            if (showModifiedOnly && !row.IsModified)
            {
                continue;
            }
            if (q.Length > 0)
            {
                if (!row.PropertyName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.ShaderDescription.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.HexText.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            else if (!showModifiedOnly && !showInternalAndUnused
                && (row.IsInternalShaderProperty || row.IsStaleProperty)
                && !row.IsModified)
            {
                continue;
            }

            filtered.Add(row);
        }

        return filtered;
    }

    public List<MaterialScalarRowViewModel> FilterScalars(
        IEnumerable<MaterialScalarRowViewModel> scalars,
        string searchText,
        bool showModifiedOnly,
        bool showInternalAndUnused)
    {
        string q = (searchText ?? string.Empty).Trim();
        var filtered = new List<MaterialScalarRowViewModel>();

        foreach (var row in scalars)
        {
            if (showModifiedOnly && !row.IsModified)
            {
                continue;
            }
            if (q.Length > 0)
            {
                if (!row.PropertyName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.ShaderDescription.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.TypeLabel.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.ValueText.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            else if (!showModifiedOnly && !showInternalAndUnused
                && (row.IsInternalShaderProperty || row.IsStaleProperty)
                && !row.IsModified)
            {
                continue;
            }

            filtered.Add(row);
        }

        return filtered;
    }

    public List<MaterialTextureRowViewModel> FilterAndPrioritizeTextures(
        IReadOnlyCollection<MaterialTextureRowViewModel> textures,
        string searchText,
        bool showModifiedOnly,
        bool showInternalAndUnused,
        bool showEmptyTextureSlots)
    {
        string q = (searchText ?? string.Empty).Trim();
        var prioritized = new List<MaterialTextureRowViewModel>(textures.Count);
        var secondary = new List<MaterialTextureRowViewModel>(textures.Count);

        foreach (var row in textures)
        {
            if (showModifiedOnly && !row.IsModified)
            {
                continue;
            }

            if (q.Length > 0)
            {
                if (!row.PropertyName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.ShaderDescription.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.ResolvedTextureName.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.SourceFileDisplay.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.PathIdText.Contains(q, StringComparison.OrdinalIgnoreCase)
                    && !row.LocalReplacementSummary.Contains(q, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            else if (!showModifiedOnly)
            {
                if (!showInternalAndUnused && (row.IsInternalShaderSlot || row.IsStaleProperty) && !row.IsModified)
                {
                    continue;
                }
                if (!showEmptyTextureSlots && !row.IsAssigned && !row.IsModified)
                {
                    continue;
                }
            }

            if (row.IsAssigned || row.IsModified)
            {
                prioritized.Add(row);
            }
            else
            {
                secondary.Add(row);
            }
        }

        prioritized.AddRange(secondary);
        return prioritized;
    }

    public List<MaterialKeywordRowViewModel> FilterKeywords(
        IEnumerable<MaterialKeywordRowViewModel> keywords,
        string searchText,
        bool showModifiedOnly)
    {
        string q = (searchText ?? string.Empty).Trim();
        var filtered = new List<MaterialKeywordRowViewModel>();

        foreach (var row in keywords)
        {
            if (showModifiedOnly && !row.IsModified)
            {
                continue;
            }
            if (q.Length > 0 && !row.Keyword.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            filtered.Add(row);
        }

        return filtered;
    }

    public (int AssignedCount, int EmptyCount) CountTextureSlots(IEnumerable<MaterialTextureRowViewModel> textures)
    {
        int assigned = 0;
        int empty = 0;
        foreach (var row in textures)
        {
            if (row.IsAssigned)
            {
                assigned++;
            }
            else
            {
                empty++;
            }
        }
        return (assigned, empty);
    }

    public IReadOnlyList<MaterialPendingLocalTextureEdit> CollectPendingLocalTextureReplacements(
        IEnumerable<MaterialTextureRowViewModel> textures)
    {
        var list = new List<MaterialPendingLocalTextureEdit>();
        foreach (var row in textures)
        {
            if (row.IsRemoved || !row.HasLocalReplacementImage || row.HasValidationError)
            {
                continue;
            }

            list.Add(new MaterialPendingLocalTextureEdit(
                SlotPropertyName: row.PropertyName,
                TargetFileId: row.CurrentFileId,
                TargetPathId: row.CurrentPathId,
                TargetTextureName: row.ResolvedTextureName,
                TargetSerializedFileName: row.TargetSerializedFileName,
                TargetSourceDiskPath: row.TargetSourceDiskPath,
                LocalImageFilePath: row.PendingLocalImagePath!,
                ImageWidth: row.LocalReplacementWidth,
                ImageHeight: row.LocalReplacementHeight));
        }

        return list;
    }

    public (
        Dictionary<string, UnityColor> Colors,
        Dictionary<string, float> Floats,
        Dictionary<string, UnityTexEnv> TexEnvs,
        HashSet<string> Keywords,
        int RenderQueue) BuildMergedLiveMaterialState(
        IReadOnlyCollection<MaterialColorRowViewModel> colors,
        IReadOnlyCollection<MaterialScalarRowViewModel> scalars,
        IReadOnlyCollection<MaterialTextureRowViewModel> textures,
        IEnumerable<MaterialKeywordRowViewModel> keywords,
        int customRenderQueue,
        SerializedFile? sourceFile = null)
    {
        var colorMap = new Dictionary<string, UnityColor>(colors.Count, StringComparer.Ordinal);
        foreach (var row in colors)
        {
            if (!row.IsRemoved)
            {
                colorMap[row.PropertyName] = row.ToUnityColor();
            }
        }

        var floatMap = new Dictionary<string, float>(scalars.Count, StringComparer.Ordinal);
        foreach (var row in scalars)
        {
            if (!row.IsRemoved)
            {
                floatMap[row.PropertyName] = row.IsInt ? row.CurrentIntValue : row.CurrentFloatValue;
            }
        }

        var texEnvMap = new Dictionary<string, UnityTexEnv>(textures.Count, StringComparer.Ordinal);
        foreach (var row in textures)
        {
            if (!row.IsRemoved)
            {
                var pptr = new PPtr<Texture>(row.CurrentFileId, row.CurrentPathId, sourceFile!);
                texEnvMap[row.PropertyName] = new UnityTexEnv(pptr, row.CurrentScale, row.CurrentOffset);
            }
        }

        var keywordSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var kw in keywords)
        {
            if (kw.IsEnabled)
            {
                keywordSet.Add(kw.Keyword);
            }
        }

        return (colorMap, floatMap, texEnvMap, keywordSet, customRenderQueue);
    }

    public MaterialEditSpec? BuildEditSpec(
        MaterialEditorSnapshot snapshot,
        IEnumerable<MaterialColorRowViewModel> colors,
        IEnumerable<MaterialScalarRowViewModel> scalars,
        IEnumerable<MaterialTextureRowViewModel> textures,
        IEnumerable<MaterialKeywordRowViewModel> keywords,
        int currentCustomRenderQueue,
        bool enableInstancingVariants,
        bool doubleSidedGI,
        int currentShaderFileId,
        long currentShaderPathId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        Dictionary<string, UnityColor>? colorPatches = null;
        Dictionary<string, float>? floatPatches = null;
        Dictionary<string, int>? intPatches = null;
        List<MaterialTexturePatch>? texturePatches = null;
        List<string>? removeProps = null;
        List<string>? addKeywords = null;
        List<string>? removeKeywords = null;

        foreach (var row in colors)
        {
            if (row.IsRemoved)
            {
                if (!row.IsAdded)
                {
                    (removeProps ??= new List<string>()).Add(row.PropertyName);
                }
            }
            else if (row.IsModified)
            {
                (colorPatches ??= new Dictionary<string, UnityColor>(StringComparer.Ordinal))[row.PropertyName] = row.ToUnityColor();
            }
        }

        foreach (var row in scalars)
        {
            if (row.IsRemoved)
            {
                if (!row.IsAdded)
                {
                    (removeProps ??= new List<string>()).Add(row.PropertyName);
                }
            }
            else if (row.IsModified)
            {
                if (row.IsInt)
                {
                    (intPatches ??= new Dictionary<string, int>(StringComparer.Ordinal))[row.PropertyName] = row.CurrentIntValue;
                }
                else
                {
                    (floatPatches ??= new Dictionary<string, float>(StringComparer.Ordinal))[row.PropertyName] = row.CurrentFloatValue;
                }
            }
        }

        foreach (var row in textures)
        {
            if (row.IsRemoved)
            {
                if (!row.IsAdded)
                {
                    (removeProps ??= new List<string>()).Add(row.PropertyName);
                }
            }
            else
            {
                var patch = row.BuildPatchIfChanged();
                if (patch != null)
                {
                    (texturePatches ??= new List<MaterialTexturePatch>()).Add(patch);
                }
            }
        }

        foreach (var kw in keywords)
        {
            if (kw.IsAdded && kw.IsEnabled)
            {
                (addKeywords ??= new List<string>()).Add(kw.Keyword);
            }
            else if (!kw.IsAdded && !kw.IsEnabled)
            {
                (removeKeywords ??= new List<string>()).Add(kw.Keyword);
            }
        }

        (int FileId, long PathId)? shaderPPtr =
            (currentShaderFileId != snapshot.ShaderFileId || currentShaderPathId != snapshot.ShaderPathId)
                ? (currentShaderFileId, currentShaderPathId)
                : null;

        int? customRenderQueue = currentCustomRenderQueue != snapshot.CustomRenderQueue
            ? currentCustomRenderQueue
            : null;

        bool? enableInstancing = enableInstancingVariants != snapshot.EnableInstancingVariants
            ? enableInstancingVariants
            : null;

        bool? doubleSidedGi = doubleSidedGI != snapshot.DoubleSidedGI
            ? doubleSidedGI
            : null;

        bool hasAny =
            (colorPatches is { Count: > 0 })
            || (floatPatches is { Count: > 0 })
            || (intPatches is { Count: > 0 })
            || (texturePatches is { Count: > 0 })
            || (removeProps is { Count: > 0 })
            || shaderPPtr.HasValue
            || customRenderQueue.HasValue
            || enableInstancing.HasValue
            || doubleSidedGi.HasValue
            || (addKeywords is { Count: > 0 })
            || (removeKeywords is { Count: > 0 });

        if (!hasAny)
        {
            return null;
        }

        return new MaterialEditSpec
        {
            Colors = colorPatches,
            Floats = floatPatches,
            Ints = intPatches,
            Textures = texturePatches,
            RemoveProperties = removeProps,
            ShaderPPtr = shaderPPtr,
            CustomRenderQueue = customRenderQueue,
            EnableInstancingVariants = enableInstancing,
            DoubleSidedGI = doubleSidedGi,
            AddValidKeywords = addKeywords,
            RemoveValidKeywords = removeKeywords
        };
    }

    public void ApplySpecToCollections(
        MaterialEditSpec spec,
        IList<MaterialColorRowViewModel> colors,
        IList<MaterialScalarRowViewModel> scalars,
        IList<MaterialTextureRowViewModel> textures,
        IList<MaterialKeywordRowViewModel> keywords,
        IReadOnlyList<MaterialTextureChoice> availableTextures,
        Action onRowChanged)
    {
        ArgumentNullException.ThrowIfNull(spec);

        if (spec.RemoveProperties != null)
        {
            var removedSet = new HashSet<string>(spec.RemoveProperties, StringComparer.Ordinal);
            foreach (var row in colors)
            {
                if (removedSet.Contains(row.PropertyName))
                {
                    row.IsRemoved = true;
                }
            }
            foreach (var row in scalars)
            {
                if (removedSet.Contains(row.PropertyName))
                {
                    row.IsRemoved = true;
                }
            }
            foreach (var row in textures)
            {
                if (removedSet.Contains(row.PropertyName))
                {
                    row.IsRemoved = true;
                }
            }
        }

        if (spec.Colors != null)
        {
            foreach (var kv in spec.Colors)
            {
                var existing = colors.FirstOrDefault(r => string.Equals(r.PropertyName, kv.Key, StringComparison.Ordinal));
                if (existing != null)
                {
                    existing.SetColor(kv.Value);
                }
                else
                {
                    colors.Add(new MaterialColorRowViewModel(
                        kv.Key,
                        kv.Value,
                        isAdded: true,
                        onRowChanged,
                        shaderDescription: null,
                        isInternalShaderProperty: false,
                        isStaleProperty: false,
                        domainService: this));
                }
            }
        }

        if (spec.Floats != null)
        {
            foreach (var kv in spec.Floats)
            {
                var existing = scalars.FirstOrDefault(r => !r.IsInt && string.Equals(r.PropertyName, kv.Key, StringComparison.Ordinal));
                if (existing != null)
                {
                    existing.SetFloatValue(kv.Value);
                }
                else
                {
                    scalars.Add(new MaterialScalarRowViewModel(
                        kv.Key,
                        kv.Value,
                        isAdded: true,
                        onRowChanged,
                        shaderDescription: null,
                        isInternalShaderProperty: false,
                        isStaleProperty: false,
                        domainService: this));
                }
            }
        }

        if (spec.Ints != null)
        {
            foreach (var kv in spec.Ints)
            {
                var existing = scalars.FirstOrDefault(r => r.IsInt && string.Equals(r.PropertyName, kv.Key, StringComparison.Ordinal));
                if (existing != null)
                {
                    existing.SetIntValue(kv.Value);
                }
                else
                {
                    scalars.Add(new MaterialScalarRowViewModel(
                        kv.Key,
                        kv.Value,
                        isAdded: true,
                        onRowChanged,
                        shaderDescription: null,
                        isInternalShaderProperty: false,
                        isStaleProperty: false,
                        domainService: this));
                }
            }
        }

        if (spec.Textures != null)
        {
            foreach (var texPatch in spec.Textures)
            {
                var existing = textures.FirstOrDefault(r => string.Equals(r.PropertyName, texPatch.PropertyName, StringComparison.Ordinal));
                if (existing != null)
                {
                    existing.ApplyPatch(texPatch);
                }
                else
                {
                    textures.Add(new MaterialTextureRowViewModel(
                        texPatch.PropertyName,
                        texPatch.FileId ?? 0,
                        texPatch.PathId ?? 0,
                        texPatch.Scale ?? new Vector2(1f, 1f),
                        texPatch.Offset ?? Vector2.Zero,
                        availableTextures,
                        isAdded: true,
                        onRowChanged,
                        shaderDescription: null,
                        isInternalShaderSlot: false,
                        isStaleProperty: false,
                        domainService: this));
                }
            }
        }

        if (spec.RemoveValidKeywords != null)
        {
            foreach (var kw in spec.RemoveValidKeywords)
            {
                var existing = keywords.FirstOrDefault(r => string.Equals(r.Keyword, kw, StringComparison.Ordinal));
                if (existing != null)
                {
                    existing.IsEnabled = false;
                }
            }
        }

        if (spec.AddValidKeywords != null)
        {
            foreach (var kw in spec.AddValidKeywords)
            {
                if (!IsValidSpecKeyword(kw))
                {
                    continue;
                }

                var existing = keywords.FirstOrDefault(r => string.Equals(r.Keyword, kw, StringComparison.Ordinal));
                if (existing != null)
                {
                    existing.IsEnabled = true;
                }
                else
                {
                    keywords.Add(new MaterialKeywordRowViewModel(kw, isAdded: true, onRowChanged));
                }
            }
        }
    }

    public MaterialEditorChangeSummary ComputeChangeSummary(
        MaterialEditorSnapshot snapshot,
        IEnumerable<MaterialColorRowViewModel> colors,
        IEnumerable<MaterialScalarRowViewModel> scalars,
        IEnumerable<MaterialTextureRowViewModel> textures,
        IEnumerable<MaterialKeywordRowViewModel> keywords,
        string? renderStateValidationError,
        int currentCustomRenderQueue,
        bool enableInstancingVariants,
        bool doubleSidedGI,
        int currentShaderFileId,
        long currentShaderPathId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        int changes = 0;
        int materialChanges = 0;
        int localImageChanges = 0;
        var errors = new List<string>();

        foreach (var row in colors)
        {
            if (row.IsModified)
            {
                changes++;
                materialChanges++;
            }
            if (row.HasValidationError)
            {
                errors.Add(row.ValidationError!);
            }
        }

        foreach (var row in scalars)
        {
            if (row.IsModified)
            {
                changes++;
                materialChanges++;
            }
            if (row.HasValidationError)
            {
                errors.Add(row.ValidationError!);
            }
        }

        foreach (var row in textures)
        {
            if (row.IsModified)
            {
                changes++;
            }
            if (!row.IsRemoved && row.HasLocalReplacementImage)
            {
                localImageChanges++;
            }
            if ((row.IsRemoved && !row.IsAdded) || row.BuildPatchIfChanged() != null)
            {
                materialChanges++;
            }
            if (row.HasValidationError)
            {
                errors.Add(row.ValidationError!);
            }
        }

        foreach (var kw in keywords)
        {
            if (kw.IsModified)
            {
                changes++;
                materialChanges++;
            }
        }

        if (!string.IsNullOrEmpty(renderStateValidationError))
        {
            errors.Add(renderStateValidationError);
        }
        else
        {
            if (currentCustomRenderQueue != snapshot.CustomRenderQueue) { changes++; materialChanges++; }
            if (enableInstancingVariants != snapshot.EnableInstancingVariants) { changes++; materialChanges++; }
            if (doubleSidedGI != snapshot.DoubleSidedGI) { changes++; materialChanges++; }
            if (currentShaderFileId != snapshot.ShaderFileId || currentShaderPathId != snapshot.ShaderPathId) { changes++; materialChanges++; }
        }

        bool hasValidationErrors = errors.Count > 0;
        string validationSummaryText = errors.Count == 0
            ? string.Empty
            : (errors.Count == 1
                ? errors[0]
                : string.Create(CultureInfo.InvariantCulture, $"{errors.Count} validation error(s) — first: {errors[0]}"));

        string summaryText;
        if (hasValidationErrors)
        {
            summaryText = validationSummaryText;
        }
        else if (changes == 0)
        {
            summaryText = "No pending changes — edit any property above.";
        }
        else if (localImageChanges > 0 && materialChanges > 0)
        {
            summaryText = string.Create(
                CultureInfo.InvariantCulture,
                $"{changes} pending change(s) ({localImageChanges} local image replacement(s)) — original files untouched");
        }
        else if (localImageChanges > 0)
        {
            summaryText = string.Create(
                CultureInfo.InvariantCulture,
                $"{localImageChanges} local image replacement(s) staged — original files untouched");
        }
        else
        {
            summaryText = string.Create(
                CultureInfo.InvariantCulture,
                $"{changes} pending change(s) — original file will not be modified");
        }

        return new MaterialEditorChangeSummary(
            PendingChangeCount: changes,
            HasMaterialPropertyChanges: materialChanges > 0,
            HasPendingLocalImageReplacements: localImageChanges > 0,
            HasValidationErrors: hasValidationErrors,
            ValidationSummaryText: validationSummaryText,
            SummaryText: summaryText);
    }

    public string FormatHeaderSubtitle(
        MaterialEditorSnapshot snapshot,
        int colorCount,
        int scalarCount,
        int assignedTextureCount,
        int totalTextureCount,
        int keywordCount)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        return !string.IsNullOrWhiteSpace(snapshot.ShaderName)
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{snapshot.ShaderName}  ·  PathID {snapshot.PathId}  ·  {colorCount}C / {scalarCount}S / {assignedTextureCount}/{totalTextureCount}T")
            : string.Create(
                CultureInfo.InvariantCulture,
                $"PathID {snapshot.PathId}  ·  {colorCount} color(s), {scalarCount} float/int(s), {totalTextureCount} texture slot(s), {keywordCount} keyword(s)");
    }

    public string FormatTextureSlotFilterSummary(
        int totalTextureCount,
        int filteredTextureCount,
        int assignedCount,
        int emptyCount,
        string searchText,
        bool showModifiedOnly,
        bool hasHiddenEmptySlots)
    {
        if (totalTextureCount == 0)
        {
            return "No texture slots on this material";
        }

        if (!string.IsNullOrWhiteSpace(searchText) || showModifiedOnly)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Showing {filteredTextureCount} of {totalTextureCount} slots");
        }

        if (hasHiddenEmptySlots)
        {
            return string.Create(
                CultureInfo.InvariantCulture,
                $"{assignedCount} assigned · {emptyCount} empty hidden");
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Showing all {totalTextureCount} slots ({assignedCount} assigned, {emptyCount} empty)");
    }

    public string FormatTexturesTabHeader(
        int totalTextureCount,
        int filteredTextureCount,
        int assignedCount,
        int emptyCount)
    {
        return totalTextureCount > 0 && assignedCount > 0 && emptyCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"Textures ({assignedCount}/{totalTextureCount})")
            : string.Create(CultureInfo.InvariantCulture, $"Textures ({filteredTextureCount})");
    }

    public MaterialEditSpec ParsePatchFromJsonFile(string jsonPath) =>
        EditPatchFiles.ParseMaterialEditSpecFromJsonFile(jsonPath);

    public string BuildDefaultPatchExportFileName(string materialName)
    {
        string safeName = AssetExportHelper.FixFileName(materialName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "material";
        }

        return $"{safeName}_patch.json";
    }

    public string ExportSpecToJsonFile(MaterialEditSpec spec, string jsonPath)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrWhiteSpace(jsonPath))
        {
            throw new ArgumentException("Export JSON path is required.", nameof(jsonPath));
        }

        string fullPath = Path.GetFullPath(jsonPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        using var stream = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

        writer.WriteStartObject();

        if (spec.Colors is { Count: > 0 })
        {
            writer.WritePropertyName("colors");
            writer.WriteStartObject();
            foreach (var kv in spec.Colors)
            {
                writer.WritePropertyName(kv.Key);
                writer.WriteStartArray();
                writer.WriteNumberValue(kv.Value.R);
                writer.WriteNumberValue(kv.Value.G);
                writer.WriteNumberValue(kv.Value.B);
                writer.WriteNumberValue(kv.Value.A);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }

        if (spec.Floats is { Count: > 0 })
        {
            writer.WritePropertyName("floats");
            writer.WriteStartObject();
            foreach (var kv in spec.Floats)
            {
                writer.WriteNumber(kv.Key, kv.Value);
            }
            writer.WriteEndObject();
        }

        if (spec.Ints is { Count: > 0 })
        {
            writer.WritePropertyName("ints");
            writer.WriteStartObject();
            foreach (var kv in spec.Ints)
            {
                writer.WriteNumber(kv.Key, kv.Value);
            }
            writer.WriteEndObject();
        }

        if (spec.Textures is { Count: > 0 })
        {
            writer.WritePropertyName("textures");
            writer.WriteStartObject();
            foreach (var tex in spec.Textures)
            {
                writer.WritePropertyName(tex.PropertyName);
                writer.WriteStartObject();
                if (tex.FileId.HasValue)
                {
                    writer.WriteNumber("fileId", tex.FileId.Value);
                }
                if (tex.PathId.HasValue)
                {
                    writer.WriteNumber("pathId", tex.PathId.Value);
                }
                if (tex.Scale.HasValue)
                {
                    writer.WritePropertyName("scale");
                    writer.WriteStartArray();
                    writer.WriteNumberValue(tex.Scale.Value.X);
                    writer.WriteNumberValue(tex.Scale.Value.Y);
                    writer.WriteEndArray();
                }
                if (tex.Offset.HasValue)
                {
                    writer.WritePropertyName("offset");
                    writer.WriteStartArray();
                    writer.WriteNumberValue(tex.Offset.Value.X);
                    writer.WriteNumberValue(tex.Offset.Value.Y);
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        if (spec.RemoveProperties is { Count: > 0 })
        {
            writer.WritePropertyName("removeProperties");
            writer.WriteStartArray();
            foreach (var prop in spec.RemoveProperties)
            {
                writer.WriteStringValue(prop);
            }
            writer.WriteEndArray();
        }

        if (spec.ShaderPPtr.HasValue)
        {
            writer.WritePropertyName("shader");
            writer.WriteStartObject();
            writer.WriteNumber("fileId", spec.ShaderPPtr.Value.FileId);
            writer.WriteNumber("pathId", spec.ShaderPPtr.Value.PathId);
            writer.WriteEndObject();
        }

        if (spec.CustomRenderQueue.HasValue)
        {
            writer.WriteNumber("customRenderQueue", spec.CustomRenderQueue.Value);
        }

        if (spec.EnableInstancingVariants.HasValue)
        {
            writer.WriteBoolean("enableInstancingVariants", spec.EnableInstancingVariants.Value);
        }

        if (spec.DoubleSidedGI.HasValue)
        {
            writer.WriteBoolean("doubleSidedGI", spec.DoubleSidedGI.Value);
        }

        if (spec.AddValidKeywords is { Count: > 0 })
        {
            writer.WritePropertyName("addValidKeywords");
            writer.WriteStartArray();
            foreach (var kw in spec.AddValidKeywords)
            {
                writer.WriteStringValue(kw);
            }
            writer.WriteEndArray();
        }

        if (spec.RemoveValidKeywords is { Count: > 0 })
        {
            writer.WritePropertyName("removeValidKeywords");
            writer.WriteStartArray();
            foreach (var kw in spec.RemoveValidKeywords)
            {
                writer.WriteStringValue(kw);
            }
            writer.WriteEndArray();
        }

        writer.WriteEndObject();
        writer.Flush();

        return fullPath;
    }

    public Task<(byte[]? ThumbnailPng, int Width, int Height)?> DecodeLocalReplacementThumbnailAsync(
        string filePath,
        int maxDimension = ReplacementThumbnailMaxDimension)
    {
        return Task.Run(() => ImageThumbnailHelper.DecodeLocalImageThumbnail(filePath, maxDimension));
    }
}
