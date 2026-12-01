using System.Runtime.InteropServices;
using Microsoft.UI.Input;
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
    private static readonly Dictionary<Type, string> Titles = new()
    {
        [typeof(HomePage)] = "BetterUnzip",
        [typeof(SettingsPage)] = "设置",
        [typeof(PasswordPage)] = "密码本",
        [typeof(AboutPage)] = "关于",
    };

    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));

        var s = Services.Settings.Snapshot();
        AppWindow.Resize(new SizeInt32(Math.Max(420, s.WindowWidth), Math.Max(480, s.WindowHeight)));
        AppWindow.Closing += OnClosing;

        ContentFrame.Navigate(typeof(HomePage));

        // 处理中在所有页面顶部显示进度条
        Services.Engine.RunStarted += () => DispatcherQueue.TryEnqueue(() => GlobalProgress.Visibility = Visibility.Visible);
        Services.Engine.RunFinished += summary => DispatcherQueue.TryEnqueue(() =>
        {
            GlobalProgress.Visibility = Visibility.Collapsed;
            Notifications.NotifyIfInBackground(this, summary);
        });
    }

    /// <summary>关闭窗口时顺手装好已经下载的新版本：先藏起窗口，替换完文件再退出，下次打开就是新版。</summary>
    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closing) return;
        SaveWindowSize();
        if (Updates.Current != Updates.Stage.Ready) return;
        args.Cancel = true;
        _closing = true;
        sender.Hide();
        await Updates.InstallOnExitAsync();
        Close();
    }

    // ---------- 页面 ----------

    public void Navigate(Type page)
    {
        if (ContentFrame.CurrentSourcePageType != page) ContentFrame.Navigate(page);
    }

    public void NavigateHome()
    {
        while (ContentFrame.CanGoBack) ContentFrame.GoBack();
    }

    private void Settings_Click(object sender, RoutedEventArgs e) => Navigate(typeof(SettingsPage));

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (ContentFrame.CanGoBack) ContentFrame.GoBack();
    }

    private void GlobalProgress_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => NavigateHome();

    private void ContentFrame_Navigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        var home = e.SourcePageType == typeof(HomePage);
        TitleText.Text = Titles.GetValueOrDefault(e.SourcePageType, "BetterUnzip");
        AppIcon.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        BackButton.Visibility = home ? Visibility.Collapsed : Visibility.Visible;
        SettingsButton.Visibility = home ? Visibility.Visible : Visibility.Collapsed;
        GlobalInfo.IsOpen = false;
        DispatcherQueue.TryEnqueue(UpdateTitleBarRegions);
    }

    // ---------- 标题栏 ----------

    private void AppTitleBar_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateTitleBarRegions();

    /// <summary>让开系统的最小化、关闭按钮；标题栏上的按钮要能点，不被当成拖动区域。</summary>
    private void UpdateTitleBarRegions()
    {
        if (AppTitleBar.XamlRoot is not { } root) return;
        var scale = root.RasterizationScale;
        AppTitleBar.Margin = new Thickness(0, 0, AppWindow.TitleBar.RightInset / scale, 0);
        var rects = new List<RectInt32>();
        foreach (var b in new FrameworkElement[] { BackButton, SettingsButton })
        {
            if (b.Visibility != Visibility.Visible || b.ActualWidth == 0) continue;
            var r = b.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, b.ActualWidth, b.ActualHeight));
            rects.Add(new RectInt32((int)Math.Round(r.X * scale), (int)Math.Round(r.Y * scale),
                (int)Math.Round(r.Width * scale), (int)Math.Round(r.Height * scale)));
        }
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Passthrough, rects.ToArray());
    }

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

    // ---------- 拖放：拖到窗口任意位置都交给任务引擎，任务进行中也可以继续拖入 ----------

    private void Root_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var busy = Services.Engine.IsBusy;
        if (DropOverlay.Visibility != Visibility.Visible)
        {
            DropOverlayText.Text = busy ? "松开后排队解压" : "松开即解压";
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
