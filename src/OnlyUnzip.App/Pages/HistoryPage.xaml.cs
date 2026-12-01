using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using OnlyUnzip.Core;
using Windows.ApplicationModel.DataTransfer;

namespace OnlyUnzip.App.Pages;

public sealed partial class HistoryPage : Page
{
    private ResultRow? _contextRow;
    private CancellationTokenSource? _searchDelay;

    public HistoryPage()
    {
        InitializeComponent();
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        Reload();
    }

    private async void Reload()
    {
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

    private async void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        _searchDelay?.Cancel();
        _searchDelay = new CancellationTokenSource();
        try
        {
            await Task.Delay(300, _searchDelay.Token);
            Reload();
        }
        catch (TaskCanceledException) { }
    }

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) => Reload();

    private void StateBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) Reload();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Reload();

    private void HistoryList_RightTapped(object sender, RightTappedRoutedEventArgs e) =>
        _contextRow = (e.OriginalSource as FrameworkElement)?.DataContext as ResultRow;

    private void HistoryList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ResultRow row)
            Services.OpenInExplorer(row.ExtractPath ?? row.FilePath);
    }

    private void Reprocess_Click(object sender, RoutedEventArgs e)
    {
        if (_contextRow is null) return;
        if (!File.Exists(_contextRow.FilePath))
        {
            Services.MainWindow?.ShowError("源文件已不存在：" + _contextRow.FilePath);
            return;
        }
        Services.Engine.Enqueue(new[] { _contextRow.FilePath });
        Services.MainWindow?.NavigateHome();
    }

    private void OpenRow_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ResultRow row) Services.OpenInExplorer(row.ExtractPath);
    }

    private void OpenSource_Click(object sender, RoutedEventArgs e) => Services.OpenInExplorer(_contextRow?.FilePath);

    private void OpenExtract_Click(object sender, RoutedEventArgs e) => Services.OpenInExplorer(_contextRow?.ExtractPath);

    private void CopyPassword_Click(object sender, RoutedEventArgs e) => Copy(_contextRow?.Password);

    private void CopyPath_Click(object sender, RoutedEventArgs e) => Copy(_contextRow?.FilePath);

    private static void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
