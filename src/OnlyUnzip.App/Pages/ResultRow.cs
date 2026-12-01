using Microsoft.UI;
using Microsoft.UI.Xaml.Media;
using OnlyUnzip.Core;

namespace OnlyUnzip.App.Pages;

/// <summary>结果列表中的一行。</summary>
public sealed class ResultRow
{
    public ResultRow(string filePath, ResultState state, string resultText, string password, string? extractPath,
        string? detail, DateTime time)
    {
        FilePath = filePath;
        ExtractPath = extractPath;
        CanOpen = state == ResultState.Success && !string.IsNullOrEmpty(extractPath);
        CanCopyPassword = state == ResultState.Success && string.IsNullOrEmpty(extractPath) &&
                          !string.IsNullOrEmpty(password) && password != "无密码";
        Password = password;
        Title = Path.GetFileName(filePath);
        var parts = new List<string> { time.ToString("MM-dd HH:mm:ss"), resultText };
        if (!string.IsNullOrEmpty(password)) parts.Add("密码：" + password);
        if (!string.IsNullOrEmpty(detail)) parts.Add(detail);
        Subtitle = string.Join("  ·  ", parts);
        (Glyph, Brush) = state switch
        {
            ResultState.Success => ("", new SolidColorBrush(Colors.SeaGreen)),
            ResultState.Skip => ("", new SolidColorBrush(Colors.DarkGoldenrod)),
            _ => ("", new SolidColorBrush(Colors.IndianRed)),
        };
    }

    public static ResultRow From(ArchiveItem item, ArchiveMode mode) =>
        new(item.FilePath, item.Result.State,
            item.Result.IsSuccess ? (mode == ArchiveMode.Extract ? "已解压" : "已找到密码") : item.Result.Text,
            item.Result.PasswordText, item.ExtractPath,
            string.Join("；", item.Notes.Append(item.Result.Detail ?? "").Where(x => x.Length > 0)), item.FinishedAt);

    public static ResultRow From(HistoryRecord r) =>
        new(r.FilePath, r.State, $"{r.Mode} {r.ResultText}", r.Password, r.ExtractPath, r.Detail, r.Time);

    public bool CanOpen { get; }
    public bool CanCopyPassword { get; }
    public string FilePath { get; }
    public string? ExtractPath { get; }
    public string Password { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string Glyph { get; }
    public SolidColorBrush Brush { get; }
}
