#nullable enable
using System;
using System.Globalization;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using AssetStudio.Extensions;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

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
    private readonly IDialogService _dialogService;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IProcessLauncher _processLauncher;

    public PluginManagerWindow()
        : this(
            new PluginManagerViewModel(new PluginRuntimeManager(), initializeOnConstruct: true, ownsRuntimeManager: true),
            dialogService: null,
            uiDispatcher: App.TryGetCompositionRoot()?.UiDispatcher,
            processLauncher: App.TryGetCompositionRoot()?.ProcessLauncher,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal PluginManagerWindow(ApplicationCompositionRoot compositionRoot, PluginManagerViewModel? viewModel)
        : this(
            viewModel ?? new PluginManagerViewModel(new PluginRuntimeManager(), initializeOnConstruct: true, ownsRuntimeManager: true),
            dialogService: null,
            uiDispatcher: (compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot))).UiDispatcher,
            processLauncher: compositionRoot.ProcessLauncher,
            compositionRoot: compositionRoot)
    {
    }

    public PluginManagerWindow(PluginManagerViewModel viewModel)
        : this(
            viewModel,
            dialogService: null,
            uiDispatcher: App.TryGetCompositionRoot()?.UiDispatcher,
            processLauncher: App.TryGetCompositionRoot()?.ProcessLauncher,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal PluginManagerWindow(
        PluginManagerViewModel viewModel,
        IDialogService? dialogService,
        IUiDispatcher? uiDispatcher = null,
        IProcessLauncher? processLauncher = null)
        : this(viewModel, dialogService, uiDispatcher, processLauncher, compositionRoot: null)
    {
    }

    private PluginManagerWindow(
        PluginManagerViewModel viewModel,
        IDialogService? dialogService,
        IUiDispatcher? uiDispatcher,
        IProcessLauncher? processLauncher,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogService = dialogService ?? compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        _uiDispatcher = uiDispatcher ?? AvaloniaUiDispatcher.Instance;
        _processLauncher = processLauncher ?? SystemProcessLauncher.Instance;
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.PickFolderAsync = PickFolderAsync;
        ViewModel.OpenFolderInShell = OpenFolderInShell;
        ViewModel.DispatchToUi = action =>
        {
            if (_uiDispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                _uiDispatcher.Post(action);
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

    private Task<string?> PickFolderAsync(string title, string? suggestedDirectory)
    {
        return _dialogService.PickOpenFolderAsync(new FolderPickerRequest(
            title: title,
            allowMultiple: false,
            suggestedStartDirectory: suggestedDirectory));
    }

    private void OpenFolderInShell(string path)
    {
        _processLauncher.OpenPathInExplorer(path);
    }
}
