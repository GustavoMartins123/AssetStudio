#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Composition;

namespace AssetStudio.Avalonia.Services.Workspace;

public sealed record TabSuspensionSnapshot(
    string TabId,
    long SuspensionEpoch,
    bool Was3DAnimPlaying,
    bool Was2DAnimPlaying,
    bool WasScene3DAnimPlaying,
    bool WasLive2DPlaying,
    bool WasParticlePlaying,
    bool WasAudioPlaying,
    bool WasVideoPlaying,
    bool WasShaderPreviewActive)
{
    public bool HasAnyResumablePlayback =>
        Was3DAnimPlaying
        || Was2DAnimPlaying
        || WasScene3DAnimPlaying
        || WasLive2DPlaying
        || WasParticlePlaying
        || WasAudioPlaying
        || WasVideoPlaying
        || WasShaderPreviewActive;

    public static TabSuspensionSnapshot CreateInactive(string tabId, long suspensionEpoch) =>
        new(
            TabId: tabId ?? string.Empty,
            SuspensionEpoch: suspensionEpoch,
            Was3DAnimPlaying: false,
            Was2DAnimPlaying: false,
            WasScene3DAnimPlaying: false,
            WasLive2DPlaying: false,
            WasParticlePlaying: false,
            WasAudioPlaying: false,
            WasVideoPlaying: false,
            WasShaderPreviewActive: false);
}

public readonly record struct TabQuiescenceStatus(
    int ActiveTimerCount,
    int ActiveRafLoopCount,
    int ActivePrepWaveCount,
    int ActiveStreamCount,
    int PendingNativeMeshRenderCount,
    int ActiveMediaPlayerCount,
    int ActiveBackgroundDecodeCount)
{
    public bool IsQuiescent =>
        ActiveTimerCount == 0
        && ActiveRafLoopCount == 0
        && ActivePrepWaveCount == 0
        && ActiveStreamCount == 0
        && PendingNativeMeshRenderCount == 0
        && ActiveMediaPlayerCount == 0
        && ActiveBackgroundDecodeCount == 0;

    public static TabQuiescenceStatus Quiescent => default;
}

public interface ITabSuspensionTarget
{
    string ActiveTabId { get; }

    bool Is3DAnimPlaying { get; }
    bool Is2DAnimPlaying { get; }
    bool IsScene3DAnimPlaying { get; }
    bool IsLive2DPlaying { get; }
    bool IsParticlePlaying { get; }
    bool IsAudioPlaying { get; }
    bool IsVideoPlaying { get; }
    bool IsShaderPreviewActive { get; }

    void CancelPendingPreviewAndLoads();
    void SuspendScene3DShaderAndRendering();
    void SuspendScene3DStreaming();
    void SuspendMeshPreview();
    void Suspend2DAnimation();
    void SuspendScene3DAnimation();
    void SuspendLive2D();
    void SuspendParticleSystem();
    void SuspendAudioAndVideo();
    void SuspendMaterialShaderPreview();
    void SuspendGalleryThumbnailDecodes();

    void ResumeMeshPreview(bool resume3DAnimation);
    void ResumeScene3DShaderAndRendering();
    void ResumeScene3DStreaming();
    void Resume2DAnimation();
    void ResumeScene3DAnimation();
    void ResumeLive2D(bool restartTimer);
    void ResumeParticleSystem(bool restartLoop);
    void ResumeAudio(bool resumePlayback);
    void ResumeVideo(bool resumePlayback);
    void ResumeMaterialShaderPreview();
    void RequestCleanSurfaceRedraw();

    int GetActiveTimerCount();
    int GetActiveRafLoopCount();
    int GetActivePrepWaveCount();
    int GetActiveStreamCount();
    int GetPendingNativeMeshRenderCount();
    int GetActiveMediaPlayerCount();
    int GetActiveBackgroundDecodeCount();
}

/// <summary>
/// Pure Avalonia-free coordinator responsible for deterministic hidden-tab suspension,
/// quiescence verification, and playback-preserving resume across all preview subsystems.
/// </summary>
public sealed class TabSuspensionCoordinator
{
    private readonly object _stateLock = new();
    private readonly Dictionary<string, TabSuspensionSnapshot> _snapshotsByTabId = new(StringComparer.Ordinal);
    private TabSuspensionSnapshot? _lastSnapshot;
    private long _suspensionEpoch;
    private int _isSuspended;

    public long CurrentSuspensionEpoch => Interlocked.Read(ref _suspensionEpoch);

    public bool IsSuspended => Volatile.Read(ref _isSuspended) != 0;

