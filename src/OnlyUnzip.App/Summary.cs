using OnlyUnzip.Core;

namespace OnlyUnzip.App;

/// <summary>一轮处理结果的统一说法，首页和系统通知用同一句话。</summary>
public static class Summary
{
    public static string Text(RunSummary s)
    {
        var parts = new List<string> { $"成功 {s.Success} 个" };
        if (s.Fail > 0) parts.Add($"失败 {s.Fail} 个");
        if (s.Skip > 0) parts.Add($"跳过 {s.Skip} 个");
        return string.Join("，", parts);
    }
}
