using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OnlyUnzip.Core;
using Windows.System;

namespace OnlyUnzip.App.Pages;

public sealed partial class HomePage : Page
{
    /// <summary>首页只列最近这么多条结果，历史文件也只保留这么多。</summary>
    public const int RecentCount = 50;

    private readonly ObservableCollection<ResultRow> _results = new();
    private readonly ObservableCollection<string> _passwords = new();
    private int _total;
    private int _index;

    public HomePage()
    {
        InitializeComponent();
        ResultList.ItemsSource = _results;
        PasswordChips.ItemsSource = _passwords;
        LoadRecent();

        var engine = Services.Engine;
        engine.RunStarted += () => Ui(OnRunStarted);
        engine.ItemStarted += (i, n, f) => Ui(() => OnItemStarted(i, n, f));
        engine.StepChanged += s => Ui(() => StageText.Text = s);
        engine.PasswordProgressChanged += (i, n, _) => Ui(() =>
        {
            StageText.Text = $"找密码 {i} / {n}";
            StageBar.Value = n == 0 ? 0 : 100.0 * i / n;
        });
        engine.ExtractProgressChanged += p => Ui(() =>
        {
            StageText.Text = $"解压 {p}%";
            StageBar.Value = p;
        });
        engine.ItemFinished += (item, _) => Ui(() =>
        {
            _results.Insert(0, ResultRow.From(item));
            while (_results.Count > RecentCount) _results.RemoveAt(_results.Count - 1);
        });
        engine.RunFinished += s => Ui(() => OnRunFinished(s));
        engine.Notice += msg => Ui(() => ShowSummary(msg, InfoBarSeverity.Informational));
        engine.QueueChanged += _ => Ui(UpdateOverall);
    }

    private void Ui(Action action) => DispatcherQueue.TryEnqueue(() => action());

    private async void LoadRecent()
    {
        var records = await Task.Run(() =>
        {
            Services.History.KeepLatest(RecentCount);
            return Services.History.Query(limit: RecentCount);
        });
        // 启动时已经开始处理的，结果已经在列表里了，接在它们后面
        foreach (var r in records)
        {
            if (_results.Count >= RecentCount) break;
            if (_results.Any(x => x.FilePath == r.FilePath && x.Time == r.Time)) continue;
            _results.Add(ResultRow.From(r));
        }
    }

    // ---------- 本次先试的密码 ----------

