using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// 2026-12-19 第三方审计 P0 修复的回归用例（数据正确性 / 超时活性 / 错误语义 / 限速同步）。
/// 每个用例都对应审计报告里可复现的具体故障路径，修复前应失败或有静默损坏风险。
/// </summary>
public sealed class P0AuditRegressionTests
{
    private static byte[] Payload(int size, int seed)
    {
        var buf = new byte[size];
        new Random(seed).NextBytes(buf);
        return buf;
    }

    private static SegmentedDownloadOptions Options(TestEnv.FileServer server, string urlPath, string dl, string parts,
        string key, string? fileName = "f.bin", int conns = 1, int maxRetries = 12, TimeSpan? stall = null) => new()
    {
        Url = server.Url(urlPath),
        Directory = dl,
        FileName = fileName,
        PartsDirectory = parts,
        PartKey = key,
        MaxConnections = conns,
        MaxRetries = maxRetries,
        StallTimeout = stall,
    };

    /// <summary>下一小段就取消，制造可续传断点。</summary>
    private static async Task PartialDownloadAsync(SegmentedDownloadOptions opts, long stopAt)
    {
        await using var d = new SegmentedHttpDownloader();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var running = d.DownloadAsync(opts, p => { if (p.CompletedLength > stopAt) cts.Cancel(); }, cts.Token);
        try { await running; } catch (OperationCanceledException) { }
    }

    private static string StateJson(SegmentedStateFile st) => JsonSerializer.Serialize(st);

    // ---------- ENG-C1：206 Content-Range 必须与请求一致 ----------

    [Fact]
    public async Task PartialResponseWithWrongContentRange_FailsWithoutCompletingCorruptFile()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(1024 * 1024, 21);
        using var server = new TestEnv.FileServer();
        // 数据 Range 的 Content-Range 起点比请求偏移 +1（探针 0-0 仍正常）：
        // 旧代码不校验，直接把响应当成请求区间写入，产出大小正确但内容错位的"完成"文件。
        server.AddFile("badcr.bin", payload, chunkBytes: 16 * 1024, chunkDelayMs: 5, contentRangeStartBias: 1);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var opts = Options(server, "badcr.bin", dl, parts, "seg-badcr-1", "badcr.bin", conns: 4);

            var ex = await Assert.ThrowsAsync<IOException>(() => d.DownloadAsync(opts, null, cts.Token));

            Assert.Contains("Content-Range", ex.Message);
            Assert.False(File.Exists(Path.Combine(dl, "badcr.bin")), "校验失败不能产出正式文件");
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- ENG-M1：续传探测返回错误页不能误判"远端已变化" ----------

    [Fact]
    public async Task ResumeProbeErrorStatus_DoesNotDiscardBreakpoint()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var content = Payload(1024 * 1024, 22);
        var headers = new Dictionary<string, string> { ["ETag"] = "\"v1\"" };
        using var server = new TestEnv.FileServer();
        server.AddFile("v.bin", content, headers, 8 * 1024, 20);

