#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;

namespace AssetStudio.Avalonia.Services.Preview;

public sealed record ReferencesFilterChipLabels(
    string AllLabel,
    string TexturesLabel,
    string MaterialsLabel,
    string MeshesLabel,
    string AnimationsLabel,
    string ObjectsLabel);

public sealed record ReferencesFilterProjection(
    IReadOnlyList<AssetReferenceItem> FilteredUsedBy,
    IReadOnlyList<AssetReferenceItem> FilteredUses,
    bool HasReferencedBy,
    bool HasReferences,
    bool HasNoReferences,
    string ReferencedByHeader,
    string ReferencesHeader,
    string HeaderSummary,
    ReferencesFilterChipLabels ChipLabels);

public sealed record PagedReferencesProjection(
    string ReferencedByHeader,
    string ReferencesHeader,
    string HeaderSummary,
    bool HasNoReferences,
    ReferencesFilterChipLabels ChipLabels);

public sealed record Il2CppAuditPresentation(
    string FormattedSource,
    string SummaryLine,
    string DiagnosticText);

public sealed record AssemblyFilterOptionsBuildResult(
    IReadOnlyList<AssemblyExplorerFilterOption> Options,
    AssemblyExplorerFilterOption? SelectedOption);

public sealed record AssemblyCatalogFilterProjection(
    IReadOnlyList<AssemblyTypeEntry> Items,
    string FilterSummary);

public sealed record ScriptSearchDisplayProjection(
    string DisplayCode,
    string MatchSummary);

public sealed record InspectorComponentsProjection(
    IReadOnlyList<GameObjectComponentInfo> FilteredComponents,
    string HeaderText);

public sealed record DialogueModeDisplayResult(
    bool ShowCards,
    bool UpdateTextContent,
    string TextContent);

public sealed record PreviewSurfaceVisibility(
    bool HasActivePreview,
    bool IsTextSurfaceVisible,
    bool IsImageSurfaceVisible,
    bool Is3DSurfaceVisible,
    bool IsMediaSurfaceVisible);

public sealed record PreviewSessionStatistics(
    PreviewSurfaceKind ActiveKind,
    int ActiveChannelCount,
    int TotalReferencedByCount,
    int TotalReferencesCount,
    int CandidateCount,
    int DialogueCardCount,
    int InspectorComponentCount,
    bool HasScriptSource,
    bool HasMonoBehaviourTree)
{
    public int TotalReferenceEdges => TotalReferencedByCount + TotalReferencesCount;

    public string SummaryLine => string.Create(
        CultureInfo.InvariantCulture,
        $"{ActiveKind} • Channels: {ActiveChannelCount}/4 • Refs: {TotalReferencedByCount:N0} in / {TotalReferencesCount:N0} out • Candidates: {CandidateCount:N0}");
}

/// <summary>
/// Pure Avalonia-free formatting, filtering, projection, hex-dump, tree/card/summary construction,
/// and preview statistics service backing <see cref="PreviewSessionViewModel"/>.
/// </summary>
public sealed class PreviewSessionFormattingService
{
    public const int DefaultMaxPreviewTextChars = 100_000;

    public static string TruncatePreviewText(
        string? text,
        string fallbackText = "",
        int maxChars = DefaultMaxPreviewTextChars)
    {
        if (text == null)
        {
            return fallbackText ?? string.Empty;
        }

        var limit = maxChars > 0 ? maxChars : DefaultMaxPreviewTextChars;
        if (text.Length > limit)
        {
            return text.Substring(0, limit) +
                $"{Environment.NewLine}...{Environment.NewLine}[Preview truncated: content is too large ({text.Length:N0} characters). Please export the asset to view full content]";
        }

        return text;
    }

