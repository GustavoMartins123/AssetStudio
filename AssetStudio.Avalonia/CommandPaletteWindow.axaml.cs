#nullable enable
using System;
using AssetStudio.Avalonia.ViewModels;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace AssetStudio.Avalonia;

public sealed partial class CommandPaletteWindow : Window
{
    private bool _closedWithResult;

    public CommandPaletteWindow()
        : this(new CommandPaletteViewModel())
    {
    }

    public CommandPaletteWindow(CommandPaletteViewModel viewModel)
    {
        ViewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        InitializeComponent();
        DataContext = ViewModel;

        ViewModel.SelectionCompleted += OnSelectionCompleted;
        ResultsListBox.DoubleTapped += OnResultsListBoxDoubleTapped;
        AddHandler(KeyDownEvent, OnWindowPreviewKeyDown, RoutingStrategies.Tunnel);
    }

    public CommandPaletteViewModel ViewModel { get; }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Dispatcher.UIThread.Post(() =>
        {
            if (SearchTextBox != null)
            {
                SearchTextBox.Focus();
                SearchTextBox.CaretIndex = SearchTextBox.Text?.Length ?? 0;
            }
        }, DispatcherPriority.Input);
    }

    protected override void OnClosed(EventArgs e)
    {
        ViewModel.SelectionCompleted -= OnSelectionCompleted;
        ResultsListBox.DoubleTapped -= OnResultsListBoxDoubleTapped;
        RemoveHandler(KeyDownEvent, OnWindowPreviewKeyDown);
        base.OnClosed(e);
    }

    private void OnSelectionCompleted(CommandPaletteSelectionResult result)
    {
        if (_closedWithResult)
        {
            return;
        }

        _closedWithResult = true;
        Close(result);
    }

    private void OnResultsListBoxDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel.ExecuteSelectedCommand.CanExecute(null))
        {
            ViewModel.ExecuteSelectedCommand.Execute(null);
        }
    }

    private void OnRowToggleBookmarkClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: CommandPaletteItemViewModel item })
        {
            ViewModel.ToggleBookmarkForItem(item);
            SearchTextBox?.Focus();
        }
    }

    private void OnRowDeleteSavedFilterClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: CommandPaletteItemViewModel item })
        {
            ViewModel.DeleteSavedFilterForItem(item);
            SearchTextBox?.Focus();
        }
    }

    private void OnWindowPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ViewModel.Cancel();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Down)
        {
            ViewModel.MoveSelectionDown();
            ScrollSelectedIntoView();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Up)
        {
            ViewModel.MoveSelectionUp();
            ScrollSelectedIntoView();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            if (ViewModel.ExecuteSelectedCommand.CanExecute(null))
            {
                ViewModel.ExecuteSelectedCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Tab)
        {
            ViewModel.CycleScope(reverse: e.KeyModifiers.HasFlag(KeyModifiers.Shift));
            ScrollSelectedIntoView();
            SearchTextBox?.Focus();
            e.Handled = true;
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.D)
        {
            if (ViewModel.ToggleSelectedBookmarkCommand.CanExecute(null))
            {
                ViewModel.ToggleSelectedBookmarkCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Control && e.Key == Key.Delete)
        {
            if (ViewModel.DeleteSelectedSavedFilterCommand.CanExecute(null))
            {
                ViewModel.DeleteSelectedSavedFilterCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    private void ScrollSelectedIntoView()
    {
        if (ViewModel.SelectedItem != null)
        {
            ResultsListBox.ScrollIntoView(ViewModel.SelectedItem);
        }
    }
}
