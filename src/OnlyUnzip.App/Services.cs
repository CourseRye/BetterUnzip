using System.Diagnostics;
using OnlyUnzip.Core;

namespace OnlyUnzip.App;

/// <summary>全局服务：数据目录、设置、密码本、历史、任务引擎、监视文件夹。</summary>
public static class Services
{
    public static AppPaths Paths { get; private set; } = null!;
    public static SettingsStore Settings { get; private set; } = null!;
    public static PasswordStore Passwords { get; private set; } = null!;
    public static HistoryStore History { get; private set; } = null!;
    public static TaskEngine Engine { get; private set; } = null!;
    public static FolderWatcher Watcher { get; private set; } = null!;
    public static MainWindow? MainWindow { get; set; }

    /// <summary>实际使用的 7-Zip：自带的和系统里安装的，取版本较新的那个。</summary>
    public static string SevenZip { get; private set; } = string.Empty;

    public static void Initialize()
    {
        Paths = AppPaths.CreateDefault();
        Settings = new SettingsStore(Paths.SettingsFile);
        Passwords = new PasswordStore(Paths.PasswordFile, Paths.BackupDir);
        History = new HistoryStore(Paths.HistoryDir);
        SevenZip = PickNewestSevenZip();
        // 算过的 7z 密钥存在 data 文件夹，下次直接用
        SevenZipKeyCache.Shared.UseFile(Path.Combine(Paths.DataDir, "7z-keys.txt"));
        Engine = new TaskEngine(Settings, Passwords, History, _ => SevenZip);
        // 处理中的意外错误：记日志，并在界面上简短提示一次
        Engine.Error += e => Report(e, "处理出错，已记入日志");
        Watcher = new FolderWatcher(Engine);
        Watcher.Error += msg => Log(new Exception(msg));
        Watcher.Apply(Settings.Snapshot());
    }

    /// <summary>
    /// 自带的 7-Zip 随程序更新；用户自己装了更新的 7-Zip 时直接用装的那个，不需要任何设置。
    /// </summary>
    private static string PickNewestSevenZip()
    {
        var candidates = new List<string> { Paths.DefaultSevenZip };
        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            if (!string.IsNullOrEmpty(root)) candidates.Add(Path.Combine(root, "7-Zip", "7z.exe"));
        }
        string best = Paths.DefaultSevenZip;
        var bestVersion = new Version(0, 0);
        foreach (var path in candidates.Where(File.Exists))
        {
            Version version;
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                version = new Version(info.FileMajorPart, info.FileMinorPart);
            }
            catch (Exception) { continue; }
            if (version > bestVersion)
            {
                best = path;
                bestVersion = version;
            }
        }
        return best;
    }

    /// <summary>只写日志，不打扰用户。用于用户无能为力的内部问题。</summary>
    public static void Log(Exception e)
    {
        try
        {
            File.AppendAllText(Paths.LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e}\n\n");
        }
        catch (IOException) { }
    }

    /// <summary>写日志，并在窗口顶部用一句话告诉用户。</summary>
    public static void Report(Exception e, string message)
    {
        Log(e);
        MainWindow?.DispatcherQueue.TryEnqueue(() => MainWindow.ShowError(message));
    }

    public static void OpenInExplorer(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                Process.Start("explorer.exe", $"\"{dir}\"");
        }
        catch (System.ComponentModel.Win32Exception) { }
    }

    /// <summary>打开解压出的文件夹本身（而不是在上一级里选中它）。</summary>
    public static void OpenFolder(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
            else OpenInExplorer(path);
        }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