    public static string FormatHexDump(ReadOnlySpan<byte> data, int maxBytes = 4096, int bytesPerRow = 16)
    {
        if (data.IsEmpty)
        {
            return "(empty)";
        }

        var rowWidth = Math.Clamp(bytesPerRow, 8, 32);
        var limit = maxBytes > 0 ? Math.Min(data.Length, maxBytes) : data.Length;
        var sb = new StringBuilder(limit * 4 + 128);

        for (var offset = 0; offset < limit; offset += rowWidth)
        {
            sb.Append(offset.ToString("X8", CultureInfo.InvariantCulture));
            sb.Append("  ");

            var rowEnd = Math.Min(offset + rowWidth, limit);
            for (var i = offset; i < offset + rowWidth; i++)
            {
                if (i < rowEnd)
                {
                    sb.Append(data[i].ToString("X2", CultureInfo.InvariantCulture));
                    sb.Append(' ');
                }
                else
                {
                    sb.Append("   ");
                }
            }

            sb.Append(" |");
            for (var i = offset; i < rowEnd; i++)
            {
                var b = data[i];
                sb.Append(b >= 0x20 && b <= 0x7E ? (char)b : '.');
            }

            sb.Append('|');
            if (rowEnd < limit)
            {
                sb.AppendLine();
            }
        }

        if (limit < data.Length)
        {
            sb.AppendLine();
            sb.Append(string.Create(
                CultureInfo.InvariantCulture,
                $"[Hex preview truncated: showing {limit:N0} of {data.Length:N0} bytes]"));
        }

        return sb.ToString();
    }

    public static string FormatChannelSummary(bool showRed, bool showGreen, bool showBlue, bool showAlpha)
    {
        if (!showRed && !showGreen && !showBlue && !showAlpha)
        {
            return "None";
        }

        if (showRed && showGreen && showBlue && showAlpha)
        {
            return "R G B A";
        }

        var parts = new List<string>(4);
        if (showRed) parts.Add("R");
        if (showGreen) parts.Add("G");
        if (showBlue) parts.Add("B");
        if (showAlpha) parts.Add("A");
        return string.Join(" ", parts);
    }

    public static PreviewChannelMask BuildChannelMask(bool red, bool green, bool blue, bool alpha)
    {
        var mask = PreviewChannelMask.None;
        if (red) mask |= PreviewChannelMask.Red;
        if (green) mask |= PreviewChannelMask.Green;
        if (blue) mask |= PreviewChannelMask.Blue;
        if (alpha) mask |= PreviewChannelMask.Alpha;
        return mask;
    }

    public static (bool Red, bool Green, bool Blue, bool Alpha) UnpackChannelMask(PreviewChannelMask mask)
    {
        var normalized = mask & PreviewChannelMask.All;
        return (
            (normalized & PreviewChannelMask.Red) != 0,
            (normalized & PreviewChannelMask.Green) != 0,
            (normalized & PreviewChannelMask.Blue) != 0,
            (normalized & PreviewChannelMask.Alpha) != 0);
    }

    public static PreviewSurfaceVisibility ComputeSurfaceVisibility(
        PreviewSurfaceKind kind,
        bool isDialogueCardsVisible,
        bool hasMonoBehaviourTree,
        bool isGameObjectInspectorVisible,
        bool isComputeShaderPreviewVisible)
    {
        var hasActive = kind != PreviewSurfaceKind.None;
        var isText = kind is PreviewSurfaceKind.Text
                or PreviewSurfaceKind.MonoBehaviour
                or PreviewSurfaceKind.AnimatorGraph
                or PreviewSurfaceKind.Prefab
            && !isDialogueCardsVisible
            && !hasMonoBehaviourTree
            && !isGameObjectInspectorVisible
            && !isComputeShaderPreviewVisible;
        var isImage = kind is PreviewSurfaceKind.Texture
            or PreviewSurfaceKind.Sprite
            or PreviewSurfaceKind.Font
            or PreviewSurfaceKind.Animation2D;
        var is3D = kind is PreviewSurfaceKind.Mesh3D
            or PreviewSurfaceKind.Animation3D
            or PreviewSurfaceKind.Avatar
            or PreviewSurfaceKind.Material;
        var isMedia = kind is PreviewSurfaceKind.Audio
            or PreviewSurfaceKind.Video;

        return new PreviewSurfaceVisibility(hasActive, isText, isImage, is3D, isMedia);
    }

