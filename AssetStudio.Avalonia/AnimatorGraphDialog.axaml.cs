using System;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.ViewModels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace AssetStudio.Avalonia;

public sealed class AnimatorGraphEdgePointConverter : IValueConverter
{
    public static readonly AnimatorGraphEdgePointConverter Start = new(isStart: true);
    public static readonly AnimatorGraphEdgePointConverter End = new(isStart: false);

    private readonly bool _isStart;

    private AnimatorGraphEdgePointConverter(bool isStart)
    {
        _isStart = isStart;
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is AnimatorGraphCanvasEdge edge)
        {
            return _isStart
                ? new Point(edge.StartX, edge.StartY)
                : new Point(edge.EndX, edge.EndY);
        }

        return default(Point);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        throw new NotSupportedException();
    }
}

public sealed partial class AnimatorGraphDialog : Window
{
    private readonly IDialogService _dialogService;
    private readonly IClipboardService _clipboardService;
    private readonly IFileSystemService _fileSystem;

    public AnimatorGraphDialog()
        : this(
            new AnimatorGraphViewModel(),
            dialogService: null,
            clipboardService: null,
            fileSystem: App.TryGetCompositionRoot()?.FileSystem,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal AnimatorGraphDialog(ApplicationCompositionRoot compositionRoot, AnimatorGraphViewModel? viewModel)
        : this(
            viewModel ?? new AnimatorGraphViewModel(),
            dialogService: null,
            clipboardService: null,
            fileSystem: (compositionRoot ?? throw new ArgumentNullException(nameof(compositionRoot))).FileSystem,
            compositionRoot: compositionRoot)
    {
    }

    public AnimatorGraphDialog(AnimatorGraphViewModel viewModel)
        : this(
            viewModel,
            dialogService: null,
            clipboardService: null,
            fileSystem: App.TryGetCompositionRoot()?.FileSystem,
            compositionRoot: App.TryGetCompositionRoot())
    {
    }

    internal AnimatorGraphDialog(
        AnimatorGraphViewModel viewModel,
        IDialogService? dialogService,
        IClipboardService? clipboardService = null,
        IFileSystemService? fileSystem = null)
        : this(viewModel, dialogService, clipboardService, fileSystem, compositionRoot: null)
    {
    }

    private AnimatorGraphDialog(
        AnimatorGraphViewModel viewModel,
        IDialogService? dialogService,
        IClipboardService? clipboardService,
        IFileSystemService? fileSystem,
        ApplicationCompositionRoot? compositionRoot)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _dialogService = dialogService ?? compositionRoot?.CreateDialogService(this) ?? new AvaloniaDialogService(this);
        _clipboardService = clipboardService ?? compositionRoot?.CreateClipboardService(this) ?? new AvaloniaClipboardService(() => this);
        _fileSystem = fileSystem ?? SystemFileSystemService.Instance;
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.SaveJsonAsync = SaveJsonWithPickerAsync;
        ViewModel.SaveDotAsync = SaveDotWithPickerAsync;
        ViewModel.CopyTextAsync = CopyTextToClipboardAsync;
        ViewModel.RequestClose += OnRequestClose;
    }

    public AnimatorGraphViewModel ViewModel { get; }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.RequestClose -= OnRequestClose;
        ViewModel.SaveJsonAsync = null;
        ViewModel.SaveDotAsync = null;
        ViewModel.CopyTextAsync = null;
        ViewModel.NavigateToClipAsync = null;
        base.OnClosed(e);
    }

    private void OnRequestClose()
    {
        Close();
    }

    private Task SaveJsonWithPickerAsync(string jsonContent)
    {
        var stem = AnimationClipMetadataService.SanitizeFileStem(ViewModel.Document.ControllerName);
        return SaveTextWithPickerAsync(
            title: "Export Animator Graph JSON",
            suggestedFileName: $"{stem}_animator_graph.json",
            defaultExtension: "json",
            fileTypeName: "JSON File",
            pattern: "*.json",
            content: jsonContent);
    }

    private Task SaveDotWithPickerAsync(string dotContent)
    {
        var stem = AnimationClipMetadataService.SanitizeFileStem(ViewModel.Document.ControllerName);
        return SaveTextWithPickerAsync(
            title: "Export Animator Graphviz DOT",
            suggestedFileName: $"{stem}_animator_graph.dot",
            defaultExtension: "dot",
            fileTypeName: "Graphviz DOT File",
            pattern: "*.dot",
            content: dotContent);
    }

    private async Task SaveTextWithPickerAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        string fileTypeName,
        string pattern,
        string content)
    {
        var localPath = await _dialogService.PickSaveFileAsync(new SaveFilePickerRequest(
            title: title,
            suggestedFileName: suggestedFileName,
            defaultExtension: defaultExtension,
            showOverwritePrompt: true,
            fileTypeFilters: new[]
            {
                new FileTypeFilterSpec(fileTypeName, pattern)
            }));
        if (string.IsNullOrWhiteSpace(localPath))
        {
            return;
        }

        await _fileSystem.WriteAllTextAsync(
            localPath,
            content,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private async Task CopyTextToClipboardAsync(string text)
    {
        await _clipboardService.SetTextAsync(text);
    }
}
