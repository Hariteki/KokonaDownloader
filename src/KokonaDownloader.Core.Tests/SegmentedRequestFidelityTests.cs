using System.Text;
using System.Text.Json;
using KokonaDownloader.Core.Api;
using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;
using KokonaDownloader.Core.Settings;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// 请求保真验收：换核心后必须仍能把浏览器扩展传来的请求头原样发出去，
/// 并且像 aria2 一样按 Content-Disposition 决定落盘名。
/// 这两条不做，需要登录/防盗链的站点会直接 403 或存成 "download"。
/// </summary>
public sealed class SegmentedRequestFidelityTests
{
    private static byte[] Payload(int size = 256 * 1024)
    {
        var buf = new byte[size];
        new Random(20261101).NextBytes(buf);
        return buf;
    }

    [Fact]
    public async Task CustomHeaders_AreSentOnEveryRequest_IncludingRange()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(1024 * 1024);
        using var server = new TestEnv.FileServer();
        // 慢一点，保证 250ms 的切分 tick 一定发生（否则只有一条裸 GET，断言 Range 会偶发失败）
        server.AddFile("h.bin", payload, null, 16 * 1024, 30);

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("h.bin"),
                Directory = dl,
                FileName = "h.bin",
                PartsDirectory = parts,
                PartKey = "seg-h1",
                MaxConnections = 3,
                Headers = new List<string>
                {
                    "Cookie: session=abc123",
                    "Authorization: Bearer token-xyz",
                    "User-Agent: MyAgent/1.0",
                    "Accept-Encoding: gzip",   // 必须被忽略：压缩会破坏按偏移写盘
                },
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);
            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "h.bin")));

            var seen = server.RequestHeaders.ToList();
            Assert.NotEmpty(seen);

            foreach (var h in seen)
            {
                Assert.Equal("session=abc123", h.GetValueOrDefault("Cookie"));
                Assert.Equal("Bearer token-xyz", h.GetValueOrDefault("Authorization"));
                Assert.Equal("MyAgent/1.0", h.GetValueOrDefault("User-Agent"));
                // 我们自己强制 identity，不能被扩展传的 gzip 顶掉
                Assert.Equal("identity", h.GetValueOrDefault("Accept-Encoding"));
            }

            // 分片仍然正常：至少有一条带 Range 的请求
            Assert.Contains(seen, h => h.ContainsKey("Range"));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ContentDisposition_DecidesName_WhenUrlHasNoFileName()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload();
        using var server = new TestEnv.FileServer();
        // URL 只是 /download，真名在响应头里——下载站点的常见形态
        server.AddFile("download", payload, new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename*=UTF-8''%E5%AD%A3%E5%BA%A6%E6%8A%A5%E5%91%8A.pdf",
        });

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("download"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-cd1",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.EndsWith("季度报告.pdf", result.FilePath!);
            Assert.True(File.Exists(Path.Combine(dl, "季度报告.pdf")), "落盘名没有按 Content-Disposition 取");
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "季度报告.pdf")));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task ContentDisposition_PathTraversal_IsStripped()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        using var server = new TestEnv.FileServer();
        server.AddFile("evil", Payload(64 * 1024), new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"../../evil.txt\"",
        });

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("evil"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-cd2",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            // 必须落在下载目录里，文件名只剩最后一段
            Assert.Equal(Path.Combine(dl, "evil.txt"), result.FilePath);
            Assert.True(File.Exists(Path.Combine(dl, "evil.txt")));
            Assert.False(File.Exists(Path.Combine(workDir, "evil.txt")), "文件被写到下载目录之外了");
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    /// <summary>
    /// 浏览器/用户实测会遇到的宽容形态：.NET 强类型 ContentDispositionHeaderValue 解析这些头会直接抛异常
    /// （尾分号、缺 disposition 类型、ext-value 里未编码的括号…），分段引擎曾因此退回 URL 末段的临时名
    /// （例如 /driverdownload → 落盘成没有后缀的 "driverdownload"）。真名在响应头里就必须用真名。
    /// </summary>
    [Theory]
    [InlineData("attachment; filename*=UTF-8''Installer%20(1).exe", "Installer (1).exe")]
    [InlineData("attachment; filename=\"Installer.exe\";", "Installer.exe")]
    [InlineData("filename=\"Installer.exe\"", "Installer.exe")]
    [InlineData("attachment; filename=Installer.exe", "Installer.exe")]
    public async Task ContentDisposition_BrowserTolerantForms_UseRealName(string header, string expected)
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        using var server = new TestEnv.FileServer();
        server.AddFile("driverdownload", Payload(64 * 1024), new Dictionary<string, string>
        {
            ["Content-Disposition"] = header,
        });

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("driverdownload"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-cd-tol",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(expected, Path.GetFileName(result.FilePath));
            Assert.True(File.Exists(Path.Combine(dl, expected)),
                $"应落盘为 {expected}，实际目录内容: {string.Join(", ", Directory.GetFiles(dl))}");
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    /// <summary>
    /// 走完整链路（真实本地 API → 分段引擎 → 落盘）：模拟扩展自动接管（POST /api/download 不带 filename），
    /// URL 末段是没有后缀的 /driverdownload，真名只在带尾分号的 Content-Disposition 里。
    /// 任务列表（/api/tasks 与引擎读的是同一份 Info）和磁盘上的文件名都必须是 Installer.exe。
    /// </summary>
    [Fact]
    public async Task ApiDownload_WithoutFileName_ResolvesRealNameFromHeader_EndToEnd()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        Directory.CreateDirectory(dl);
        int apiPort = TestEnv.GetFreePort();
        const string secret = "name-e2e-secret";
        var settings = new SettingsStore(Path.Combine(workDir, "settings.json"));
        settings.Update(s =>
        {
            s.ApiSecret = secret;
            s.ApiPort = apiPort;
            s.DefaultDownloadDir = dl;
            return true;
        });

        using var server = new TestEnv.FileServer();
        server.AddFile("driverdownload", Payload(64 * 1024), new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"Installer.exe\";",
        });

        var engine = new DownloadEngine(SegmentedTestEnv.Config(workDir, dl),
            new TaskStore(Path.Combine(workDir, "tasks.json")));
        await engine.StartAsync();
        using var api = new ApiService(engine, settings, apiPort);
        api.Start();
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{apiPort}") };
        try
        {
            var msg = new HttpRequestMessage(HttpMethod.Post, "/api/download");
            msg.Headers.Add("X-Kokona-Secret", secret);
            msg.Content = new StringContent(
                JsonSerializer.Serialize(new { urls = new[] { server.Url("driverdownload") } }),
                Encoding.UTF8, "application/json");
            var resp = await http.SendAsync(msg);
            Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
            var gid = JsonDocument.Parse(await resp.Content.ReadAsStringAsync())
                .RootElement.GetProperty("gid").GetString()!;
            Assert.StartsWith("seg-", gid, StringComparison.Ordinal);

            DownloadTaskInfo? done = null;
            var deadline = DateTime.Now.AddSeconds(30);
            while (DateTime.Now < deadline)
            {
                done = await engine.GetTaskAsync(gid);
                if (done?.State == TaskState.Completed) break;
                await Task.Delay(150);
            }

            Assert.NotNull(done);
            Assert.Equal(TaskState.Completed, done!.State);
            Assert.Equal("Installer.exe", done.Name);
            Assert.Equal(Path.Combine(dl, "Installer.exe"), done.FilePath);
            Assert.True(File.Exists(Path.Combine(dl, "Installer.exe")));
            Assert.False(File.Exists(Path.Combine(dl, "driverdownload")), "不应落盘为 URL 临时名 driverdownload");
        }
        finally
        {
            api.Stop();
            await engine.DisposeAsync();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    /// <summary>
    /// 真实响应里裸写 UTF-8 字节的 filename=（不符合 RFC 但很常见）：SocketsHttpHandler 按 Latin-1 读入后
    /// 必须还原成正确中文名，而不是乱码。用裸 TCP 服务器精确控制响应头字节（HttpListener 写不了这种头）。
    /// </summary>
    [Fact]
    public async Task RawUtf8ContentDisposition_IsRepaired_NotMojibake()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(32 * 1024);
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        int port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var net = client.GetStream();
                var buf = new byte[8192];
                var seen = new List<byte>();
                while (true)
                {
                    int n = await net.ReadAsync(buf, 0, buf.Length);
                    if (n <= 0) break;
                    seen.AddRange(buf.Take(n));
                    if (System.Text.Encoding.ASCII.GetString(seen.ToArray()).Contains("\r\n\r\n")) break;
                }

                using var head = new MemoryStream();
                void WriteAscii(string s)
                {
                    var b = System.Text.Encoding.ASCII.GetBytes(s);
                    head.Write(b, 0, b.Length);
                }
                WriteAscii("HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\n");
                WriteAscii($"Content-Length: {payload.Length}\r\nConnection: close\r\n");
                // 文件名按 UTF-8 原始字节直接写进头里（浏览器宽容，.NET 会按 Latin-1 读成乱码）
                var raw = System.Text.Encoding.UTF8.GetBytes("Content-Disposition: attachment; filename=\"安装程序.exe\"\r\n");
                head.Write(raw, 0, raw.Length);
                WriteAscii("\r\n");
                await net.WriteAsync(head.ToArray(), 0, (int)head.Length);
                await net.WriteAsync(payload, 0, payload.Length);
                await net.FlushAsync();
            }
            catch { }
        });

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = $"http://127.0.0.1:{port}/driverdownload",
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-raw-utf8",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("安装程序.exe", Path.GetFileName(result.FilePath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(result.FilePath!));
        }
        finally
        {
            listener.Stop();
            try { await serve; } catch { }
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    /// <summary>
    /// 站点常见形态：链接末段是 /driverdownload（没有后缀），302 到带真实文件名的地址，且没有 Content-Disposition。
    /// 跟随重定向后必须按最终地址命名，不能停在原始链接的临时名上。
    /// </summary>
    [Fact]
    public async Task RedirectToRealFileName_NoContentDisposition_UsesFinalUrlName()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        using var server = new TestEnv.FileServer();
        server.AddFile("files/Installer.exe", Payload(64 * 1024));
        server.AddRedirect("driverdownload", server.Url("files/Installer.exe"));

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("driverdownload"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-redirect-name",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("Installer.exe", Path.GetFileName(result.FilePath));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    /// <summary>
    /// URL 末段自身是百分号编码的文件名时，兜底命名必须解码后再落盘。
    /// </summary>
    [Fact]
    public async Task PercentEncodedUrlFallback_IsDecoded()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        using var server = new TestEnv.FileServer();
        server.AddFile("Installer%20Pro.exe", Payload(64 * 1024));

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("Installer%20Pro.exe"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-encoded-name",
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("Installer Pro.exe", Path.GetFileName(result.FilePath));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    /// <summary>
    /// 排队任务补位时必须仍然按响应头解析名字。旧实现把"URL 猜的显示名"当成显式文件名回传，
    /// 排队的任务一启动就把临时名（如 driverdownload）钉死成落盘名，Content-Disposition 被跳过。
    /// </summary>
    [Fact]
    public async Task QueuedTask_StillUsesContentDispositionName()
    {
        var engine = SegmentedTestEnv.CreateEngine(out _, out var workDir, out var dl);
        using var server = new TestEnv.FileServer();
        server.AddFile("first.bin", Payload(1024 * 1024), null, 8 * 1024, 25);
        server.AddFile("driverdownload", Payload(64 * 1024), new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"Installer.exe\"",
        });

        try
        {
            await engine.StartAsync();
            await engine.SetMaxConcurrentDownloadsAsync(1);

            var first = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("first.bin") },
                Directory = dl,
            });
            var second = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("driverdownload") },
                Directory = dl,
            });
            Assert.Equal(TaskState.Waiting, second.State);

            var secondDone = await WaitAsync(engine, second.Gid, t => t.State == TaskState.Completed, 90000, "排队任务没有完成");
            await WaitAsync(engine, first.Gid, t => t.State == TaskState.Completed, 90000, "第一个任务没有完成");

            Assert.Equal("Installer.exe", secondDone.Name);
            Assert.True(File.Exists(Path.Combine(dl, "Installer.exe")),
                $"排队任务应按响应头落盘 Installer.exe，实际目录内容: {string.Join(", ", Directory.GetFiles(dl))}");
            Assert.False(File.Exists(Path.Combine(dl, "driverdownload")), "不应落盘为 URL 临时名 driverdownload");
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    /// <summary>
    /// 调用方把 URL 末段当文件名传进来（旧版扩展/外部脚本的伪文件名）时，HTTP 任务也必须丢弃它，
    /// 否则显式文件名会压过响应头里的真名，落盘成没有后缀的临时名。
    /// </summary>
    [Fact]
    public async Task UrlDerivedExplicitFileName_IsDropped_SoHeaderNameWins()
    {
        var engine = SegmentedTestEnv.CreateEngine(out _, out var workDir, out var dl);
        using var server = new TestEnv.FileServer();
        server.AddFile("driverdownload", Payload(64 * 1024), new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"Installer.exe\"",
        });

        try
        {
            await engine.StartAsync();
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("driverdownload") },
                Directory = dl,
                FileName = "driverdownload",
            });

            await WaitAsync(engine, task.Gid, t => t.State == TaskState.Completed, 60000, "任务没有完成");
            Assert.True(File.Exists(Path.Combine(dl, "Installer.exe")),
                $"应落盘 Installer.exe，实际目录内容: {string.Join(", ", Directory.GetFiles(dl))}");
            Assert.False(File.Exists(Path.Combine(dl, "driverdownload")));
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    /// <summary>用户显式指定的真实文件名仍然优先于响应头（不能被本次改动改坏）。</summary>
    [Fact]
    public async Task ExplicitRealFileName_StillWinsOverContentDisposition()
    {
        var engine = SegmentedTestEnv.CreateEngine(out _, out var workDir, out var dl);
        using var server = new TestEnv.FileServer();
        server.AddFile("driverdownload", Payload(64 * 1024), new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"Installer.exe\"",
        });

        try
        {
            await engine.StartAsync();
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("driverdownload") },
                Directory = dl,
                FileName = "chosen.exe",
            });

            await WaitAsync(engine, task.Gid, t => t.State == TaskState.Completed, 60000, "任务没有完成");
            Assert.True(File.Exists(Path.Combine(dl, "chosen.exe")));
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task Resume_KeepsResolvedName_InsteadOfFallingBackToUrl()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(1024 * 1024);
        using var server = new TestEnv.FileServer();
        server.AddFile("dl", payload, new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"movie.bin\"",
        }, chunkBytes: 8 * 1024, chunkDelayMs: 40);

        try
        {
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("dl"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-resume-name",
                MaxConnections = 1,
            };

            // 第一轮：下一点就取消，制造断点
            await using (var d1 = new SegmentedHttpDownloader())
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var running = d1.DownloadAsync(opts, p => { if (p.CompletedLength > 128 * 1024) cts.Cancel(); }, cts.Token);
                try { await running; } catch (OperationCanceledException) { }
            }

            // 第二轮：续传，名字必须沿用第一轮解析出的 movie.bin
            await using var d2 = new SegmentedHttpDownloader();
            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var result = await d2.DownloadAsync(opts, null, cts2.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(Path.Combine(dl, "movie.bin"), result.FilePath);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "movie.bin")));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task Headers_SurviveRestart_OnResume()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string storePath = Path.Combine(workDir, "tasks.json");
        Directory.CreateDirectory(dl);

        using var server = new TestEnv.FileServer();
        server.AddFile("auth.bin", Payload(1024 * 1024), null, 8 * 1024, 60);

        var headers = new List<string> { "Cookie: sid=keepme" };
        string gid;

        try
        {
            // ---- 第一轮：带 Cookie 下载，下到一半暂停 ----
            var store = new TaskStore(storePath);
            var engine = new DownloadEngine(SegmentedTestEnv.Config(workDir, dl, connections: 1), store);
            try
            {
                await engine.StartAsync();
                var task = await engine.AddTaskAsync(new NewTaskRequest
                {
                    Urls = new List<string> { server.Url("auth.bin") },
                    Directory = dl,
                    Headers = headers,
                });
                gid = task.Gid;

                await WaitAsync(engine, gid, t => t.CompletedLength > 0, 25000, "下载没有开始");
                await engine.PauseAsync(gid);
                await WaitAsync(engine, gid, t => t.State == TaskState.Paused, 20000, "暂停没有生效");
                store.SaveNow();
            }
            finally { await engine.DisposeAsync(); }

            // 元数据里必须留下 headers，否则重启后没法带 Cookie 续传
            var meta = new TaskStore(storePath).GetMeta(gid);
            Assert.NotNull(meta);
            Assert.Equal(headers, meta!.Headers);

            int before = server.RequestHeaders.Count;

            // ---- 第二轮：重启后继续 ----
            var engine2 = new DownloadEngine(SegmentedTestEnv.Config(workDir, dl, connections: 1),
                new TaskStore(storePath));
            try
            {
                await engine2.StartAsync();
                var restored = await engine2.GetTaskAsync(gid);
                Assert.Equal(TaskState.Paused, restored!.State);

                await engine2.ResumeAsync(gid);
                await WaitAsync(engine2, gid, t => t.State == TaskState.Completed, 90000, "续传没有完成");

                var after = server.RequestHeaders.Skip(before).ToList();
                Assert.NotEmpty(after);
                Assert.All(after, h => Assert.Equal("sid=keepme", h.GetValueOrDefault("Cookie")));
            }
            finally
            {
                await engine2.DisposeAsync();
            }
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task UrlDerivedExplicitFileName_WithExistingCollision_HeaderNameStillWins()
    {
        var engine = SegmentedTestEnv.CreateEngine(out _, out var workDir, out var dl);
        using var server = new TestEnv.FileServer();
        var payload = Payload(64 * 1024);
        server.AddFile("driverdownload", payload, new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"Installer.exe\"",
        });

        try
        {
            await File.WriteAllTextAsync(Path.Combine(dl, "driverdownload"), "旧文件");
            await engine.StartAsync();
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("driverdownload") },
                Directory = dl,
                FileName = "driverdownload",   // 旧版扩展/外部脚本传入的 URL 末段伪名
            });

            await WaitAsync(engine, task.Gid, t => t.State == TaskState.Completed, 60000, "任务没有完成");
            Assert.True(File.Exists(Path.Combine(dl, "Installer.exe")),
                $"已存在同名伪文件时仍应按响应头落盘为 Installer.exe，实际: {string.Join(", ", Directory.GetFiles(dl))}");
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "Installer.exe")));
            Assert.Equal("旧文件", await File.ReadAllTextAsync(Path.Combine(dl, "driverdownload")));
            Assert.False(File.Exists(Path.Combine(dl, "driverdownload (1)")));
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task LegacyKdpartWithPercentEncodedUrl_IsMigratedAndRemoved()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        var payload = Payload(64 * 1024);
        using var server = new TestEnv.FileServer();
        server.AddFile("My%20File.zip", payload);

        string legacy = Path.Combine(dl, "My%20File.zip.kdpart");
        await File.WriteAllBytesAsync(legacy, new byte[4096]);   // 旧版按未解码 URL 末段命名的断点

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("My%20File.zip"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-legacy-encoded",
            };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.False(File.Exists(legacy), "旧版 .kdpart 应已迁移，不能在下载目录残留");
            Assert.True(File.Exists(Path.Combine(dl, "My File.zip")));
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "My File.zip")));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task Restore_InitialUniqueDisplayName_IsNotPassedAsExplicitFileName()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        Directory.CreateDirectory(dl);
        var payload = Payload(64 * 1024);
        using var server = new TestEnv.FileServer();
        server.AddFile("driverdownload", payload, new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename=\"Installer.exe\"",
        });
        const string gid = "seg-7777";
        // 断点文件存在（partsDir 与下载目录同卷 → 就在 dl 里）；无 state 文件，续传时重新探测响应头
        await File.WriteAllBytesAsync(Path.Combine(dl, gid + ".kdpart"), Array.Empty<byte>());
        var manager = new SegmentedTaskManager(dl, 4, null, 3, dl);
        try
        {
            int restored = manager.Restore(new List<TaskMeta>
            {
                new()
                {
                    Gid = gid,
                    TaskNumber = 1,
                    Name = "driverdownload (1)", // UniqueInitialName 生成的初始显示名
                    Urls = new List<string> { server.Url("driverdownload") },
                    Dir = dl,
                    ExplicitFileName = "", // 明确不是调用方显式指定的名字
                },
            });
            Assert.Equal(1, restored);
            Assert.True(await manager.ResumeAsync(gid));
            var deadline = Environment.TickCount64 + 60000;
            while (Environment.TickCount64 < deadline && manager.Get(gid)?.State != TaskState.Completed)
                await Task.Delay(120);
            Assert.Equal(TaskState.Completed, manager.Get(gid)?.State);
            Assert.True(File.Exists(Path.Combine(dl, "Installer.exe")),
                $"恢复后应按响应头落盘 Installer.exe，实际: {string.Join(", ", Directory.GetFiles(dl))}");
            Assert.False(File.Exists(Path.Combine(dl, "driverdownload (1)")));
        }
        finally
        {
            await manager.DisposeAsync();
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    private static async Task<DownloadTaskInfo> WaitAsync(DownloadEngine engine, string gid,
        Func<DownloadTaskInfo, bool> condition, int timeoutMs, string because)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        DownloadTaskInfo? last = null;
        while (Environment.TickCount64 < deadline)
        {
            last = await engine.GetTaskAsync(gid);
            if (last is not null && condition(last)) return last;
            await Task.Delay(120);
        }
        throw new TimeoutException($"{because}；最后：{last?.State} {last?.CompletedLength}/{last?.TotalLength} {last?.ErrorMessage}");
    }
}
