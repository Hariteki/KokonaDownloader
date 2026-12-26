using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// PROTO-M1 回归：aria2 会话恢复会分配新 gid，旧元数据（tasks.json）必须按 URL+Dir / infohash
/// 重新关联到新 gid，完成时才能落历史；完全没有元数据的会话条目在完成时补建终态元数据。
/// </summary>
public class SessionReconcileTests : IAsyncLifetime
{
    private TestEnv.FileServer _server = null!;
    private string _workDir = null!;

    public Task InitializeAsync()
    {
        _server = new TestEnv.FileServer();
        _workDir = TestEnv.NewWorkDir();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        try { _server?.Dispose(); } catch { }
        try { if (_workDir != null) Directory.Delete(_workDir, true); } catch { }
        await Task.CompletedTask;
    }

    private DownloadEngine NewEngine(string downloadDir, string storeFile, out TaskStore store, bool btEnabled = false)
    {
        Directory.CreateDirectory(downloadDir);
        store = new TaskStore(storeFile);
        var config = new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = _workDir,
            DefaultDownloadDir = downloadDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "proto-m1-secret",
            MaxConcurrentDownloads = 3,
            DefaultConnections = 1,
            BtEnabled = btEnabled,
            BtSeedEnabled = false,
            BtListenPort = TestEnv.GetFreePort(),
            UseSegmentedProtocol = false,
            SegmentedPartsDir = Path.Combine(_workDir, "parts"),
            PollIntervalMs = 200
        };
        return new DownloadEngine(config, store, _ => { });
    }

    private static async Task<DownloadTaskInfo> WaitTerminalAsync(DownloadEngine engine, string gid, int timeoutSeconds = 60)
    {
        var deadline = DateTime.Now.AddSeconds(timeoutSeconds);
        while (DateTime.Now < deadline)
        {
            var all = await engine.GetAllTasksAsync();
            var row = all.FirstOrDefault(t => t.Gid == gid);
            if (row is { State: TaskState.Completed or TaskState.Failed }) return row;
            await Task.Delay(150);
        }
        throw new TimeoutException($"等任务 {gid} 结束超时");
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> check, int timeoutMs = 20000)
    {
        var deadline = DateTime.Now.AddMilliseconds(timeoutMs);
        while (DateTime.Now < deadline)
        {
            if (check()) return true;
            await Task.Delay(150);
        }
        return check();
    }

    /// <summary>轮询等待列表里该 gid 的任务行满足条件（避免读到引擎终态处理前的旧快照）。</summary>
    private static async Task<DownloadTaskInfo?> WaitTaskRowAsync(DownloadEngine engine, string gid,
        Func<DownloadTaskInfo, bool> predicate, int timeoutMs = 8000)
    {
        var deadline = DateTime.Now.AddMilliseconds(timeoutMs);
        DownloadTaskInfo? row = null;
        while (DateTime.Now < deadline)
        {
            row = (await engine.GetAllTasksAsync()).FirstOrDefault(t => t.Gid == gid);
            if (row != null && predicate(row)) return row;
            await Task.Delay(150);
        }
        return row;
    }

    [Fact]
    public async Task 重启后新gid继承旧元数据_完成落历史_且跨再次重启仍可见()
    {
        var downloadDir = Path.Combine(_workDir, "dl-restore");
        Directory.CreateDirectory(downloadDir);
        var content = new byte[1024 * 1024];
        new Random(411).NextBytes(content);
        // 慢速下发：保证 engine1 优雅停止时任务尚未完成、仍会写进 aria2.session
        _server.AddFile("restore-meta.bin", content, chunkBytes: 16 * 1024, chunkDelayMs: 60);
        var url = _server.Url("restore-meta.bin");
        var storeFile = Path.Combine(_workDir, "tasks-restore.json");

        var engine1 = NewEngine(downloadDir, storeFile, out var store1);
        string oldGid;
        long oldTaskNumber;
        DateTime oldAddedAt;
        await engine1.StartAsync();
        try
        {
            var task = await engine1.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { url },
                Directory = downloadDir,
                Connections = 1,
                Referer = "http://127.0.0.1/referer/",
                Headers = new List<string> { "User-Agent: KokonaSession/1.0", "X-Custom: keep", "Cookie: c=1" }
            });
            oldGid = task.Gid;
            // 等它真正开始下载（有进度再停，避免会话文件里还没有这条）
            var deadline = DateTime.Now.AddSeconds(30);
            DownloadTaskInfo? mid = null;
            while (DateTime.Now < deadline)
            {
                mid = await engine1.GetTaskAsync(oldGid);
                if (mid is { CompletedLength: > 0 }) break;
                await Task.Delay(100);
            }
            Assert.True(mid is { CompletedLength: > 0 }, "任务应在 dispose 前已开始下载");
            var running = store1.GetMeta(oldGid);
            Assert.NotNull(running);
            Assert.Equal(TaskState.Active, (await engine1.GetTaskAsync(oldGid))!.State);
            oldTaskNumber = running!.TaskNumber;
        }
        finally { await engine1.DisposeAsync(); }

        // 优雅停止后会话文件必须留有这条未完成任务
        var sessionFile = Path.Combine(_workDir, "aria2.session");
        var sessionText = File.Exists(sessionFile) ? await File.ReadAllTextAsync(sessionFile) : string.Empty;
        Assert.Contains(url, sessionText);
        // 内置 aria2 1.37 闲置/优雅停止写出的会话条目可能带 gid= 行（带时沿用旧 gid，不触发失配）；
        // 这里主动去掉 gid= 行（不存在时过滤为空操作，不断言其必然存在），以确定性覆盖"分配新 gid"的场景。
        await File.WriteAllTextAsync(sessionFile, string.Join("\n",
            sessionText.Split('\n').Where(l => !l.TrimStart().StartsWith("gid=", StringComparison.OrdinalIgnoreCase))));

        // 把旧元数据的 AddedAt 改到 30 分钟前：若没有被重新关联，PruneStaleMetasOnce 会把它当失效孤儿回收
        var patched = new TaskStore(storeFile);
        var oldMeta = patched.GetMeta(oldGid);
        Assert.NotNull(oldMeta);
        oldMeta!.AddedAt = DateTime.Now.AddMinutes(-30);
        patched.SaveNow();
        oldAddedAt = oldMeta.AddedAt; // 后续按落盘后的值断言"改键保留原 AddedAt"

        // engine2：同一 WorkDir / storeFile，新端口（等价于关掉应用再打开）
        var engine2 = NewEngine(downloadDir, storeFile, out var store2);
        string newGid;
        await engine2.StartAsync();
        try
        {
            var rekeyed = await WaitUntilAsync(
                () => store2.GetMeta(oldGid) == null && store2.All().Any(m => m.Gid != oldGid && m.Urls.Contains(url)),
                15000);
            var metas = store2.All().Where(m => m.Urls.Contains(url)).ToList();
            Assert.True(rekeyed, $"会话恢复后旧元数据应改键到新 gid（当前 meta: {string.Join(",", metas.Select(m => m.Gid))}）");
            var newMeta = metas.Single();
            newGid = newMeta.Gid;
            Assert.NotEqual(oldGid, newGid);
            Assert.Null(store2.GetMeta(oldGid));
            Assert.Equal(oldTaskNumber, newMeta.TaskNumber);
            Assert.Equal(oldAddedAt, newMeta.AddedAt);
            Assert.NotNull(newMeta.Headers);
            Assert.Contains("User-Agent: KokonaSession/1.0", newMeta.Headers!);
            Assert.Contains("X-Custom: keep", newMeta.Headers!);
            Assert.Equal("http://127.0.0.1/referer/", newMeta.Referer);

            // 会话恢复的任务可能是暂停态：需要时显式继续
            var restored = await engine2.GetTaskAsync(newGid);
            Assert.NotNull(restored);
            if (restored!.State == TaskState.Paused)
                await engine2.ResumeAsync(newGid);

            var done = await WaitTerminalAsync(engine2, newGid);
            Assert.Equal(TaskState.Completed, done.State);
            Assert.True(await WaitUntilAsync(() => store2.GetMeta(newGid)?.FinalState == "Completed"),
                "完成时元数据应写入终态快照");
            var finishedMeta = store2.GetMeta(newGid)!;
            Assert.Equal("Completed", finishedMeta.FinalState);
            Assert.False(string.IsNullOrEmpty(finishedMeta.FilePath));
            Assert.True(File.Exists(finishedMeta.FilePath), $"最终文件应存在: {finishedMeta.FilePath}");
            Assert.Equal(content, await File.ReadAllBytesAsync(finishedMeta.FilePath!));
            // 终态脱敏仍生效：Cookie 被剥离，非敏感头保留
            Assert.DoesNotContain("Cookie: c=1", finishedMeta.Headers ?? new List<string>());
            Assert.Contains("User-Agent: KokonaSession/1.0", finishedMeta.Headers!);
        }
        finally { await engine2.DisposeAsync(); }

        // engine3：再次重启，完成记录必须从 tasks.json 的终态快照合成历史行
        var engine3 = NewEngine(downloadDir, storeFile, out _);
        await engine3.StartAsync();
        try
        {
            var rows = await engine3.GetAllTasksAsync();
            var row = rows.FirstOrDefault(t => t.Gid == newGid);
            Assert.NotNull(row);
            Assert.Equal(TaskState.Completed, row!.State);
            Assert.Equal(oldTaskNumber, row.TaskNumber);
        }
        finally { await engine3.DisposeAsync(); }
    }

    [Fact]
    public async Task 无元数据的会话任务完成时补建元数据并入历史()
    {
        var downloadDir = Path.Combine(_workDir, "dl-orphan-session");
        Directory.CreateDirectory(downloadDir);
        var content = new byte[64 * 1024];
        new Random(412).NextBytes(content);
        _server.AddFile("orphan-session.bin", content);
        var url = _server.Url("orphan-session.bin");

        // 手工构造会话文件：只有 URL/目录/文件名，tasks.json 不存在（没有任何元数据）
        var sessionFile = Path.Combine(_workDir, "aria2.session");
        await File.WriteAllTextAsync(sessionFile,
            $"{url}\n  dir={downloadDir}\n  out=orphan-session.bin\n");
        var storeFile = Path.Combine(_workDir, "tasks-orphan-session.json");

        var engine = NewEngine(downloadDir, storeFile, out var store);
        string gid;
        long taskNumber;
        await engine.StartAsync();
        try
        {
            var built = await WaitUntilAsync(
                () => store.All().Any(m => m.FinalState == "Completed" && m.Urls.Contains(url)),
                15000);
            Assert.True(built, "无元数据的会话任务完成时应补建终态元数据（FinalState=Completed）");
            var meta = store.All().Single(m => m.Urls.Contains(url));
            gid = meta.Gid;
            taskNumber = meta.TaskNumber;
            Assert.Equal("Completed", meta.FinalState);
            Assert.True(taskNumber > 0, "补建的元数据应分配有效 TaskNumber");
            Assert.NotNull(meta.FilePath);
            Assert.True(File.Exists(meta.FilePath!), $"最终文件应存在: {meta.FilePath}");
            Assert.Equal(content, await File.ReadAllBytesAsync(meta.FilePath!));
            Assert.Equal(content.Length, meta.TotalLength);
            Assert.Contains(url, meta.Urls);

            // 同会话内的任务行也带同一编号（轮询等待该 gid 的行为刷新为 Completed 且编号已回填）
            var row = await WaitTaskRowAsync(engine, gid, t => t.State == TaskState.Completed && t.TaskNumber > 0);
            Assert.NotNull(row);
            Assert.Equal(TaskState.Completed, row!.State);
            Assert.Equal(taskNumber, row.TaskNumber);
        }
        finally { await engine.DisposeAsync(); }

        var engine2 = NewEngine(downloadDir, storeFile, out _);
        await engine2.StartAsync();
        try
        {
            var rows = await engine2.GetAllTasksAsync();
            var row = rows.FirstOrDefault(t => t.Gid == gid);
            Assert.NotNull(row);
            Assert.Equal(TaskState.Completed, row!.State);
            Assert.Equal(taskNumber, row.TaskNumber);
        }
        finally { await engine2.DisposeAsync(); }
    }

    [Fact]
    public async Task torrent任务元数据带合成SourceMagnet并可被会话恢复按infohash重关联()
    {
        var downloadDir = Path.Combine(_workDir, "dl-torrent");
        Directory.CreateDirectory(downloadDir);
        var content = new byte[64 * 1024];
        new Random(413).NextBytes(content);
        using var tracker = new MiniTracker();
        var torrent = new TorrentBuilder("meta-t.bin", content, 16384, tracker.AnnounceUrl);
        var storeFile = Path.Combine(_workDir, "tasks-torrent.json");

        var engine = NewEngine(downloadDir, storeFile, out var store, btEnabled: true);
        string oldGid;
        long taskNumber;
        await engine.StartAsync();
        try
        {
            var task = await engine.AddTorrentAsync(torrent.TorrentBytes, new NewTaskRequest
            {
                Urls = new List<string> { Path.Combine(_workDir, "meta-t.bin.torrent") },
                Directory = downloadDir
            });
            oldGid = task.Gid;
            var meta = store.GetMeta(oldGid);
            Assert.NotNull(meta);
            Assert.True(meta!.IsBt);
            Assert.NotNull(meta.SourceMagnet);
            Assert.Contains($"btih:{torrent.InfoHashHex.ToLowerInvariant()}", meta.SourceMagnet!.ToLowerInvariant());
            taskNumber = meta.TaskNumber;
            store.SaveNow();
        }
        finally { await engine.DisposeAsync(); }

        // 未 Start 的新引擎 + 新 TaskStore：模拟重启后会恢复出分配新 gid、files uris 只有 tracker 的任务
        var reloadedStore = new TaskStore(storeFile);
        var reloadedConfig = new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = _workDir,
            DefaultDownloadDir = downloadDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "proto-m1-secret",
            BtEnabled = true,
            BtSeedEnabled = false,
            BtListenPort = TestEnv.GetFreePort(),
            SegmentedPartsDir = Path.Combine(_workDir, "parts")
        };
        await using var reloaded = new DownloadEngine(reloadedConfig, reloadedStore, _ => { });
        var raw = new Aria2TaskStatus
        {
            Gid = "new-torrent-gid",
            Status = "waiting",
            Dir = downloadDir,
            InfoHash = torrent.InfoHashHex,
            Bittorrent = new Aria2BittorrentInfo { Mode = "single" },
            Files = new List<Aria2File>
            {
                new()
                {
                    Path = Path.Combine(downloadDir, "meta-t.bin"),
                    Uris = new List<Aria2Uri> { new() { Uri = "http://tracker.example/announce" } }
                }
            }
        };
        Assert.Equal(1, reloaded.ReconcileSessionMetas(new[] { raw }, DateTime.Now.AddSeconds(5)));
        Assert.Null(reloadedStore.GetMeta(oldGid));
        var rekeyed = reloadedStore.GetMeta("new-torrent-gid");
        Assert.NotNull(rekeyed);
        Assert.Equal(taskNumber, rekeyed!.TaskNumber);
        Assert.True(rekeyed.IsBt);
    }
}

