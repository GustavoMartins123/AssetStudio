#nullable enable
using System.Collections.Generic;
using System.Threading;
using AssetStudio;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    private CancellationTokenSource? preloaderCts;
    private readonly object preloaderLock = new();
    private readonly HashSet<string> preloadedUniqueIds = new();

    private void UpdatePreloadWindow(AssetItem currentItem)
        => GetLoadingCoordinator().UpdatePreloadWindow(this, currentItem, ref preloaderCts);
}