    public static string FormatAssetTitle(AssetItem? asset, string fallbackTitle)
    {
        return asset != null
            ? $"{asset.DisplayType}: {asset.Name}"
            : fallbackTitle;
    }

    public static string FormatReferencesTargetTitle(ClassIDType targetType, string? targetName, string defaultTitle)
    {
        return !string.IsNullOrWhiteSpace(targetName)
            ? $"{AssetItem.GetCachedTypeString(targetType)}: {targetName}"
            : defaultTitle;
    }

    public static string FormatVisualTextureMetaLine(string? ownerMaterialName, string? resolutionText)
    {
        var hasMaterial = !string.IsNullOrWhiteSpace(ownerMaterialName);
        var hasResolution = !string.IsNullOrWhiteSpace(resolutionText);
        if (hasMaterial && hasResolution)
        {
            return $"{ownerMaterialName} • {resolutionText}";
        }

        if (hasMaterial)
        {
            return ownerMaterialName!;
        }

        return resolutionText ?? string.Empty;
    }

    public static string FormatVisualTextureTooltip(
        string textureName,
        string slotLabel,
        string? ownerMaterialName,
        string? resolutionText)
    {
        var sizeSuffix = !string.IsNullOrWhiteSpace(resolutionText)
            ? $"\nSize: {resolutionText}"
            : string.Empty;
        return !string.IsNullOrWhiteSpace(ownerMaterialName)
            ? $"{textureName}\nSlot: {slotLabel}\nMaterial: {ownerMaterialName}{sizeSuffix}"
            : $"{textureName}\nSlot: {slotLabel}{sizeSuffix}";
    }

    public static string FormatVisualReferencesHeader(
        int textureCount,
        string texturesSectionTitle,
        int outfitCount,
        string outfitsSectionTitle)
    {
        if (textureCount > 0 && outfitCount > 0)
        {
            return $"Visual Outfit & Textures ({textureCount} textures • {outfitCount} models)";
        }

        if (textureCount > 0)
        {
            return $"{texturesSectionTitle} ({textureCount})";
        }

        return $"{outfitsSectionTitle} ({outfitCount})";
    }

