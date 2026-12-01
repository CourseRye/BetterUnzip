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