    public TabSuspensionSnapshot? LastSnapshot
    {
        get
        {
            lock (_stateLock)
            {
                return _lastSnapshot;
            }
        }
    }

    public TabSuspensionSnapshot? GetSnapshot(string? tabId)
    {
        var key = tabId ?? string.Empty;
        lock (_stateLock)
        {
            return _snapshotsByTabId.TryGetValue(key, out var snapshot) ? snapshot : null;
        }
    }

    public bool ClearSnapshot(string? tabId)
    {
        var key = tabId ?? string.Empty;
        lock (_stateLock)
        {
            var removed = _snapshotsByTabId.Remove(key);
            if (_lastSnapshot != null && string.Equals(_lastSnapshot.TabId, key, StringComparison.Ordinal))
            {
                _lastSnapshot = null;
            }

            return removed;
        }
    }

    public void ClearAllSnapshots()
    {
        lock (_stateLock)
        {
            _snapshotsByTabId.Clear();
            _lastSnapshot = null;
        }
    }

    public TabSuspensionSnapshot SuspendTab(WorkspaceTabScope? tabScope, ITabSuspensionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var epoch = Interlocked.Increment(ref _suspensionEpoch);
        var tabId = ResolveTabId(tabScope, target);

        var was3DAnim = SafeReadBool(() => target.Is3DAnimPlaying);
        var was2DAnim = SafeReadBool(() => target.Is2DAnimPlaying);
        var wasScene3DAnim = SafeReadBool(() => target.IsScene3DAnimPlaying);
        var wasLive2D = SafeReadBool(() => target.IsLive2DPlaying);
        var wasParticle = SafeReadBool(() => target.IsParticlePlaying);
        var wasAudio = SafeReadBool(() => target.IsAudioPlaying);
        var wasVideo = SafeReadBool(() => target.IsVideoPlaying);
        var wasShaderPreview = SafeReadBool(() => target.IsShaderPreviewActive);

        TabSuspensionSnapshot snapshot;
        lock (_stateLock)
        {
            if (Volatile.Read(ref _isSuspended) != 0
                && _snapshotsByTabId.TryGetValue(tabId, out var existing))
            {
                snapshot = new TabSuspensionSnapshot(
                    TabId: tabId,
                    SuspensionEpoch: epoch,
                    Was3DAnimPlaying: existing.Was3DAnimPlaying || was3DAnim,
                    Was2DAnimPlaying: existing.Was2DAnimPlaying || was2DAnim,
                    WasScene3DAnimPlaying: existing.WasScene3DAnimPlaying || wasScene3DAnim,
                    WasLive2DPlaying: existing.WasLive2DPlaying || wasLive2D,
                    WasParticlePlaying: existing.WasParticlePlaying || wasParticle,
                    WasAudioPlaying: existing.WasAudioPlaying || wasAudio,
                    WasVideoPlaying: existing.WasVideoPlaying || wasVideo,
                    WasShaderPreviewActive: existing.WasShaderPreviewActive || wasShaderPreview);
            }
            else
            {
                snapshot = new TabSuspensionSnapshot(
                    TabId: tabId,
                    SuspensionEpoch: epoch,
                    Was3DAnimPlaying: was3DAnim,
                    Was2DAnimPlaying: was2DAnim,
                    WasScene3DAnimPlaying: wasScene3DAnim,
                    WasLive2DPlaying: wasLive2D,
                    WasParticlePlaying: wasParticle,
                    WasAudioPlaying: wasAudio,
                    WasVideoPlaying: wasVideo,
                    WasShaderPreviewActive: wasShaderPreview);
            }

            _snapshotsByTabId[tabId] = snapshot;
            _lastSnapshot = snapshot;
        }

        Volatile.Write(ref _isSuspended, 1);

        if (tabScope != null && !tabScope.IsDisposed)
        {
            SafeInvoke(() => tabScope.Suspend());
        }

        SafeInvoke(target.CancelPendingPreviewAndLoads);
        SafeInvoke(target.SuspendScene3DShaderAndRendering);
        SafeInvoke(target.SuspendScene3DStreaming);
        SafeInvoke(target.SuspendMeshPreview);
        SafeInvoke(target.Suspend2DAnimation);
        SafeInvoke(target.SuspendScene3DAnimation);
        SafeInvoke(target.SuspendLive2D);
        SafeInvoke(target.SuspendParticleSystem);
        SafeInvoke(target.SuspendAudioAndVideo);
        SafeInvoke(target.SuspendMaterialShaderPreview);
        SafeInvoke(target.SuspendGalleryThumbnailDecodes);

        return snapshot;
    }

