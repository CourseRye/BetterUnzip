namespace OnlyUnzip.Core;

/// <summary>处理模式：测试密码 / 解压。</summary>
public enum ArchiveMode { Test, Extract }

/// <summary>文件预筛选模式。</summary>
public enum PreFilterMode { Default, BlackList, WhiteList }

/// <summary>解压模式。</summary>
public enum ExtractMode { Smart, SameFolder, Direct }

/// <summary>同名文件冲突时的处理方式。</summary>
public enum CoverMode { Skip, Overwrite, RenameNew, RenameOld }

/// <summary>解散文件夹的方式。</summary>
public enum BreakFolderMode { MoveBottom, MoveToTop, MoveFiles }

/// <summary>文本插入位置。</summary>
public enum TextPosition { Left, Right }

/// <summary>压缩文件在分卷组中的角色。</summary>
public enum ArchiveRole { Normal, VolumeFirst, VolumeMember }

/// <summary>处理结果类型。</summary>
public enum ResultKind
{
    Success,
    Skip,
    Warning,
    WrongPassword,
    MissingVolume,
    WrongFiletype,
    UnknownError,
    CommandError,
    NotEnoughMemory,
    UserStopped,
}

/// <summary>结果的总体状态，用于统计和筛选。</summary>
public enum ResultState { Success, Fail, Skip }

/// <summary>一次 7-Zip 调用或一次文件处理的结果。</summary>
public sealed record ArchiveResult(ResultKind Kind, string? Password = null, string? Detail = null)
{
    public static ArchiveResult Success(string? password = null) => new(ResultKind.Success, password);
    public static ArchiveResult Skip(string? detail = null) => new(ResultKind.Skip, null, detail);
    public static ArchiveResult Fail(ResultKind kind, string? detail = null) => new(kind, null, detail);

    public bool IsSuccess => Kind == ResultKind.Success;

    public ResultState State => Kind switch
    {
        ResultKind.Success => ResultState.Success,
        ResultKind.Skip => ResultState.Skip,
        _ => ResultState.Fail,
    };

    /// <summary>界面显示的结果文本，沿用旧版用语。</summary>
    public string Text => Kind switch
    {
        ResultKind.Success => "成功",
        ResultKind.Skip => string.IsNullOrEmpty(Detail) ? "跳过" : $"跳过：{Detail}",
        ResultKind.Warning => "文件被占用",
        ResultKind.WrongPassword => "未找到密码",
        ResultKind.MissingVolume => "缺失分卷",
        ResultKind.WrongFiletype => "错误的文件类型",
        ResultKind.CommandError => "错误的命令行",
        ResultKind.NotEnoughMemory => "内存或磁盘空间不足",
        ResultKind.UserStopped => "用户终止操作",
        _ => "未知错误",
    };

    /// <summary>用于显示的密码：没有密码时显示“无密码”。</summary>
    public string PasswordText => Kind != ResultKind.Success ? string.Empty
        : string.IsNullOrEmpty(Password) || Password == Constants.FakePassword ? "无密码" : Password!;
}

public static class Constants
{
    /// <summary>虚拟密码，用于探测压缩包是否加密；与旧版保持一致。</summary>
    public const string FakePassword = "FAKEPASSWORD";

    /// <summary>临时解压文件夹的名称前缀，每个任务唯一。</summary>
    public const string TempFolderPrefix = ".OnlyUnzip-tmp-";

    public const string AppName = "BetterUnzip";
}

/// <summary>一个待处理的压缩文件，分卷组只保留首个分卷。</summary>
public sealed class ArchiveItem
{
    public ArchiveItem(string filePath, ArchiveRole role, IReadOnlyList<string> members)
    {
        FilePath = filePath;
        Role = role;
        Members = members.Count > 0 ? members : new[] { filePath };
    }

    public string FilePath { get; set; }
    public ArchiveRole Role { get; }
    /// <summary>同组的全部文件，普通压缩文件只有自身。</summary>
    public IReadOnlyList<string> Members { get; set; }
    public ArchiveResult Result { get; set; } = ArchiveResult.Skip();
    public string? ExtractPath { get; set; }
    public DateTime FinishedAt { get; set; }
    /// <summary>附加说明，例如改名记录。</summary>
    public List<string> Notes { get; } = new();
}
