using System.Diagnostics;
using OnlyUnzip.Core;

namespace OnlyUnzip.App;

/// <summary>
/// 一键更新：启动后在后台悄悄查一次新版本，有新版本时在窗口顶部提示；
/// 点一下就下载、替换文件、重启，设置和密码本都在 data 文件夹里，不受影响。
/// 正在解压时不会打断，等当前任务做完再重启。
/// </summary>
public static class Updates
{
    public enum Stage
    {
        None,          // 还没查，或查不到（网络不通时不打扰用户）
        UpToDate,
        Available,
        Downloading,
        WaitingForIdle, // 新版本已装好，等当前任务做完再重启
        Restarting,
        Failed,
    }

    private static readonly HttpClient Http = Updater.CreateHttpClient();
    private static readonly string AppDir = AppContext.BaseDirectory;
    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _idleTimer;

    public static Stage Current { get; private set; } = Stage.None;
    public static UpdateInfo? Info { get; private set; }
    public static double Progress { get; private set; }

    /// <summary>界面状态变化，在界面线程上触发。</summary>
    public static event Action? Changed;

    public static Version CurrentVersion =>
        Updater.Normalize(typeof(Updates).Assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>程序放在不能写入的位置（如 Program Files）时，只能去发布页手动下载。</summary>
    public static bool CanInstall { get; } = Updater.CanUpdateInPlace(AppContext.BaseDirectory);

    /// <summary>启动时调用：清理上次更新留下的旧文件，稍后在后台查新版本。</summary>
    public static async void Start()
    {
        try
        {
            await Task.Run(() => Updater.CleanupOld(AppDir));
            await Task.Delay(TimeSpan.FromSeconds(3));
            await CheckAsync();
        }
        catch (Exception e)
        {
            Services.Log(e);
        }
    }

    public static async Task CheckAsync()
    {
        if (Current is Stage.Downloading or Stage.WaitingForIdle or Stage.Restarting) return;
        try
        {
            Info = await Updater.CheckAsync(Http, CurrentVersion, CancellationToken.None,
                Environment.GetEnvironmentVariable("BETTERUNZIP_UPDATE_FEED"));
            Set(Info is null ? Stage.UpToDate : Stage.Available);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            // 没联网、GitHub 访问不了或限流：下次启动再查，不打扰用户，也不算错误
        }
        catch (Exception e)
        {
            Services.Log(e);
        }
    }

    /// <summary>按下“更新”：下载、替换、重启。不能直接替换时打开发布页。</summary>
    public static async void Install()
    {
        if (Info is not { } info || Current is Stage.Downloading or Stage.WaitingForIdle or Stage.Restarting) return;
        if (!CanInstall)
        {
            OpenReleasePage();
            return;
        }
        var zip = Path.Combine(Path.GetTempPath(), $"BetterUnzip-{info.Version}.zip");
        try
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
            await Task.Run(() => Updater.Apply(zip, AppDir));
        }
        catch (Exception e)
        {
            Services.Log(e);
            Set(Stage.Failed);
            return;
        }
        finally
        {
            try { File.Delete(zip); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        RestartWhenIdle();
    }

    public static void OpenReleasePage()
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

    private static void Restart()
    {
        Set(Stage.Restarting);
        try
        {
            var exe = Path.Combine(AppDir, "BetterUnzip.exe");
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = AppDir };
            start.ArgumentList.Add(Program.UpdatedArg);
            start.ArgumentList.Add(Environment.ProcessId.ToString());
            Process.Start(start);
        }
        catch (Exception e)
        {
            // 新文件已经换好，只是没能自动重启：让用户自己重新打开即可
            Services.Report(e, "新版本已装好，请重新打开 BetterUnzip");
            return;
        }
        Services.MainWindow?.SaveWindowSize();
        Microsoft.UI.Xaml.Application.Current.Exit();
    }

    private static void Set(Stage stage)
    {
        Current = stage;
        Changed?.Invoke();
    }
}
