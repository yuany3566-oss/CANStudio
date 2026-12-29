using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CanStudio.Services;

public sealed record DesktopRelease(Version Version, Uri Url, long Size, string Digest);

public sealed class GitHubUpdateService(HttpClient client)
{
    public const string Repository = "yuany3566-oss/CANStudio";
    public const string Package = "CANStudio-desktop-win-x86.zip";
    private const long MaxDownload = 300L * 1024 * 1024;
    public static readonly Version Current = new(typeof(GitHubUpdateService).Assembly.GetName().Version!.ToString(3));

    public static bool ShouldCheck(bool interactive, DateTimeOffset? lastUpToDate, DateTimeOffset now) =>
        interactive || !lastUpToDate.HasValue || lastUpToDate > now || now - lastUpToDate.Value >= TimeSpan.FromHours(6);

    public async Task<DesktopRelease?> CheckAsync(CancellationToken token)
    {
        try
        {
            return await CheckReleasePageAsync(token);
        }
        catch (Exception ex) when ((ex is HttpRequestException or OperationCanceledException) && !token.IsCancellationRequested)
        {
            // 仅在访问失败时切换。非法标签、校验清单等错误不得静默跳过。
            return await CheckApiAsync(token);
        }
    }

    private static Version ParseVersion(string tag)
    {
        if (!Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z") ||
            !Version.TryParse(tag[1..], out var version))
            throw new InvalidDataException("发布标签应为 v主版本.次版本.修订号。");
        return version;
    }

    private async Task<DesktopRelease?> CheckReleasePageAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var repo = $"https://github.com/{Repository}/releases";
        using var latest = new HttpRequestMessage(HttpMethod.Head, $"{repo}/latest");
        using var page = await client.SendAsync(latest, ct);
        page.EnsureSuccessStatusCode();
        var location = page.RequestMessage?.RequestUri?.AbsoluteUri ?? "";
        var prefix = $"{repo}/tag/";
        if (!location.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException("未能定位 GitHub 正式版本。");
        var tag = location[prefix.Length..];
        var version = ParseVersion(tag);
        if (version <= Current) return null;

        // 固定同一个标签，避免检查过程中 Latest 变化造成校验文件与安装包不一致。
        var assets = $"{repo}/download/{tag}";
        var sums = await client.GetStringAsync($"{assets}/SHA256SUMS.txt", ct);
        var matches = Regex.Matches(sums, $@"(?m)^([0-9a-fA-F]{{64}})[ \t]+\*?{Regex.Escape(Package)}\r?$");
        if (matches.Count != 1) throw new InvalidDataException("校验清单中缺少唯一的桌面包 SHA-256。");
        var url = new Uri($"{assets}/{Package}");
        using var head = new HttpRequestMessage(HttpMethod.Head, url);
        using var package = await client.SendAsync(head, ct);
        package.EnsureSuccessStatusCode();
        if (package.Content.Headers.ContentLength is not long size)
            throw new HttpRequestException("无法获取安装包长度。");
        if (size is <= 0 or > MaxDownload) throw new InvalidDataException("安装包大小异常。");
        return new(version, url, size, matches[0].Groups[1].Value);
    }

    private async Task<DesktopRelease?> CheckApiAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd($"CANStudio/{Current}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        using var response = await client.SendAsync(request, timeout.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests &&
            response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0") &&
            response.Headers.TryGetValues("X-RateLimit-Reset", out var reset) &&
            long.TryParse(reset.FirstOrDefault(), out var seconds) && seconds is >= 0 and <= 253402300799)
        {
            var retry = DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
            throw new HttpRequestException($"GitHub 检查次数已达上限，请在本地时间 {retry:MM-dd HH:mm:ss} 后重试。");
        }
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(timeout.Token));
        var root = json.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        var version = ParseVersion(tag);
        if (version <= Current) return null;

        var url = new Uri($"https://github.com/{Repository}/releases/download/{tag}/{Package}");
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != Package) continue;
            var size = asset.GetProperty("size").GetInt64();
            if (size is <= 0 or > MaxDownload || !asset.TryGetProperty("digest", out var digest) ||
                digest.GetString() is not string hash || !Regex.IsMatch(hash, @"\Asha256:[0-9a-fA-F]{64}\z"))
                throw new InvalidDataException("安装包大小异常或缺少 GitHub SHA-256 摘要。");
            return new(version, url, size, hash[7..]);
        }
        throw new InvalidDataException($"新版本缺少 {Package}。");
    }

    public async Task StageAsync(DesktopRelease release, string stage, IProgress<int> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = timeout.Token;
        using var response = await client.GetAsync(release.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await using var zip = new FileStream(stage + ".zip", FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var buffer = new byte[81920];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var lastPercent = -1;
        int read;
        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            if (zip.Length + read > release.Size) throw new InvalidDataException("下载超出声明大小。");
            hash.AppendData(buffer, 0, read);
            await zip.WriteAsync(buffer.AsMemory(0, read), ct);
            var percent = (int)(zip.Length * 100 / release.Size);
            if (percent != lastPercent) progress.Report(lastPercent = percent);
        }
        if (zip.Length != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包长度或 SHA-256 校验失败，已停止更新。");

        zip.Position = 0;
        await Task.Run(() => Extract(zip, stage, release.Version, ct), ct);
    }

    private static void Extract(Stream zip, string stage, Version expected, CancellationToken token)
    {
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true);
        long remaining = 1024L * 1024 * 1024;
        if (archive.Entries.Count > 6000) throw new InvalidDataException("安装包文件过多。");
        foreach (var entry in archive.Entries)
        {
            if (entry.Length > remaining || entry.FullName.Contains(':') ||
                entry.FullName.Split('/', '\\').Any(part => part is ".." or "."))
                throw new InvalidDataException("安装包路径或大小不合法。");
            remaining -= entry.Length;
        }
        token.ThrowIfCancellationRequested();
        // .NET 验证解压目标路径，禁止写到独立暂存目录之外。
        archive.ExtractToDirectory(stage, overwriteFiles: false);
        token.ThrowIfCancellationRequested();
        foreach (var file in new[] { "CanStudio.exe", "CanStudio.dll", "CanStudio.runtimeconfig.json", "CanStudio.deps.json",
            "coreclr.dll", "hostfxr.dll", "driver-host/CanStudio.DriverHost.exe", "driver-host/CanStudio.DriverHost.dll", "driver-host/Ginkgo_Driver.dll" })
            if (!File.Exists(Path.Combine(stage, file))) throw new InvalidDataException($"更新包缺少 {file}。");
        var app = AssemblyName.GetAssemblyName(Path.Combine(stage, "CanStudio.dll"));
        if (app.Name != "CanStudio" || app.Version?.ToString(3) != expected.ToString())
            throw new InvalidDataException("安装包程序版本与发布标签不一致。");
    }
}
