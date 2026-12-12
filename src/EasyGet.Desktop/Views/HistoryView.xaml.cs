using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EasyGet.Behaviors;
using EasyGet.Controls;
using EasyGet.ViewModels;

namespace EasyGet.Views;

public partial class HistoryView : System.Windows.Controls.UserControl
{
    private const string HistoryItemsDataFormat = "EasyGet.HistoryItems";
    private const double HistoryCardSlotWidth = 280;
    private const double HistoryFolderRailMinWidth = 220;
    private const double HistoryFolderRailMaxWidth = 360;
    private const int LargeFolderAnimationThreshold = 20;
    private Point _historyDragStart;
    private bool _historyDragCanStart;
    private bool _historyDragWasInitiated;
    private HistoryViewModel? _observedViewModel;
    private readonly DispatcherTimer _scrollResetTimer;

    public HistoryView()
    {
        InitializeComponent();
        _scrollResetTimer = new DispatcherTimer(DispatcherPriority.ContextIdle, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(140)
        };
        _scrollResetTimer.Tick += (_, _) =>
        {
            _scrollResetTimer.Stop();
            FindVisualChild<ScrollViewer>(HistoryList)?.ScrollToTop();
        };
    }

    public void FocusSearch()
    {
        HistorySearchBox.Focus();
        Keyboard.Focus(HistorySearchBox);
        HistorySearchBox.SelectAll();
    }

