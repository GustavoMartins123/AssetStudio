#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal interface ISceneEffectDiagnosticLog
{
    void LogPreviewRestriction(string message);
}

internal sealed class Scene3DShaderOutcomeTracker
{
    private sealed class CounterBox
    {
        public int Count;
    }

    private sealed class DiagnosticEntry(string message)
    {
        public string Message { get; } = message;
        public int Count;
    }

    private readonly ConcurrentDictionary<(string Key, string Reason), byte> _loggedWarnings = new();
    private readonly ConcurrentDictionary<string, byte> _recordedRendererFeatures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Key, string Category), DiagnosticEntry> _sessionDiagnostics = new();
    private readonly ConcurrentDictionary<(string MaterialName, string ShaderName, ShaderPreviewFallbackKind Kind, string Reason), CounterBox> _shaderFallbackEntries = new();
    private readonly ConcurrentDictionary<string, ShaderVariantDiagnosticReport> _variantDiagnostics = new(StringComparer.Ordinal);

    private int _missingMaterialCount;
    private int _recordedMissingMaterialCount;
    private int _missingShaderCount;
    private int _unsupportedShaderCount;
    private int _nativeCompiledShaderCount;
    private int _relaxedCompiledShaderCount;
    private int _approximatedFallbackShaderCount;
    private int _basicFallbackShaderCount;
    private int _totalShaderDiskDecodeCount;
    private int _originalNativeExecutionCount;
    private int _compatibleTranslationExecutionCount;
    private int _approximateInterpretationExecutionCount;
    private int _unsupportedFallbackExecutionCount;

    public int UniqueWarningCount => _loggedWarnings.Count;
    public int OriginalNativeExecutionCount => Volatile.Read(ref _originalNativeExecutionCount);
    public int CompatibleTranslationExecutionCount => Volatile.Read(ref _compatibleTranslationExecutionCount);
    public int ApproximateInterpretationExecutionCount => Volatile.Read(ref _approximateInterpretationExecutionCount);
    public int UnsupportedFallbackExecutionCount => Volatile.Read(ref _unsupportedFallbackExecutionCount);
    public int MissingMaterialCount => Volatile.Read(ref _missingMaterialCount);
    public int MissingShaderCount => Volatile.Read(ref _missingShaderCount);
    public int UnsupportedShaderCount => Volatile.Read(ref _unsupportedShaderCount);
    public int NativeCompiledShaderCount => Volatile.Read(ref _nativeCompiledShaderCount);
    public int RelaxedCompiledShaderCount => Volatile.Read(ref _relaxedCompiledShaderCount);
    public int ApproximatedFallbackShaderCount => Volatile.Read(ref _approximatedFallbackShaderCount);
    public int BasicFallbackShaderCount =>
        Volatile.Read(ref _basicFallbackShaderCount)
        + Math.Max(0, MissingMaterialCount - Volatile.Read(ref _recordedMissingMaterialCount));
    public int TotalShaderDiskDecodeCount => Volatile.Read(ref _totalShaderDiskDecodeCount);

    public void IncrementMissingShader() => Interlocked.Increment(ref _missingShaderCount);
    public void IncrementUnsupportedShader() => Interlocked.Increment(ref _unsupportedShaderCount);
    public void IncrementShaderDiskDecode() => Interlocked.Increment(ref _totalShaderDiskDecodeCount);

    public void RecordExecutionMode(ShaderExecutionMode mode)
    {
        switch (mode)
        {
            case ShaderExecutionMode.OriginalNative:
                Interlocked.Increment(ref _originalNativeExecutionCount);
                break;
            case ShaderExecutionMode.CompatibleTranslation:
                Interlocked.Increment(ref _compatibleTranslationExecutionCount);
                break;
            case ShaderExecutionMode.ApproximateInterpretation:
                Interlocked.Increment(ref _approximateInterpretationExecutionCount);
                break;
            case ShaderExecutionMode.UnsupportedFallback:
                Interlocked.Increment(ref _unsupportedFallbackExecutionCount);
                break;
        }
    }

    public void RecordVariantDiagnostic(ShaderVariantDiagnosticReport report)
    {
        if (report == null)
        {
            return;
        }
        string key = $"{report.ShaderName}|{report.SubShaderIndex}|{report.PassName}|{report.LightMode}|{report.ExecutionMode}|{report.Platform}|{string.Join(",", report.MatchedKeywords)}|{string.Join(",", report.DroppedKeywords)}";
        _variantDiagnostics.AddOrUpdate(
            key,
            static (_, incoming) => incoming,
            static (_, existing, incoming) => MergeVariantDiagnostic(existing, incoming),
            report);
    }

    private static ShaderVariantDiagnosticReport MergeVariantDiagnostic(
        ShaderVariantDiagnosticReport existing,
        ShaderVariantDiagnosticReport incoming)
    {
        List<ShaderVariantIncompatibility>? mergedIncomp = null;
        if (incoming.Incompatibilities.Count > 0)
        {
            var seenIncomp = new HashSet<ShaderVariantIncompatibility>(existing.Incompatibilities);
            for (int i = 0; i < incoming.Incompatibilities.Count; i++)
            {
                var item = incoming.Incompatibilities[i];
                if (seenIncomp.Add(item))
                {
                    mergedIncomp ??= new List<ShaderVariantIncompatibility>(existing.Incompatibilities);
                    mergedIncomp.Add(item);
                }
            }
        }

        List<string>? mergedNotes = null;
        if (incoming.Notes.Count > 0)
        {
            var seenNotes = new HashSet<string>(existing.Notes, StringComparer.Ordinal);
            for (int i = 0; i < incoming.Notes.Count; i++)
            {
                string note = incoming.Notes[i];
                if (seenNotes.Add(note))
                {
                    mergedNotes ??= new List<string>(existing.Notes);
                    mergedNotes.Add(note);
                }
            }
        }

        if (mergedIncomp == null && mergedNotes == null)
        {
            return existing;
        }

        return existing with
        {
            Incompatibilities = mergedIncomp ?? existing.Incompatibilities,
            Notes = mergedNotes ?? existing.Notes
        };
    }

    public void RecordVariantDiagnostics(IReadOnlyList<ShaderVariantDiagnosticReport>? reports)
    {
        if (reports == null || reports.Count == 0)
        {
            return;
        }
        for (int i = 0; i < reports.Count; i++)
        {
            RecordVariantDiagnostic(reports[i]);
        }
    }

    public IReadOnlyList<ShaderVariantDiagnosticReport> GetVariantDiagnostics()
    {
        if (_variantDiagnostics.IsEmpty)
        {
            return Array.Empty<ShaderVariantDiagnosticReport>();
        }
        var list = new List<ShaderVariantDiagnosticReport>(_variantDiagnostics.Values);
        list.Sort(static (a, b) =>
        {
            int cmp = b.ExecutionMode.CompareTo(a.ExecutionMode);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.ShaderName, b.ShaderName);
            if (cmp != 0) return cmp;
            cmp = a.SubShaderIndex.CompareTo(b.SubShaderIndex);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.PassName, b.PassName);
        });
        return list;
    }

    public void RecordShaderOutcome(
        string? materialName,
        string? shaderName,
        ShaderPreviewFallbackKind kind,
        string? reason = null)
    {
        switch (kind)
        {
            case ShaderPreviewFallbackKind.NativeCompiled:
                Interlocked.Increment(ref _nativeCompiledShaderCount);
                return;
            case ShaderPreviewFallbackKind.NativeCompiledWithRelaxedFallback:
                Interlocked.Increment(ref _relaxedCompiledShaderCount);
                break;
            case ShaderPreviewFallbackKind.ApproximatedPbr:
                Interlocked.Increment(ref _approximatedFallbackShaderCount);
                break;
            case ShaderPreviewFallbackKind.BasicFallback:
                Interlocked.Increment(ref _basicFallbackShaderCount);
                break;
        }

        string safeMat = string.IsNullOrWhiteSpace(materialName) ? "<unnamed>" : materialName.Trim();
        string safeShader = string.IsNullOrWhiteSpace(shaderName) ? "<unresolved>" : shaderName.Trim();
        string safeReason = string.IsNullOrWhiteSpace(reason) ? kind.ToString() : reason.Trim();
        var key = (safeMat, safeShader, kind, safeReason);

        var counter = _shaderFallbackEntries.GetOrAdd(key, static _ => new CounterBox());
        Interlocked.Increment(ref counter.Count);
    }

    public void RecordMissingMaterial(
        Scene3DRenderItem item,
        int slot,
        AssetDiskPathResolver diskPathResolver,
        EphemeralBundleStore bundleStore)
    {
        Interlocked.Increment(ref _missingMaterialCount);
        Interlocked.Increment(ref _recordedMissingMaterialCount);
        if (item.MaterialPathId == 0 && item.TerrainDataId.Length == 0)
        {
            RecordShaderOutcome(
                item.Name,
                item.ShaderName,
                ShaderPreviewFallbackKind.BasicFallback,
                "Renderer has no assigned material asset.");
            return;
        }

        string warnKey = BuildMaterialFailureKey(item);
        string diagnostic = item.TerrainDataId.Length != 0 && item.MaterialPathId == 0
            ? "the Terrain component has no material template"
            : BuildMissingMaterialDiagnostic(item, slot, diskPathResolver, bundleStore);
        RecordShaderOutcome(item.Name, item.ShaderName, ShaderPreviewFallbackKind.BasicFallback, diagnostic);
        LogWarningOnce(
            warnKey,
            "missing-material",
            $"Real shader view: material of '{item.Name}' could not be loaded ({diagnostic}).");
    }

    internal ILogger? RendererFeatureLogger { get; init; }

    public void RecordRendererFeatures(IReadOnlyList<Scene3DRendererFeatureDescriptor>? features)
    {
        if (features == null || features.Count == 0)
        {
            return;
        }

        for (int i = 0; i < features.Count; i++)
        {
            var feature = features[i];
            if (feature == null)
            {
                continue;
            }

            if (feature.SupportKind is Scene3DRendererFeatureSupportKind.Supported or Scene3DRendererFeatureSupportKind.Disabled)
            {
                continue;
            }

            string key = string.IsNullOrWhiteSpace(feature.AssemblyName)
                ? $"{feature.ClassName}@{feature.RenderPassEvent}#{feature.OrderIndex}:{feature.Name}"
                : $"{feature.AssemblyName}:{feature.ClassName}@{feature.RenderPassEvent}#{feature.OrderIndex}:{feature.Name}";
            if (!_recordedRendererFeatures.TryAdd(key, 0))
            {
                continue;
            }

            switch (feature.SupportKind)
            {
                case Scene3DRendererFeatureSupportKind.UnavailableCustomLogic:
                    string message = $"Renderer feature '{feature.Name}' ({feature.ClassName}, assembly '{feature.AssemblyName}', event {feature.RenderPassEvent}): {feature.Detail}";
                    RecordDiagnostic(key, "unavailable-custom-feature", message);
                    // The HUD already presents these restrictions. Keep them in the session log
                    // without overwriting the current loading status or a resource failure.
                    if (RendererFeatureLogger is ISceneEffectDiagnosticLog log)
                        log.LogPreviewRestriction(message);
                    else
                        RendererFeatureLogger?.Log(LoggerEvent.Warning, message);
                    break;
                case Scene3DRendererFeatureSupportKind.MissingResource:
                    RecordFeatureWarning(
                        key,
                        "missing-feature-resource",
                        $"Renderer feature '{feature.Name}' ({feature.ClassName}, event {feature.RenderPassEvent}): {feature.Detail}");
                    break;
                case Scene3DRendererFeatureSupportKind.PartiallySupported:
                    RecordDiagnostic(
                        key,
                        "partial-renderer-feature",
                        $"Renderer feature '{feature.Name}' ({feature.ClassName}, event {feature.RenderPassEvent}): {feature.Detail}");
                    break;
            }
        }
    }

    private void RecordFeatureWarning(string key, string category, string message)
    {
        RecordDiagnostic(key, category, message);
        RendererFeatureLogger?.Log(LoggerEvent.Warning, message);
    }

    public void RecordHdrpCustomPasses(IReadOnlyList<Scene3DHdrpCustomPassDescriptor>? customPasses)
    {
        if (customPasses == null || customPasses.Count == 0)
        {
            return;
        }

        for (int i = 0; i < customPasses.Count; i++)
        {
            var pass = customPasses[i];
            if (pass == null)
            {
                continue;
            }

            if (pass.SupportKind is Scene3DRendererFeatureSupportKind.Supported or Scene3DRendererFeatureSupportKind.Disabled)
            {
                continue;
            }

            string key = string.IsNullOrWhiteSpace(pass.AssemblyName)
                ? $"hdrp:{pass.ClassName}@{pass.InjectionPoint}#{pass.OrderIndex}:{pass.Name}"
                : $"hdrp:{pass.AssemblyName}:{pass.ClassName}@{pass.InjectionPoint}#{pass.OrderIndex}:{pass.Name}";
            if (!_recordedRendererFeatures.TryAdd(key, 0))
            {
                continue;
            }

            switch (pass.SupportKind)
            {
                case Scene3DRendererFeatureSupportKind.UnavailableCustomLogic:
                    LogWarningOnce(
                        key,
                        "unavailable-custom-pass",
                        $"HDRP custom pass '{pass.Name}' ({pass.ClassName}, assembly '{pass.AssemblyName}', injection {pass.InjectionPoint}, order {pass.OrderIndex}): {pass.Detail}");
                    break;
                case Scene3DRendererFeatureSupportKind.MissingResource:
                    LogWarningOnce(
                        key,
                        "missing-custom-pass-resource",
                        $"HDRP custom pass '{pass.Name}' ({pass.ClassName}, injection {pass.InjectionPoint}, order {pass.OrderIndex}): {pass.Detail}");
                    break;
                case Scene3DRendererFeatureSupportKind.PartiallySupported:
                    RecordDiagnostic(
                        key,
                        "partial-custom-pass",
                        $"HDRP custom pass '{pass.Name}' ({pass.ClassName}, injection {pass.InjectionPoint}, order {pass.OrderIndex}): {pass.Detail}");
                    break;
            }
        }
    }

    public void RecordDiagnostic(string key, string category, string message)
    {
        string safeKey = key ?? string.Empty;
        string safeCategory = category ?? string.Empty;
        string safeMessage = message ?? string.Empty;
        var entry = _sessionDiagnostics.GetOrAdd(
            (safeKey, safeCategory),
            static (_, msg) => new DiagnosticEntry(msg),
            safeMessage);
        Interlocked.Increment(ref entry.Count);
    }

    public void LogWarningOnce(string key, string reason, string message)
    {
        string safeKey = key ?? string.Empty;
        string safeReason = reason ?? string.Empty;
        RecordDiagnostic(safeKey, safeReason, message);

        if (!_loggedWarnings.TryAdd((safeKey, safeReason), 0))
        {
            return;
        }

        Logger.Warning(message);
    }

    public IReadOnlyList<Scene3DSessionDiagnostic> GetSessionDiagnostics()
    {
        var diagnostics = new List<Scene3DSessionDiagnostic>(_sessionDiagnostics.Count);
        foreach (var kv in _sessionDiagnostics)
        {
            int count = Volatile.Read(ref kv.Value.Count);
            if (count <= 0)
            {
                continue;
            }

            diagnostics.Add(new Scene3DSessionDiagnostic(
                kv.Key.Key,
                kv.Key.Category,
                kv.Value.Message,
                count));
        }

        diagnostics.Sort(static (a, b) =>
        {
            int cmp = string.CompareOrdinal(a.Category, b.Category);
            if (cmp != 0) return cmp;
            cmp = b.OccurrenceCount.CompareTo(a.OccurrenceCount);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.Key, b.Key);
        });

        return diagnostics;
    }

    public ShaderPreviewFallbackSummary GetShaderFallbackSummary()
    {
        var entries = new List<ShaderPreviewFallbackEntry>(_shaderFallbackEntries.Count);
        foreach (var kv in _shaderFallbackEntries)
        {
            int count = Volatile.Read(ref kv.Value.Count);
            if (count <= 0)
            {
                continue;
            }
            entries.Add(new ShaderPreviewFallbackEntry(
                kv.Key.MaterialName,
                kv.Key.ShaderName,
                kv.Key.Kind,
                kv.Key.Reason,
                count));
        }

        int unrecordedMissingMaterials = Math.Max(0, MissingMaterialCount - Volatile.Read(ref _recordedMissingMaterialCount));
        if (unrecordedMissingMaterials > 0)
        {
            entries.Add(new ShaderPreviewFallbackEntry(
                "<missing-material>",
                "<unresolved>",
                ShaderPreviewFallbackKind.BasicFallback,
                "Material asset could not be loaded for real shader preview.",
                unrecordedMissingMaterials));
        }

        entries.Sort(static (a, b) =>
        {
            int cmp = b.Kind.CompareTo(a.Kind);
            if (cmp != 0) return cmp;
            cmp = b.OccurrenceCount.CompareTo(a.OccurrenceCount);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.ShaderName, b.ShaderName);
            if (cmp != 0) return cmp;
            return string.CompareOrdinal(a.MaterialName, b.MaterialName);
        });

        return new ShaderPreviewFallbackSummary(
            NativeCompiledCount: NativeCompiledShaderCount,
            RelaxedCompiledCount: RelaxedCompiledShaderCount,
            ApproximatedPbrCount: ApproximatedFallbackShaderCount,
            BasicFallbackCount: BasicFallbackShaderCount,
            FallbackEntries: entries);
    }

    public static string BuildMissingMaterialDiagnostic(
        Scene3DRenderItem item,
        int slot,
        AssetDiskPathResolver diskPathResolver,
        EphemeralBundleStore bundleStore)
    {
        string targetFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        string displayFile = string.IsNullOrWhiteSpace(targetFile) ? "<none>" : targetFile;
        string hint;

        if (AssetDiskPathResolver.IsBuiltInUnityVirtualResourceName(targetFile))
        {
            hint = "built-in Unity resource not present in project";
        }
        else if (string.IsNullOrWhiteSpace(targetFile) && item.MaterialPathId == 0 && item.GameObjectPathId == 0)
        {
            hint = "no material or renderer reference";
        }
        else if (item.MaterialPathId == 0)
        {
            hint = "renderer has no material assigned (PathID=0)";
        }
        else
        {
            string? diskPath = !string.IsNullOrWhiteSpace(targetFile)
                ? diskPathResolver.ResolveDiskPathForSerializedFileName(targetFile)
                : null;
            if (string.IsNullOrWhiteSpace(diskPath))
            {
                hint = "bundle/file not found or encrypted";
            }
            else
            {
                string fullPath = Path.GetFullPath(diskPath);
                bool openFailed = bundleStore.IsDiskPathFailed(fullPath);
                hint = openFailed
                    ? "bundle failed to open (encrypted or unsupported)"
                    : "material PathID not found in resolved file";
            }
        }

        return $"file='{displayFile}', PathID={item.MaterialPathId}, slot={slot}: {hint}";
    }

    public static string BuildMaterialFailureKey(Scene3DRenderItem item) =>
        item.MaterialPathId != 0
            ? $"{item.MaterialSourceFileName}#{item.MaterialPathId}"
            : $"{item.SourceFileName}#{item.GameObjectPathId}:{item.MeshIndex}";

    public static string BuildMaterialWarningKey(Material material) =>
        $"{material.assetsFile?.fileName ?? string.Empty}#{material.m_PathID}:{material.m_Name}";
}
