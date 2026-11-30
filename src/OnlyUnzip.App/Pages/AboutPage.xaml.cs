using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OnlyUnzip.App.Pages;

public sealed partial class AboutPage : Page
{
    public AboutPage()
    {
        InitializeComponent();
        var version = typeof(AboutPage).Assembly.GetName().Version;
        VersionText.Text = $"版本 {version?.ToString(3)}";
        DataDirText.Text = "数据目录：" + Services.Paths.DataDir;
    }

    private void OpenData_Click(object sender, RoutedEventArgs e) =>
        System.Diagnostics.Process.Start("explorer.exe", $"\"{Services.Paths.DataDir}\"");
}
