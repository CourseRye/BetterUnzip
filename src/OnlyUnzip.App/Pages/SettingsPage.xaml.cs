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
        Section("解压");
        Card(
            Hint("解压到压缩包旁边。成功后压缩包移到回收站，失败的保持不动；网络位置和 U 盘上的压缩包不会动。"),
            LayoutChoice(),
            Toggle("解压出的压缩包继续解压", "最多 10 层", _s.ExtractNested, v => Save(s => s.ExtractNested = v)),
            ToggleWith("解压时跳过部分文件", "例如压缩包里夹带的广告网页", _s.FilterEnabled, v => Save(s => s.FilterEnabled = v),
                Lines("每行一条，* 表示任意字符", _s.FilterRules, v => Save(s => s.FilterRules = v))));

        Section("自动解压");
        Card(WatchEditor());
    }

    /// <summary>整理方式：每个选项配一个结果示例，选中后立即更新。</summary>
    private UIElement LayoutChoice()
    {
        var examples = new Dictionary<ExtractLayoutMode, string>
        {
            [ExtractLayoutMode.Tidy] = "资料.zip 解压为“资料”文件夹，去掉一层套一层的空文件夹：资料/外层/中间/图片 → 资料/图片",
            [ExtractLayoutMode.Flatten] = "资料.zip 解压为“资料”文件夹，所有文件放到同一层，不保留子文件夹，重名的自动编号",
        };
        var example = Hint(examples[_s.Layout]);
        var choice = Choice("整理方式", new[]
        {
            ("整理到同名文件夹", ExtractLayoutMode.Tidy), ("平铺到同名文件夹", ExtractLayoutMode.Flatten),
        }, _s.Layout, v =>
        {
            example.Text = examples[v];
            Save(s => s.Layout = v);
        });
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(choice);
        panel.Children.Add(example);
        return panel;
    }

    // ---------- 监视文件夹 ----------

    /// <summary>
    /// 打开开关时如果还没有文件夹，直接弹出选择框；取消选择就把开关关回去。
    /// </summary>
    private UIElement WatchEditor()
    {
        var folders = new List<string>(_s.WatchFolders);
        var list = new StackPanel { Spacing = 6 };
        var details = new StackPanel { Spacing = 10, Margin = new Thickness(16, 0, 0, 4) };
        var toggle = new ToggleSwitch { IsOn = _s.WatchEnabled && folders.Count > 0, OnContent = "", OffContent = "", MinWidth = 0 };
        details.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;

        void Apply() => Services.Watcher.Apply(Services.Settings.Snapshot());

        void Render()
        {
            list.Children.Clear();
            foreach (var f in folders.ToList())
            {
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = f, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                var remove = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 } };
                ToolTipService.SetToolTip(remove, "不再监视这个文件夹");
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
        }

        // 选择框里可以按住 Ctrl 一次选多个文件夹
        async Task<bool> AddFolderAsync()
        {
            IReadOnlyList<string> picked;
            try
            {
                picked = await Pickers.PickFoldersAsync("选择要监视的文件夹（可按住 Ctrl 多选）");
            }
            catch (Exception ex)
            {
                Services.Report(ex, "无法打开文件夹选择框，已记录到日志");
                return false;
            }
            if (picked.Count == 0) return false;
            foreach (var folder in picked)
                if (!folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) folders.Add(folder);
            Save(s => s.WatchFolders = folders.ToList());
            Render();
            return true;
        }

        toggle.Toggled += async (_, _) =>
        {
            if (toggle.IsOn && folders.Count == 0 && !await AddFolderAsync())
            {
                toggle.IsOn = false;
                return;
            }
            details.Visibility = toggle.IsOn ? Visibility.Visible : Visibility.Collapsed;
            Save(s => s.WatchEnabled = toggle.IsOn);
            Apply();
        };

        Render();
        var add = new Button { Content = "添加文件夹" };
        add.Click += async (_, _) => { if (await AddFolderAsync()) Apply(); };
        details.Children.Add(list);
        details.Children.Add(add);

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Labeled("监视文件夹", "新文件下载或复制完成后自动解压，里面各级子文件夹也会监视，例如监视“下载”文件夹", toggle));
        panel.Children.Add(details);
        return panel;
    }

    // ---------- 控件工厂 ----------

    private void Section(string title) =>
        Panel.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["SectionTitle"] });

    private void Card(params UIElement[] rows)
    {
        var stack = new StackPanel { Spacing = 12 };
        foreach (var r in rows) stack.Children.Add(r);
        Panel.Children.Add(new Border { Style = (Style)Application.Current.Resources["CardBorder"], Child = stack });
    }

    private static TextBlock Hint(string text) =>
        new() { Text = text, Style = (Style)Application.Current.Resources["HintText"] };

    private static UIElement Labeled(string header, string? hint, FrameworkElement control)
    {
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = header, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(hint)) texts.Children.Add(Hint(hint));
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(texts);
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static UIElement Toggle(string header, string? hint, bool value, Action<bool> set)
    {
        var t = new ToggleSwitch { IsOn = value, OnContent = "", OffContent = "", MinWidth = 0 };
        t.Toggled += (_, _) => set(t.IsOn);
        return Labeled(header, hint, t);
    }

    /// <summary>开关加上只在打开时显示的子选项。</summary>
    private static UIElement ToggleWith(string header, string? hint, bool value, Action<bool> set, params UIElement[] details)
    {
        var detailPanel = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(16, 0, 0, 4),
            Visibility = value ? Visibility.Visible : Visibility.Collapsed,
        };
        foreach (var d in details) detailPanel.Children.Add(d);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Toggle(header, hint, value, v =>
        {
            detailPanel.Visibility = v ? Visibility.Visible : Visibility.Collapsed;
            set(v);
        }));
        panel.Children.Add(detailPanel);
        return panel;
    }

    private static UIElement Choice<T>(string header, (string Label, T Value)[] options, T value, Action<T> set)
    {
        var box = new ComboBox { MinWidth = 180 };
        foreach (var o in options) box.Items.Add(o.Label);
        var index = Array.FindIndex(options, o => EqualityComparer<T>.Default.Equals(o.Value, value));
        box.SelectedIndex = index < 0 ? 0 : index;
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex >= 0) set(options[box.SelectedIndex].Value);
        };
        return Labeled(header, null, box);
    }

    /// <summary>多行规则：停止输入半秒后自动保存，不依赖失去焦点，直接关窗口也不会丢。</summary>
    private UIElement Lines(string hint, List<string> value, Action<List<string>> set)
    {
        var box = new TextBox
        {
            Text = string.Join("\r", value), AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 110,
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
        var panel = new StackPanel { Spacing = 6 };
        panel.Children.Add(Hint(hint));
        panel.Children.Add(box);
        return panel;
    }
}