    public bool ResumeTab(
        WorkspaceTabScope? tabScope,
        ITabSuspensionTarget target,
        TabSuspensionSnapshot? explicitSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (tabScope != null)
        {
            if (tabScope.IsDisposed)
            {
                return false;
            }

            var activeTabId = target.ActiveTabId;
            if (!string.IsNullOrWhiteSpace(activeTabId)
                && !string.Equals(tabScope.TabId, activeTabId, StringComparison.Ordinal))
            {
                return false;
            }
        }

        var tabId = ResolveTabId(tabScope, target);
        TabSuspensionSnapshot snapshot;
        lock (_stateLock)
        {
            if (explicitSnapshot != null)
            {
                snapshot = explicitSnapshot;
                _snapshotsByTabId.Remove(tabId);
            }
            else if (_snapshotsByTabId.Remove(tabId, out var stored))
            {
                snapshot = stored;
            }
            else if (_lastSnapshot != null
                && (string.IsNullOrEmpty(tabId)
                    || string.Equals(_lastSnapshot.TabId, tabId, StringComparison.Ordinal)))
            {
                snapshot = _lastSnapshot;
            }
            else
            {
                snapshot = TabSuspensionSnapshot.CreateInactive(tabId, CurrentSuspensionEpoch);
            }

            if (_lastSnapshot != null && string.Equals(_lastSnapshot.TabId, tabId, StringComparison.Ordinal))
            {
                _lastSnapshot = null;
            }
        }

        if (tabScope != null && !tabScope.IsDisposed)
        {
            SafeInvoke(() => tabScope.Resume());
        }

        Volatile.Write(ref _isSuspended, 0);

        SafeInvoke(() => target.ResumeMeshPreview(snapshot.Was3DAnimPlaying));
        SafeInvoke(target.ResumeScene3DShaderAndRendering);
        SafeInvoke(target.ResumeScene3DStreaming);

        if (snapshot.Was2DAnimPlaying)
        {
            SafeInvoke(target.Resume2DAnimation);
        }

        if (snapshot.WasScene3DAnimPlaying)
        {
            SafeInvoke(target.ResumeScene3DAnimation);
        }

        SafeInvoke(() => target.ResumeLive2D(restartTimer: snapshot.WasLive2DPlaying));
        SafeInvoke(() => target.ResumeParticleSystem(restartLoop: snapshot.WasParticlePlaying));
        SafeInvoke(() => target.ResumeAudio(resumePlayback: snapshot.WasAudioPlaying));
        SafeInvoke(() => target.ResumeVideo(resumePlayback: snapshot.WasVideoPlaying));

        if (snapshot.WasShaderPreviewActive)
        {
            SafeInvoke(target.ResumeMaterialShaderPreview);
        }

        SafeInvoke(target.RequestCleanSurfaceRedraw);
        return true;
    }

    public TabQuiescenceStatus CaptureQuiescenceStatus(ITabSuspensionTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);

        return new TabQuiescenceStatus(
            ActiveTimerCount: SafeReadCount(target.GetActiveTimerCount),
            ActiveRafLoopCount: SafeReadCount(target.GetActiveRafLoopCount),
            ActivePrepWaveCount: SafeReadCount(target.GetActivePrepWaveCount),
            ActiveStreamCount: SafeReadCount(target.GetActiveStreamCount),
            PendingNativeMeshRenderCount: SafeReadCount(target.GetPendingNativeMeshRenderCount),
            ActiveMediaPlayerCount: SafeReadCount(target.GetActiveMediaPlayerCount),
            ActiveBackgroundDecodeCount: SafeReadCount(target.GetActiveBackgroundDecodeCount));
    }

    private static string ResolveTabId(WorkspaceTabScope? tabScope, ITabSuspensionTarget target)
    {
        if (tabScope != null && !string.IsNullOrWhiteSpace(tabScope.TabId))
        {
            return tabScope.TabId;
        }

        return target.ActiveTabId ?? string.Empty;
    }

    private static void SafeInvoke(Action action)
    {
        try
        {
            action();
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warning($"Tab suspension action failed: {ex.Message}");
        }
    }

    private static bool SafeReadBool(Func<bool> probe)
    {
        try
        {
            return probe();
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Tab suspension bool probe failed: {ex.Message}");
            return false;
        }
    }

    private static int SafeReadCount(Func<int> probe)
    {
        try
        {
            return Math.Max(0, probe());
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Warning($"Tab suspension count probe failed: {ex.Message}");
            return 0;
        }
    }
}
