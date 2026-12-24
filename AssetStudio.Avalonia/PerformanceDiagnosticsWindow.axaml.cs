#nullable enable
using System;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public partial class PerformanceDiagnosticsWindow : Window
{
    public PerformanceDiagnosticsWindow()
        : this(new PerformanceDiagnosticsViewModel(new PerformanceDiagnosticsSampler(), ownsSampler: true))
    {
    }

    public PerformanceDiagnosticsWindow(PerformanceDiagnosticsViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();

        ViewModel.RequestClose += OnRequestClose;
        DataContext = ViewModel;
    }

    public PerformanceDiagnosticsViewModel ViewModel { get; }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        ViewModel.Activate(CreateDispatcherTimer, enableDetailedCollectionOnOpen: true);
    }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.Deactivate();
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnRequestClose() => Close();

    private static IDisposable CreateDispatcherTimer(TimeSpan interval, Action tickAction)
    {
        var timer = new DispatcherTimer { Interval = interval };
        EventHandler handler = (_, _) => tickAction();
        timer.Tick += handler;
        timer.Start();
        return new DispatcherTimerLease(timer, handler);
    }

    private sealed class DispatcherTimerLease : IDisposable
    {
        private DispatcherTimer? _timer;
        private EventHandler? _handler;

        public DispatcherTimerLease(DispatcherTimer timer, EventHandler handler)
        {
            _timer = timer;
            _handler = handler;
        }

        public void Dispose()
        {
            var timer = Interlocked.Exchange(ref _timer, null);
            var handler = Interlocked.Exchange(ref _handler, null);
            if (timer != null)
            {
                timer.Stop();
                if (handler != null)
                {
                    timer.Tick -= handler;
                }
            }
        }
    }
}
