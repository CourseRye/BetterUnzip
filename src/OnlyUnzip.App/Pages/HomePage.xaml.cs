using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OnlyUnzip.Core;
using Windows.ApplicationModel.DataTransfer;

namespace OnlyUnzip.App.Pages;

public sealed partial class HomePage : Page
{
    private readonly ObservableCollection<ResultRow> _results = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private DateTime _runStart;
    private DateTime _fileStart;
    private ResultRow? _contextRow;
    private readonly List<string> _failed = new();

    public HomePage()
    {
        InitializeComponent();
        ResultList.ItemsSource = _results;
        _timer.Tick += (_, _) => UpdateElapsed();

        var engine = Services.Engine;
        engine.RunStarted += () => Ui(OnRunStarted);
        engine.ItemStarted += (i, n, f) => Ui(() => OnItemStarted(i, n, f));
        engine.StepChanged += s => Ui(() => StepText.Text = s);
        engine.PasswordProgressChanged += (i, n, pw) => Ui(() => OnPasswordProgress(i, n, pw));
        engine.ExtractProgressChanged += p => Ui(() => ExtractBar.Value = p);
        engine.ItemFinished += (item, _) => Ui(() => OnItemFinished(item));
        engine.RunFinished += s => Ui(() => OnRunFinished(s));
        engine.Notice += msg => Ui(() => ShowSummary(msg, InfoBarSeverity.Warning));
        engine.QueueChanged += n => Ui(() => QueueText.Text = n > 0 ? $"排队中：{n} 批" : string.Empty);

        Services.Settings.Changed += () => Ui(LoadQuickOptions);
        LoadQuickOptions();
    }

    private void Ui(Action action) => DispatcherQueue.TryEnqueue(() => action());

    // ---------- 常用开关 ----------

    private bool _loading;

    private void LoadQuickOptions()
    {
        _loading = true;
        var s = Services.Settings.Snapshot();
        TestModeButton.IsChecked = s.Mode == ArchiveMode.Test;
        ExtractModeButton.IsChecked = s.Mode == ArchiveMode.Extract;
        UnknownBox.IsChecked = s.TryUnknownFiletype;
        RecursiveBox.IsChecked = s.RecursiveExtract;
        DeleteBox.IsChecked = s.AfterSuccessEnabled && s.DeleteSourceOnSuccess;
        TopBox.IsChecked = s.TopMost;
        RecursiveBox.IsEnabled = DeleteBox.IsEnabled = s.Mode == ArchiveMode.Extract;
        DropHint.Text = s.Mode == ArchiveMode.Extract
            ? $"当前为解压模式：{ExtractModeName(s.ExtractMode)}"
            : "当前为测试模式：只查找密码，不解压";
        _loading = false;
    }

    private static string ExtractModeName(ExtractMode m) => m switch
    {
        ExtractMode.Smart => "智能解压",
        ExtractMode.SameFolder => "解压到同名文件夹",
        _ => "直接解压",
    };

    private void Mode_Click(object sender, RoutedEventArgs e)
    {
        var mode = (sender as FrameworkElement)?.Tag as string == "extract" ? ArchiveMode.Extract : ArchiveMode.Test;
        Services.Settings.Update(s => s.Mode = mode);
    }

    private void Quick_Click(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Services.Settings.Update(s =>
        {
            s.TryUnknownFiletype = UnknownBox.IsChecked == true;
            s.RecursiveExtract = RecursiveBox.IsChecked == true;
            s.TopMost = TopBox.IsChecked == true;
            var delete = DeleteBox.IsChecked == true;
            s.DeleteSourceOnSuccess = delete;
            if (delete) s.AfterSuccessEnabled = true;
        });
    }

    // ---------- 选择文件 ----------

    private async void PickFiles_Click(object sender, RoutedEventArgs e)
    {
        var files = await Pickers.PickFilesAsync();
        if (files.Count > 0) Services.Engine.Enqueue(files);
    }

    private async void PickFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = await Pickers.PickFolderAsync();
        if (folder is not null) Services.Engine.Enqueue(new[] { folder });
    }

    // ---------- 任务进度 ----------

    private void OnRunStarted()
    {
        _runStart = DateTime.Now;
        _results.Clear();
        _failed.Clear();
        SummaryBar.IsOpen = false;
        SummaryBar.ActionButton = null;
        DropZone.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;
        FileIndexText.Text = "准备中";
        CurrentFileText.Text = StepText.Text = PasswordText.Text = string.Empty;
        PasswordBar.Value = ExtractBar.Value = 0;
        _timer.Start();
    }

    private void OnItemStarted(int index, int total, string file)
    {
        _fileStart = DateTime.Now;
        FileIndexText.Text = $"文件 {index} / {total}";
        CurrentFileText.Text = Path.GetFileName(file);
        ToolTipService.SetToolTip(CurrentFileText, file);
        PasswordText.Text = string.Empty;
        PasswordBar.Value = ExtractBar.Value = 0;
    }

    private void OnPasswordProgress(int index, int total, string password)
    {
        PasswordText.Text = $"密码 {index} / {total}：{password}";
        PasswordBar.Value = total == 0 ? 0 : 100.0 * index / total;
    }

    private void UpdateElapsed()
    {
        var all = DateTime.Now - _runStart;
        var cur = DateTime.Now - _fileStart;
        ElapsedText.Text = $"当前 {cur:hh\\:mm\\:ss}  总计 {all:hh\\:mm\\:ss}";
    }

    private void OnItemFinished(ArchiveItem item)
    {
        _results.Insert(0, ResultRow.From(item));
        // 记录失败的文件，供“重试”使用；失败后可能被移动或改名，取处理后的路径
        if (item.Result.State == ResultState.Fail && item.Result.Kind != ResultKind.UserStopped &&
            item.Members.FirstOrDefault(File.Exists) is { } path)
            _failed.Add(path);
    }

    private void OnRunFinished(RunSummary summary)
    {
        _timer.Stop();
        ProgressPanel.Visibility = Visibility.Collapsed;
        DropZone.Visibility = Visibility.Visible;
        if (summary.Total == 0) return;
        var severity = summary.Fail > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
        var title = summary.Stopped ? "已停止" : "处理完成";
        ShowSummary($"{title}：{summary}，用时 {summary.Elapsed:hh\\:mm\\:ss}", severity);
        if (_failed.Count > 0)
        {
            var retry = new Button { Content = $"重试失败的 {_failed.Count} 个文件" };
            ToolTipService.SetToolTip(retry, "可以先在密码页添加临时密码再重试");
            var files = _failed.ToList();
            retry.Click += (_, _) => Services.Engine.Enqueue(files);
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
        StepText.Text = "将在当前文件完成后停止";
    }

    // ---------- 结果右键菜单 ----------

    private void ResultList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        _contextRow = (e.OriginalSource as FrameworkElement)?.DataContext as ResultRow;
    }

    private void ResultList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ResultRow row)
            Services.OpenInExplorer(row.ExtractPath ?? row.FilePath);
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e) => Services.OpenInExplorer(_contextRow?.FilePath);

    private void OpenExtract_Click(object sender, RoutedEventArgs e) => Services.OpenInExplorer(_contextRow?.ExtractPath);

    private void CopyPassword_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_contextRow?.Password)) return;
        var package = new DataPackage();
        package.SetText(_contextRow.Password);
        Clipboard.SetContent(package);
    }
}
