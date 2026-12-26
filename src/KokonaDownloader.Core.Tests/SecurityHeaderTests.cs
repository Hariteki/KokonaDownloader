using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// 会话凭据保护：Cookie/Authorization/Referer 只允许发往原始下载主机，
/// 跨主机重定向、第三方镜像与终态持久化元数据均不得保留敏感头。
/// </summary>
public sealed class SecurityHeaderTests
{
    private static byte[] Payload(int size = 64 * 1024)
    {
        var buf = new byte[size];
        new Random(20261218).NextBytes(buf);
        return buf;
    }

    [Theory]
    [InlineData("https://example.com/a", "https://example.com/b", true)]
    [InlineData("http://example.com/a", "https://example.com/b", true)]  // 同主机升级
    [InlineData("https://example.com/a", "http://example.com/b", false)] // 降级
    [InlineData("https://example.com/a", "https://cdn.example.com/b", false)]
    [InlineData("https://example.com/a", "https://other.com/b", false)]
    [InlineData("http://example.com/a", "http://example.com:8080/b", false)] // 同主机不同端口
    [InlineData("not-a-url", "https://example.com/b", false)]
    public void 敏感头仅允许同主机且不降级的目标(string original, string target, bool expected)
    {
        Assert.Equal(expected, HeaderOriginPolicy.AllowsSensitiveHeaders(original, target));
    }

    [Fact]
    public async Task CrossHostRedirect_StripsCookieAuthAndReferer_ButKeepsUserAgent()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        var payload = Payload();

