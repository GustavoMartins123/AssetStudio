#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class Scene3DShaderOutcomeTracker
{
    private const int MaxLoggedWarningsPerSession = 12;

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
    private readonly ConcurrentDictionary<(string Key, string Category), DiagnosticEntry> _sessionDiagnostics = new();
    private readonly ConcurrentDictionary<(string MaterialName, string ShaderName, ShaderPreviewFallbackKind Kind, string Reason), CounterBox> _shaderFallbackEntries = new();

    private int _emittedWarningCount;
    private int _missingMaterialCount;
    private int _recordedMissingMaterialCount;
    private int _missingShaderCount;
    private int _unsupportedShaderCount;
    private int _nativeCompiledShaderCount;
    private int _relaxedCompiledShaderCount;
    private int _approximatedFallbackShaderCount;
    private int _basicFallbackShaderCount;
    private int _totalShaderDiskDecodeCount;

    public int UniqueWarningCount => _loggedWarnings.Count;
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

        if (Interlocked.Increment(ref _emittedWarningCount) <= MaxLoggedWarningsPerSession)
        {
            Logger.Warning(message);
        }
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
