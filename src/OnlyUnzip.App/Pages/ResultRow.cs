using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using OnlyUnzip.Core;

namespace OnlyUnzip.App.Pages;

/// <summary>结果列表中的一行，首页和历史页共用，同一个结果在两处说法一致。</summary>
public sealed class ResultRow
{
    private ResultRow(string filePath, ResultState state, string resultText, string password, string? extractPath,
        string? detail, bool recycled, bool needsPassword, string time)
    {
        FilePath = filePath;
        ExtractPath = extractPath;
        Password = password;
        CanOpen = state == ResultState.Success && !string.IsNullOrEmpty(extractPath);
        NeedsPassword = needsPassword;
        Title = Path.GetFileName(filePath);
        var parts = new List<string> { time, resultText };
        if (!string.IsNullOrEmpty(password)) parts.Add("密码 " + password);
        if (recycled) parts.Add("压缩包已移到回收站");
        if (!string.IsNullOrEmpty(detail)) parts.Add(detail);
        Subtitle = string.Join("  ·  ", parts);
        (Glyph, Brush) = state switch
        {
            ResultState.Success => ("", new SolidColorBrush(Colors.SeaGreen)),
            ResultState.Skip => ("", new SolidColorBrush(Colors.DarkGoldenrod)),
            _ when needsPassword => ("", new SolidColorBrush(Colors.DarkGoldenrod)),
            _ => ("", new SolidColorBrush(Colors.IndianRed)),
        };
    }

    public static ResultRow From(ArchiveItem item) =>
        new(item.FilePath, item.Result.State,
            item.Result.IsSuccess ? "已解压" : item.Result.Text,
            item.Result.PasswordText, item.ExtractPath,
            string.Join("；", item.Notes.Append(item.Result.Detail ?? "").Where(x => x.Length > 0)),
            item.SourceRecycled,
            item.Result.Kind == ResultKind.WrongPassword && File.Exists(item.FilePath),
            item.FinishedAt.ToString("HH:mm"));

    public static ResultRow From(HistoryRecord r) =>
        new(r.FilePath, r.State,
            r.State != ResultState.Success ? r.ResultText : r.Mode == "解压" ? "已解压" : "已找到密码",
            r.Password == "无密码" ? string.Empty : r.Password, r.ExtractPath, r.Detail, r.SourceRecycled,
            false, r.Time.ToString("MM-dd HH:mm"));

    public bool CanOpen { get; }
    /// <summary>没找到密码、文件还在：这一行直接给一个密码输入框。</summary>
    public bool NeedsPassword { get; }
    public bool HasPassword => !string.IsNullOrEmpty(Password);
    public bool HasExtractPath => !string.IsNullOrEmpty(ExtractPath);
    public string FilePath { get; }
    public string? ExtractPath { get; }
    public string Password { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string Glyph { get; }
    public SolidColorBrush Brush { get; }
}
