using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OnlyUnzip.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace OnlyUnzip.App.Pages;

public sealed partial class HomePage : Page
{
    private readonly ObservableCollection<ResultRow> _results = new();
    private readonly ObservableCollection<string> _passwords = new();
    private readonly List<string> _failed = new();
    private int _total;
    private int _index;
    private ArchiveMode _currentMode = ArchiveMode.Extract;

    public HomePage()
    {
        InitializeComponent();
        ResultList.ItemsSource = _results;
        PasswordChips.ItemsSource = _passwords;

        var engine = Services.Engine;
        engine.RunStarted += () => Ui(OnRunStarted);
        engine.ItemStarted += (i, n, f) => Ui(() => OnItemStarted(i, n, f));
        engine.StepChanged += s => Ui(() => StageText.Text = s);
        engine.PasswordProgressChanged += (i, n, pw) => Ui(() =>
        {
            StageText.Text = $"正在试密码 {i} / {n}";
            StageBar.Value = n == 0 ? 0 : 100.0 * i / n;
        });
        engine.ExtractProgressChanged += p => Ui(() =>
        {
            StageText.Text = $"正在解压 {p}%";
            StageBar.Value = p;
        });
        engine.ItemFinished += (item, mode) => Ui(() => OnItemFinished(item, mode));
        engine.RunFinished += s => Ui(() => OnRunFinished(s));
        engine.Notice += msg => Ui(() => ShowSummary(msg, InfoBarSeverity.Warning));
        engine.QueueChanged += _ => Ui(UpdateOverall);

        Services.Settings.Changed += () => Ui(UpdateDropHint);
        UpdateDropHint();
    }

    private void Ui(Action action) => DispatcherQueue.TryEnqueue(() => action());

    /// <summary>拖放区说明结果会放在哪里。</summary>
    private void UpdateDropHint()
    {
        var s = Services.Settings.Snapshot();
        DropHint.Text = s.OutputFolderEnabled && !string.IsNullOrWhiteSpace(s.OutputFolder)
            ? $"自动找密码并解压到 {s.OutputFolder}\n拖到下方小区域则只找密码"
            : "自动找密码并解压到压缩包旁边\n拖动时放到下方小区域则只找密码";
    }

    // ---------- 本次先试的密码 ----------

    private void PasswordInput_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        foreach (var pw in PasswordImport.ParseText(PasswordInput.Text).Select(p => p.Trim()).Where(p => p.Length > 0))
            if (!_passwords.Contains(pw)) _passwords.Insert(0, pw);
        PasswordInput.Text = string.Empty;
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
        PasswordInput.PlaceholderText = _passwords.Count == 0
            ? "知道密码就粘贴在这里，按回车，会最先尝试"
            : "再加一个密码，按回车";
    }

    // ---------- 选择文件 ----------

    private async void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        var files = await Pickers.PickFilesAsync();
        if (files.Count > 0) Services.Engine.Enqueue(files, TaskSource.User, ArchiveMode.Extract);
    }

    // ---------- 任务进度 ----------

    private void OnRunStarted()
    {
        _failed.Clear();
        _total = _index = 0;
        SummaryBar.IsOpen = false;
        SummaryBar.ActionButton = null;
        DropZone.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        CurrentFileText.Text = "正在查找压缩包…";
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
        StageText.Text = "正在检查…";
        StageBar.Value = 0;
        UpdateOverall();
    }

    private void UpdateOverall()
    {
        if (_total == 0) return;
        var queued = Services.Engine.QueuedBatches;
        OverallText.Text = $"第 {_index} 个，共 {_total} 个" + (queued > 0 ? $"，之后还有 {queued} 批" : string.Empty);
    }

    private void OnItemFinished(ArchiveItem item, ArchiveMode mode)
    {
        _currentMode = mode;
        _results.Insert(0, ResultRow.From(item, mode));
        if (item.Result.State == ResultState.Fail && item.Result.Kind != ResultKind.UserStopped &&
            item.Members.FirstOrDefault(File.Exists) is { } path)
            _failed.Add(path);
    }

    private void OnRunFinished(RunSummary summary)
    {
        ProgressPanel.Visibility = Visibility.Collapsed;
        DropZone.Visibility = Visibility.Visible;
        if (summary.Total == 0) return;
        var head = summary.Stopped ? "已停止" : "处理完成";
        var parts = new List<string> { $"成功 {summary.Success} 个" };
        if (summary.Fail > 0) parts.Add($"失败 {summary.Fail} 个");
        if (summary.Skip > 0) parts.Add($"跳过 {summary.Skip} 个");
        ShowSummary($"{head}：{string.Join("，", parts)}", summary.Fail > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        if (_failed.Count > 0)
        {
            var files = _failed.ToList();
            var mode = _currentMode;
            var retry = new Button { Content = $"重试失败的 {files.Count} 个" };
            ToolTipService.SetToolTip(retry, "可以先在上方输入密码再重试");
            retry.Click += (_, _) => Services.Engine.Enqueue(files, TaskSource.User, mode);
            SummaryBar.ActionButton = retry;
        }
    }

    private void ShowSummary(string message, InfoBarSeverity severity)
    {
        SummaryBar.Message = message;
        SummaryBar.Severity = severity;
        SummaryBar.IsOpen = true;
    }

    private void StopNow_Click(object sender, RoutedEventArgs e) => Services.Engine.StopNow();

    private void StopAfter_Click(object sender, RoutedEventArgs e)
    {
        Services.Engine.StopAfterCurrent();
        OverallText.Text = "处理完当前文件后停止";
    }

    // ---------- 结果行按钮 ----------

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ResultRow row) Services.OpenInExplorer(row.ExtractPath);
    }

    private void CopyPassword_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not ResultRow row || string.IsNullOrEmpty(row.Password)) return;
        var package = new DataPackage();
        package.SetText(row.Password);
        Clipboard.SetContent(package);
        if (sender is Button b) b.Content = "已复制";
    }
}
