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

        // 处理中在所有页面顶部显示进度条
        Services.Engine.RunStarted += () => DispatcherQueue.TryEnqueue(() => GlobalProgress.Visibility = Visibility.Visible);
        Services.Engine.RunFinished += summary => DispatcherQueue.TryEnqueue(() =>
        {
            GlobalProgress.Visibility = Visibility.Collapsed;
            Notifications.NotifyIfInBackground(this, summary);
        });
    }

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
        if (DropOverlay.Visibility != Visibility.Visible)
        {
            var s = Services.Settings.Snapshot();
            ExtractTargetHint.Text = s.OutputFolderEnabled && !string.IsNullOrWhiteSpace(s.OutputFolder)
                ? "解压到 " + s.OutputFolder
                : "解压到压缩包旁边";
            DropOverlay.Visibility = Visibility.Visible;
        }
        var findOnly = IsOver(FindTarget, e);
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = findOnly ? "只找密码" : Services.Engine.IsBusy ? "解压，排在当前任务之后" : "解压";
        FindTarget.BorderBrush = (Brush)Application.Current.Resources[findOnly
            ? "AccentFillColorDefaultBrush" : "ControlStrongStrokeColorDefaultBrush"];
        ExtractTarget.Opacity = findOnly ? 0.6 : 1;
    }

    private void Root_DragLeave(object sender, DragEventArgs e)
    {
        // 在落点之间移动也会触发离开事件，只有真正离开窗口时才收起
        var p = e.GetPosition(Root);
        if (p.X <= 0 || p.Y <= 0 || p.X >= Root.ActualWidth || p.Y >= Root.ActualHeight)
            DropOverlay.Visibility = Visibility.Collapsed;
    }

    private static bool IsOver(FrameworkElement element, DragEventArgs e)
    {
        var p = e.GetPosition(element);
        return p.X >= 0 && p.Y >= 0 && p.X <= element.ActualWidth && p.Y <= element.ActualHeight;
    }

    private async void Root_Drop(object sender, DragEventArgs e)
    {
        var findOnly = IsOver(FindTarget, e);
        DropOverlay.Visibility = Visibility.Collapsed;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
        if (paths.Count == 0) return;
        // 不跳转页面，不打断用户正在看的内容；进度显示在顶部
        Services.Engine.Enqueue(paths, TaskSource.User, findOnly ? ArchiveMode.Test : ArchiveMode.Extract);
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
