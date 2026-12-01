using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OnlyUnzip.Core;

namespace OnlyUnzip.App.Pages;

/// <summary>
/// 设置页：只留用户真正需要决定的几项，其余由程序自动处理。每项修改立即保存。
/// 页面只生成一次，来回切换不会丢掉滚动位置。
/// </summary>
public sealed partial class SettingsPage : Page
{
    private readonly AppSettings _s;

    public SettingsPage()
    {
        InitializeComponent();
        _s = Services.Settings.Snapshot();
        Build();
    }

    private static void Save(Action<AppSettings> change) => Services.Settings.Update(change);

    private void Build()
    {
        Panel.Children.Add(Cards.GroupTitle("解压", first: true));
        Panel.Children.Add(Cards.Card(Cards.Row("整理方式", LayoutChoice())));
        Panel.Children.Add(ToggleCard("继续解压里面的压缩包", _s.ExtractNested, v => Save(s => s.ExtractNested = v)));
        Panel.Children.Add(ToggleCard("跳过部分文件", _s.FilterEnabled, v => Save(s => s.FilterEnabled = v),
            Lines(_s.FilterRules, v => Save(s => s.FilterRules = v))));

        Panel.Children.Add(Cards.GroupTitle("自动解压"));
        Panel.Children.Add(WatchEditor());

        Panel.Children.Add(Cards.GroupTitle("其他"));
        var count = Cards.Secondary();
        void ShowCount() => count.Text = $"{Services.Passwords.Count} 个";
        ShowCount();
        Services.Passwords.Changed += () => DispatcherQueue.TryEnqueue(ShowCount);
        Panel.Children.Add(Cards.Link("密码本", count, () => Services.MainWindow?.Navigate(typeof(PasswordPage))));
        var version = Cards.Secondary();
        void ShowVersion() => version.Text = Updates.Current == Updates.Stage.Manual
            ? $"有新版本 {Updates.Info?.Version}" : Updates.CurrentVersion.ToString(3);
        ShowVersion();
        Updates.Changed += () => DispatcherQueue.TryEnqueue(ShowVersion);
        Panel.Children.Add(Cards.Link("关于", version, () => Services.MainWindow?.Navigate(typeof(AboutPage))));
    }

    /// <summary>选项名本身说明结果，不另加解释。</summary>
    private static ComboBox LayoutChoice()
    {
        var options = new[] { ExtractLayoutMode.Tidy, ExtractLayoutMode.Flatten };
        var box = new ComboBox { MinWidth = 160 };
        box.Items.Add("保留文件夹结构");
        box.Items.Add("全部放在一层");
        box.SelectedIndex = Math.Max(0, Array.IndexOf(options, Services.Settings.Snapshot().Layout));
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex >= 0) Save(s => s.Layout = options[box.SelectedIndex]);
        };
        return box;
    }

    /// <summary>开关卡片；有子选项时只在打开后显示。</summary>
    private static Border ToggleCard(string label, bool value, Action<bool> set, UIElement? detail = null)
    {
        var toggle = Cards.Toggle(value);
        var body = detail is null ? null : Cards.Body(detail);
        if (body is not null) body.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        toggle.Toggled += (_, _) =>
        {
            if (body is not null) body.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            set(toggle.IsOn);
        };
        return Cards.Card(Cards.Row(label, toggle), body);
    }

    // ---------- 监视文件夹 ----------

    /// <summary>
    /// 打开开关时如果还没有文件夹，直接弹出选择框；取消选择就把开关关回去。
    /// </summary>
    private UIElement WatchEditor()
    {
        var folders = new List<string>(_s.WatchFolders);
        var list = new StackPanel { Spacing = 4 };
        var toggle = Cards.Toggle(_s.WatchEnabled && folders.Count > 0);
        var add = new Button { Content = "添加文件夹", Margin = new Thickness(0, 4, 0, 0) };
        var body = Cards.Body(list, add);
        body.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

        void Apply() => Services.Watcher.Apply(Services.Settings.Snapshot());

        void Render()
        {
            list.Children.Clear();
            foreach (var f in folders.ToList())
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = f, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                // 无底色的图标按钮，右边缘和上面的开关对齐
                var remove = new Button
                {
                    Style = (Style)Application.Current.Resources["IconButton"],
                    Width = 32, Height = 32, Margin = new Thickness(0, 0, -8, 0),
                    Content = new FontIcon { Glyph = "\uE711", FontSize = 12 },
                };
                ToolTipService.SetToolTip(remove, "移除");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(remove, "移除");
                remove.Click += (_, _) =>
                {
                    folders.Remove(f);
                    Save(s => s.WatchFolders = folders.ToList());
                    // 最后一个文件夹也移除了，开关随之关闭
                    if (folders.Count == 0) toggle.IsOn = false;
                    else Apply();
                    Render();
                };
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                list.Children.Add(row);
            }
            list.Visibility = folders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // 选择框里可以按住 Ctrl 一次选多个文件夹
        async Task<bool> AddFolderAsync()
        {
            IReadOnlyList<string> picked;
            try
            {
                picked = await Pickers.PickFoldersAsync("选择要监视的文件夹");
            }
            catch (Exception ex)
            {
                Services.Report(ex, "无法打开选择框");
                return false;
            }
            if (picked.Count == 0) return false;
            foreach (var folder in picked)
                if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
            Save(s => s.WatchFolders = folders.ToList());
            Render();
            return true;
        }

        // 打开开关时还没有文件夹，直接弹出选择框；取消就把开关关回去
        toggle.Toggled += async (_, _) =>
        {
            if (toggle.IsOn && folders.Count == 0 && !await AddFolderAsync())
            {
                toggle.IsOn = false;
                return;
            }
            body.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            Save(s => s.WatchEnabled = toggle.IsOn);
            Apply();
        };
        add.Click += async (_, _) => { if (await AddFolderAsync()) Apply(); };

        Render();
        return Cards.Card(Cards.Row("监视文件夹", toggle), body);
    }

    /// <summary>多行规则：停止输入半秒后自动保存，不依赖失去焦点，直接关窗口也不会丢。</summary>
    private UIElement Lines(List<string> value, Action<List<string>> set)
    {
        var box = new TextBox
        {
            Text = string.Join("\r", value), AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 112,
            PlaceholderText = "每行一条，如 *.url",
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(500);
        timer.IsRepeating = false;
        void Commit() => set(box.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList());
        timer.Tick += (_, _) => Commit();
        box.TextChanged += (_, _) => { timer.Stop(); timer.Start(); };
        box.LostFocus += (_, _) => { timer.Stop(); Commit(); };
        return box;
    }
}
