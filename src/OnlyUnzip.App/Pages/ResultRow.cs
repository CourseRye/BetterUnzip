using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using OnlyUnzip.Core;

namespace OnlyUnzip.App.Pages;

/// <summary>首页结果列表中的一行：刚处理完的和历史记录用同一种说法。</summary>
public sealed class ResultRow
{
    private ResultRow(string filePath, ResultState state, string resultText, string password, string? extractPath,
        string? detail, bool needsPassword, DateTime time)
    {
        FilePath = filePath;
        ExtractPath = extractPath;
        Password = password;
        Time = time;
        CanOpen = state == ResultState.Success && !string.IsNullOrEmpty(extractPath);
        NeedsPassword = needsPassword;
        Title = Path.GetFileName(filePath);
        var parts = new List<string> { time.Date == DateTime.Today ? time.ToString("HH:mm") : time.ToString("M月d日"), resultText };
        if (!string.IsNullOrEmpty(password)) parts.Add("密码 " + password);
        if (!string.IsNullOrEmpty(detail)) parts.Add(detail);
        // 用全角空格分隔，不用符号
        Subtitle = string.Join("\u3000", parts);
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
            item.Result.Kind == ResultKind.WrongPassword && File.Exists(item.FilePath),
            item.FinishedAt == default ? DateTime.Now : item.FinishedAt);

    public static ResultRow From(HistoryRecord r) =>
        new(r.FilePath, r.State,
            r.State != ResultState.Success ? r.ResultText : r.Mode == "解压" ? "已解压" : "已找到密码",
            r.Password == "无密码" ? string.Empty : r.Password, r.ExtractPath, r.Detail, false, r.Time);

    public bool CanOpen { get; }
    /// <summary>没找到密码、文件还在：这一行直接给一个密码输入框。</summary>
    public bool NeedsPassword { get; }
    public bool HasPassword => !string.IsNullOrEmpty(Password);
    public bool HasExtractPath => !string.IsNullOrEmpty(ExtractPath);
    public string FilePath { get; }
    public string? ExtractPath { get; }
    public string Password { get; }
    public DateTime Time { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string Glyph { get; }
    public SolidColorBrush Brush { get; }
}