    public static ReferencesFilterChipLabels ComputeReferencesFilterChips(
        IReadOnlyList<AssetReferenceItem> referencedBy,
        IReadOnlyList<AssetReferenceItem> references)
    {
        var total = referencedBy.Count + references.Count;
        var textures = 0;
        var materials = 0;
        var meshes = 0;
        var animations = 0;
        var objects = 0;

        void Count(IReadOnlyList<AssetReferenceItem> list)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var type = list[i].AssetType;
                if (AssetVisualReferencesService.MatchesTypeFilter(type, ReferencesTypeFilter.Textures))
                {
                    textures++;
                }
                else if (AssetVisualReferencesService.MatchesTypeFilter(type, ReferencesTypeFilter.Materials))
                {
                    materials++;
                }
                else if (AssetVisualReferencesService.MatchesTypeFilter(type, ReferencesTypeFilter.Meshes))
                {
                    meshes++;
                }
                else if (AssetVisualReferencesService.MatchesTypeFilter(type, ReferencesTypeFilter.Animations))
                {
                    animations++;
                }
                else
                {
                    objects++;
                }
            }
        }

        Count(referencedBy);
        Count(references);

        return new ReferencesFilterChipLabels(
            AllLabel: $"All ({total})",
            TexturesLabel: $"Textures ({textures})",
            MaterialsLabel: $"Materials ({materials})",
            MeshesLabel: $"Meshes ({meshes})",
            AnimationsLabel: $"Animations ({animations})",
            ObjectsLabel: $"Objects ({objects})");
    }

    public static ReferencesFilterChipLabels ComputeReferencesFilterChips(
        int totalReferencedBy,
        int totalReferences,
        IReadOnlyDictionary<ClassIDType, int> typeCounts)
    {
        int Count(ReferencesTypeFilter filter)
        {
            var total = 0;
            foreach (var (kind, count) in typeCounts)
            {
                if (AssetVisualReferencesService.MatchesTypeFilter(kind, filter))
                {
                    total += count;
                }
            }

            return total;
        }

        return new ReferencesFilterChipLabels(
            AllLabel: $"All ({totalReferencedBy + totalReferences})",
            TexturesLabel: $"Textures ({Count(ReferencesTypeFilter.Textures)})",
            MaterialsLabel: $"Materials ({Count(ReferencesTypeFilter.Materials)})",
            MeshesLabel: $"Meshes ({Count(ReferencesTypeFilter.Meshes)})",
            AnimationsLabel: $"Animations ({Count(ReferencesTypeFilter.Animations)})",
            ObjectsLabel: $"Objects ({Count(ReferencesTypeFilter.Objects)})");
    }

    public static ReferencesFilterProjection BuildReferencesProjection(
        IReadOnlyList<AssetReferenceItem> allReferencedBy,
        IReadOnlyList<AssetReferenceItem> allReferences,
        string? filterText,
        ReferencesTypeFilter typeFilter,
        bool isLoading)
    {
        var chipLabels = ComputeReferencesFilterChips(allReferencedBy, allReferences);
        var filter = filterText?.Trim();
        var hasTextFilter = !string.IsNullOrEmpty(filter);
        var hasTypeFilter = typeFilter != ReferencesTypeFilter.All;
        var hasFilter = hasTextFilter || hasTypeFilter;

        List<AssetReferenceItem> filteredUsedBy;
        List<AssetReferenceItem> filteredUses;
        if (!hasFilter)
        {
            filteredUsedBy = allReferencedBy.Count > 0
                ? new List<AssetReferenceItem>(allReferencedBy)
                : new List<AssetReferenceItem>();
            filteredUses = allReferences.Count > 0
                ? new List<AssetReferenceItem>(allReferences)
                : new List<AssetReferenceItem>();
        }
        else
        {
            filteredUsedBy = new List<AssetReferenceItem>();
            for (var i = 0; i < allReferencedBy.Count; i++)
            {
                var item = allReferencedBy[i];
                if ((!hasTypeFilter || AssetVisualReferencesService.MatchesTypeFilter(item.AssetType, typeFilter))
                    && (!hasTextFilter || item.MatchesFilter(filter)))
                {
                    filteredUsedBy.Add(item);
                }
            }

            filteredUses = new List<AssetReferenceItem>();
            for (var i = 0; i < allReferences.Count; i++)
            {
                var item = allReferences[i];
                if ((!hasTypeFilter || AssetVisualReferencesService.MatchesTypeFilter(item.AssetType, typeFilter))
                    && (!hasTextFilter || item.MatchesFilter(filter)))
                {
                    filteredUses.Add(item);
                }
            }
        }

        var hasNoReferences = !isLoading && allReferencedBy.Count == 0 && allReferences.Count == 0;
        string referencedByHeader;
        string referencesHeader;
        string headerSummary;

        if (hasFilter)
        {
            referencedByHeader = string.Create(
                CultureInfo.InvariantCulture,
                $"Referenced By / Used By ({filteredUsedBy.Count:N0} of {allReferencedBy.Count:N0})");
            referencesHeader = string.Create(
                CultureInfo.InvariantCulture,
                $"References / Uses ({filteredUses.Count:N0} of {allReferences.Count:N0})");
            headerSummary = string.Create(
                CultureInfo.InvariantCulture,
                $"Showing {filteredUsedBy.Count:N0}/{allReferencedBy.Count:N0} Used By • {filteredUses.Count:N0}/{allReferences.Count:N0} Uses");
        }
        else
        {
            referencedByHeader = string.Create(
                CultureInfo.InvariantCulture,
                $"Referenced By / Used By ({allReferencedBy.Count:N0})");
            referencesHeader = string.Create(
                CultureInfo.InvariantCulture,
                $"References / Uses ({allReferences.Count:N0})");
            headerSummary = allReferencedBy.Count == 0 && allReferences.Count == 0
                ? "No incoming or outgoing references found."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Used by {allReferencedBy.Count:N0} asset(s) • Uses {allReferences.Count:N0} asset(s)");
        }

        return new ReferencesFilterProjection(
            FilteredUsedBy: filteredUsedBy,
            FilteredUses: filteredUses,
            HasReferencedBy: filteredUsedBy.Count > 0,
            HasReferences: filteredUses.Count > 0,
            HasNoReferences: hasNoReferences,
            ReferencedByHeader: referencedByHeader,
            ReferencesHeader: referencesHeader,
            HeaderSummary: headerSummary,
            ChipLabels: chipLabels);
    }

    public static string FormatReferencePageHeader(
        string label,
        AssetReferencePage page,
        int pageSize = AssetReferenceBrowser.PageSize)
    {
        var range = page.MatchCount > pageSize
            ? $"{page.Offset + 1:N0}–{page.Offset + page.Items.Count:N0} of {page.MatchCount:N0}"
            : $"{page.MatchCount:N0}";
        if (page.MatchCount != page.TotalCount)
        {
            range += $" matches / {page.TotalCount:N0} total";
        }

        return $"{label} ({range})";
    }

    public static PagedReferencesProjection BuildPagedReferencesProjection(AssetReferencePages pages)
    {
        ArgumentNullException.ThrowIfNull(pages);
        var incoming = pages.Incoming;
        var outgoing = pages.Outgoing;
        var hasNoReferences = incoming.TotalCount == 0 && outgoing.TotalCount == 0;
        var referencedByHeader = FormatReferencePageHeader("Referenced By / Used By", incoming);
        var referencesHeader = FormatReferencePageHeader("References / Uses", outgoing);
        var summary = hasNoReferences
            ? "No references found."
            : $"Used by {incoming.TotalCount:N0} asset(s) • Uses {outgoing.TotalCount:N0} asset(s)";
        var chips = ComputeReferencesFilterChips(incoming.TotalCount, outgoing.TotalCount, pages.TypeCounts);

        return new PagedReferencesProjection(
            ReferencedByHeader: referencedByHeader,
            ReferencesHeader: referencesHeader,
            HeaderSummary: summary,
            HasNoReferences: hasNoReferences,
            ChipLabels: chips);
    }

    public static Il2CppAuditPresentation FormatIl2CppAuditPresentation(Il2CppMetadataAuditReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var formatted = report.FormatSummaryReport();
        var summary = BuildIl2CppAuditSummaryLine(report);
        var diagnostic = report.ProtectionKind is Il2CppMetadataProtectionKind.HighEntropyEncrypted
            or Il2CppMetadataProtectionKind.HeaderShiftedOrCustomLayout
            or Il2CppMetadataProtectionKind.InvalidOrTruncated
            or Il2CppMetadataProtectionKind.NoneOrMissing
            ? report.DiagnosticDetail
            : (report.SymbolObfuscationKind == Il2CppSymbolObfuscationKind.HeavilyObfuscated
                ? string.Create(CultureInfo.InvariantCulture, $"Heavy symbol obfuscation detected ({report.ObfuscatedTypeRatio * 100.0:F1}% of game types).")
                : string.Empty);

        return new Il2CppAuditPresentation(formatted, summary, diagnostic);
    }

    public static string BuildIl2CppAuditSummaryLine(Il2CppMetadataAuditReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var parts = new List<string>(4)
        {
            report.ProtectionKind.ToString()
        };

        if (report.DetectedMetadataVersion > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"v{report.DetectedMetadataVersion}"));
        }

        if (report.TypeCount > 0)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"{report.AssemblyCount:N0} assemblies / {report.TypeCount:N0} types"));
        }

        if (report.SymbolObfuscationKind != Il2CppSymbolObfuscationKind.Unknown)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"Symbols: {report.SymbolObfuscationKind} ({report.ObfuscatedTypeRatio * 100.0:F1}%)"));
        }

        parts.Add(string.Create(CultureInfo.InvariantCulture, $"{report.ElapsedMs:N0} ms"));
        return string.Join(" • ", parts);
    }

    public static bool HasAnyGameAssembly(AssemblyCatalogSnapshot catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        for (var i = 0; i < catalog.Assemblies.Count; i++)
        {
            if (catalog.Assemblies[i].IsGameAssembly)
            {
                return true;
            }
        }

        return false;
    }

    public static AssemblyFilterOptionsBuildResult BuildAssemblyFilterOptions(
        AssemblyCatalogSnapshot catalog,
        bool showGameAssembliesOnly,
        string? previousSelectionShortName)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var options = new List<AssemblyExplorerFilterOption>();

        if (catalog.HasAnyAssemblies)
        {
            var visibleAssemblies = new List<AssemblyInfoEntry>();
            var totalVisibleTypes = 0;
            for (var i = 0; i < catalog.Assemblies.Count; i++)
            {
                var asm = catalog.Assemblies[i];
                if (showGameAssembliesOnly && !asm.IsGameAssembly)
                {
                    continue;
                }

                visibleAssemblies.Add(asm);
                totalVisibleTypes += asm.TypeCount;
            }

            var allLabel = showGameAssembliesOnly
                ? string.Create(CultureInfo.InvariantCulture, $"All Game Assemblies ({visibleAssemblies.Count:N0} • {totalVisibleTypes:N0} types)")
                : string.Create(CultureInfo.InvariantCulture, $"All Assemblies ({visibleAssemblies.Count:N0} • {totalVisibleTypes:N0} types)");
            options.Add(new AssemblyExplorerFilterOption(null, allLabel));

            for (var i = 0; i < visibleAssemblies.Count; i++)
            {
                var asm = visibleAssemblies[i];
                options.Add(new AssemblyExplorerFilterOption(asm.AssemblyName, asm.DisplayLabel));
            }
        }

        AssemblyExplorerFilterOption? restored = null;
        if (previousSelectionShortName != null)
        {
            for (var i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].AssemblyShortName, previousSelectionShortName, StringComparison.OrdinalIgnoreCase))
                {
                    restored = options[i];
                    break;
                }
            }
        }

        restored ??= options.Count > 0 ? options[0] : null;
        return new AssemblyFilterOptionsBuildResult(options, restored);
    }

    public static AssemblyCatalogFilterProjection FilterAssemblyCatalog(
        AssemblyCatalogSnapshot catalog,
        string? searchText,
        bool showGameAssembliesOnly,
        string? assemblyShortNameFilter,
        int maxResults = 5000)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!catalog.HasAnyTypes)
        {
            return new AssemblyCatalogFilterProjection(Array.Empty<AssemblyTypeEntry>(), string.Empty);
        }

        var result = catalog.Filter(
            query: searchText ?? string.Empty,
            showEngineAssemblies: !showGameAssembliesOnly,
            assemblyShortNameFilter: assemblyShortNameFilter,
            maxResults: maxResults);

        var summary = result.WasTruncated
            ? string.Create(CultureInfo.InvariantCulture, $"{result.Items.Count:N0}+ / {result.TotalMatchCount:N0}")
            : string.Create(CultureInfo.InvariantCulture, $"{result.TotalMatchCount:N0} type{(result.TotalMatchCount == 1 ? string.Empty : "s")}");

        return new AssemblyCatalogFilterProjection(result.Items, summary);
    }

    public static ScriptSearchDisplayProjection ResolveScriptSearchDisplay(
        string? fullSourceCode,
        string? searchText,
        bool filterOnly,
        int maxChars = DefaultMaxPreviewTextChars)
    {
        if (string.IsNullOrEmpty(fullSourceCode))
        {
            return new ScriptSearchDisplayProjection(string.Empty, string.Empty);
        }

        if (string.IsNullOrWhiteSpace(searchText))
        {
            return new ScriptSearchDisplayProjection(
                TruncatePreviewText(fullSourceCode, maxChars: maxChars),
                string.Empty);
        }

        var searchResult = ScriptCodeSearchHelper.ApplySearch(fullSourceCode, searchText, filterOnly);
        return new ScriptSearchDisplayProjection(
            TruncatePreviewText(searchResult.DisplayText, maxChars: maxChars),
            searchResult.MatchSummary);
    }

    public static InspectorComponentsProjection BuildInspectorComponentsProjection(
        IReadOnlyList<GameObjectComponentInfo> allComponents,
        string? filterText)
    {
        var filter = filterText?.Trim();
        if (string.IsNullOrEmpty(filter))
        {
            return new InspectorComponentsProjection(
                allComponents,
                string.Create(CultureInfo.InvariantCulture, $"Components ({allComponents.Count:N0})"));
        }

        var filtered = new List<GameObjectComponentInfo>();
        for (var i = 0; i < allComponents.Count; i++)
        {
            if (allComponents[i].MatchesFilter(filter))
            {
                filtered.Add(allComponents[i]);
            }
        }

        return new InspectorComponentsProjection(
            filtered,
            string.Create(CultureInfo.InvariantCulture, $"Components ({filtered.Count:N0} of {allComponents.Count:N0})"));
    }

    public static (string BackTooltip, string ForwardTooltip) FormatNavigationTooltips(
        AssetNavigationEntry? previousEntry,
        AssetNavigationEntry? nextEntry,
        string defaultBackTooltip,
        string defaultForwardTooltip)
    {
        var back = previousEntry != null && !string.IsNullOrWhiteSpace(previousEntry.Name)
            ? $"Back to {previousEntry.Name} (Alt+Left)"
            : defaultBackTooltip;

        var forward = nextEntry != null && !string.IsNullOrWhiteSpace(nextEntry.Name)
            ? $"Forward to {nextEntry.Name} (Alt+Right)"
            : defaultForwardTooltip;

        return (back, forward);
    }

    public static string FormatDialogueSubtitle(string? formatName, int cardCount, int parsedStringCount)
    {
        return !string.IsNullOrWhiteSpace(formatName)
            ? $"{formatName} | {cardCount:N0} dialogue-like strings | {parsedStringCount:N0} parsed strings"
            : $"{cardCount:N0} dialogue-like strings";
    }

    public static DialogueModeDisplayResult ResolveDialogueModeDisplay(
        TextAssetDisplayMode mode,
        int cardCount,
        string plainTextScript,
        string detailsText,
        int maxChars = DefaultMaxPreviewTextChars)
    {
        return mode switch
        {
            TextAssetDisplayMode.Cards => new DialogueModeDisplayResult(
                ShowCards: cardCount > 0,
                UpdateTextContent: false,
                TextContent: string.Empty),
            TextAssetDisplayMode.Text => new DialogueModeDisplayResult(
                ShowCards: false,
                UpdateTextContent: true,
                TextContent: TruncatePreviewText(plainTextScript, maxChars: maxChars)),
            TextAssetDisplayMode.Info => new DialogueModeDisplayResult(
                ShowCards: false,
                UpdateTextContent: true,
                TextContent: TruncatePreviewText(detailsText, maxChars: maxChars)),
            _ => new DialogueModeDisplayResult(false, false, string.Empty)
        };
    }

    public static PreviewCandidateItem? ResolveSelectedCandidate(
        IReadOnlyList<PreviewCandidateItem> candidates,
        PreviewCandidateItem? preferred)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        if (preferred != null)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                if (ReferenceEquals(candidates[i], preferred))
                {
                    return candidates[i];
                }
            }
        }

        return candidates[0];
    }

    public static PreviewSessionStatistics ComputeStatistics(
        PreviewSurfaceKind activeKind,
        int activeChannelCount,
        int totalReferencedByCount,
        int totalReferencesCount,
        int candidateCount,
        int dialogueCardCount,
        int inspectorComponentCount,
        bool hasScriptSource,
        bool hasMonoBehaviourTree)
    {
        return new PreviewSessionStatistics(
            ActiveKind: activeKind,
            ActiveChannelCount: activeChannelCount,
            TotalReferencedByCount: totalReferencedByCount,
            TotalReferencesCount: totalReferencesCount,
            CandidateCount: candidateCount,
            DialogueCardCount: dialogueCardCount,
            InspectorComponentCount: inspectorComponentCount,
            HasScriptSource: hasScriptSource,
            HasMonoBehaviourTree: hasMonoBehaviourTree);
    }
}
