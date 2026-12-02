using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace OnlyUnzip.Core;

/// <summary>发布里的一个文件。</summary>
public sealed record PackageAsset(string Url, long Size, string? Sha256);

/// <summary>GitHub 上可用的新版本。DownloadUrl 等是完整发布包。</summary>
public sealed record UpdateInfo(Version Version, string DownloadUrl, string PageUrl, long Size, string? Sha256)
{
    /// <summary>只含这一版改动文件的小包；没有时为 null。</summary>
    public PackageAsset? Patch { get; init; }

    /// <summary>这一版全部文件的清单，用来判断小包够不够用。</summary>
    public string? ManifestUrl { get; init; }

    public bool IsPatch => Patch is not null && DownloadUrl == Patch.Url;
}

/// <summary>发布包的文件清单：每个文件的 SHA-256，以及小包里有哪些文件。</summary>
public sealed class UpdateManifest
{
    public Dictionary<string, string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Patch { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// 一键更新：查 GitHub 最新发布，下载压缩包，把新文件换进程序文件夹。
/// 程序运行中的 exe 和 dll 不能删除或覆盖，但可以改名，所以先把旧文件改名让位，
/// 再把新文件放进去；下次启动时删掉改名留下的旧文件。data 文件夹不动，设置全部保留。
/// </summary>
public static class Updater
{
    public const string Repo = "CourseRye/BetterUnzip";
    public const string AssetName = "BetterUnzip-win-x64.zip";
    public const string PatchAssetName = "BetterUnzip-win-x64-patch.zip";
    public const string ManifestAssetName = "BetterUnzip-win-x64-files.json";
    public const string ReleasesPage = "https://github.com/" + Repo + "/releases/latest";
    public const string OldSuffix = ".old-update";
    private const string StagingName = ".update";
    private const string ExeName = "BetterUnzip.exe";

    /// <summary>"v1.2.3" → 1.2.3；不是版本号时返回 null。</summary>
    public static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim().TrimStart('v', 'V');
        if (!Version.TryParse(text, out var v)) return null;
        return Normalize(v);
    }

    /// <summary>只比较前三段，缺的段当 0。</summary>
    public static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));

    /// <summary>解析 GitHub releases/latest 的返回内容；没有比当前更新的版本时返回 null。</summary>
    public static UpdateInfo? ParseRelease(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True) return null;
        if (root.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True) return null;
        var version = ParseVersion(root.TryGetProperty("tag_name", out var tag) ? tag.GetString() : null);
        if (version is null || version <= Normalize(current)) return null;
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        PackageAsset? full = null, patch = null;
        string? manifest = null;
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.TryGetProperty("name", out var nm) ? nm.GetString() : null;
            var url = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
            if (string.IsNullOrEmpty(url)) continue;
            var size = asset.TryGetProperty("size", out var s) && s.TryGetInt64(out var n) ? n : 0;
            string? sha = null;
            if (asset.TryGetProperty("digest", out var d) && d.GetString() is { } digest &&
                digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                sha = digest["sha256:".Length..].ToLowerInvariant();
            if (string.Equals(name, AssetName, StringComparison.OrdinalIgnoreCase)) full = new PackageAsset(url, size, sha);
            else if (string.Equals(name, PatchAssetName, StringComparison.OrdinalIgnoreCase)) patch = new PackageAsset(url, size, sha);
            else if (string.Equals(name, ManifestAssetName, StringComparison.OrdinalIgnoreCase)) manifest = url;
        }
        if (full is null) return null;
        var page = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPage : ReleasesPage;
        return new UpdateInfo(version, full.Url, page, full.Size, full.Sha256)
        {
            Patch = manifest is null ? null : patch,
            ManifestUrl = patch is null ? null : manifest,
        };
    }

    /// <summary>解析文件清单：{"files": {"相对路径": "sha256"}, "patch": ["相对路径", ...]}。</summary>
    public static UpdateManifest? ParseManifest(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var m = new UpdateManifest();
            if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Object) return null;
            foreach (var f in files.EnumerateObject())
                if (f.Value.GetString() is { } sha) m.Files[RelPath(f.Name)] = sha.ToLowerInvariant();
            if (doc.RootElement.TryGetProperty("patch", out var patch) && patch.ValueKind == JsonValueKind.Array)
                foreach (var p in patch.EnumerateArray())
                    if (p.GetString() is { } rel) m.Patch.Add(RelPath(rel));
            return m.Files.Count == 0 ? null : m;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string RelPath(string rel) => rel.Replace('\\', '/');

    /// <summary>
    /// 小包够不够用：小包以外的每个文件，本机都已经是新版的样子（通常只有运行库没变时成立）。
    /// 只要有一个对不上，就下载完整包。
    /// </summary>
    public static bool PatchCovers(UpdateManifest manifest, string appDir)
    {
        foreach (var (rel, sha) in manifest.Files)
        {
            if (manifest.Patch.Contains(rel) || IsDataPath(rel)) continue;
            var path = Path.Combine(appDir, rel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path)) return false;
            using var stream = File.OpenRead(path);
            if (Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant() != sha) return false;
        }
        return true;
    }

    /// <summary>决定下载哪个包：小包够用就下小包，其他任何情况都下完整包。</summary>
    public static async Task<UpdateInfo> ChooseDownloadAsync(HttpClient http, UpdateInfo info, string appDir, CancellationToken ct)
    {
        if (info.Patch is not { } patch || info.ManifestUrl is null) return info;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var json = await http.GetStringAsync(info.ManifestUrl, timeout.Token).ConfigureAwait(false);
            if (ParseManifest(json) is not { } manifest) return info;
            if (!await Task.Run(() => PatchCovers(manifest, appDir), ct).ConfigureAwait(false)) return info;
            return info with { DownloadUrl = patch.Url, Size = patch.Size, Sha256 = patch.Sha256 };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            return info;
        }
    }

    public static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(Constants.AppName);
        return http;
    }

    /// <summary>查 GitHub 上的最新版本。网络不通等情况直接抛出，由调用方决定是否提示。</summary>
    /// <param name="feedUrl">返回 GitHub releases/latest 格式内容的地址；为空时查 GitHub。测试时指向本地。</param>
    public static async Task<UpdateInfo?> CheckAsync(HttpClient http, Version current, CancellationToken ct,
        string? feedUrl = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            string.IsNullOrEmpty(feedUrl) ? $"https://api.github.com/repos/{Repo}/releases/latest" : feedUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        return ParseRelease(json, current);
    }

    /// <summary>下载新版压缩包，并核对大小和 SHA-256（GitHub 提供时）。progress 为 0~1。</summary>
    public static async Task DownloadAsync(HttpClient http, UpdateInfo info, string destination,
        IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using (var response = await http.GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? info.Size;
            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                done += read;
                if (total > 0) progress?.Report(Math.Min(1, (double)done / total));
            }
        }
        Verify(destination, info);
    }

    /// <summary>核对下载结果，不对就删掉并抛出。</summary>
    public static void Verify(string file, UpdateInfo info)
    {
        var length = new FileInfo(file).Length;
        string? problem = null;
        if (info.Size > 0 && length != info.Size) problem = $"大小不对：{length}，应为 {info.Size}";
        else if (info.Sha256 is { } expected)
        {
            using var stream = File.OpenRead(file);
            var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            if (actual != expected) problem = "SHA-256 不一致";
        }
        if (problem is null) return;
        try { File.Delete(file); } catch (IOException) { }
        throw new InvalidDataException("下载的新版本不完整：" + problem);
    }

    /// <summary>程序文件夹能否直接写入。放在 Program Files 之类的位置时不能，只能去网页下载。</summary>
    public static bool CanUpdateInPlace(string appDir)
    {
        try
        {
            var probe = Path.Combine(appDir, ".write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// 用压缩包里的新文件替换程序文件夹里的文件，程序可以正在运行。
    /// 中途出错时把已经换掉的文件全部换回来，保证程序还能照常启动。
    /// </summary>
    public static void Apply(string zipPath, string appDir)
    {
        appDir = Path.GetFullPath(appDir);
        var staging = Path.Combine(appDir, StagingName);
        DeleteDirectory(staging);
        try
        {
            ZipFile.ExtractToDirectory(zipPath, staging);
            var source = FindPackageRoot(staging)
                         ?? throw new InvalidDataException("压缩包里没有 " + ExeName + "，不是 BetterUnzip 的发布包");

            var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
                .Select(f => Path.GetRelativePath(source, f))
                .Where(rel => !IsDataPath(rel))
                .OrderBy(rel => string.Equals(rel, ExeName, StringComparison.OrdinalIgnoreCase)) // exe 最后换，换到一半出错时旧 exe 还在
                .ToList();

            var replaced = new List<(string Dest, string? Old)>();
            try
            {
                foreach (var rel in files)
                {
                    var dest = Path.Combine(appDir, rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    string? old = null;
                    if (File.Exists(dest))
                    {
                        old = FreeOldName(dest);
                        File.Move(dest, old);
                    }
                    replaced.Add((dest, old));
                    File.Move(Path.Combine(source, rel), dest);
                }
            }
            catch
            {
                Rollback(replaced);
                throw;
            }
        }
        finally
        {
            DeleteDirectory(staging);
        }
    }

    /// <summary>启动时调用：删掉上次更新时改名留下的旧文件。仍在使用的删不掉就留到下次。</summary>
    public static int CleanupOld(string appDir)
    {
        var removed = 0;
        try
        {
            DeleteDirectory(Path.Combine(appDir, StagingName));
            foreach (var file in Directory.EnumerateFiles(appDir, "*" + OldSuffix, SearchOption.AllDirectories))
            {
                if (IsDataPath(Path.GetRelativePath(appDir, file))) continue;
                try
                {
                    File.Delete(file);
                    removed++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return removed;
    }

    private static string? FindPackageRoot(string staging)
    {
        if (File.Exists(Path.Combine(staging, ExeName))) return staging;
        // 兼容压缩包里多套了一层文件夹的情况
        var dirs = Directory.GetDirectories(staging);
        if (dirs.Length == 1 && File.Exists(Path.Combine(dirs[0], ExeName))) return dirs[0];
        return null;
    }

    private static bool IsDataPath(string relative)
    {
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return string.Equals(first, "data", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(first, StagingName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>旧文件改名后的名字；上次留下的同名旧文件删不掉（仍在使用）时换一个名字。</summary>
    private static string FreeOldName(string dest)
    {
        var old = dest + OldSuffix;
        if (!File.Exists(old)) return old;
        try
        {
            File.Delete(old);
            return old;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"{dest}.{Guid.NewGuid():N}{OldSuffix}";
        }
    }

    private static void Rollback(List<(string Dest, string? Old)> replaced)
    {
        for (var i = replaced.Count - 1; i >= 0; i--)
        {
            var (dest, old) = replaced[i];
            try
            {
                // 刚放进来的新文件还没有被谁打开，可以直接删
                if (File.Exists(dest)) File.Delete(dest);
                if (old is not null) File.Move(old, dest);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void DeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
