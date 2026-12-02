using System.Diagnostics;
using OnlyUnzip.Core;

namespace OnlyUnzip.App;

/// <summary>
/// 自动更新，不打扰用户：启动后在后台查新版本并下载好，关闭窗口时顺手替换文件，下次打开就是新版。
/// 设置、密码本都在 data 文件夹里，不受影响。想马上用新版，可以在“关于”里点“立即重启”。
/// 程序放在不能写入的位置（如 Program Files）时，只在“关于”里提示去下载。
/// </summary>
public static class Updates
{
    public enum Stage
    {
        None,           // 还没查，或查不到（网络不通时不打扰用户）
        UpToDate,
        Downloading,
        Ready,          // 已下载并校验，关闭窗口时安装
        Manual,         // 有新版本，但只能手动下载
        WaitingForIdle, // 点了“立即重启”，等当前任务做完
        Restarting,
        Failed,
    }

    private static readonly HttpClient Http = Updater.CreateHttpClient();
    private static readonly string AppDir = AppContext.BaseDirectory;
    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _idleTimer;
    private static string? _zip;

    public static Stage Current { get; private set; } = Stage.None;
    public static UpdateInfo? Info { get; private set; }
    public static double Progress { get; private set; }

    /// <summary>界面状态变化，在界面线程上触发。</summary>
    public static event Action? Changed;

    public static Version CurrentVersion =>
        Updater.Normalize(typeof(Updates).Assembly.GetName().Version ?? new Version(0, 0, 0));

    private static readonly bool CanInstall = Updater.CanUpdateInPlace(AppContext.BaseDirectory);

    /// <summary>启动时调用：清理上次更新留下的旧文件，稍后在后台查新版本并下载。</summary>
    public static async void Start()
    {
        try
        {
            await Task.Run(() => Updater.CleanupOld(AppDir));
            await Task.Delay(TimeSpan.FromSeconds(3));
            Info = await Updater.CheckAsync(Http, CurrentVersion, CancellationToken.None,
                Environment.GetEnvironmentVariable("BETTERUNZIP_UPDATE_FEED"));
            if (Info is null) Set(Stage.UpToDate);
            else if (!CanInstall) Set(Stage.Manual);
            else await DownloadAsync(Info);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            // 没联网、GitHub 访问不了或限流：下次启动再查，不打扰用户，也不算错误
            if (Current == Stage.Downloading) Set(Stage.Failed);
        }
        catch (Exception e)
        {
            Services.Log(e);
            Set(Stage.Failed);
        }
    }

    private static async Task DownloadAsync(UpdateInfo release)
    {
        // 运行库没变时只下载改动的文件，通常不到 2 MB；否则下载完整包
        var info = await Updater.ChooseDownloadAsync(Http, release, AppDir, CancellationToken.None);
        var zip = Path.Combine(Path.GetTempPath(), $"BetterUnzip-{info.Version}{(info.IsPatch ? "-patch" : "")}.zip");
        // 上次已经下好但没来得及安装：校验通过就直接用
        if (!File.Exists(zip) || !await Task.Run(() => IsValid(zip, info)))
        {
            Progress = 0;
            Set(Stage.Downloading);
            var progress = new Progress<double>(p =>
            {
                // 每变化 1% 刷新一次界面
                if ((int)(p * 100) == (int)(Progress * 100)) return;
                Progress = p;
                Changed?.Invoke();
            });
            await Updater.DownloadAsync(Http, info, zip, progress, CancellationToken.None);
        }
        _zip = zip;
        Set(Stage.Ready);
    }

    private static bool IsValid(string zip, UpdateInfo info)
    {
        try
        {
            Updater.Verify(zip, info);
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>关闭窗口时调用：替换程序文件。失败只记日志，当前版本照常可用，下次启动再试。</summary>
    public static async Task InstallOnExitAsync()
    {
        if (Current != Stage.Ready || _zip is null) return;
        try
        {
            await Task.Run(() => Updater.Apply(_zip, AppDir));
            DeleteZip();
        }
        catch (Exception e)
        {
            Services.Log(e);
        }
    }

    /// <summary>“关于”里的按钮：装好的新版本立即重启生效；不能自动更新时打开下载页。</summary>
    public static void Act()
    {
        if (Current == Stage.Ready) RestartWhenIdle();
        else if (Current is Stage.Manual or Stage.Failed) OpenReleasePage();
    }

    private static void OpenReleasePage()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Info?.PageUrl ?? Updater.ReleasesPage) { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private static void RestartWhenIdle()
    {
        if (!Services.Engine.IsBusy)
        {
            Restart();
            return;
        }
        Set(Stage.WaitingForIdle);
        var queue = Services.MainWindow?.DispatcherQueue;
        if (queue is null) return;
        _idleTimer = queue.CreateTimer();
        _idleTimer.Interval = TimeSpan.FromSeconds(1);
        _idleTimer.Tick += (t, _) =>
        {
            if (Services.Engine.IsBusy) return;
            t.Stop();
            Restart();
        };
        _idleTimer.Start();
    }

    private static async void Restart()
    {
        Set(Stage.Restarting);
        try
        {
            await Task.Run(() => Updater.Apply(_zip!, AppDir));
            DeleteZip();
            var exe = Path.Combine(AppDir, "BetterUnzip.exe");
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = AppDir };
            start.ArgumentList.Add(Program.UpdatedArg);
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            Process.Start(start);
        }
        catch (Exception e)
        {
            Services.Log(e);
            Set(Stage.Failed);
            return;
        }
        Services.MainWindow?.SaveWindowSize();
        Microsoft.UI.Xaml.Application.Current.Exit();
    }

    private static void DeleteZip()
    {
        try { if (_zip is not null) File.Delete(_zip); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void Set(Stage stage)
    {
        Current = stage;
        Changed?.Invoke();
    }
}
