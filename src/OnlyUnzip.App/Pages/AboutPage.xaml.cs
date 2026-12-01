using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OnlyUnzip.App.Pages;

public sealed partial class AboutPage : Page
{
    private readonly TextBlock _updateText = Cards.Secondary();
    private readonly Button _updateButton = new() { Visibility = Visibility.Collapsed };

    public AboutPage()
    {
        InitializeComponent();

        var version = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        version.Children.Add(_updateText);
        version.Children.Add(_updateButton);
        _updateButton.Click += (_, _) => Updates.Act();
        Panel.Children.Add(Cards.Card(Cards.Row($"BetterUnzip {Updates.CurrentVersion.ToString(3)}", version)));

        Panel.Children.Add(Cards.Card(Cards.Row("7-Zip", Cards.Secondary(SevenZipVersion()))));

        var open = new Button { Content = "打开" };
        open.Click += (_, _) => System.Diagnostics.Process.Start("explorer.exe", $"\"{Services.Paths.DataDir}\"");
        Panel.Children.Add(Cards.Card(Cards.Row("数据文件夹", open)));

        Panel.Children.Add(Cards.GroupTitle("致谢"));
        Panel.Children.Add(Cards.Card(Cards.Row("原项目", new HyperlinkButton
        {
            Content = "PPJUST/OnlyUnzip", NavigateUri = new Uri("https://github.com/PPJUST/OnlyUnzip"), Margin = new Thickness(0, 0, -12, 0),
        })));
        // 7-Zip 按 GNU LGPL 随附，许可文本在 7-Zip 文件夹的 License.txt
        Panel.Children.Add(Cards.Card(Cards.Row("7-Zip", Cards.Secondary("© Igor Pavlov，GNU LGPL"))));

        Loaded += (_, _) =>
        {
            Updates.Changed += ShowUpdate;
            ShowUpdate();
        };
        Unloaded += (_, _) => Updates.Changed -= ShowUpdate;
    }

    /// <summary>更新在后台自动完成，这里只显示状态；想马上用新版可以点“立即重启”。</summary>
    private void ShowUpdate()
    {
        var v = Updates.Info?.Version;
        (string Text, string? Action) state = Updates.Current switch
        {
            Updates.Stage.UpToDate => ("已是最新", null),
            Updates.Stage.Downloading => ($"正在下载 {Updates.Progress:P0}", null),
            Updates.Stage.Ready => ($"{v} 将在关闭后更新", "立即重启"),
            Updates.Stage.Manual => ($"有新版本 {v}", "下载"),
            Updates.Stage.WaitingForIdle => ("解压完成后重启", null),
            Updates.Stage.Restarting => ("正在重启", null),
            Updates.Stage.Failed => ("更新失败", "下载"),
            _ => ("", null),
        };
        _updateText.Text = state.Text;
        _updateButton.Content = state.Action;
        _updateButton.Visibility = state.Action is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private static string SevenZipVersion()
    {
        try
        {
            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(Services.SevenZip);
            return $"{info.FileMajorPart}.{info.FileMinorPart:00}";
        }
        catch (Exception)
        {
            return "";
        }
    }
}