        using var origin = new TestEnv.FileServer();
        using var target = new TestEnv.FileServer();
        origin.AddRedirect("driverdownload", target.Url("files/Installer.exe"));
        target.AddFile("files/Installer.exe", payload);

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = origin.Url("driverdownload"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "sec-redirect",
                Headers = new List<string>
                {
                    "Cookie: session=secret",
                    "Authorization: Bearer token-xyz",
                    "User-Agent: MyAgent/1.0",
                },
                Referer = "https://origin.example/page",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);
            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "Installer.exe")));

            Assert.NotEmpty(origin.RequestHeaders);
            Assert.All(origin.RequestHeaders, h =>
            {
                Assert.Equal("session=secret", h.GetValueOrDefault("Cookie"));
                Assert.Equal("Bearer token-xyz", h.GetValueOrDefault("Authorization"));
                Assert.Equal("https://origin.example/page", h.GetValueOrDefault("Referer"));
            });

            Assert.NotEmpty(target.RequestHeaders);
            Assert.All(target.RequestHeaders, h =>
            {
                Assert.False(h.ContainsKey("Cookie"), "跨主机重定向不得携带 Cookie");
                Assert.False(h.ContainsKey("Authorization"), "跨主机重定向不得携带 Authorization");
                Assert.False(h.ContainsKey("Referer"), "跨主机重定向不得携带 Referer");
                Assert.Equal("MyAgent/1.0", h.GetValueOrDefault("User-Agent"));
            });
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task SameHostRedirect_KeepsSensitiveHeaders()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        var payload = Payload();

        using var server = new TestEnv.FileServer();
        server.AddRedirect("entry", server.Url("final.bin"));
        server.AddFile("final.bin", payload);

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("entry"),
                Directory = dl,
                FileName = "final.bin",
                PartsDirectory = parts,
                PartKey = "sec-same-host",
                Headers = new List<string> { "Cookie: session=secret", "Authorization: Bearer t" },
                Referer = "https://same.example/page",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);
            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "final.bin")));

            Assert.NotEmpty(server.RequestHeaders);
            Assert.All(server.RequestHeaders, h =>
            {
                Assert.Equal("session=secret", h.GetValueOrDefault("Cookie"));
                Assert.Equal("Bearer t", h.GetValueOrDefault("Authorization"));
                Assert.Equal("https://same.example/page", h.GetValueOrDefault("Referer"));
            });
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task CrossHostMirror_DoesNotReceiveSensitiveHeaders()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        var payload = Payload();

        using var primary = new TestEnv.FileServer();   // 没有该文件 → 404，触发切换镜像
        using var mirror = new TestEnv.FileServer();
        mirror.AddFile("file.bin", payload);

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = primary.Url("file.bin"),
                Mirrors = new List<string> { mirror.Url("file.bin") },
                Directory = dl,
                FileName = "file.bin",
                PartsDirectory = parts,
                PartKey = "sec-mirror",
                Headers = new List<string>
                {
                    "Cookie: session=secret",
                    "Authorization: Bearer token-xyz",
                    "User-Agent: MirrorAgent/1.0",
                },
                Referer = "https://origin.example/page",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);
            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "file.bin")));

            Assert.NotEmpty(mirror.RequestHeaders);
            Assert.All(mirror.RequestHeaders, h =>
            {
                Assert.False(h.ContainsKey("Cookie"), "镜像不得收到 Cookie");
                Assert.False(h.ContainsKey("Authorization"), "镜像不得收到 Authorization");
                Assert.False(h.ContainsKey("Referer"), "镜像不得收到 Referer");
                Assert.Equal("MirrorAgent/1.0", h.GetValueOrDefault("User-Agent"));
            });
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task RemoteNameResolver_CrossHostRedirect_StripsSensitiveHeaders()
    {
        using var origin = new TestEnv.FileServer();
        using var target = new TestEnv.FileServer();
        origin.AddRedirect("download", target.Url("files/Real%20Name.exe"));
        target.AddFile("files/Real%20Name.exe", Payload(), new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"Real Name.exe\"",
        });

        var resolver = new RemoteNameResolver();
        var name = await resolver.ResolveAsync(
            origin.Url("download"),
            "https://origin.example/page",
            new List<string> { "Cookie: session=secret", "Authorization: Bearer token-xyz" },
            new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);

        Assert.Equal("Real Name.exe", name);
        Assert.NotEmpty(origin.RequestHeaders);
        Assert.All(origin.RequestHeaders, h =>
        {
            Assert.Equal("session=secret", h.GetValueOrDefault("Cookie"));
            Assert.Equal("Bearer token-xyz", h.GetValueOrDefault("Authorization"));
            Assert.Equal("https://origin.example/page", h.GetValueOrDefault("Referer"));
        });
        Assert.NotEmpty(target.RequestHeaders);
        Assert.All(target.RequestHeaders, h =>
        {
            Assert.False(h.ContainsKey("Cookie"));
            Assert.False(h.ContainsKey("Authorization"));
            Assert.False(h.ContainsKey("Referer"));
        });
    }

    [Fact]
    public async Task TaskStore_FinishedMeta_StripsSensitiveHeaders_AndKeepsHarmlessOnes()
    {
        string workDir = TestEnv.NewWorkDir();
        string path = Path.Combine(workDir, "tasks.json");
        try
        {
            var store = new TaskStore(path);
            store.AddMeta("g1", new TaskMeta
            {
                Gid = "g1",
                Name = "a.bin",
                Referer = "https://origin.example/page",
                Headers = new List<string>
                {
                    "Cookie: session=secret",
                    "Authorization: Bearer token-xyz",
                    "Referer: https://origin.example/page",
                    "User-Agent: UA/1.0",
                    "Accept-Language: zh-CN",
                },
            });
            store.UpdateFinished(new DownloadTaskInfo { Gid = "g1", Name = "a.bin", State = TaskState.Completed });
            store.SaveNow();

            var meta = new TaskStore(path).GetMeta("g1")!;
            // Referer 保留：历史行重新下载仍靠它通过防盗链；Cookie/Authorization 必须清掉
            Assert.Equal("https://origin.example/page", meta.Referer);
            Assert.NotNull(meta.Headers);
            Assert.Contains("User-Agent: UA/1.0", meta.Headers!);
            Assert.Contains("Accept-Language: zh-CN", meta.Headers!);
            Assert.DoesNotContain(meta.Headers!, h => h.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(meta.Headers!, h => h.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(meta.Headers!, h => h.StartsWith("Referer:", StringComparison.OrdinalIgnoreCase));

            string raw = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("session=secret", raw);
            Assert.DoesNotContain("token-xyz", raw);
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public void TaskStore_LoadStripsSensitiveHeaders_FromLegacyFinishedMeta()
    {
        string workDir = TestEnv.NewWorkDir();
        string path = Path.Combine(workDir, "tasks.json");
        try
        {
            // 模拟旧版本写下的终态元数据：仍带 Cookie/Referer
            var old = new TaskStore(path);
            old.AddMeta("g-old", new TaskMeta
            {
                Gid = "g-old",
                Name = "old.bin",
                FinishedAt = DateTime.Now.AddDays(-1),
                FinalState = "Completed",
                Referer = "https://origin.example/old",
                Headers = new List<string> { "Cookie: old-session=1", "User-Agent: LegacyUA" },
            });
            old.SaveNow();

            var reloaded = new TaskStore(path);
            var meta = reloaded.GetMeta("g-old")!;
            Assert.Equal("https://origin.example/old", meta.Referer);
            Assert.NotNull(meta.Headers);
            Assert.DoesNotContain(meta.Headers!, h => h.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("User-Agent: LegacyUA", meta.Headers!);
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }
}
