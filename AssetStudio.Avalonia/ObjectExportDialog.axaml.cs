using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AssetStudio.Avalonia;

internal sealed record ObjectExportItem(string Name, ClassIDType Type, ExportObjectReference Reference)
{
    public override string ToString() => $"{Name} ({Type}, {Reference.File.fileName}, {Reference.PathID})";
}

internal sealed record ExportDependencyItem(SerializedFile File)
{
    public override string ToString() => $"{File.fileName} ({File.originalPath})";
}

internal sealed record ObjectExportDialogResult(ObjectExportItem Primary, string Mode, bool ChooseAssemblies,
    IReadOnlyList<ObjectExportItem> Extras, IReadOnlyList<SerializedFile> Dependencies);

public sealed partial class ObjectExportDialog : Window
{
    private readonly IReadOnlyList<ObjectExportItem> items = [];

    public ObjectExportDialog() => InitializeComponent();

    internal ObjectExportDialog(IReadOnlyList<ObjectExportItem> items, IEnumerable<SerializedFile> files) : this()
    {
        this.items = items;
        Dependencies.ItemsSource = files.OrderBy(f => f.fileName).Select(f => new ExportDependencyItem(f)).ToList();
        Primary.ItemsSource = items;
        Primary.SelectedIndex = 0;
    }

    private void PrimaryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (Primary.SelectedItem is not ObjectExportItem primary) return;
        Mode.ItemsSource = ObjectExportService.ModesFor(primary.Type);
        Mode.SelectedIndex = 0;
        UpdateOptions();
    }

    private void ModeChanged(object? sender, SelectionChangedEventArgs e) => UpdateOptions();

    private void UpdateOptions()
    {
        if (Mode.SelectedItem is not string mode || Primary.SelectedItem is not ObjectExportItem primary) return;
        var hierarchy = ObjectExportService.IsHierarchy(mode);
        var model = ObjectExportService.IsModel(mode);
        var extras = items.Where(i => i != primary && ((hierarchy && i.Type is ClassIDType.Material or ClassIDType.Texture2D)
            || (model && i.Type is ClassIDType.GameObject or ClassIDType.AnimationClip))).ToArray();
        Extras.ItemsSource = extras;
        ExtrasPanel.IsVisible = extras.Length > 0;
        DependencyPanel.IsVisible = hierarchy;
        UseAssemblies.IsVisible = mode == "dump";
    }

    private void CancelClick(object? sender, RoutedEventArgs e) => Close();

    private void ExportClick(object? sender, RoutedEventArgs e)
    {
        if (Primary.SelectedItem is ObjectExportItem primary && Mode.SelectedItem is string mode)
            Close(new ObjectExportDialogResult(primary, mode, mode == "dump" && UseAssemblies.IsChecked == true,
                Extras.SelectedItems!.Cast<ObjectExportItem>().ToArray(),
                DependencyPanel.IsVisible
                    ? Dependencies.SelectedItems!.Cast<ExportDependencyItem>().Select(i => i.File).ToArray()
                    : []));
    }
}