/// <summary>会话恢复元数据重关联的纯单测（不启动 aria2，直接调用 internal 重关联方法）。</summary>
public class SessionReconcileUnitTests
{
    private static DownloadEngine NewEngine(string workDir, out TaskStore store)
    {
        store = new TaskStore(Path.Combine(workDir, "tasks.json"));
        var config = new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = workDir,
            DefaultDownloadDir = workDir,
            RpcPort = TestEnv.GetFreePort(),
            BtEnabled = false,
            SegmentedPartsDir = Path.Combine(workDir, "parts")
        };
        return new DownloadEngine(config, store, _ => { });
    }

    private static Aria2TaskStatus HttpRaw(string gid, string url, string? dir) => new()
    {
        Gid = gid,
        Status = "waiting",
        Dir = dir,
        Files = new List<Aria2File>
        {
            new()
            {
                Path = Path.Combine(dir ?? @"C:\dl", "file.bin"),
                Uris = new List<Aria2Uri> { new() { Uri = url } }
            }
        }
    };

    [Fact]
    public async Task HTTP新gid通过URL与目录改键并保留全部原字段()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            var dir = Path.Combine(work, "dl");
            var oldAdded = DateTime.Now.AddMinutes(-20);
            await using var engine = NewEngine(work, out var store);
            store.AddMeta("old-gid", new TaskMeta
            {
                Gid = "old-gid",
                TaskNumber = 9001,
                Name = "a.bin",
                Urls = new List<string> { "http://example.test/a.bin" },
                Referer = "http://example.test/ref",
                Headers = new List<string> { "User-Agent: Unit/1.0", "X-Custom: abc" },
                ExplicitFileName = "a.bin",
                SpeedLimit = 4096,
                IsBt = false,
                AddedAt = oldAdded,
                Dir = dir
            });

            var raw = HttpRaw("new-gid", "http://example.test/a.bin", dir);
            Assert.Equal(1, engine.ReconcileSessionMetas(new[] { raw }, DateTime.Now));

            Assert.Null(store.GetMeta("old-gid"));
            var meta = store.GetMeta("new-gid");
            Assert.NotNull(meta);
            Assert.Equal("new-gid", meta!.Gid);
            Assert.Equal(9001, meta.TaskNumber);
            Assert.Equal("a.bin", meta.Name);
            Assert.Equal(new[] { "http://example.test/a.bin" }, meta.Urls);
            Assert.Equal("http://example.test/ref", meta.Referer);
            Assert.Equal(new[] { "User-Agent: Unit/1.0", "X-Custom: abc" }, meta.Headers);
            Assert.Equal("a.bin", meta.ExplicitFileName);
            Assert.Equal(4096, meta.SpeedLimit);
            Assert.Equal(oldAdded, meta.AddedAt);
            Assert.Equal(dir, meta.Dir);

            // 落盘后重开：改键结果必须持久化在新 gid 下
            store.SaveNow();
            var reloaded = new TaskStore(Path.Combine(work, "tasks.json"));
            Assert.Null(reloaded.GetMeta("old-gid"));
            var persisted = reloaded.GetMeta("new-gid");
            Assert.NotNull(persisted);
            Assert.Equal("new-gid", persisted!.Gid);
            Assert.Equal(9001, persisted.TaskNumber);
            Assert.Equal(oldAdded, persisted.AddedAt);
            Assert.Contains("X-Custom: abc", persisted.Headers!);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 目录不一致时不改键_旧元数据目录为空时按通配匹配()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            var dirA = Path.Combine(work, "dirA");
            var dirB = Path.Combine(work, "dirB");
            var dirC = Path.Combine(work, "dirC");
            var oldAdded = DateTime.Now.AddMinutes(-20);
            await using var engine = NewEngine(work, out var store);
            store.AddMeta("mismatch-old", new TaskMeta
            {
                Gid = "mismatch-old", TaskNumber = 1, Name = "mismatch.bin",
                Urls = new List<string> { "http://example.test/mismatch.bin" },
                AddedAt = oldAdded, Dir = dirA
            });
            store.AddMeta("wildcard-old", new TaskMeta
            {
                Gid = "wildcard-old", TaskNumber = 2, Name = "wildcard.bin",
                Urls = new List<string> { "http://example.test/wildcard.bin" },
                AddedAt = oldAdded, Dir = null
            });
            store.AddMeta("norm-old", new TaskMeta
            {
                Gid = "norm-old", TaskNumber = 3, Name = "norm.bin",
                Urls = new List<string> { "http://example.test/norm.bin" },
                AddedAt = oldAdded, Dir = dirC + Path.DirectorySeparatorChar
            });

            var raws = new[]
            {
                HttpRaw("new-mismatch", "http://example.test/mismatch.bin", dirB),
                HttpRaw("new-wildcard", "http://example.test/wildcard.bin", dirB),
                HttpRaw("new-norm", "http://example.test/norm.bin", dirC.Replace('\\', '/'))
            };
            Assert.Equal(2, engine.ReconcileSessionMetas(raws, DateTime.Now));

            // 目录确实不同：不改键，旧元数据原样保留
            Assert.NotNull(store.GetMeta("mismatch-old"));
            Assert.Null(store.GetMeta("new-mismatch"));
            // 旧元数据目录为空 = 通配
            Assert.Null(store.GetMeta("wildcard-old"));
            Assert.Equal(2, store.GetMeta("new-wildcard")!.TaskNumber);
            // 尾部分隔符与斜杠风格不同：规范化后相等
            Assert.Null(store.GetMeta("norm-old"));
            Assert.Equal(3, store.GetMeta("new-norm")!.TaskNumber);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 歧义保护_多个候选时不改键()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            var dir = Path.Combine(work, "dl");
            var oldAdded = DateTime.Now.AddMinutes(-20);
            await using var engine = NewEngine(work, out var store);
            // 两个同 URL 同目录的孤儿 meta 对一个新 gid
            store.AddMeta("amb-1", new TaskMeta
            {
                Gid = "amb-1", TaskNumber = 11, Name = "amb.bin",
                Urls = new List<string> { "http://example.test/amb.bin" }, AddedAt = oldAdded, Dir = dir
            });
            store.AddMeta("amb-2", new TaskMeta
            {
                Gid = "amb-2", TaskNumber = 12, Name = "amb.bin",
                Urls = new List<string> { "http://example.test/amb.bin" }, AddedAt = oldAdded, Dir = dir
            });
            // 一个孤儿 meta 对两个同 URL 同目录的新 gid
            store.AddMeta("rev-1", new TaskMeta
            {
                Gid = "rev-1", TaskNumber = 13, Name = "rev.bin",
                Urls = new List<string> { "http://example.test/rev.bin" }, AddedAt = oldAdded, Dir = dir
            });

            var raws = new[]
            {
                HttpRaw("new-amb", "http://example.test/amb.bin", dir),
                HttpRaw("new-rev-1", "http://example.test/rev.bin", dir),
                HttpRaw("new-rev-2", "http://example.test/rev.bin", dir)
            };
            Assert.Equal(0, engine.ReconcileSessionMetas(raws, DateTime.Now));

            Assert.NotNull(store.GetMeta("amb-1"));
            Assert.NotNull(store.GetMeta("amb-2"));
            Assert.Null(store.GetMeta("new-amb"));
            Assert.NotNull(store.GetMeta("rev-1"));
            Assert.Null(store.GetMeta("new-rev-1"));
            Assert.Null(store.GetMeta("new-rev-2"));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task BT按infohash匹配且终态_分段任务与cutoff后的元数据不参与匹配()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            var dir = Path.Combine(work, "bt");
            var oldAdded = DateTime.Now.AddMinutes(-20);
            var cutoff = DateTime.Now;
            const string hashA = "0123456789abcdef0123456789abcdef01234567";
            const string magnetA = "magnet:?xt=urn:btih:" + "0123456789ABCDEF0123456789ABCDEF01234567" + "&dn=a";
            const string hashB = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string magnetB = "magnet:?xt=urn:btih:" + hashB + "&dn=b";
            const string rawHashOther = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

            await using var engine = NewEngine(work, out var store);
            store.AddMeta("bt-old", new TaskMeta
            {
                Gid = "bt-old", TaskNumber = 21, Name = "bt.bin", IsBt = true,
                SourceMagnet = magnetA, Urls = new List<string> { magnetA }, AddedAt = oldAdded, Dir = dir
            });
            store.AddMeta("bt-other-old", new TaskMeta
            {
                Gid = "bt-other-old", TaskNumber = 22, Name = "other.bin", IsBt = true,
                SourceMagnet = magnetB, Urls = new List<string> { magnetB }, AddedAt = oldAdded, Dir = dir
            });
            store.AddMeta("term-old", new TaskMeta
            {
                Gid = "term-old", TaskNumber = 23, Name = "term.bin",
                Urls = new List<string> { "http://example.test/term.bin" },
                AddedAt = oldAdded, Dir = dir, FinishedAt = DateTime.Now.AddMinutes(-5), FinalState = "Completed"
            });
            store.AddMeta("seg-123", new TaskMeta
            {
                Gid = "seg-123", TaskNumber = 24, Name = "seg.bin",
                Urls = new List<string> { "http://example.test/seg.bin" }, AddedAt = oldAdded, Dir = dir
            });
            store.AddMeta("recent-old", new TaskMeta
            {
                Gid = "recent-old", TaskNumber = 25, Name = "recent.bin",
                Urls = new List<string> { "http://example.test/recent.bin" },
                AddedAt = cutoff.AddMinutes(1), Dir = dir
            });

            var rawBtMatch = new Aria2TaskStatus
            {
                Gid = "new-bt",
                Status = "waiting",
                Dir = dir,
                InfoHash = hashA, // 小写；meta 里是大写
                Bittorrent = new Aria2BittorrentInfo { Mode = "multi" },
                // 文件 URI 给 tracker 而非磁力：证明命中靠的是 infohash 而不是 URL 交集
                Files = new List<Aria2File>
                {
                    new() { Path = Path.Combine(dir, "bt.bin"), Uris = new List<Aria2Uri> { new() { Uri = "http://tracker.example/announce" } } }
                }
            };
            var rawBtMismatch = new Aria2TaskStatus
            {
                Gid = "new-bt-mismatch",
                Status = "waiting",
                Dir = dir,
                InfoHash = rawHashOther,
                Bittorrent = new Aria2BittorrentInfo { Mode = "single" },
                // URL 交集命中 magnetB，但 infohash 不等：不得匹配
                Files = new List<Aria2File>
                {
                    new() { Path = Path.Combine(dir, "other.bin"), Uris = new List<Aria2Uri> { new() { Uri = magnetB } } }
                }
            };

            var raws = new[]
            {
                rawBtMatch,
                rawBtMismatch,
                HttpRaw("new-term", "http://example.test/term.bin", dir),
                HttpRaw("new-seg", "http://example.test/seg.bin", dir),
                HttpRaw("new-recent", "http://example.test/recent.bin", dir)
            };
            Assert.Equal(1, engine.ReconcileSessionMetas(raws, cutoff));

            // 大小写不同的 infohash 匹配成功并改键
            Assert.Null(store.GetMeta("bt-old"));
            var rekeyed = store.GetMeta("new-bt");
            Assert.NotNull(rekeyed);
            Assert.Equal(21, rekeyed!.TaskNumber);
            Assert.Equal(magnetA, rekeyed.SourceMagnet);
            // infohash 不等：仅凭 URL 交集不得改键
            Assert.NotNull(store.GetMeta("bt-other-old"));
            Assert.Null(store.GetMeta("new-bt-mismatch"));
            // 终态 / 分段任务 / 添加时间不早于 cutoff 的元数据都不是孤儿候选
            Assert.NotNull(store.GetMeta("term-old"));
            Assert.Null(store.GetMeta("new-term"));
            Assert.NotNull(store.GetMeta("seg-123"));
            Assert.Null(store.GetMeta("new-seg"));
            Assert.NotNull(store.GetMeta("recent-old"));
            Assert.Null(store.GetMeta("new-recent"));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 同TaskNumber同infohash的重复孤儿元数据按去重改键并清理()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            var dir = Path.Combine(work, "bt");
            var oldAdded = DateTime.Now.AddMinutes(-20);
            const string hash = "0123456789abcdef0123456789abcdef01234567";
            var magnet = $"magnet:?xt=urn:btih:{hash}";
            await using var engine = NewEngine(work, out var store);
            // 模拟升级前遗留：元数据阶段 meta（Dir 为空、AddedAt 较新）与派生任务 meta（带 Dir、AddedAt 较早）
            store.AddMeta("derive-gid", new TaskMeta
            {
                Gid = "derive-gid", TaskNumber = 777, Name = "bt-dup.bin", IsBt = true,
                SourceMagnet = magnet, Urls = new List<string> { magnet },
                SpeedLimit = 2048, AddedAt = oldAdded, Dir = dir
            });
            store.AddMeta("meta-stage-gid", new TaskMeta
            {
                Gid = "meta-stage-gid", TaskNumber = 777, Name = "bt-dup.bin", IsBt = true,
                SourceMagnet = magnet, Urls = new List<string> { magnet },
                AddedAt = oldAdded.AddMinutes(1), Dir = null
            });

            var raw = new Aria2TaskStatus
            {
                Gid = "new-bt-dup",
                Status = "waiting",
                Dir = dir,
                InfoHash = hash,
                Bittorrent = new Aria2BittorrentInfo { Mode = "single" },
                Files = new List<Aria2File>
                {
                    new() { Path = Path.Combine(dir, "bt-dup.bin"), Uris = new List<Aria2Uri> { new() { Uri = "http://tracker.example/announce" } } }
                }
            };
            Assert.Equal(1, engine.ReconcileSessionMetas(new[] { raw }, DateTime.Now));

            // 优先选 Dir 非空的候选改键，其余重复 meta 清理；两个旧 gid 都从 store 消失
            Assert.Null(store.GetMeta("derive-gid"));
            Assert.Null(store.GetMeta("meta-stage-gid"));
            var meta = store.GetMeta("new-bt-dup");
            Assert.NotNull(meta);
            Assert.Equal("new-bt-dup", meta!.Gid);
            Assert.Equal(777, meta.TaskNumber);
            Assert.Equal("bt-dup.bin", meta.Name);
            Assert.Equal(magnet, meta.SourceMagnet);
            Assert.Equal(dir, meta.Dir);
            Assert.Equal(2048, meta.SpeedLimit);
            Assert.Equal(oldAdded, meta.AddedAt);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }
}
