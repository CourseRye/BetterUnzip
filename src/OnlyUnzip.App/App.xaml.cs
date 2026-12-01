using Microsoft.UI.Xaml;
using OnlyUnzip.Core;

namespace OnlyUnzip.App;

public partial class App : Application
{
    private readonly SingleInstance _instance;
    private readonly IReadOnlyList<string> _startupPaths;
    private MainWindow? _window;

    public App(SingleInstance instance, IReadOnlyList<string> startupPaths)
    {
        _instance = instance;
        _startupPaths = startupPaths;
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Services.Log(e.Exception);
            e.Handled = true;
            _window?.ShowError("程序出现错误：" + e.Exception.Message);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        Services.Initialize();
        _window = new MainWindow();
        Services.MainWindow = _window;
        Notifications.Register(_window);
        _window.Closed += (_, _) => Notifications.Unregister();
        _window.Activate();

        _instance.ArgumentsReceived += paths => _window.DispatcherQueue.TryEnqueue(() =>
        {
            _window.BringToFront();
            if (paths.Count > 0) Services.Engine.Enqueue(paths, TaskSource.CommandLine, ArchiveMode.Extract);
        });
        if (_startupPaths.Count > 0) Services.Engine.Enqueue(_startupPaths, TaskSource.CommandLine, ArchiveMode.Extract);
    }
}
