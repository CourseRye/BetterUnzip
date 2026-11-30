using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OnlyUnzip.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace OnlyUnzip.App.Pages;

public sealed partial class PasswordPage : Page
{
    public PasswordPage()
    {
        InitializeComponent();
        Services.Passwords.Changed += () => DispatcherQueue.TryEnqueue(Reload);
        Reload();
    }

    private void Reload()
    {
        var keyword = SearchBox.Text?.Trim() ?? string.Empty;
        var entries = Services.Passwords.GetEntries();
        PasswordList.ItemsSource = keyword.Length == 0
            ? entries
            : entries.Where(e => e.Password.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        CountText.Text = $"共 {entries.Count} 个";
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Reload();

    // ---------- 临时密码 ----------

    private void TempBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var list = PasswordImport.ParseText(TempBox.Text);
        Services.Engine.TempPasswords = list;
        TempHeader.Text = list.Count == 0 ? "临时密码" : $"临时密码（{list.Count} 个）";
    }

    private async void PasteTemp_Click(object sender, RoutedEventArgs e)
    {
        var content = Clipboard.GetContent();
        if (!content.Contains(StandardDataFormats.Text)) return;
        var text = await content.GetTextAsync();
        TempBox.Text = string.IsNullOrEmpty(TempBox.Text) ? text : TempBox.Text.TrimEnd() + "\r" + text;
    }

    private void ClearTemp_Click(object sender, RoutedEventArgs e) => TempBox.Text = string.Empty;

    private void TempToStore_Click(object sender, RoutedEventArgs e)
    {
        var added = Services.Passwords.Add(PasswordImport.ParseText(TempBox.Text));
        Services.MainWindow?.ShowInfo($"已写入密码本，新增 {added} 个", InfoBarSeverity.Success);
    }

    // ---------- 密码本 ----------

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        var box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 200, PlaceholderText = "每行一个密码" };
        var dialog = new ContentDialog
        {
            Title = "添加密码",
            Content = box,
            PrimaryButtonText = "添加",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var added = Services.Passwords.Add(PasswordImport.ParseText(box.Text));
        Services.MainWindow?.ShowInfo($"新增 {added} 个密码", InfoBarSeverity.Success);
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var files = await Pickers.PickFilesAsync(".txt", ".pkl", ".ini", ".json");
        ImportFiles(files);
    }

    private void ImportFiles(IReadOnlyList<string> files)
    {
        if (files.Count == 0) return;
        var pkl = files.Where(f => LegacyPickleReader.TryReadPasswords(f, out _)).ToList();
        foreach (var f in pkl)
        {
            // 旧版密码本：连同使用次数一起导入
            LegacyPickleReader.TryReadPasswords(f, out var entries);
            Services.Passwords.Import(entries);
        }
        var others = files.Except(pkl).ToList();
        var json = others.Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var f in json)
        {
            var entries = JsonFile.Read<List<PasswordEntry>>(f);
            if (entries is not null) Services.Passwords.Import(entries);
        }
        var added = Services.Passwords.Add(PasswordImport.ReadFromFiles(others.Except(json)));
        Services.MainWindow?.ShowInfo($"导入完成，新增 {added} 个文本密码，旧版密码本 {pkl.Count} 个", InfoBarSeverity.Success);
    }

    private void ImportZone_DragOver(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = "导入密码";
        e.Handled = true;
    }

    private async void ImportZone_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        ImportFiles(items.OfType<StorageFile>().Select(f => f.Path).ToList());
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var path = await Pickers.PickSaveTextAsync("OnlyUnzip 密码本");
        if (path is null) return;
        await File.WriteAllTextAsync(path, Services.Passwords.ExportText());
        Services.MainWindow?.ShowInfo("已导出到 " + path, InfoBarSeverity.Success);
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        var selected = PasswordList.SelectedItems.OfType<PasswordEntry>().Select(p => p.Password).ToList();
        if (selected.Count == 0) return;
        var dialog = new ContentDialog
        {
            Title = $"删除 {selected.Count} 个密码？",
            Content = "删除前会自动备份密码本，备份保存在数据目录的 backup 文件夹。",
            PrimaryButtonText = "删除",
            CloseButtonText = "取消",
            XamlRoot = XamlRoot,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary) Services.Passwords.Delete(selected);
    }
}
