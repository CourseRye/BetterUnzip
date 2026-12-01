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

        // 处理中在所有页面顶部显示进度条
        Services.Engine.RunStarted += () => DispatcherQueue.TryEnqueue(() => GlobalProgress.Visibility = Visibility.Visible);
        Services.Engine.RunFinished += summary => DispatcherQueue.TryEnqueue(() =>
        {
            GlobalProgress.Visibility = Visibility.Collapsed;
            Notifications.NotifyIfInBackground(this, summary);
        });

        Updates.Changed += ShowUpdate;
        if (Program.JustUpdated) ShowInfo($"已更新到版本 {Updates.CurrentVersion}，设置和密码本都已保留", InfoBarSeverity.Success);
    }

    // ---------- 更新 ----------

    private bool _updateDismissed;

    private void ShowUpdate()
    {
        var info = Updates.Info;
        UpdateProgress.Visibility = Visibility.Collapsed;
        UpdateButton.Visibility = Visibility.Visible;
        UpdateButton.IsEnabled = true;
        UpdateBar.IsClosable = true;
        UpdateBar.Severity = InfoBarSeverity.Informational;
        UpdateBar.Title = info is null ? "" : $"新版本 {info.Version}";
        switch (Updates.Current)
        {
            case Updates.Stage.Available when !_updateDismissed:
                UpdateBar.Message = Updates.CanInstall
                    ? "只替换程序文件，设置、密码本和历史都会保留"
                    : "程序所在的文件夹不能直接写入，请到发布页下载新版";
                UpdateButton.Content = Updates.CanInstall ? "更新并重启" : "前往下载";
                break;
            case Updates.Stage.Downloading:
                UpdateBar.Message = $"正在下载 {Updates.Progress:P0}";
                UpdateProgress.Value = Updates.Progress;
                UpdateProgress.Visibility = Visibility.Visible;
                UpdateButton.Visibility = Visibility.Collapsed;
                UpdateBar.IsClosable = false;
                break;
            case Updates.Stage.WaitingForIdle:
                UpdateBar.Message = "新版本已装好，当前解压完成后自动重启";
                UpdateButton.Visibility = Visibility.Collapsed;
                UpdateBar.IsClosable = false;
                break;
            case Updates.Stage.Restarting:
                UpdateBar.Message = "正在重启…";
                UpdateButton.Visibility = Visibility.Collapsed;
                UpdateBar.IsClosable = false;
                break;
            case Updates.Stage.Failed:
                UpdateBar.Severity = InfoBarSeverity.Warning;
                UpdateBar.Message = "更新没有完成，当前版本不受影响，可以到发布页手动下载";
                UpdateButton.Content = "前往下载";
                break;
            default:
                UpdateBar.IsOpen = false;
                return;
        }
        UpdateBar.IsOpen = true;
    }

    private void UpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (Updates.Current == Updates.Stage.Failed) Updates.OpenReleasePage();
        else Updates.Install();
    }

    private void UpdateBar_CloseButtonClick(InfoBar sender, object args) => _updateDismissed = true;

    private void ApplySettings(AppSettings s)
    {
        if (AppWindow.Presenter is OverlappedPresenter p) p.IsAlwaysOnTop = s.TopMost;
        PinButton.IsChecked = s.TopMost;
        ToolTipService.SetToolTip(PinButton, s.TopMost ? "取消置顶" : "窗口置顶");
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        var on = PinButton.IsChecked == true;
        Services.Settings.Update(s => s.TopMost = on);
    }

    private void GlobalProgress_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => NavigateHome();

    /// <summary>窗口当前是否在前台。</summary>
    public bool IsForeground => GetForegroundWindow() == Handle;

    public void SaveWindowSize()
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
        var busy = Services.Engine.IsBusy;
        if (DropOverlay.Visibility != Visibility.Visible)
        {
            DropOverlayHint.Text = busy ? "排在当前任务之后，解压到压缩包旁边" : "解压到压缩包旁边，成功后压缩包移到回收站";
            DropOverlay.Visibility = Visibility.Visible;
        }
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = busy ? "排队解压" : "解压";
    }

    private void Root_DragLeave(object sender, DragEventArgs e)
    {
        // 在子元素之间移动也会触发离开事件，只有真正离开窗口时才收起
        var p = e.GetPosition(Root);
        if (p.X <= 0 || p.Y <= 0 || p.X >= Root.ActualWidth || p.Y >= Root.ActualHeight)
            DropOverlay.Visibility = Visibility.Collapsed;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        if (paths.Count == 0) return;
        // 不跳转页面，不打断用户正在看的内容；进度显示在顶部
        Services.Engine.Enqueue(paths, TaskSource.User, ArchiveMode.Extract);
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

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
