using System.Text;
using System.Text.Json;

namespace OnlyUnzip.Core;

/// <summary>一条处理历史。</summary>
public sealed class HistoryRecord
{
    public DateTime Time { get; set; }
    public string FilePath { get; set; } = string.Empty;
    public string ResultText { get; set; } = string.Empty;
    public ResultState State { get; set; }
    public string Password { get; set; } = string.Empty;
    public string? ExtractPath { get; set; }
    public string Mode { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public bool SourceRecycled { get; set; }

    public static HistoryRecord From(ArchiveItem item, ArchiveMode mode) => new()
    {
        Time = item.FinishedAt == default ? DateTime.Now : item.FinishedAt,
        FilePath = item.FilePath,
        ResultText = item.Result.Text,
        State = item.Result.State,
        Password = item.Result.PasswordText,
        ExtractPath = item.ExtractPath,
        Mode = mode == ArchiveMode.Extract ? "解压" : "测试",
        SourceRecycled = item.SourceRecycled,
        Detail = item.Notes.Count > 0 || item.Result.Detail is not null
            ? string.Join("；", item.Notes.Append(item.Result.Detail ?? string.Empty).Where(s => s.Length > 0))
            : null,
    };
}

/// <summary>历史记录，按天保存为 JSON Lines 文件，追加写入，单条损坏不影响其他记录。</summary>
public sealed class HistoryStore
{
    private readonly string _dir;
    private readonly object _lock = new();

    public HistoryStore(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    public event Action<HistoryRecord>? Added;

    public void Add(HistoryRecord record)
    {
        lock (_lock)
        {
            var file = Path.Combine(_dir, record.Time.ToString("yyyy-MM-dd") + ".jsonl");
            var line = JsonSerializer.Serialize(record, Compact) + "\n";
            File.AppendAllText(file, line, new UTF8Encoding(false));
        }
        Added?.Invoke(record);
    }

    public void AddRange(IEnumerable<HistoryRecord> records)
    {
        lock (_lock)
        {
            foreach (var group in records.GroupBy(r => r.Time.ToString("yyyy-MM-dd")))
            {
                var file = Path.Combine(_dir, group.Key + ".jsonl");
                var sb = new StringBuilder();
                foreach (var r in group) sb.Append(JsonSerializer.Serialize(r, Compact)).Append('\n');
                File.AppendAllText(file, sb.ToString(), new UTF8Encoding(false));
            }
        }
    }

    public IReadOnlyList<string> GetDays()
    {
        lock (_lock)
            return Directory.GetFiles(_dir, "*.jsonl").Select(Path.GetFileNameWithoutExtension)
                .OrderByDescending(d => d).ToList()!;
    }

    /// <summary>读取记录，按时间倒序；可按关键词和状态筛选。</summary>
    public List<HistoryRecord> Query(string? keyword = null, ResultState? state = null, int limit = 5000)
    {
        var result = new List<HistoryRecord>();
        foreach (var day in GetDays())
        {
            var records = ReadDay(day);
            for (var i = records.Count - 1; i >= 0; i--)
            {
                var r = records[i];
                if (state is not null && r.State != state) continue;
                if (!string.IsNullOrEmpty(keyword) &&
                    !(r.FilePath.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                      r.Password.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                      (r.ExtractPath?.Contains(keyword, StringComparison.OrdinalIgnoreCase) ?? false) ||
                      r.ResultText.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                    continue;
                result.Add(r);
                if (result.Count >= limit) return result;
            }
        }
        return result;
    }

    public List<HistoryRecord> ReadDay(string day)
    {
        var file = Path.Combine(_dir, day + ".jsonl");
        var list = new List<HistoryRecord>();
        if (!File.Exists(file)) return list;
        string[] lines;
        lock (_lock) lines = File.ReadAllLines(file, Encoding.UTF8);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                var r = JsonSerializer.Deserialize<HistoryRecord>(line, Compact);
                if (r is not null) list.Add(r);
            }
            catch (JsonException) { }
        }
        return list.OrderBy(r => r.Time).ToList();
    }

    private static readonly JsonSerializerOptions Compact = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
