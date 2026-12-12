using System.Windows;
using System.Windows.Input;
using EasyGet.Controls;
using EasyGet.ViewModels;

namespace EasyGet.Views;

public partial class BatchDownloadView : System.Windows.Controls.UserControl
{
    public BatchDownloadView()
    {
        InitializeComponent();
    }

    private void LocateMissingTitle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { CommandParameter: System.Windows.Controls.ListBox list }
            || DataContext is not BatchDownloadViewModel vm
            || vm.PendingItems.FirstOrDefault(item => string.IsNullOrWhiteSpace(item.Title)) is not { } draft)
            return;

        list.ScrollIntoView(draft);
        // Wait for the virtualized row to be realized before moving the keyboard focus.
        Dispatcher.InvokeAsync(() =>
        {
            if (list.ItemContainerGenerator.ContainerFromItem(draft) is UIElement row)
                row.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    public bool TryHandleQueueShortcut(Key key)
    {
        if (QueueList.SelectedItem is not DownloadTask task
            || DataContext is not BatchDownloadViewModel vm)
        {
            return false;
        }

        ICommand? command = (key, task.Status) switch
        {
            (Key.Space, DownloadStatus.Downloading) => vm.PauseTaskCommand,
            (Key.Space, DownloadStatus.Paused) => vm.ResumeTaskCommand,
            (Key.Delete, _) => vm.CancelTaskCommand,
            _ => null
        };
        return UiCommands.TryExecute(command, task.Id);
    }

    private void OverflowButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { ContextMenu: { } menu } button)
            return;

        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void UserControl_DragOver(object sender, System.Windows.DragEventArgs e)
    {
        if (DataContext is BatchDownloadViewModel { CanEditPlaylistPreview: true, IsBatchDownloadMode: true }
            && (e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(DataFormats.UnicodeText)))
        {
            e.Effects = System.Windows.DragDropEffects.Copy;
            DragDropOverlay.Visibility = Visibility.Visible;
            DragDropOverlay.Opacity = 1;
        }
        else
        {
            e.Effects = System.Windows.DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void UserControl_DragLeave(object sender, System.Windows.DragEventArgs e)
    {
        DragDropOverlay.Visibility = Visibility.Collapsed;
        DragDropOverlay.Opacity = 0;
        e.Handled = true;
    }

    private async void UserControl_Drop(object sender, System.Windows.DragEventArgs e)
    {
        e.Handled = true;
        DragDropOverlay.Visibility = Visibility.Collapsed;
        DragDropOverlay.Opacity = 0;

        if (DataContext is not BatchDownloadViewModel { IsBatchDownloadMode: true } vm)
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
            await vm.ImportTextFilesAsync(files);
        else if (e.Data.GetData(DataFormats.UnicodeText) is string text)
            vm.ImportText(text);
    }
}
