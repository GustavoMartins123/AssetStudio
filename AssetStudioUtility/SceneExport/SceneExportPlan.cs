using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace AssetStudio;

// Shared by headless and interactive exporters. Paths, selections and callbacks stay local to each operation.
internal sealed record SceneExportPlan(string Name, string ScenePath, SceneExportOptions Options, bool IncludeInactive)
{
    internal IReadOnlyList<string>? AdditionalSceneNames { get; init; }
    internal IReadOnlyList<string>? ResolvedDependencies { get; init; }
    internal IReadOnlyList<string>? MissingDependencies { get; init; }
    internal IReadOnlyList<Material> Materials { get; init; } = [];
    internal IReadOnlyList<Texture2D> Textures { get; init; } = [];
    internal bool ThrowOnCancellation { get; init; }

    internal static bool IncludeInactiveRoots(IReadOnlyList<GameObject> roots, bool requested) =>
        requested || !roots.Any(static root => root != null && root.m_IsActive);

    internal static HashSet<ClassIDType> RequiredTypes(
        bool includeAnimations, bool includeCamerasAndLights, bool resolveStaticScriptSpawns,
        bool includeUnityProjectExtras, bool includeUi, bool includeParticles, bool preloadTextures)
    {
        var types = SceneGlbExporter.GetRequiredSceneObjectTypes(
            includeAnimations, includeCamerasAndLights, resolveStaticScriptSpawns);
        if (!includeUnityProjectExtras)
            return types;

        if (preloadTextures)
            types.Add(ClassIDType.Texture2D);
        types.Add(ClassIDType.Sprite);
        types.Add(ClassIDType.Font);
        types.Add(ClassIDType.MonoBehaviour);
        types.Add(ClassIDType.MonoScript);
        if (includeUi)
        {
            types.Add(ClassIDType.Canvas);
            types.Add(ClassIDType.CanvasGroup);
            types.Add(ClassIDType.CanvasRenderer);
        }
        if (includeParticles)
        {
            types.Add(ClassIDType.ParticleSystem);
            types.Add(ClassIDType.ParticleSystemRenderer);
        }
        return types;
    }

    private const int DefaultMemoryLimitPercent = 90;
    private const long MemoryPressureCollectIntervalMs = 5000;
    private static long s_lastPressureCollectTickMs;

    internal static bool TryRelieveMemoryPressureIfNeeded()
    {
        int limitPercent = DefaultMemoryLimitPercent;
        string? configured = Environment.GetEnvironmentVariable("ASSETSTUDIO_MEMORY_LIMIT_PERCENT");
        if (int.TryParse(configured, out int parsed) && parsed > 0)
        {
            limitPercent = Math.Min(parsed, 100);
        }

        if (limitPercent >= 100)
        {
            return false;
        }

        GCMemoryInfo info = GC.GetGCMemoryInfo();
        if (info.HighMemoryLoadThresholdBytes <= 0 || info.MemoryLoadBytes <= 0)
        {
            return false;
        }

        int loadPercent = (int)Math.Ceiling(info.MemoryLoadBytes * 100d / info.HighMemoryLoadThresholdBytes);
        if (loadPercent < limitPercent)
        {
            return false;
        }

        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref s_lastPressureCollectTickMs);
        if (now - previous < MemoryPressureCollectIntervalMs
            || Interlocked.CompareExchange(ref s_lastPressureCollectTickMs, now, previous) != previous)
        {
            return false;
        }

        GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);
        return true;
    }

    internal static void ReleaseConvertedSources(IReadOnlyList<GameObject> roots,
        IReadOnlyList<SerializedFile>? files, Action? onConversionCompleted, bool spillStorage)
    {
        SceneGlbExporter.ReleaseProcessedSceneMeshes(roots, files);
        onConversionCompleted?.Invoke();
        if (spillStorage)
        {
            SkiaSharp.SKGraphics.PurgeAllCaches();
            TryRelieveMemoryPressureIfNeeded();
        }
    }
}
