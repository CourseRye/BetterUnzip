using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using OnlyUnzip.Core;

namespace OnlyUnzip.App.Pages;

/// <summary>设置页：按“想达到什么”分五组，子选项只在需要时出现，不常用的收进“高级”。每项修改立即保存。</summary>
public sealed partial class SettingsPage : Page
{
    private AppSettings _s = new();

    public SettingsPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Build();
    }

    private static void Save(Action<AppSettings> change) => Services.Settings.Update(change);

    private void Build()
    {
        _s = Services.Settings.Snapshot();
        Panel.Children.Clear();

        // ---------- 1 解压到哪里 ----------
        Section("解压到哪里");
        Card(
            ChoiceWith("位置", new[] { ("压缩包旁边", false), ("指定文件夹", true) }, _s.OutputFolderEnabled,
                v => Save(s => s.OutputFolderEnabled = v), v => v,
                FolderPath("文件夹", _s.OutputFolder, v => Save(s => s.OutputFolder = v))),
            ExtractModeChoice(),
            ToggleWith("去掉多余的嵌套文件夹", "解压后只剩一层层单独文件夹时，把里面的内容提出来",
                _s.BreakFolderEnabled, v => Save(s => s.BreakFolderEnabled = v),
                Choice("方式", new[]
                {
                    ("移到顶层：保留最里层的结构", BreakFolderMode.MoveToTop),
                    ("移出最里层的文件夹", BreakFolderMode.MoveBottom),
                    ("所有文件平铺到一层", BreakFolderMode.MoveFiles),
                }, _s.BreakFolderMode, v => Save(s => s.BreakFolderMode = v))));

        // ---------- 2 完成之后 ----------
        Section("解压完成之后");
        var successAction = _s.DeleteSourceOnSuccess ? 1 : _s.MoveSourceOnSuccess ? 2 : 0;
        Card(
            ChoiceWith("压缩包", new[] { ("保留", 0), ("移到回收站", 1), ("移到指定文件夹", 2) }, successAction,
                v => SaveSuccess(s =>
                {
                    s.DeleteSourceOnSuccess = v == 1;
                    s.MoveSourceOnSuccess = v == 2;
                }), v => v == 2,
                FolderPath("文件夹", _s.MoveSourceOnSuccessPath, v => Save(s => s.MoveSourceOnSuccessPath = v))),
            ToggleWith("把密码写进压缩包文件名", "解压和只找密码时都生效，例如“123 资料.7z”",
                _s.WritePasswordOnSuccess || _s.WritePasswordToFilenameOnTest,
                v => SaveSuccess(s => { s.WritePasswordOnSuccess = v; s.WritePasswordToFilenameOnTest = v; }),
                Text("密码左边加", _s.WriteLeftText, v => Save(s => s.WriteLeftText = v)),
                Text("密码右边加", _s.WriteRightText, v => Save(s => s.WriteRightText = v)),
                Choice("写在", new[] { ("文件名前面", TextPosition.Left), ("文件名后面", TextPosition.Right) },
                    _s.WritePosition, v => Save(s => s.WritePosition = v))),
            ToggleWith("在压缩包文件名上加标记", null, _s.InsertTextOnSuccess,
                v => SaveSuccess(s => s.InsertTextOnSuccess = v),
                Text("标记", _s.InsertTextOnSuccessText, v => Save(s => s.InsertTextOnSuccessText = v)),
                Choice("写在", new[] { ("文件名前面", TextPosition.Left), ("文件名后面", TextPosition.Right) },
                    _s.InsertTextOnSuccessPosition, v => Save(s => s.InsertTextOnSuccessPosition = v))));

        // ---------- 3 失败之后 ----------
        Section("解压失败之后");
        Card(
            Hint("你手动停止的文件不受影响。"),
            ChoiceWith("压缩包", new[] { ("保留", false), ("移到指定文件夹", true) }, _s.MoveSourceOnFailure,
                v => SaveFailure(s => s.MoveSourceOnFailure = v), v => v,
                FolderPath("文件夹", _s.MoveSourceOnFailurePath, v => Save(s => s.MoveSourceOnFailurePath = v))),
            ToggleWith("在压缩包文件名上加标记", null, _s.InsertTextOnFailure,
                v => SaveFailure(s => s.InsertTextOnFailure = v),
                Text("标记", _s.InsertTextOnFailureText, v => Save(s => s.InsertTextOnFailureText = v)),
                Choice("写在", new[] { ("文件名前面", TextPosition.Left), ("文件名后面", TextPosition.Right) },
                    _s.InsertTextOnFailurePosition, v => Save(s => s.InsertTextOnFailurePosition = v))));

        // ---------- 4 自动处理 ----------
        Section("自动处理");
        Card(
            ToggleWith("监视文件夹", "新文件下载或复制完成后自动解压", _s.WatchEnabled,
                v => { Save(s => s.WatchEnabled = v); ApplyWatcher(); },
                Toggle("包含子文件夹", null, _s.WatchIncludeSubfolders, v => { Save(s => s.WatchIncludeSubfolders = v); ApplyWatcher(); }),
                WatchFoldersEditor()),
            Toggle("解压出的压缩包继续解压", "最多 10 层", _s.RecursiveExtract, v => Save(s => s.RecursiveExtract = v)),
            Toggle("扩展名不对时改为 .7z", "文件开头就是压缩包数据，扩展名却是 .dll、.webp 等时，先改名再处理",
                _s.FixExtension, v => Save(s => s.FixExtension = v)),
            ToggleWith("解压前按关键词改名", "例如把“1.7z删除”改为“1.7z”", _s.RenameRulesEnabled,
                v => Save(s => s.RenameRulesEnabled = v), RenameRulesEditor()),
            Toggle("处理完成后发系统通知", "只在窗口不在前台时发送", _s.NotifyWhenDone, v => Save(s => s.NotifyWhenDone = v)));

        // ---------- 5 高级，默认折叠 ----------
        var advanced = new StackPanel { Spacing = 12 };
        foreach (var row in new[]
        {
            Toggle("从文件名中读取密码", "识别 #密码、【密码】、解压码xxx 等写法", _s.ReadPasswordFromFilename, v => Save(s => s.ReadPasswordFromFilename = v)),
            Toggle("尝试处理认不出格式的文件", "不判断文件类型，所有文件都交给 7-Zip 试一次", _s.TryUnknownFiletype, v => Save(s => s.TryUnknownFiletype = v)),
            Choice("压缩包里有同名文件时", new[]
            {
                ("覆盖", CoverMode.Overwrite), ("跳过", CoverMode.Skip), ("重命名新文件", CoverMode.RenameNew), ("重命名旧文件", CoverMode.RenameOld),
            }, _s.CoverMode, v => Save(s => s.CoverMode = v), "解压结果放到目标位置时，已有的同名文件不会被覆盖，会自动编号"),
            Choice("zip 文件名编码", new[]
            {
                ("自动识别", "auto"), ("系统默认", "system"), ("简体中文 GBK", "936"), ("繁体中文 Big5", "950"),
                ("日文 Shift-JIS", "932"), ("韩文", "949"), ("UTF-8", "65001"),
            }, _s.ZipCodePage, v => Save(s => s.ZipCodePage = v), "解压出的文件名乱码时再改"),
            FilePath("7-Zip 路径", "留空使用程序自带的 7-Zip", _s.SevenZipPath, v => Save(s => s.SevenZipPath = v), true),
            ToggleWith("解压时排除部分文件", null, _s.FilterEnabled, v => Save(s => s.FilterEnabled = v),
                Lines("排除规则", "每行一条，* 表示任意字符。例如：广告.*、*.html", _s.FilterRules, v => Save(s => s.FilterRules = v))),
            PreFilterEditor(),
            LegacyImportRow(),
        }) advanced.Children.Add(row);
        Panel.Children.Add(new Expander
        {
            Header = "高级",
            Content = advanced,
            IsExpanded = false,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 16, 0, 0),
        });
    }

    /// <summary>“完成之后”各项只要有一项开着，就自动打开旧版的总开关，用户不用再管它。</summary>
    private static void SaveSuccess(Action<AppSettings> change) => Save(s =>
    {
        change(s);
        s.AfterSuccessEnabled = s.DeleteSourceOnSuccess || s.MoveSourceOnSuccess || s.WritePasswordOnSuccess || s.InsertTextOnSuccess;
    });

    private static void SaveFailure(Action<AppSettings> change) => Save(s =>
    {
        change(s);
        s.AfterFailureEnabled = s.MoveSourceOnFailure || s.InsertTextOnFailure;
    });

    /// <summary>解压方式：每个选项配一个结果示例，选中后立即更新。</summary>
    private UIElement ExtractModeChoice()
    {
        var examples = new Dictionary<ExtractMode, string>
        {
            [ExtractMode.Smart] = "资料.zip 里只有一个文件：直接放出这个文件；里面只有一个文件夹：放出这个文件夹；有多项：放进“资料”文件夹",
            [ExtractMode.SameFolder] = "总是放进“资料”文件夹；包里只有一个同名文件夹时去掉这一层",
            [ExtractMode.Direct] = "包里有什么就原样放出来，不新建文件夹",
        };
        var example = Hint(examples[_s.ExtractMode]);
        var choice = Choice("整理方式", new[]
        {
            ("智能", ExtractMode.Smart), ("放进同名文件夹", ExtractMode.SameFolder), ("原样放出", ExtractMode.Direct),
        }, _s.ExtractMode, v =>
        {
            example.Text = examples[v];
            Save(s => s.ExtractMode = v);
        });
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(choice);
        panel.Children.Add(example);
        return panel;
    }

    /// <summary>预筛选：选了黑名单或白名单才显示对应的规则。</summary>
    private UIElement PreFilterEditor()
    {
        var black = Lines("跳过这些文件", "每行一条正则表达式，匹配文件名", _s.BlackList, v => Save(s => s.BlackList = v));
        var white = Lines("只处理这些文件", "每行一条正则表达式，匹配文件名", _s.WhiteList, v => Save(s => s.WhiteList = v));
        void Show(PreFilterMode m)
        {
            black.Visibility = m == PreFilterMode.BlackList ? Visibility.Visible : Visibility.Collapsed;
            white.Visibility = m == PreFilterMode.WhiteList ? Visibility.Visible : Visibility.Collapsed;
        }
        Show(_s.PreFilterMode);
        var choice = Choice("拖入文件夹时筛选文件", new[]
        {
            ("不筛选", PreFilterMode.Default), ("跳过匹配的文件", PreFilterMode.BlackList), ("只处理匹配的文件", PreFilterMode.WhiteList),
        }, _s.PreFilterMode, v => { Show(v); Save(s => s.PreFilterMode = v); });
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(choice);
        panel.Children.Add(Indent(black));
        panel.Children.Add(Indent(white));
        return panel;
    }

    private UIElement LegacyImportRow()
    {
        var import = new Button { Content = "选择旧版文件夹" };
        import.Click += ImportLegacy_Click;
        return Labeled("从旧版 OnlyUnzip 导入数据", "设置、密码本和历史记录；已有的密码会合并", import);
    }

    /// <summary>开关加上只在打开时显示的子选项。</summary>
    private static UIElement ToggleWith(string header, string? hint, bool value, Action<bool> set, params UIElement[] details)
    {
        var detailPanel = DetailPanel(details, value);
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Toggle(header, hint, value, v =>
        {
            detailPanel.Visibility = v ? Visibility.Visible : Visibility.Collapsed;
            set(v);
        }));
        panel.Children.Add(detailPanel);
        return panel;
    }

    /// <summary>选项加上只在特定值时显示的子选项。</summary>
    private static UIElement ChoiceWith<T>(string header, (string Label, T Value)[] options, T value, Action<T> set,
        Func<T, bool> showDetails, params UIElement[] details)
    {
        var detailPanel = DetailPanel(details, showDetails(value));
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(Choice(header, options, value, v =>
        {
            detailPanel.Visibility = showDetails(v) ? Visibility.Visible : Visibility.Collapsed;
            set(v);
        }));
        panel.Children.Add(detailPanel);
        return panel;
    }

    private static StackPanel DetailPanel(UIElement[] details, bool visible)
    {
        var panel = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(16, 0, 0, 4),
            Visibility = visible ? Visibility.Visible : Visibility.Collapsed,
        };
        foreach (var d in details) panel.Children.Add(d);
        return panel;
    }

    private static UIElement Indent(UIElement element)
    {
        var border = new Border { Margin = new Thickness(16, 0, 0, 0), Child = element };
        return border;
    }

    private static void ApplyWatcher() => Services.Watcher.Apply(Services.Settings.Snapshot());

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

    private static UIElement Labeled(string header, string? hint, UIElement control, bool controlBelow = false)
    {
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock { Text = header, TextWrapping = TextWrapping.Wrap });
        if (!string.IsNullOrEmpty(hint)) texts.Children.Add(Hint(hint));
        if (controlBelow)
        {
            var stack = new StackPanel { Spacing = 6 };
            stack.Children.Add(texts);
            stack.Children.Add(control);
            return stack;
        }
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(texts);
        Grid.SetColumn((FrameworkElement)control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private static UIElement Toggle(string header, string? hint, bool value, Action<bool> set)
    {
        var t = new ToggleSwitch { IsOn = value, OnContent = "", OffContent = "", MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
        t.Toggled += (_, _) => set(t.IsOn);
        return Labeled(header, hint, t);
    }

    private static UIElement Choice<T>(string header, (string Label, T Value)[] options, T value, Action<T> set, string? hint = null)
    {
        var box = new ComboBox { MinWidth = 180, VerticalAlignment = VerticalAlignment.Center };
        foreach (var o in options) box.Items.Add(o.Label);
        var index = Array.FindIndex(options, o => EqualityComparer<T>.Default.Equals(o.Value, value));
        box.SelectedIndex = index < 0 ? 0 : index;
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedIndex >= 0) set(options[box.SelectedIndex].Value);
        };
        return Labeled(header, hint, box, controlBelow: hint is { Length: > 40 });
    }

    private static UIElement Text(string header, string value, Action<string> set)
    {
        var box = new TextBox { Text = value, MinWidth = 180, VerticalAlignment = VerticalAlignment.Center };
        box.LostFocus += (_, _) => set(box.Text);
        return Labeled(header, null, box);
    }

    private static UIElement Lines(string header, string hint, List<string> value, Action<List<string>> set)
    {
        var box = new TextBox
        {
            Text = string.Join("\r", value), AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, Height = 110,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
        };
        ScrollViewer.SetVerticalScrollBarVisibility(box, ScrollBarVisibility.Auto);
        box.LostFocus += (_, _) => set(box.Text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Trim()).Where(l => l.Length > 0).ToList());
        return Labeled(header, hint, box, controlBelow: true);
    }

    private static UIElement FolderPath(string header, string value, Action<string> set) => PathRow(header, null, value, set, false);

    private static UIElement FilePath(string header, string hint, string value, Action<string> set, bool exe) =>
        PathRow(header, hint, value, set, exe);

    private static UIElement PathRow(string header, string? hint, string value, Action<string> set, bool exe)
    {
        var box = new TextBox { Text = value, PlaceholderText = exe ? "例如 C:\\Program Files\\7-Zip\\7z.exe" : "选择文件夹" };
        box.LostFocus += (_, _) => set(box.Text.Trim());
        var browse = new Button { Content = "浏览" };
        browse.Click += async (_, _) =>
        {
            var picked = exe ? await Pickers.PickExeAsync() : await Pickers.PickFolderAsync();
            if (picked is null) return;
            box.Text = picked;
            set(picked);
        };
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(box);
        Grid.SetColumn(browse, 1);
        grid.Children.Add(browse);
        return Labeled(header, hint, grid, controlBelow: true);
    }

    // ---------- 关键词改名规则 ----------

    private UIElement RenameRulesEditor()
    {
        var rules = new ObservableCollection<RenameRule>(_s.RenameRules.Select(r => new RenameRule
        {
            Find = r.Find, Replace = r.Replace, IsRegex = r.IsRegex, Enabled = r.Enabled,
        }));
        var list = new StackPanel { Spacing = 6 };
        void Persist() => Save(s => s.RenameRules = rules.Where(r => r.Find.Length > 0).Select(r => new RenameRule
        {
            Find = r.Find, Replace = r.Replace, IsRegex = r.IsRegex, Enabled = r.Enabled,
        }).ToList());

        void Render()
        {
            list.Children.Clear();
            foreach (var rule in rules)
            {
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var enabled = new CheckBox { IsChecked = rule.Enabled, MinWidth = 0 };
                ToolTipService.SetToolTip(enabled, "启用");
                enabled.Click += (_, _) => { rule.Enabled = enabled.IsChecked == true; Persist(); };
                var find = new TextBox { Text = rule.Find, PlaceholderText = "查找，例如 删除" };
                find.LostFocus += (_, _) => { rule.Find = find.Text; Persist(); };
                var replace = new TextBox { Text = rule.Replace, PlaceholderText = "替换为，留空即删除" };
                replace.LostFocus += (_, _) => { rule.Replace = replace.Text; Persist(); };
                var regex = new CheckBox { Content = "正则", IsChecked = rule.IsRegex, MinWidth = 0 };
                regex.Click += (_, _) => { rule.IsRegex = regex.IsChecked == true; Persist(); };
                var remove = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 } };
                remove.Click += (_, _) => { rules.Remove(rule); Persist(); Render(); };
                row.Children.Add(enabled);
                Grid.SetColumn(find, 1); row.Children.Add(find);
                Grid.SetColumn(replace, 2); row.Children.Add(replace);
                Grid.SetColumn(regex, 3); row.Children.Add(regex);
                Grid.SetColumn(remove, 4); row.Children.Add(remove);
                list.Children.Add(row);
            }
        }

        Render();
        var add = new Button { Content = "添加规则" };
        add.Click += (_, _) => { rules.Add(new RenameRule()); Render(); };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(list);
        panel.Children.Add(add);
        panel.Children.Add(Hint("例如：查找“删除”替换为空，“1.7z删除”会先改为“1.7z”再处理。"));
        return panel;
    }

    // ---------- 监视文件夹列表 ----------

    private UIElement WatchFoldersEditor()
    {
        var folders = new List<string>(_s.WatchFolders);
        var list = new StackPanel { Spacing = 6 };
        void Persist() { Save(s => s.WatchFolders = folders.ToList()); ApplyWatcher(); }
        void Render()
        {
            list.Children.Clear();
            if (folders.Count == 0) list.Children.Add(Hint("还没有添加文件夹"));
            foreach (var f in folders.ToList())
            {
                var row = new Grid { ColumnSpacing = 6 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = f, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                var remove = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 14 } };
                remove.Click += (_, _) => { folders.Remove(f); Persist(); Render(); };
                Grid.SetColumn(remove, 1);
                row.Children.Add(remove);
                list.Children.Add(row);
            }
        }
        Render();
        var add = new Button { Content = "添加文件夹" };
        add.Click += async (_, _) =>
        {
            var folder = await Pickers.PickFolderAsync();
            if (folder is null || folders.Contains(folder, StringComparer.OrdinalIgnoreCase)) return;
            folders.Add(folder);
            Persist();
            Render();
        };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(list);
        panel.Children.Add(add);
        return panel;
    }

    // ---------- 旧版数据 ----------

    private async void ImportLegacy_Click(object sender, RoutedEventArgs e)
    {
        var folder = await Pickers.PickFolderAsync();
        if (folder is null) return;
        if (!LegacyMigrator.HasLegacyData(folder))
        {
            Services.MainWindow?.ShowError("这个文件夹里没有找到 setting.ini、password.pkl 或 history.txt");
            return;
        }
        var report = await Task.Run(() => LegacyMigrator.Migrate(folder, Services.Settings, Services.Passwords, Services.History));
        Services.MainWindow?.ShowInfo(report.ToString(), InfoBarSeverity.Success);
        Build();
    }
}
