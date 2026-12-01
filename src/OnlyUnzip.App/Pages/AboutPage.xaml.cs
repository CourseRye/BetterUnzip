using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OnlyUnzip.App.Pages;

public sealed partial class AboutPage : Page
{
    public AboutPage()
    {
        InitializeComponent();
        var version = typeof(AboutPage).Assembly.GetName().Version;
        VersionText.Text = $"版本 {version?.ToString(3)}  ·  {SevenZipText()}";
        DataDirText.Text = "数据目录：" + Services.Paths.DataDir;
        Loaded += (_, _) =>
        {
            Updates.Changed += ShowUpdate;
            ShowUpdate();
        };
        Unloaded += (_, _) => Updates.Changed -= ShowUpdate;
    }

    /// <summary>窗口顶部的更新提示被关掉后，这里仍然可以更新。</summary>
    private void ShowUpdate()
    {
        var version = Updates.Info?.Version;
        UpdateText.Text = Updates.Current switch
        {
            Updates.Stage.UpToDate => "已是最新版本",
            Updates.Stage.Available => $"有新版本 {version}",
            Updates.Stage.Failed => $"更新到 {version} 没有完成",
            Updates.Stage.Downloading => $"正在下载 {version}  {Updates.Progress:P0}",
            Updates.Stage.WaitingForIdle => "新版本已装好，当前解压完成后自动重启",
            Updates.Stage.Restarting => "正在重启…",
            _ => "",
        };
        var actionable = Updates.Current is Updates.Stage.Available or Updates.Stage.Failed;
        UpdateButton.Content = Updates.Current == Updates.Stage.Available && Updates.CanInstall ? "更新并重启" : "前往下载";
        UpdateButton.Visibility = actionable ? Visibility.Visible : Visibility.Collapsed;
        UpdatePanel.Visibility = UpdateText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        if (Updates.Current == Updates.Stage.Failed) Updates.OpenReleasePage();
        else Updates.Install();
    }

    /// <summary>说明正在用哪个 7-Zip：自带的，还是系统里装的更新版本。</summary>
    private static string SevenZipText()
    {
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(Services.SevenZip);
            var bundled = Services.SevenZip.StartsWith(AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase);
            return $"7-Zip {info.FileMajorPart}.{info.FileMinorPart:00}" + (bundled ? "（自带）" : "（使用系统中安装的较新版本）");
        }
        catch (Exception)
        {
            return "7-Zip";
        }
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) =>
        System.Diagnostics.Process.Start("explorer.exe", $"\"{Services.Paths.DataDir}\"");
}
