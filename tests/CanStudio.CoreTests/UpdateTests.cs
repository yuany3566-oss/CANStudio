using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using CanStudio.Services;

internal static class UpdateTests
{
    private sealed class MockGitHub : HttpMessageHandler
    {
        public string Tag = "v99.0.1";
        public bool Preview;
        public bool PageAvailable;
        public int ApiCalls;
        public string? Checksums;
        public string? Digest = "sha256:" + new string('0', 64);
        public long Size = 3;
        public Func<Stream> Download = () => new MemoryStream([1, 2, 3]);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!.AbsoluteUri;
            const string releases = "https://github.com/yuany3566-oss/CANStudio/releases";
            if (uri == $"{releases}/latest" && request.Method == HttpMethod.Head)
                return Task.FromResult(PageAvailable
                    ? new HttpResponseMessage { RequestMessage = new HttpRequestMessage(HttpMethod.Head, $"{releases}/tag/{Tag}") }
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (uri == $"{releases}/download/{Tag}/SHA256SUMS.txt")
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(Checksums!) });
            if (request.Method == HttpMethod.Head && uri == $"{releases}/download/{Tag}/{GitHubUpdateService.Package}")
            {
                var head = new HttpResponseMessage();
                head.Content.Headers.ContentLength = Size;
                return Task.FromResult(head);
            }
            if (uri == $"https://github.com/yuany3566-oss/CANStudio/releases/download/{Tag}/{GitHubUpdateService.Package}")
                return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(Download()) });
            if (uri != "https://api.github.com/repos/yuany3566-oss/CANStudio/releases/latest")
                throw new Exception("Unexpected update endpoint");
            ApiCalls++;
            if (Tag == "limited")
            {
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                response.Headers.Add("X-RateLimit-Remaining", "0");
                response.Headers.Add("X-RateLimit-Reset", "1798517881");
                return Task.FromResult(response);
            }
            if (Tag == "") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var data = new { tag_name = Tag, draft = false, prerelease = Preview,
                assets = new[] { new { name = GitHubUpdateService.Package, digest = Digest, size = Size } } };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(data)) });
        }
    }

    public static async Task RunAsync(string? package)
    {
        var now = DateTimeOffset.UtcNow;
        if (!GitHubUpdateService.ShouldCheck(true, now, now) ||
            GitHubUpdateService.ShouldCheck(false, now.AddHours(-5), now) ||
            !GitHubUpdateService.ShouldCheck(false, now.AddHours(-6), now) ||
            !GitHubUpdateService.ShouldCheck(false, null, now) ||
            !GitHubUpdateService.ShouldCheck(false, now.AddHours(1), now))
            throw new Exception("Startup cache or manual check failed");
        var mock = new MockGitHub();
        using var client = new HttpClient(mock);
        var service = new GitHubUpdateService(client);
        var root = Directory.CreateTempSubdirectory("CanStudioTest-");
        var stage = Path.Combine(root.FullName, "stage");
        async Task Download()
        {
            var release = await service.CheckAsync(default) ?? throw new Exception("Missing update");
            await service.StageAsync(release, stage, new Progress<int>(), default);
        }
        async Task Reject()
        {
            try { await Download(); }
            catch (InvalidDataException) { return; }
            throw new Exception("Accepted invalid update");
        }
        try
        {
            mock.PageAvailable = true;
            var checksum = new string('a', 64);
            mock.Checksums = $"{checksum}  {GitHubUpdateService.Package}\r\n";
            var found = await service.CheckAsync(default);
            if (found?.Version.ToString() != "99.0.1" || found.Size != 3 || found.Digest != checksum)
                throw new Exception("Release page detection failed");
            mock.Checksums += mock.Checksums;
            await Reject();
            mock.Checksums = $"{checksum}  wrong.zip";
            await Reject();
            mock.Tag = $"v{GitHubUpdateService.Current}";
            if (await service.CheckAsync(default) != null || mock.ApiCalls != 0)
                throw new Exception("Unexpected REST API request");
            mock.PageAvailable = false;
            mock.Tag = "v99.0.1";
            await Reject();
            if (mock.ApiCalls != 1) throw new Exception("REST fallback failed");
            mock.Digest = null;
            await Reject();
            mock.Preview = true;
            if (await service.CheckAsync(default) != null) throw new Exception("Preview");
            mock.Preview = false;
            foreach (var tag in new[] { "", "v0.9.0", $"v{GitHubUpdateService.Current}" })
            {
                mock.Tag = tag;
                if (await service.CheckAsync(default) != null) throw new Exception("Version check");
            }
            mock.Tag = "limited";
            try
            {
                await service.CheckAsync(default);
                throw new Exception("Missing rate limit warning");
            }
            catch (HttpRequestException ex) when (ex.Message.Contains("检查次数已达上限")) { }
            mock.Tag = "v99.0.1";
            using var data = new MemoryStream();
            using (var zip = new ZipArchive(data, ZipArchiveMode.Create, true)) zip.CreateEntry("../escape");
            var bytes = data.ToArray();
            mock.Size = bytes.Length;
            mock.Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(bytes));
            mock.Download = () => new MemoryStream(bytes);
            await Reject();
            if (Directory.EnumerateFileSystemEntries(root.FullName).Any()) throw new Exception("Unexpected staged files");
            if (package is not null)
            {
                mock.Tag = Directory.GetParent(package)!.Name;
                mock.Download = () => File.OpenRead(package);
                using var file = mock.Download();
                mock.Size = file.Length;
                mock.Digest = "sha256:" + Convert.ToHexString(SHA256.HashData(file));
                await Download();
                if (!File.Exists(Path.Combine(stage, "CanStudio.exe"))) throw new Exception("Missing desktop");
                Console.WriteLine($"PASS: {mock.Tag} 安装包下载、摘要、解压及程序集版本校验。");
            }
            Console.WriteLine("PASS: GitHub 发布页免 API 检查、校验清单、API 回退、无发布、版本判断、预发布跳过、错误摘要及越界解压拒绝。");
        }
        finally { root.Delete(true); }
    }
}
