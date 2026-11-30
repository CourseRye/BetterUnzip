using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OnlyUnzip.App.Pages;
using OnlyUnzip.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;

namespace OnlyUnzip.App;

public sealed partial class MainWindow : Window
{
    private readonly Dictionary<string, Type> _pages = new()
    {
        ["home"] = typeof(HomePage),
        ["password"] = typeof(PasswordPage),
        ["history"] = typeof(HistoryPage),
        ["settings"] = typeof(SettingsPage),
        ["about"] = typeof(AboutPage),
    };

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));

        var s = Services.Settings.Snapshot();
        AppWindow.Resize(new SizeInt32(Math.Max(420, s.WindowWidth), Math.Max(480, s.WindowHeight)));
        ApplySettings(s);
        Services.Settings.Changed += () => DispatcherQueue.TryEnqueue(() => ApplySettings(Services.Settings.Snapshot()));
        AppWindow.Closing += (_, _) => SaveWindowSize();

        ContentFrame.Navigate(typeof(HomePage));
        if (Services.MigrationMessage is { } msg) ShowInfo(msg, InfoBarSeverity.Success);
    }

    private void ApplySettings(AppSettings s)
    {
        if (AppWindow.Presenter is OverlappedPresenter p) p.IsAlwaysOnTop = s.TopMost;
        ModeBadge.Text = s.Mode == ArchiveMode.Extract ? "解压模式" : "测试模式";
    }

    private void SaveWindowSize()
    {
        var size = AppWindow.Size;
        Services.Settings.Update(s =>
        {
            s.WindowWidth = size.Width;
            s.WindowHeight = size.Height;
        });
    }

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer?.Tag is string tag && _pages.TryGetValue(tag, out var type) &&
            ContentFrame.CurrentSourcePageType != type)
            ContentFrame.Navigate(type);
    }

    public void NavigateHome()
    {
        Nav.SelectedItem = Nav.MenuItems[0];
    }

    // ---------- 拖放：拖到窗口任意位置都交给任务引擎，任务进行中也可以继续拖入 ----------

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = Services.Engine.IsBusy ? "加入队列" : "开始处理";
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        if (e.Handled || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        if (paths.Count == 0) return;
        NavigateHome();
        Services.Engine.Enqueue(paths);
    }

    // ---------- 提示 ----------

    public void ShowError(string message) => ShowInfo(message, InfoBarSeverity.Error);

    public void ShowInfo(string message, InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        GlobalInfo.Message = message;
        GlobalInfo.Severity = severity;
        GlobalInfo.IsOpen = true;
    }

    public nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public void BringToFront()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        SetForegroundWindow(Handle);
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);
}
