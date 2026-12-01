using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OnlyUnzip.Core;
using Windows.ApplicationModel.DataTransfer;

namespace OnlyUnzip.App.Pages;

public sealed partial class HistoryPage : Page
{
    private CancellationTokenSource? _reloadDelay;
    private bool _dirty = true;

    public HistoryPage()
    {
        InitializeComponent();
        // 有新记录时自动刷新；页面不可见时只做标记，回到页面再刷新
        Services.History.Added += _ => DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded) ReloadSoon();
            else _dirty = true;
        });
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_dirty) Reload();
    }

    private async void Reload()
    {
        _dirty = false;
        var keyword = SearchBox.Text?.Trim();
        ResultState? state = StateBox.SelectedIndex switch
        {
            1 => ResultState.Success,
            2 => ResultState.Fail,
            3 => ResultState.Skip,
            _ => null,
        };
        var records = await Task.Run(() => Services.History.Query(keyword, state, 3000));
        HistoryList.ItemsSource = records.Select(ResultRow.From).ToList();
        CountText.Text = records.Count >= 3000 ? "显示最近 3000 条" : $"共 {records.Count} 条";
    }

    /// <summary>连续输入或连续完成多个文件时合并成一次刷新。</summary>
    private async void ReloadSoon()
    {
        _reloadDelay?.Cancel();
        _reloadDelay = new CancellationTokenSource();
        try
        {
            await Task.Delay(300, _reloadDelay.Token);
            Reload();
        }
        catch (TaskCanceledException) { }
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) ReloadSoon();
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) => Reload();

    private void StateBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) Reload();
    }

    private void HistoryList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not ResultRow row) return;
        if (row.HasExtractPath) Services.OpenFolder(row.ExtractPath);
        else Services.OpenInExplorer(row.FilePath);
    }

    private void OpenRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ResultRow row) Services.OpenFolder(row.ExtractPath);
    }

    /// <summary>右键菜单只列出对这一行有用的操作。</summary>
    private void HistoryList_RightTapped(object sender, RightTappedRoutedEventArgs e)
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
        // 不跳转页面，进度显示在顶部
        if (sourceExists) Add("重新解压", () => Services.Engine.Enqueue(new[] { row.FilePath }, TaskSource.User, ArchiveMode.Extract));
        if (row.HasExtractPath && Directory.Exists(row.ExtractPath)) Add("打开解压位置", () => Services.OpenFolder(row.ExtractPath));
        if (sourceExists) Add("打开压缩包位置", () => Services.OpenInExplorer(row.FilePath));
        if (row.HasPassword) Add("复制密码", () => Copy(row.Password));
        Add("复制文件路径", () => Copy(row.FilePath));
        menu.ShowAt(e.OriginalSource as FrameworkElement, e.GetPosition(e.OriginalSource as UIElement));
        e.Handled = true;
    }

    private static void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