    private async void HistoryView_Loaded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (DataContext is HistoryViewModel vm)
        {
            ObserveViewModel(vm);
            await vm.EnsureHistoryLoadedAsync();
            ScrollHistoryToTop();
        }
    }

    private void HistoryView_Unloaded(object sender, RoutedEventArgs e)
    {
        _scrollResetTimer.Stop();
        ObserveViewModel(null);
    }

    private void HistoryView_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not HistoryViewModel vm || NewFolderPopup.IsOpen)
            return;

        if (e.Key == Key.Escape)
            e.Handled = UiCommands.TryExecute(vm.ClearSelectionCommand);
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control
                 && vm.HasDisplayedHistoryCards && !IsTextEntryElement(e.OriginalSource as DependencyObject))
            e.Handled = UiCommands.TryExecute(vm.SelectAllVisibleCommand);
    }

    private void ObserveViewModel(HistoryViewModel? viewModel)
    {
        if (ReferenceEquals(_observedViewModel, viewModel))
            return;
        if (_observedViewModel is not null)
            _observedViewModel.PropertyChanged -= HistoryViewModel_PropertyChanged;
        _observedViewModel = viewModel;
        if (viewModel is not null)
            viewModel.PropertyChanged += HistoryViewModel_PropertyChanged;
    }

    private void HistoryViewModel_PropertyChanged(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(HistoryViewModel.SelectedFolderId)
            or nameof(HistoryViewModel.SelectedBatchKey)
            or nameof(HistoryViewModel.SelectedMediaFilter)
            or nameof(HistoryViewModel.SearchKeyword))
        {
            ScrollHistoryToTop();

            if (e.PropertyName is not nameof(HistoryViewModel.SearchKeyword))
                AnimateContentTransition();
        }
    }

    private void ScrollHistoryToTop()
    {
        _scrollResetTimer.Stop();
        _scrollResetTimer.Start();
        Dispatcher.BeginInvoke(
            DispatcherPriority.ContextIdle,
            new Action(() => FindVisualChild<ScrollViewer>(HistoryList)?.ScrollToTop()));
    }

    private void AnimateContentTransition()
    {
        if (DataContext is HistoryViewModel { VisibleHistoryCount: > LargeFolderAnimationThreshold })
        {
            HistoryContentHost.BeginAnimation(OpacityProperty, null);
            HistoryContentTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            return;
        }

        Dispatcher.InvokeAsync(() => Motion.Enter(HistoryContentHost, 0.58, 8, 220), DispatcherPriority.Render);
    }

    private void HistoryList_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is not HistoryViewModel vm || e.NewSize.Width <= 0)
            return;

        var columnCount = Math.Max(
            1,
            (int)Math.Floor((e.NewSize.Width + 16) / HistoryCardSlotWidth));
        vm.SetHistoryCardColumnCount(columnCount);
    }

    private static void FocusAndSelect(TextBox textBox)
        => textBox.Dispatcher.InvokeAsync(() =>
        {
            textBox.Focus();
            textBox.SelectAll();
        }, DispatcherPriority.Input);

    private void NewFolderPopup_Opened(object? sender, EventArgs e)
        => FocusAndSelect(NewFolderTextBox);

    private void CloseNewFolder_Click(object sender, RoutedEventArgs e)
        => NewFolderToggle.IsChecked = false;

    private void NewFolderTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape || (e.Key == Key.Enter && DataContext is HistoryViewModel vm
            && UiCommands.TryExecute(vm.CreateFolderCommand)))
        {
            NewFolderToggle.IsChecked = false;
            e.Handled = true;
        }
    }

    private void CompactFolder_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not HistoryViewModel vm || sender is not ComboBox combo)
            return;
        switch (combo.SelectedItem)
        {
            case HistoryFolder folder:
                vm.SelectFolderCommand.Execute(folder);
                break;
            case DownloadHistoryGroup group:
                vm.SelectBatchFolderCommand.Execute(group);
                break;
        }
    }

    private void HistoryFolderRailResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
        => ResizeHistoryFolderRail(e.HorizontalChange);

    private void HistoryFolderRailResizeThumb_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        var widthDelta = e.Key switch
        {
            Key.Left => -16,
            Key.Right => 16,
            _ => 0
        };
        if (widthDelta == 0)
            return;

        ResizeHistoryFolderRail(widthDelta);
        e.Handled = true;
    }

    private void ResizeHistoryFolderRail(double widthDelta)
    {
        var currentWidth = double.IsNaN(HistoryFolderRailHost.Width)
            ? HistoryFolderRailHost.ActualWidth
            : HistoryFolderRailHost.Width;
        HistoryFolderRailHost.Width = Math.Clamp(
            currentWidth + widthDelta,
            HistoryFolderRailMinWidth,
            HistoryFolderRailMaxWidth);
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
                return match;
            var descendant = FindVisualChild<T>(child);
            if (descendant is not null)
                return descendant;
        }

        return null;
    }

    private void HistoryCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _historyDragStart = e.GetPosition(this);
        _historyDragCanStart = !IsInteractiveCardElement(e.OriginalSource as DependencyObject);
        _historyDragWasInitiated = false;
    }

    private void HistoryCard_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_historyDragCanStart
            || e.LeftButton != MouseButtonState.Pressed
            || sender is not FrameworkElement element
            || element.DataContext is not DownloadHistory history
            || DataContext is not HistoryViewModel vm)
        {
            return;
        }

        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _historyDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - _historyDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var ids = vm.PrepareHistoryDrag(history.Id).ToArray();
        if (ids.Length == 0)
            return;

        var data = new DataObject();
        data.SetData(HistoryItemsDataFormat, ids);
        _historyDragWasInitiated = true;
        DragDrop.DoDragDrop(element, data, DragDropEffects.Move);
        e.Handled = true;
    }

    private void HistoryCard_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var shouldToggle = _historyDragCanStart
                           && !_historyDragWasInitiated
                           && e.ClickCount == 1
                           && !IsInteractiveCardElement(e.OriginalSource as DependencyObject);
        _historyDragCanStart = false;

        if (!shouldToggle
            || sender is not FrameworkElement
            {
                DataContext: DownloadHistory history
            } element)
        {
            return;
        }

        history.IsSelected = !history.IsSelected;
        e.Handled = true;
    }

    private static bool IsInteractiveCardElement(DependencyObject? source)
        => HasAncestor(source, static element => element is ButtonBase);

    private static bool IsTextEntryElement(DependencyObject? source)
        => HasAncestor(source, static element => element is TextBoxBase or PasswordBox or ComboBox);

    private static bool HasAncestor(DependencyObject? source, Predicate<DependencyObject> match)
    {
        while (source is not null)
        {
            if (match(source))
                return true;
            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void HistoryFolder_DragOver(object sender, DragEventArgs e)
    {
        var canAcceptDrop = sender is FrameworkElement
        {
            DataContext: HistoryFolder { CanAcceptDrop: true }
        };
        e.Effects = e.Data.GetDataPresent(HistoryItemsDataFormat) && canAcceptDrop
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void HistoryFolder_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(HistoryItemsDataFormat)
            || e.Data.GetData(HistoryItemsDataFormat) is not long[] ids
            || ids.Length == 0
            || DataContext is not HistoryViewModel vm
            || sender is not FrameworkElement element)
        {
            e.Handled = true;
            return;
        }

        var folderId = element.DataContext is HistoryFolder folder
            ? folder.Id
            : element.Tag is long longId
                ? longId
                : long.TryParse(element.Tag?.ToString(), out var parsed)
                    ? parsed
                    : -1;
        if (folderId >= 0)
            await vm.MoveItemsToFolderAsync(ids, folderId);

        e.Handled = true;
    }

    private void FolderRenameTextBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is TextBox textBox && e.NewValue is true)
            FocusAndSelect(textBox);
    }

    private void FolderRenameTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: HistoryFolder folder }
            || DataContext is not HistoryViewModel vm)
        {
            return;
        }

        System.Windows.Input.ICommand? command = e.Key switch
        {
            Key.Enter => vm.SaveRenameFolderCommand,
            Key.Escape => vm.CancelRenameFolderCommand,
            _ => null
        };
        e.Handled = UiCommands.TryExecute(command, folder);
    }
}
