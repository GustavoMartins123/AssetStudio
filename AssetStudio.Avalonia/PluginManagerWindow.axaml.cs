#nullable enable
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public static class PluginManagerConverters
{
    private static readonly IBrush LoadedBg = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#2810B981"));
    private static readonly IBrush LoadedBorder = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#8810B981"));
    private static readonly IBrush OutOfProcessBg = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#283B82F6"));
    private static readonly IBrush OutOfProcessBorder = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#883B82F6"));
    private static readonly IBrush ConsentBg = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#30F59E0B"));
    private static readonly IBrush ConsentBorder = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#B8D97706"));
    private static readonly IBrush DangerBg = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#30EF4444"));
    private static readonly IBrush DangerBorder = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#B8DC2626"));
    private static readonly IBrush HighRiskBg = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#30F97316"));
    private static readonly IBrush HighRiskBorder = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#B8EA580C"));
    private static readonly IBrush NeutralBg = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#22808080"));
    private static readonly IBrush NeutralBorder = new SolidColorBrush(global::Avalonia.Media.Color.Parse("#66808080"));

    public static IValueConverter StatusToBackground { get; } = new SafeConverter(static value =>
    {
        if (value is not PluginRuntimeStatus status)
        {
            return NeutralBg;
        }

        return status switch
        {
            PluginRuntimeStatus.Loaded => LoadedBg,
            PluginRuntimeStatus.LegacyDecryptionLoaded => LoadedBg,
            PluginRuntimeStatus.OutOfProcessReady => OutOfProcessBg,
            PluginRuntimeStatus.AwaitingConsent => ConsentBg,
            PluginRuntimeStatus.VerificationFailed => DangerBg,
            PluginRuntimeStatus.Faulted => DangerBg,
            _ => NeutralBg
        };
    });

    public static IValueConverter StatusToBorder { get; } = new SafeConverter(static value =>
    {
        if (value is not PluginRuntimeStatus status)
        {
            return NeutralBorder;
        }

        return status switch
        {
            PluginRuntimeStatus.Loaded => LoadedBorder,
            PluginRuntimeStatus.LegacyDecryptionLoaded => LoadedBorder,
            PluginRuntimeStatus.OutOfProcessReady => OutOfProcessBorder,
            PluginRuntimeStatus.AwaitingConsent => ConsentBorder,
            PluginRuntimeStatus.VerificationFailed => DangerBorder,
            PluginRuntimeStatus.Faulted => DangerBorder,
            _ => NeutralBorder
        };
    });

    public static IValueConverter RiskToBackground { get; } = new SafeConverter(static value =>
    {
        if (value is not ExtensionRiskLevel level)
        {
            return NeutralBg;
        }

        return level switch
        {
            ExtensionRiskLevel.Low => LoadedBg,
            ExtensionRiskLevel.Medium => ConsentBg,
            ExtensionRiskLevel.High => HighRiskBg,
            ExtensionRiskLevel.Critical => DangerBg,
            _ => NeutralBg
        };
    });

    public static IValueConverter RiskToBorder { get; } = new SafeConverter(static value =>
    {
        if (value is not ExtensionRiskLevel level)
        {
            return NeutralBorder;
        }

        return level switch
        {
            ExtensionRiskLevel.Low => LoadedBorder,
            ExtensionRiskLevel.Medium => ConsentBorder,
            ExtensionRiskLevel.High => HighRiskBorder,
            ExtensionRiskLevel.Critical => DangerBorder,
            _ => NeutralBorder
        };
    });

    public static IValueConverter DiagnosticSeverityToBackground { get; } = new SafeConverter(static value =>
    {
        if (value is not ExtensionDiagnosticSeverity severity)
        {
            return NeutralBg;
        }

        return severity switch
        {
            ExtensionDiagnosticSeverity.Error => DangerBg,
            ExtensionDiagnosticSeverity.Warning => ConsentBg,
            _ => OutOfProcessBg
        };
    });

    public static IValueConverter ConformancePassToBackground { get; } = new SafeConverter(static value =>
    {
        return value is bool passed && passed ? LoadedBg : DangerBg;
    });

    private sealed class SafeConverter : IValueConverter
    {
        private readonly Func<object?, object?> _convert;

        public SafeConverter(Func<object?, object?> convert)
        {
            _convert = convert;
        }

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
            => _convert(value);

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}

public sealed partial class PluginManagerWindow : Window
{
    public PluginManagerWindow()
        : this(new PluginManagerViewModel(new PluginRuntimeManager(), initializeOnConstruct: true, ownsRuntimeManager: true))
    {
    }

    public PluginManagerWindow(PluginManagerViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.PickFolderAsync = PickFolderAsync;
        ViewModel.OpenFolderInShell = OpenFolderInShell;
        ViewModel.DispatchToUi = action =>
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                action();
            }
            else
            {
                Dispatcher.UIThread.Post(action);
            }
        };
        ViewModel.RequestClose += OnRequestClose;
    }

    public PluginManagerViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.PickFolderAsync = null;
        ViewModel.OpenFolderInShell = null;
        ViewModel.DispatchToUi = null;
        ViewModel.Dispose();
        base.OnClosed(e);
    }

    private void OnRequestClose()
    {
        Close();
    }

    private async Task<string?> PickFolderAsync(string title, string? suggestedDirectory)
    {
        TopLevel? topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null)
        {
            return null;
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = await TryGetStartFolderAsync(topLevel, suggestedDirectory)
        });

        return folders is { Count: > 0 } ? folders[0].Path.LocalPath : null;
    }

    private static void OpenFolderInShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch
        {
        }
    }

    private static async Task<IStorageFolder?> TryGetStartFolderAsync(TopLevel topLevel, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return null;
        }

        try
        {
            string absolute = Path.GetFullPath(path).Replace('\\', '/');
            if (!absolute.StartsWith("/", StringComparison.Ordinal))
            {
                absolute = "/" + absolute;
            }

            return await topLevel.StorageProvider.TryGetFolderFromPathAsync(new Uri("file://" + absolute));
        }
        catch
        {
            return null;
        }
    }
}
