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

    // ---------- 密码本 ----------

    private void AddBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        var added = Services.Passwords.Add(PasswordImport.ParseText(AddBox.Text).Select(p => p.Trim()).Where(p => p.Length > 0));
        AddBox.Text = string.Empty;
        AddBox.PlaceholderText = added > 0 ? $"已保存 {added} 个，可以继续添加" : "这个密码已经在密码本里了";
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
        Services.MainWindow?.ShowInfo($"已导入，新增 {added} 个密码" + (pkl.Count > 0 ? $"，另有 {pkl.Count} 个旧版密码本" : ""), InfoBarSeverity.Success);
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var path = await Pickers.PickSaveTextAsync("OnlyUnzip 密码本");
        if (path is null) return;
        await File.WriteAllTextAsync(path, Services.Passwords.ExportText());
        Services.MainWindow?.ShowInfo("已导出到 " + path, InfoBarSeverity.Success);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var selected = PasswordList.SelectedItems.OfType<PasswordEntry>().ToList();
        if (selected.Count == 0) return;
        Services.Passwords.Delete(selected.Select(p => p.Password));
        // 不弹确认框：直接删除，并提供撤销
        var undo = new Button { Content = "撤销" };
        undo.Click += (_, _) =>
        {
            Services.Passwords.Import(selected);
            PageInfo.IsOpen = false;
        };
        PageInfo.Message = $"已删除 {selected.Count} 个密码";
        PageInfo.Severity = InfoBarSeverity.Informational;
        PageInfo.ActionButton = undo;
        PageInfo.IsOpen = true;
    }
}