    private void PasswordInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        AddTempPasswords(PasswordInput.Text);
        PasswordInput.Text = string.Empty;
    }

    private void AddTempPasswords(string text)
    {
        foreach (var pw in PasswordImport.ParseText(text).Select(p => p.Trim()).Where(p => p.Length > 0))
            if (!_passwords.Contains(pw)) _passwords.Insert(0, pw);
        SyncPasswords();
    }

    private void RemoveChip_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is string pw) _passwords.Remove(pw);
        SyncPasswords();
    }

    private void SyncPasswords()
    {
        Services.Engine.TempPasswords = _passwords.ToList();
        PasswordChips.Visibility = _passwords.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- 选择文件 ----------

    private async void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        var files = await Pickers.PickFilesAsync("选择要解压的文件");
        if (files.Count > 0) Services.Engine.Enqueue(files, TaskSource.User, ArchiveMode.Extract);
    }

    // ---------- 任务进度 ----------

    private void OnRunStarted()
    {
        _total = _index = 0;
        SummaryBar.IsOpen = false;
        SummaryBar.Visibility = Visibility.Collapsed;
        SummaryBar.ActionButton = null;
        DropZone.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        StopButton.IsEnabled = true;
        StopButton.Content = "停止";
        CurrentFileText.Text = "准备中";
        StageText.Text = string.Empty;
        StageBar.Value = 0;
        OverallText.Text = string.Empty;
    }

    private void OnItemStarted(int index, int total, string file)
    {
        _index = index;
        _total = total;
        CurrentFileText.Text = Path.GetFileName(file);
        ToolTipService.SetToolTip(CurrentFileText, file);
        StageText.Text = "检查压缩包";
        StageBar.Value = 0;
        UpdateOverall();
    }

    private void UpdateOverall()
    {
        if (_total == 0) return;
        var queued = Services.Engine.QueuedBatches;
        OverallText.Text = $"{_index} / {_total}" + (queued > 0 ? $"，还有 {queued} 批排队" : string.Empty);
    }

    private void OnRunFinished(RunSummary summary)
    {
        ProgressPanel.Visibility = Visibility.Collapsed;
        DropZone.Visibility = Visibility.Visible;

        // 每个文件的结果都在下面的列表里，不再重复汇总；只有停下来时提示可以接着做
        if (summary.Remaining.Count == 0) return;
        ShowSummary("已停止", InfoBarSeverity.Informational);
        var remaining = summary.Remaining.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var resume = new Button { Content = "继续" };
        resume.Click += (_, _) =>
        {
            SummaryBar.IsOpen = false;
        SummaryBar.Visibility = Visibility.Collapsed;
            Services.Engine.Enqueue(remaining, TaskSource.User, ArchiveMode.Extract);
        };
        SummaryBar.ActionButton = resume;
    }

    private void ShowSummary(string message, InfoBarSeverity severity)
    {
        SummaryBar.Message = message;
        SummaryBar.Severity = severity;
        SummaryBar.Visibility = Visibility.Visible;
        SummaryBar.IsOpen = true;
    }

    private void SummaryBar_Closed(InfoBar sender, InfoBarClosedEventArgs args) => sender.Visibility = Visibility.Collapsed;

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        Services.Engine.StopNow();
        StopButton.IsEnabled = false;
        StopButton.Content = "停止中";
    }

    // ---------- 结果行 ----------

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ResultRow row) Services.OpenFolder(row.ExtractPath);
    }

    private void ResultList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not ResultRow row) return;
        if (row.HasExtractPath) Services.OpenFolder(row.ExtractPath);
        else Services.OpenInExplorer(row.FilePath);
    }

    /// <summary>右键菜单只列出对这一行有用的操作。</summary>
    private void ResultList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not ResultRow row) return;
        var menu = new MenuFlyout();
        void Add(string text, Action action)
        {
            var item = new MenuFlyoutItem { Text = text };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }
        var sourceExists = File.Exists(row.FilePath);
        if (sourceExists) Add("重新解压", () => Services.Engine.Enqueue(new[] { row.FilePath }, TaskSource.User, ArchiveMode.Extract));
        if (row.HasExtractPath && Directory.Exists(row.ExtractPath)) Add("打开解压位置", () => Services.OpenFolder(row.ExtractPath));
        if (sourceExists) Add("打开压缩包位置", () => Services.OpenInExplorer(row.FilePath));
        if (row.HasPassword) Add("复制密码", () => Copy(row.Password));
        Add("复制路径", () => Copy(row.FilePath));
        menu.ShowAt(e.OriginalSource as FrameworkElement, e.GetPosition(e.OriginalSource as UIElement));
        e.Handled = true;
    }

    private static void Copy(string text)
    {
        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(text);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    /// <summary>
    /// 在没找到密码的那一行输入密码：这个密码加入“先试的密码”，
    /// 本轮所有需要密码的文件一起重试（同一来源的压缩包往往是同一个密码），这一行先试。
    /// </summary>
    private void RowPassword_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || sender is not TextBox box || box.DataContext is not ResultRow row) return;
        e.Handled = true;
        if (string.IsNullOrWhiteSpace(box.Text)) return;
        AddTempPasswords(box.Text);
        var retry = _results.Where(r => r.NeedsPassword && File.Exists(r.FilePath)).ToList();
        retry.Remove(row);
        retry.Insert(0, row);
        foreach (var r in retry) _results.Remove(r);
        SummaryBar.IsOpen = false;
        SummaryBar.Visibility = Visibility.Collapsed;
        Services.Engine.Enqueue(retry.Select(r => r.FilePath).ToList(), TaskSource.User, ArchiveMode.Extract);
    }
}
