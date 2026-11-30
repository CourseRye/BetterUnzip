using Windows.Storage.Pickers;

namespace OnlyUnzip.App;

/// <summary>未打包的 WinUI3 程序使用系统选择框时，需要先关联窗口句柄。</summary>
public static class Pickers
{
    private static T Init<T>(T picker)
    {
        WinRT.Interop.InitializeWithWindow.Initialize(picker!, Services.MainWindow!.Handle);
        return picker;
    }

    public static async Task<string?> PickFolderAsync()
    {
        var picker = Init(new FolderPicker());
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        return folder?.Path;
    }

    public static async Task<IReadOnlyList<string>> PickFilesAsync(params string[] types)
    {
        var picker = Init(new FileOpenPicker());
        if (types.Length == 0) picker.FileTypeFilter.Add("*");
        foreach (var t in types) picker.FileTypeFilter.Add(t);
        var files = await picker.PickMultipleFilesAsync();
        return files?.Select(f => f.Path).ToList() ?? new List<string>();
    }

    public static async Task<string?> PickExeAsync()
    {
        var picker = Init(new FileOpenPicker());
        picker.FileTypeFilter.Add(".exe");
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    public static async Task<string?> PickSaveTextAsync(string suggestedName)
    {
        var picker = Init(new FileSavePicker());
        picker.SuggestedFileName = suggestedName;
        picker.FileTypeChoices.Add("文本文件", new List<string> { ".txt" });
        var file = await picker.PickSaveFileAsync();
        return file?.Path;
    }
}
