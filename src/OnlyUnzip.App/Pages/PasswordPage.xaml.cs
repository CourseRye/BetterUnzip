using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using OnlyUnzip.Core;
using Windows.System;

namespace OnlyUnzip.App.Pages;

public sealed partial class PasswordPage : Page
{
    /// <summary>密码本在后台变了，但用户正在选择或页面不可见，先不刷新，免得打断。</summary>
    private bool _dirty = true;

    public PasswordPage()
    {
        InitializeComponent();
        Services.Passwords.Changed += () => DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded && PasswordList.SelectedItems.Count == 0) Reload();
            else _dirty = true;
        });
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        if (_dirty) Reload();
    }

    private void Reload()
    {
        _dirty = false;
        var keyword = SearchBox.Text?.Trim() ?? string.Empty;
        var entries = Services.Passwords.GetEntries();
        var shown = keyword.Length == 0
            ? entries
            : entries.Where(e => e.Password.Contains(keyword, StringComparison.OrdinalIgnoreCase)).ToList();
        PasswordList.ItemsSource = shown;
        CountText.Text = keyword.Length == 0 ? $"共 {entries.Count} 个"
            : shown.Count == 0 ? $"没有找到，按回车把“{keyword}”加进密码本"
            : $"找到 {shown.Count} 个，共 {entries.Count} 个";
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => Reload();

    private void SearchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var text = SearchBox.Text ?? string.Empty;
        var passwords = PasswordImport.ParseText(text).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (passwords.Count == 0) return;
        var added = Services.Passwords.Add(passwords);
        SearchBox.Text = string.Empty;
        Reload();
        ShowInfo(added > 0 ? $"已添加 {added} 个密码" : "这个密码已经在密码本里了");
    }

    private void PasswordList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var count = PasswordList.SelectedItems.Count;
        DeleteButton.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DeleteButton.Label = count > 1 ? $"删除 {count} 个" : "删除";
        if (count == 0 && _dirty) Reload();
    }

    private void PasswordList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Delete) return;
        e.Handled = true;
        DeleteSelected();
    }

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        var files = await Pickers.PickFilesAsync("导入密码", ".txt", ".pkl", ".ini", ".json");
        if (files.Count == 0) return;
        var before = Services.Passwords.Count;
        var failed = new List<string>();
        foreach (var f in files)
        {
            try
            {
                // 旧版密码本和本程序的备份：连同使用次数一起导入
                if (LegacyPickleReader.TryReadPasswords(f, out var legacy))
                    Services.Passwords.Import(legacy);
                else if (f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && TryReadEntries(f) is { } json)
                    Services.Passwords.Import(json);
                else
                    Services.Passwords.Add(PasswordImport.ReadFromFiles(new[] { f }));
            }
            catch (Exception ex)
            {
                Services.Log(ex);
                failed.Add(Path.GetFileName(f));
            }
        }
        var added = Services.Passwords.Count - before;
        var message = added > 0 ? $"已导入，新增 {added} 个密码" : "这些密码都已经在密码本里了";
        if (failed.Count > 0)
            ShowInfo((added > 0 ? message + "。" : "") + "无法读取：" + string.Join("、", failed), severity: InfoBarSeverity.Warning);
        else
            ShowInfo(message);
    }

    /// <summary>本程序导出的 json 密码本；格式不对时返回 null，按普通文本导入。</summary>
    private static List<PasswordEntry>? TryReadEntries(string file)
    {
        try
        {
            // 不用 JsonFile.Read：它遇到格式不对的文件会在旁边留一份副本，这里只是试读用户选的文件
            using var stream = File.OpenRead(file);
            return System.Text.Json.JsonSerializer.Deserialize<List<PasswordEntry>>(stream, JsonFile.Options);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var path = await Pickers.PickSaveTextAsync("导出密码", "BetterUnzip 密码本");
        if (path is null) return;
        try
        {
            await File.WriteAllTextAsync(path, Services.Passwords.ExportText());
            ShowInfo("已导出到 " + path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Services.Log(ex);
            ShowInfo("无法写入这个位置，换一个文件夹试试", severity: InfoBarSeverity.Warning);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e) => DeleteSelected();

    /// <summary>不弹确认框：直接删除，并提供撤销。</summary>
    private void DeleteSelected()
    {
        var selected = PasswordList.SelectedItems.OfType<PasswordEntry>().ToList();
        if (selected.Count == 0) return;
        PasswordList.SelectedItems.Clear();
        Services.Passwords.Delete(selected.Select(p => p.Password));
        var undo = new Button { Content = "撤销" };
        undo.Click += (_, _) =>
        {
            Services.Passwords.Import(selected);
            PageInfo.IsOpen = false;
        };
        ShowInfo($"已删除 {selected.Count} 个密码", undo);
    }

    private void ShowInfo(string message, ButtonBase? action = null,
        InfoBarSeverity severity = InfoBarSeverity.Informational)
    {
        PageInfo.Message = message;
        PageInfo.Severity = severity;
        PageInfo.ActionButton = action;
        PageInfo.IsOpen = true;
    }
}
