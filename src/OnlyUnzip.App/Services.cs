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

    /// <summary>首次启动时自动迁移的结果，界面上提示一次。</summary>
    public static string? MigrationMessage { get; private set; }

    public static void Initialize()
    {
        Paths = AppPaths.CreateDefault();
        Settings = new SettingsStore(Paths.SettingsFile);
        Passwords = new PasswordStore(Paths.PasswordFile, Paths.BackupDir);
        History = new HistoryStore(Paths.HistoryDir);
        Engine = new TaskEngine(Settings, Passwords, History, SevenZipPath);
        Engine.Error += Log;
        Watcher = new FolderWatcher(Engine);
        Watcher.Error += msg => Log(new Exception(msg));

        // 首次启动：程序目录里有旧版数据就自动导入一次
        var s = Settings.Snapshot();
        if (!s.LegacyMigrated && LegacyMigrator.HasLegacyData(Paths.AppDir))
        {
            try
            {
                MigrationMessage = "已自动导入旧版数据。" +
                                   LegacyMigrator.Migrate(Paths.AppDir, Settings, Passwords, History);
            }
            catch (Exception e)
            {
                Log(e);
                MigrationMessage = "旧版数据导入失败：" + e.Message;
            }
        }
        Watcher.Apply(Settings.Snapshot());
    }

    public static string SevenZipPath(AppSettings s) =>
        !string.IsNullOrWhiteSpace(s.SevenZipPath) && File.Exists(s.SevenZipPath) ? s.SevenZipPath : Paths.DefaultSevenZip;

    public static void Log(Exception e)
    {
        try
        {
            File.AppendAllText(Paths.LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e}\n\n");
        }
        catch (IOException) { }
        MainWindow?.DispatcherQueue.TryEnqueue(() => MainWindow.ShowError(e.Message));
    }

    public static void OpenInExplorer(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir))
                System.Diagnostics.Process.Start("explorer.exe", $"\"{dir}\"");
        }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
