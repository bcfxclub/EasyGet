using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using EasyGet.Controls;
using EasyGet.ViewModels;
using EasyGet.Views;
using Microsoft.Extensions.DependencyInjection;

namespace EasyGet;

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private readonly MainViewModel _viewModel;
    private readonly ConfigService _configService;
    private readonly WindowPlacementManager _windowPlacement;
    private readonly TrayIconService? _trayIconService;
    private bool _exitRequested;
    private bool _closeInProgress;
    private bool _closeCommitted;

    public MainWindow(
        MainViewModel viewModel,
        ConfigService configService,
        TrayIconService? trayIconService = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _configService = configService;
        _trayIconService = trayIconService;
        DataContext = _viewModel;
        _windowPlacement = new WindowPlacementManager(this, _configService.Config.Window);
        _windowPlacement.PrepareInitialBounds();

        SourceInitialized += MainWindow_SourceInitialized;

        Loaded += async (_, _) =>
        {
            await InitializeLoadedServicesAsync(
                _viewModel.InitializeAsync,
                _trayIconService is null ? null : () => _trayIconService.TryInitialize());
        };

        Closing += MainWindow_Closing;
        Closed += (_, _) => _windowPlacement.Dispose();

        Activated += MainWindow_Activated;
        PreviewKeyDown += MainWindow_PreviewKeyDown;
        SizeChanged += (_, _) => _viewModel.IsCompactLayout = ActualWidth <= 1180;
        StateChanged += MainWindow_StateChanged;
        if (_trayIconService is not null)
        {
            _trayIconService.ShowRequested += RestoreFromTray;
            _trayIconService.ExitRequested += ExitFromTray;
        }
        _viewModel.IsCompactLayout = Width <= 1180;
    }

    internal static async Task InitializeLoadedServicesAsync(
        Func<Task> initializeMainViewModel,
        Func<bool>? tryInitializeTrayIcon)
    {
        ArgumentNullException.ThrowIfNull(initializeMainViewModel);

        await initializeMainViewModel();
        if (tryInitializeTrayIcon is null)
            return;

        try
        {
            _ = tryInitializeTrayIcon();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MainWindow] Tray initialization was skipped: {ex.Message}");
        }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        TryEnableDarkSystemTitleBar();
        _windowPlacement.InitializeSource();
    }

    private async void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeCommitted)
            return;

        e.Cancel = true;
        if (_closeInProgress)
            return;

        var trayAvailable = !_exitRequested
                            && _trayIconService?.TryInitialize() == true;
        if (ShouldHideWindowOnClose(_exitRequested, trayAvailable))
        {
            SaveWindowState();
            Hide();
            return;
        }

        _closeInProgress = true;
        try
        {
            SaveWindowState();
            var settingsSaved = await _viewModel.SettingsVM.FlushPendingSaveAsync();
            var configSaved = await _configService.SaveAsync();
            if (!settingsSaved || !configSaved)
            {
                _exitRequested = false;
                _closeInProgress = false;
                RestoreFromTray();
                System.Windows.MessageBox.Show(
                    this,
                    "设置保存失败，EasyGet 暂未退出。请检查配置目录权限后重试。",
                    "EasyGet",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            _closeCommitted = true;
            if (System.Windows.Application.Current is { } application)
                application.Shutdown();
            else
                Close();
        }
        catch (Exception)
        {
            _exitRequested = false;
            _closeInProgress = false;
            RestoreFromTray();
            System.Windows.MessageBox.Show(
                this,
                "设置保存时发生异常，EasyGet 暂未退出，请重试。",
                "EasyGet",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    internal static bool ShouldHideWindowOnClose(bool explicitExitRequested, bool trayAvailable)
        => !explicitExitRequested && trayAvailable;

    private void MainWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var ctrl = Keyboard.Modifiers == ModifierKeys.Control;
        var editing = Keyboard.FocusedElement is TextBoxBase or PasswordBox;
        var page = PageHost.Content;

        // Ctrl + 1~4
        if (ctrl && ResolveNavigationShortcut(e.Key) is { } destination)
            e.Handled = UiCommands.TryExecute(_viewModel.NavigateCommand, destination);
        else if (ctrl && e.Key == Key.F && page is HistoryView history)
        {
            history.FocusSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
            e.Handled = HandleEscape(page);
        // Ctrl + V outside native text controls.
        else if (ctrl && e.Key == Key.V && !editing)
        {
            try
            {
                _viewModel.AcceptMediaText(Clipboard.GetText());
            }
            catch (COMException)
            {
                _viewModel.ShowInfoToast("剪贴板正被占用，请稍后再试。");
            }
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.None && !editing)
        {
            e.Handled = page switch
            {
                BatchDownloadView batch when e.Key is Key.Space or Key.Delete => batch.TryHandleQueueShortcut(e.Key),
                HistoryView when e.Key == Key.Delete => UiCommands.TryExecute(_viewModel.HistoryVM.DeleteSelectedCommand),
                _ => false
            };
        }
    }

    private bool HandleEscape(object page)
    {
        var batch = _viewModel.BatchDownloadVM;
        if (page is BatchDownloadView && batch.IsBatchDownloadMode && batch.IsResolvingNames
            && UiCommands.TryExecute(batch.EditBatchInputCommand))
            return true;
        if (_viewModel.DownloadVM.IsParsing)
            return UiCommands.TryExecute(_viewModel.DownloadVM.CancelParseCommand);
        if (page is HistoryView && UiCommands.TryExecute(_viewModel.HistoryVM.ClearSelectionCommand))
            return true;
        return _viewModel.Notifications.Count > 0 && UiCommands.TryExecute(_viewModel.DismissNotificationCommand);
    }

    internal static string? ResolveNavigationShortcut(Key key)
        => key switch
        {
            Key.D1 => "download",
            Key.D2 => "batch",
            Key.D3 => "history",
            Key.D4 => "settings",
            _ => null
        };

    private void MainWindow_Activated(object? sender, EventArgs e)
    {
        try
        {
            if (_viewModel.SettingsVM.ClipboardMonitoringEnabled
                && System.Windows.Clipboard.ContainsText())
            {
                var text = System.Windows.Clipboard.GetText();
                _viewModel.DownloadVM.CheckClipboardAndPrompt(text);
            }
        }
        catch (COMException)
        {
            // Ignore clipboard access errors if other processes occupy it
        }
        catch (Exception)
        {
            // General safety net
        }
    }

    private void TryEnableDarkSystemTitleBar()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        var useDarkMode = 1;
        var cornerPreference = DWMWCP_ROUND;
        try
        {
            _ = DwmSetWindowAttribute(handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref useDarkMode, sizeof(int));
            _ = DwmSetWindowAttribute(handle, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));
        }
        catch (DllNotFoundException)
        {
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    private void SaveWindowState()
        => _windowPlacement.Save();

    private void TopBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }

        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_configService.Config.MinimizeToTray
            && _trayIconService?.TryInitialize() == true)
        {
            Hide();
            _trayIconService.ShowNotification("EasyGet", "EasyGet 正在系统托盘中运行。");
            return;
        }

        WindowState = System.Windows.WindowState.Minimized;
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == System.Windows.WindowState.Minimized
            && _configService.Config.MinimizeToTray
            && _trayIconService?.TryInitialize() == true)
        {
            Hide();
        }
    }

    internal void RestoreAndActivate()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(RestoreAndActivate);
            return;
        }

        Show();
        if (WindowState == System.Windows.WindowState.Minimized)
            WindowState = System.Windows.WindowState.Normal;
        Activate();
    }

    internal void AcceptExternalUrl(string url)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(() => AcceptExternalUrl(url));
            return;
        }

        RestoreAndActivate();
        _viewModel.AcceptMediaText(url);
    }

    private void RestoreFromTray()
        => RestoreAndActivate();

    private void ExitFromTray() => Dispatcher.Invoke(() =>
                                        {
                                            _exitRequested = true;
                                            Close();
                                        });

    private void MaximizeButton_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize() => WindowState = WindowState == System.Windows.WindowState.Maximized
            ? System.Windows.WindowState.Normal
            : System.Windows.WindowState.Maximized;

    private void ToastCard_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is NotificationItem item)
        {
            item.Pause();
        }
    }

    private void ToastCard_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (sender is FrameworkElement element && element.DataContext is NotificationItem item)
        {
            item.Resume();
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd,
        int dwAttribute,
        ref int pvAttribute,
        int cbAttribute);
}
