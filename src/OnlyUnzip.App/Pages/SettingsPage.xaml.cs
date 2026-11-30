using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using OnlyUnzip.Core;

namespace OnlyUnzip.App.Pages;

/// <summary>设置页。控件用代码生成，每项修改立即保存，下一个开始处理的文件即生效。</summary>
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

        // ---------- 常规 ----------
        Section("常规");
        Card(
            Choice("处理模式", new[] { ("测试密码", ArchiveMode.Test), ("解压", ArchiveMode.Extract) }, _s.Mode, v => Save(s => s.Mode = v)),
            Toggle("窗口置顶", null, _s.TopMost, v => Save(s => s.TopMost = v)),
            Toggle("从文件名中读取密码", "识别 #密码、@密码、【密码】、[密码]、(密码)、密码xxx、解压码xxx、pw xxx，以及按空格分隔的第一段和最后一段",
                _s.ReadPasswordFromFilename, v => Save(s => s.ReadPasswordFromFilename = v)),
            Toggle("尝试处理未知格式", "不判断文件类型，所有文件都交给 7-Zip 尝试", _s.TryUnknownFiletype, v => Save(s => s.TryUnknownFiletype = v)),
            Choice("zip 文件名编码", new[]
            {
                ("自动识别", "auto"), ("系统默认", "system"), ("简体中文 GBK", "936"), ("繁体中文 Big5", "950"),
                ("日文 Shift-JIS", "932"), ("韩文", "949"), ("UTF-8", "65001"),
            }, _s.ZipCodePage, v => Save(s => s.ZipCodePage = v), "解压出的文件名乱码时修改"),
            FilePath("7-Zip 路径", "留空使用程序自带的 7-Zip", _s.SevenZipPath, v => Save(s => s.SevenZipPath = v), true));

        // ---------- 预筛选 ----------
        Section("文件预筛选");
        Card(
            Choice("筛选方式", new[] { ("不筛选", PreFilterMode.Default), ("黑名单：排除匹配的文件", PreFilterMode.BlackList), ("白名单：只处理匹配的文件", PreFilterMode.WhiteList) },
                _s.PreFilterMode, v => Save(s => s.PreFilterMode = v)),
            Lines("黑名单规则", "每行一条正则表达式，匹配文件名，不区分大小写", _s.BlackList, v => Save(s => s.BlackList = v)),
            Lines("白名单规则", "每行一条正则表达式，匹配文件名，不区分大小写", _s.WhiteList, v => Save(s => s.WhiteList = v)));

        // ---------- 自动改名 ----------
        Section("解压前自动改名");
        Card(
            Toggle("扩展名改为 .7z", "文件开头就是 7z、zip、rar 数据，但扩展名是 .dll、.webp 等其他格式时，统一改为 .7z。不处理分卷和 Office 文档",
                _s.FixExtension, v => Save(s => s.FixExtension = v)),
            Toggle("按关键词改名", "在完整文件名中查找并替换，替换为空即删除；改名后目标已存在时跳过该文件",
                _s.RenameRulesEnabled, v => Save(s => s.RenameRulesEnabled = v)),
            RenameRulesEditor());

        // ---------- 测试模式 ----------
        Section("测试模式");
        Card(
            Toggle("找到密码后写入文件名", null, _s.WritePasswordToFilenameOnTest, v => Save(s => s.WritePasswordToFilenameOnTest = v)),
            Text("密码左侧文本", _s.WriteLeftText, v => Save(s => s.WriteLeftText = v)),
            Text("密码右侧文本", _s.WriteRightText, v => Save(s => s.WriteRightText = v)),
            Choice("写入位置", new[] { ("文件名左侧", TextPosition.Left), ("文件名右侧", TextPosition.Right) }, _s.WritePosition,
                v => Save(s => s.WritePosition = v), "解压成功后写入密码也使用这里的格式"));

        // ---------- 解压模式 ----------
        Section("解压模式");
        Card(
            Choice("解压方式", new[]
            {
                ("智能解压", ExtractMode.Smart), ("解压到同名文件夹", ExtractMode.SameFolder), ("直接解压", ExtractMode.Direct),
            }, _s.ExtractMode, v => Save(s => s.ExtractMode = v),
                "智能解压：逐层进入只有一个文件夹的层级，单个文件直接放出，多个项目放入同名文件夹；同名文件夹：总是新建同名文件夹，包内只有一个同名文件夹时去掉这一层；直接解压：不调整层级"),
            Choice("压缩包内有重名文件时", new[]
            {
                ("覆盖", CoverMode.Overwrite), ("跳过", CoverMode.Skip), ("重命名新文件", CoverMode.RenameNew), ("重命名旧文件", CoverMode.RenameOld),
            }, _s.CoverMode, v => Save(s => s.CoverMode = v), "移到目标位置时如果已有同名文件或文件夹，会自动编号，不会覆盖已有文件"),
            Toggle("递归解压", "解压结果里还有压缩包时继续解压，最多 10 层", _s.RecursiveExtract, v => Save(s => s.RecursiveExtract = v)),
            Toggle("解压到指定文件夹", null, _s.OutputFolderEnabled, v => Save(s => s.OutputFolderEnabled = v)),
            FolderPath("指定文件夹", _s.OutputFolder, v => Save(s => s.OutputFolder = v)),
            Toggle("解压时过滤文件", null, _s.FilterEnabled, v => Save(s => s.FilterEnabled = v)),
            Lines("过滤规则", "每行一条，通配符为 *。例如：广告.*、*汉化组*.*、*.html", _s.FilterRules, v => Save(s => s.FilterRules = v)),
            Toggle("解压后解散文件夹", null, _s.BreakFolderEnabled, v => Save(s => s.BreakFolderEnabled = v)),
            Choice("解散方式", new[]
            {
                ("移动到顶层目录：保留底层内部结构", BreakFolderMode.MoveToTop),
                ("移动底层文件夹：把底层文件夹移出", BreakFolderMode.MoveBottom),
                ("仅移动文件：所有文件平铺", BreakFolderMode.MoveFiles),
            }, _s.BreakFolderMode, v => Save(s => s.BreakFolderMode = v)));

        Section("解压成功后");
        Card(
            Toggle("启用", null, _s.AfterSuccessEnabled, v => Save(s => s.AfterSuccessEnabled = v)),
            Toggle("删除源文件", "移到回收站，分卷会一起删除", _s.DeleteSourceOnSuccess, v => Save(s => s.DeleteSourceOnSuccess = v)),
            Toggle("移动源文件", null, _s.MoveSourceOnSuccess, v => Save(s => s.MoveSourceOnSuccess = v)),
            FolderPath("移动到", _s.MoveSourceOnSuccessPath, v => Save(s => s.MoveSourceOnSuccessPath = v)),
            Toggle("把密码写入源文件名", "格式见测试模式", _s.WritePasswordOnSuccess, v => Save(s => s.WritePasswordOnSuccess = v)),
            Toggle("在源文件名中插入文本", null, _s.InsertTextOnSuccess, v => Save(s => s.InsertTextOnSuccess = v)),
            Text("插入的文本", _s.InsertTextOnSuccessText, v => Save(s => s.InsertTextOnSuccessText = v)),
            Choice("插入位置", new[] { ("左侧", TextPosition.Left), ("右侧", TextPosition.Right) }, _s.InsertTextOnSuccessPosition,
                v => Save(s => s.InsertTextOnSuccessPosition = v)));

        Section("解压失败后");
        Card(
            Toggle("启用", "用户手动停止的文件不处理", _s.AfterFailureEnabled, v => Save(s => s.AfterFailureEnabled = v)),
            Toggle("移动源文件", null, _s.MoveSourceOnFailure, v => Save(s => s.MoveSourceOnFailure = v)),
            FolderPath("移动到", _s.MoveSourceOnFailurePath, v => Save(s => s.MoveSourceOnFailurePath = v)),
            Toggle("在源文件名中插入文本", null, _s.InsertTextOnFailure, v => Save(s => s.InsertTextOnFailure = v)),
            Text("插入的文本", _s.InsertTextOnFailureText, v => Save(s => s.InsertTextOnFailureText = v)),
            Choice("插入位置", new[] { ("左侧", TextPosition.Left), ("右侧", TextPosition.Right) }, _s.InsertTextOnFailurePosition,
                v => Save(s => s.InsertTextOnFailurePosition = v)));

        // ---------- 监视文件夹 ----------
        Section("监视文件夹");
        Card(
            Toggle("启用", "新文件下载或复制完成后自动处理，处理方式与拖入相同", _s.WatchEnabled, v => { Save(s => s.WatchEnabled = v); ApplyWatcher(); }),
            Toggle("包含子文件夹", null, _s.WatchIncludeSubfolders, v => { Save(s => s.WatchIncludeSubfolders = v); ApplyWatcher(); }),
            WatchFoldersEditor());

        // ---------- 数据 ----------
        Section("数据");
        var import = new Button { Content = "从旧版导入数据" };
        import.Click += ImportLegacy_Click;
        Card(Hint("导入旧版 OnlyUnzip 程序目录中的设置、密码本（含使用次数）和历史记录。已有的密码会合并，不会丢失。"), import);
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
