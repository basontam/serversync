using System.Windows;
using Hardcodet.Wpf.TaskbarNotification;
using ServerSync.App.ViewModels;
using ServerSync.App.Views;

namespace ServerSync.App;

public partial class App : Application
{
    private TaskbarIcon? _tray;
    private MainViewModel? _mainVm;
    private MainWindow? _mainWindow;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 未处理异常兜底：托盘应用崩溃时用户看不到任何提示，必须显式告知
        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"发生未处理的错误：\n\n{args.Exception.Message}",
                "ServerSync", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };

        _tray = (TaskbarIcon)FindResource("TrayIcon");

        _mainVm = new MainViewModel();
        ShowMainWindow();

        // 引擎可用时立即开始监控
        if (_mainVm.IsEngineReady)
        {
            _ = _mainVm.StartMonitoringCommand.ExecuteAsync(null);
        }
    }

    private void OnOpenMainWindow(object sender, RoutedEventArgs e) => ShowMainWindow();

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            _mainWindow = new MainWindow(_mainVm!);
            _mainWindow.Closed += (_, _) => _mainWindow = null;
        }

        _mainWindow.Show();

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_mainVm is not null)
        {
            _mainVm.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        _tray?.Dispose();
        base.OnExit(e);
    }
}