        try
        {
            var opts = Options(server, "v.bin", dl, parts, "seg-probe-1", "v.bin");
            await PartialDownloadAsync(opts, 160 * 1024);
            int plainBefore = server.PlainRequestCountFor("v.bin");

            // 服务器现在对 0-0 探测返回 403 错误页（带 Content-Length=25）：
            // 旧代码会把错误页长度 25 当成远端总长 → 判定"远端变化" → 清空断点从头下。
            server.AddFile("v.bin", content, headers, 8 * 1024, 20, failProbeStatus: 403);

            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(dl, "v.bin")));
            Assert.Equal(plainBefore, server.PlainRequestCountFor("v.bin"));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- DATA-C1：断点状态校验 + .kdpart 实际长度 ----------

    [Fact]
    public void TryLoadState_RejectsOverlapGapAndDuplicateIds()
    {
        string workDir = TestEnv.NewWorkDir();
        string path = Path.Combine(workDir, "state.json");
        try
        {
            SegmentedStateFile Make(params ChunkTable.Segment[] segs) => new()
            {
                Url = "http://127.0.0.1/a.bin",
                TotalLength = 10,
                Segments = segs.ToList(),
            };

            var valid = Make(new ChunkTable.Segment { Id = 0, Start = 0, End = 10 });
            File.WriteAllText(path, StateJson(valid));
            Assert.NotNull(SegmentedHttpDownloader.TryLoadState(path));

            // 区间长度和 = 10 但 [3,4) 重叠、[6,7) 空洞：旧校验只看总长会放行
            var overlapGap = Make(
                new ChunkTable.Segment { Id = 0, Start = 0, End = 4 },
                new ChunkTable.Segment { Id = 1, Start = 3, End = 6 },
                new ChunkTable.Segment { Id = 2, Start = 7, End = 10 });
            File.WriteAllText(path, StateJson(overlapGap));
            Assert.Null(SegmentedHttpDownloader.TryLoadState(path));

            // 重复 Id：字典恢复时后者覆盖前者，只剩一段却可能被判已完成
            var dupId = Make(
                new ChunkTable.Segment { Id = 0, Start = 0, End = 5 },
                new ChunkTable.Segment { Id = 0, Start = 5, End = 10 });
            File.WriteAllText(path, StateJson(dupId));
            Assert.Null(SegmentedHttpDownloader.TryLoadState(path));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public async Task TruncatedPartFile_DiscardsBrokenResumeAndRedownloadsCorrectly()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var content = Payload(512 * 1024, 23);
        using var server = new TestEnv.FileServer();
        server.AddFile("trunc.bin", content, chunkBytes: 8 * 1024, chunkDelayMs: 20);

        try
        {
            var opts = Options(server, "trunc.bin", dl, parts, "seg-trunc-1", "trunc.bin");
            await PartialDownloadAsync(opts, 128 * 1024);

            string part = Path.Combine(parts, "seg-trunc-1.kdpart");
            Assert.True(File.Exists(part));
            // 模拟断电/截断：状态文件声称写了不少字节，但 .kdpart 实际数据已经没了
            using (var fs = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.None)) fs.SetLength(0);

            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(dl, "trunc.bin")));
            Assert.Empty(Directory.GetFiles(parts, "*.tmp"));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- ENG-M2：If-Range ----------

    [Fact]
    public async Task IfRange_IsSentOnDataRangeRequests()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(2 * 1024 * 1024, 24);
        using var server = new TestEnv.FileServer();
        server.AddFile("ifr.bin", payload, new Dictionary<string, string> { ["ETag"] = "\"keep\"" },
            chunkBytes: 16 * 1024, chunkDelayMs: 5);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var opts = Options(server, "ifr.bin", dl, parts, "seg-ifr-1", "ifr.bin", conns: 4);
            opts = opts with { MinSplitSize = 64 * 1024 };
            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            var headers = server.RequestHeaders.ToArray();
            int dataRanges = headers.Count(h => h.TryGetValue("Range", out var r)
                                                && r.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)
                                                && !r.Replace(" ", "").StartsWith("bytes=0-0", StringComparison.OrdinalIgnoreCase));
            Assert.True(dataRanges >= 1, "没有发出数据分片 Range 请求");
            Assert.Contains(headers, h => h.TryGetValue("If-Range", out var v) && v == "\"keep\"");
            // 能力探测 0-0 不带 If-Range（它用来判断当前能力，不是搬运数据）
            Assert.DoesNotContain(headers, h => h.TryGetValue("Range", out var r)
                && r.Replace(" ", "").Equals("bytes=0-0", StringComparison.OrdinalIgnoreCase)
                && h.ContainsKey("If-Range"));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public async Task RemoteChangeDuringResume_IfRangeReturns200_AbortsWithoutSplicing()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var oldContent = Payload(512 * 1024, 25);
        var newContent = Payload(512 * 1024, 26);
        var headers = new Dictionary<string, string> { ["ETag"] = "\"v1\"" };
        using var server = new TestEnv.FileServer();
        server.AddFile("v.bin", oldContent, headers, 8 * 1024, 20);

        try
        {
            var opts = Options(server, "v.bin", dl, parts, "seg-ifr-change-1", "v.bin");
            await PartialDownloadAsync(opts, 128 * 1024);

            // 探测仍返回旧版本（v1），但真正带 If-Range 的数据 Range 请求会命中"远端已变"→ 200 新内容
            server.AddFile("v.bin", oldContent, headers, 8 * 1024, 20, ifRangeMismatchContent: newContent);

            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            var ex = await Assert.ThrowsAsync<IOException>(() => d.DownloadAsync(opts, null, cts.Token));

            Assert.Contains("远端文件已变化", ex.Message);
            Assert.False(File.Exists(Path.Combine(dl, "v.bin")), "新旧内容混杂时不能产出完成文件");
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- ENG-M13：跨卷复制失败不删除已有目标 ----------

    [Fact]
    public void MoveByCopy_OverwriteFailure_KeepsExistingTarget()
    {
        string workDir = TestEnv.NewWorkDir();
        try
        {
            string dst = Path.Combine(workDir, "target.bin");
            File.WriteAllText(dst, "KEEP");
            string missingSrc = Path.Combine(workDir, "missing-src.bin");

            Assert.ThrowsAny<IOException>(() => SegmentedHttpDownloader.MoveByCopy(missingSrc, dst, overwrite: true));

            Assert.Equal("KEEP", File.ReadAllText(dst));   // 旧实现会在 catch 里把 dst 删掉
            Assert.Empty(Directory.GetFiles(workDir, "*.tmp"));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public void MoveByCopy_NoOverwrite_ExistingTarget_ThrowsAndKeepsBoth()
    {
        string workDir = TestEnv.NewWorkDir();
        try
        {
            string src = Path.Combine(workDir, "src.bin");
            string dst = Path.Combine(workDir, "target.bin");
            File.WriteAllText(src, "NEW");
            File.WriteAllText(dst, "KEEP");

            Assert.ThrowsAny<IOException>(() => SegmentedHttpDownloader.MoveByCopy(src, dst, overwrite: false));

            Assert.Equal("KEEP", File.ReadAllText(dst));
            Assert.Equal("NEW", File.ReadAllText(src));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public void MoveByCopy_OverwriteSuccess_ReplacesTargetAndDeletesSource()
    {
        string workDir = TestEnv.NewWorkDir();
        try
        {
            string src = Path.Combine(workDir, "src.bin");
            string dst = Path.Combine(workDir, "target.bin");
            File.WriteAllText(src, "NEW");
            File.WriteAllText(dst, "OLD");

            SegmentedHttpDownloader.MoveByCopy(src, dst, overwrite: true);

            Assert.Equal("NEW", File.ReadAllText(dst));
            Assert.False(File.Exists(src));
            Assert.Empty(Directory.GetFiles(workDir, "*.tmp"));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- ENG-M5 / M6：超时与 200 回退活性 ----------

    [Fact]
    public async Task UnknownLengthStall_TimesOutInsteadOfHanging()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        using var server = new TestEnv.FileServer();
        server.AddFile("dyn.bin", Payload(256 * 1024, 27), chunked: true,
            chunkBytes: 16 * 1024, stallAfterBytes: 32 * 1024);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var opts = Options(server, "dyn.bin", dl, parts, "seg-dyn-stall-1", "dyn.bin",
                stall: TimeSpan.FromSeconds(1));

            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => d.DownloadAsync(opts, null, cts.Token));
            sw.Stop();

            Assert.Contains("没有收到任何数据", ex.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"未知长度路径没有超时：{sw.Elapsed.TotalSeconds:0.0}s");
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public async Task HeaderTimeout_FailsInsteadOfHanging()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        using var server = new TestEnv.FileServer();
        server.AddFile("slowhdr.bin", Payload(64 * 1024, 28), headerDelayMs: 5000);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var opts = Options(server, "slowhdr.bin", dl, parts, "seg-hdr-1", "slowhdr.bin",
                stall: TimeSpan.FromSeconds(1));

            var sw = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<TimeoutException>(() => d.DownloadAsync(opts, null, cts.Token));
            sw.Stop();

            Assert.Contains("等待响应头超时", ex.Message);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"响应头等待没有超时：{sw.Elapsed.TotalSeconds:0.0}s");
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public async Task ResumeWithIgnoreRangeServer_SkipsLargePrefixWithoutWatchdogKill()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        Directory.CreateDirectory(parts);

        var payload = Payload(2 * 1024 * 1024, 29);
        using var server = new TestEnv.FileServer();
        // 忽略 Range：续传的 Range 请求会收到整份 200，需要跳过前 512KB 前缀再继续写
        server.AddFile("skip200.bin", payload, ignoreRange: true, chunkBytes: 16 * 1024, chunkDelayMs: 50);

        const int written = 512 * 1024;
        string key = "seg-skip200-1";
        string part = Path.Combine(parts, key + ".kdpart");
        using (var fs = new FileStream(part, FileMode.CreateNew, FileAccess.Write))
            fs.Write(payload, 0, written);
        var st = new SegmentedStateFile
        {
            Url = server.Url("skip200.bin"),
            FilePath = Path.Combine(dl, "skip200.bin"),
            TotalLength = payload.Length,
            RangesSupported = true,
            Segments = new List<ChunkTable.Segment>
            {
                new() { Id = 0, Start = 0, End = payload.Length, Written = written },
            },
        };
        File.WriteAllText(part + ".state.json", StateJson(st));

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var opts = Options(server, "skip200.bin", dl, parts, key, "skip200.bin",
                stall: TimeSpan.FromSeconds(1));

            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "skip200.bin")));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- ENG-M7：5xx/429 退避重试 ----------

    [Fact]
    public async Task Transient503OnRangeRequests_RetriesWithBackoffAndCompletes()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(512 * 1024, 30);
        using var server = new TestEnv.FileServer();
        // 前 3 次数据 Range 请求返回 503（瞬时故障），之后恢复正常
        server.AddFile("flaky-range.bin", payload, chunkBytes: 8 * 1024, chunkDelayMs: 2,
            failRangeTransientCount: 3);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var opts = Options(server, "flaky-range.bin", dl, parts, "seg-flaky-range-1", "flaky-range.bin",
                conns: 4, maxRetries: 3) with { MinSplitSize = 64 * 1024 };

            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "flaky-range.bin")));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- ENG-M8：默认（未开启 HTTP/2）走 1.1 ----------

    [Fact]
    public void ResolveRequestVersion_DefaultsToHttp11_UnlessExplicitly2()
    {
        var baseOpts = new SegmentedDownloadOptions { Url = "https://example.invalid/a", Directory = "x" };
        Assert.Equal(HttpVersion.Version11, SegmentedHttpDownloader.ResolveRequestVersion(baseOpts));
        Assert.Equal(HttpVersion.Version20,
            SegmentedHttpDownloader.ResolveRequestVersion(baseOpts with { RequestVersion = HttpVersion.Version20 }));
    }

    // ---------- NAME-C1：非 UTF-8 文件名 ----------

    [Theory]
    [InlineData("attachment; filename*=windows-1252''report.pdf", "report.pdf")]
    [InlineData("attachment; filename*=windows-1252''%E9t%E9.pdf", "été.pdf")]
    [InlineData("attachment; filename*=GBK''%B1%A8%B8%E6.pdf", "报告.pdf")]
    [InlineData("attachment; filename*=gb2312''%B1%A8%B8%E6.pdf", "报告.pdf")]
    [InlineData("attachment; filename*=x-unknown-999''fallback.pdf", "fallback.pdf")]
    public void NonUtf8Charset_IsDecodedOrFallsBackWithoutThrowing(string header, string expected)
    {
        Assert.Equal(expected, ContentDispositionParser.ParseFileName(header));
    }

    [Fact]
    public async Task GbkContentDispositionFileName_DownloadCompletesWithDecodedName()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(64 * 1024, 31);
        using var server = new TestEnv.FileServer();
        server.AddFile("gbkname", payload, new Dictionary<string, string>
        {
            ["Content-Disposition"] = "attachment; filename*=GBK''%B1%A8%B8%E6.pdf",
        });

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var opts = Options(server, "gbkname", dl, parts, "seg-gbk-1", fileName: null);

            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("报告.pdf", Path.GetFileName(result.FilePath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(result.FilePath!));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- ENG-M15：限速/并发先同步分段引擎 ----------

    [Fact]
    public async Task SpeedLimitAndConcurrency_UpdateSegmentedEvenWhenAria2RpcFails()
    {
        string work = TestEnv.NewWorkDir();
        var store = new TaskStore(Path.Combine(work, "tasks.json"));
        var config = new EngineConfig
        {
            Aria2Path = Path.Combine(work, "aria2c-不存在.exe"),
            WorkDir = Path.Combine(work, "engine"),
            DefaultDownloadDir = work,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "dead-engine-secret",
            BtEnabled = false,
            PollIntervalMs = 200,
        };
        await using var engine = new DownloadEngine(config, store);
        try
        {
            await Assert.ThrowsAnyAsync<Exception>(() => engine.SetGlobalSpeedLimitAsync(123456));
            await Assert.ThrowsAnyAsync<Exception>(() => engine.SetMaxConcurrentDownloadsAsync(7));

            var seg = typeof(DownloadEngine)
                .GetField("_segmented", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(engine)!;
            var limit = typeof(SegmentedTaskManager)
                .GetField("_globalLimit", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(seg);
            var maxConcurrent = typeof(SegmentedTaskManager)
                .GetField("_maxConcurrent", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(seg);

            Assert.Equal(123456L, Convert.ToInt64(limit));
            Assert.Equal(7, Convert.ToInt32(maxConcurrent));
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
            await Task.CompletedTask;
        }
    }
}
