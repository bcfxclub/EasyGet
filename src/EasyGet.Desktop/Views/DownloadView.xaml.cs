using System.Collections.Specialized;
using EasyGet.ViewModels;

namespace EasyGet.Views;

public partial class DownloadView : System.Windows.Controls.UserControl
{
    private DownloadViewModel? _observedViewModel;
    private bool _logScrollPending;

    public DownloadView()
    {
        InitializeComponent();
        System.Windows.DataObject.AddPastingHandler(UrlTextBox, OnPastingMediaText);
        LogExpander.Expanded += (_, _) => RequestLogScroll();
        Loaded += DownloadView_Loaded;
        Unloaded += DownloadView_Unloaded;
        DataContextChanged += DownloadView_DataContextChanged;
    }

    private void OnPastingMediaText(object sender, System.Windows.DataObjectPastingEventArgs e)
    {
        // A single-line TextBox otherwise truncates a pasted share at the first newline.
        if (DataContext is not DownloadViewModel vm
            || e.DataObject.GetData(System.Windows.DataFormats.UnicodeText) is not string text)
            return;
        if (vm.TryImportMultipleLinks(text))
            e.CancelCommand();
        else if (text.IndexOfAny(['\r', '\n']) >= 0
                 && Services.ShareUrlExtractor.EnumerateValidUrls(text).FirstOrDefault() is { } url)
        {
            e.CancelCommand();
            vm.Url = url;
        }
    }

    private void DownloadView_Loaded(object sender, System.Windows.RoutedEventArgs e)
        => ObserveViewModel(DataContext as DownloadViewModel);

    private void DownloadView_Unloaded(object sender, System.Windows.RoutedEventArgs e)
        => ObserveViewModel(null);

    private void DownloadView_DataContextChanged(
        object sender,
        System.Windows.DependencyPropertyChangedEventArgs e)
    {
        if (IsLoaded)
            ObserveViewModel(e.NewValue as DownloadViewModel);
    }

    private void ObserveViewModel(DownloadViewModel? viewModel)
    {
        if (ReferenceEquals(_observedViewModel, viewModel))
            return;

        if (_observedViewModel is not null)
            _observedViewModel.LogLines.CollectionChanged -= LogLines_CollectionChanged;

        _observedViewModel = viewModel;
        if (_observedViewModel is not null)
            _observedViewModel.LogLines.CollectionChanged += LogLines_CollectionChanged;
    }

    private void LogLines_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => RequestLogScroll();

    private void RequestLogScroll()
    {
        if (_logScrollPending || !LogExpander.IsExpanded || _observedViewModel is null
            || _observedViewModel.LogLines.Count == 0)
            return;

        _logScrollPending = true;
        LogTextBox.Dispatcher.InvokeAsync(() =>
        {
            _logScrollPending = false;
            if (IsLoaded && LogExpander.IsExpanded)
                LogTextBox.ScrollToEnd();
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
