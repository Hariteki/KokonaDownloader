using System.Collections.Concurrent;
using System.Security.Cryptography;
using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// BT/磁力离线回环集成测试：本机 MiniTracker + 独立 aria2c 做种进程 + 被测引擎，全程不依赖外网 DHT/tracker。
/// 关键语义：做种开启时 aria2 下载完成后保持 active(seeder=true) 即 Seeding 状态 —— 测试以 Seeding 作为“下载完成”信号；
/// 关闭做种（seed-time=0）时才会出现 Completed，用于断言终态映射。
/// </summary>
public class BtIntegrationTests : IAsyncLifetime
{
    private string _workDir = null!;
    private string _downloadDir = null!;
    private MiniTracker _tracker = null!;
    private readonly List<Aria2Seeder> _seeders = new();
    private readonly List<DownloadEngine> _engines = new();

    public Task InitializeAsync()
    {
        _workDir = TestEnv.NewWorkDir();
        _downloadDir = Path.Combine(_workDir, "downloads");
        Directory.CreateDirectory(_downloadDir);
        _tracker = new MiniTracker();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        foreach (var engine in _engines) { try { await engine.DisposeAsync(); } catch { } }
        foreach (var seeder in _seeders) { try { seeder.Dispose(); } catch { } }
        _tracker.Dispose();
        try { Directory.Delete(_workDir, true); } catch { }
    }

    // ---- 测试 ----

    [Fact]
    public async Task 磁力链接两阶段下载并进入做种()
    {
        var content = new byte[512 * 1024];
        Random.Shared.NextBytes(content);
        var fx = await StartLoopbackAsync("kokona-magnet-test.bin", content);
        var engine = await StartEngineAsync(seedEnabled: true);

        var events = new ConcurrentQueue<EngineEventArgs>();
        engine.EngineEvent += (_, e) => events.Enqueue(e);

        // 阶段一：添加磁力链接 → aria2 创建 [METADATA] 元数据任务
        var magnet = BuildMagnet(fx.Torrent, _tracker.AnnounceUrl);
        var added = await engine.AddTaskAsync(new NewTaskRequest { Urls = [magnet], Directory = _downloadDir });
        Assert.True(added.IsBt);

        // 阶段二：元数据就绪后 followedBy 派生真实任务；做种开启时 complete 永不出现，Seeding 即下载完成
        var final = await PollBtTaskAsync(engine, added.Gid, fx.Torrent.Name,
            t => t.State == TaskState.Seeding, timeoutMs: 90_000);

        Assert.Equal(TaskState.Seeding, final.State);
        Assert.True(final.IsBt);
        Assert.NotEqual(added.Gid, final.Gid);          // 真实任务由 followedBy 派生，gid 不同
        Assert.Equal(fx.Torrent.NumPieces, final.NumPieces);
        Assert.Equal(content.Length, final.TotalLength);
        Assert.Equal(FullBitField(fx.Torrent.NumPieces), final.BitField);  // 分片位图全 1：方块矩阵数据源正确

        // 元数据任务已自动清理并通知 UI；真实任务按“新建任务”推送
        Assert.Contains(events, e => e.Type == "TaskRemoved" && e.Task?.Gid == added.Gid);
        Assert.Contains(events, e => e.Type == "TaskChanged" && e.IsNewTask && e.Task != null && e.Task.Gid == final.Gid);

        // 下载内容与源数据逐字节一致
        var downloaded = await File.ReadAllBytesAsync(Path.Combine(_downloadDir, fx.Torrent.Name));
        Assert.True(content.AsSpan().SequenceEqual(downloaded));
    }

    [Fact]
    public async Task 种子文件直接添加_关闭做种_完成后状态为Completed()
    {
        var content = new byte[256 * 1024 + 777];  // 非整分片长度，覆盖尾片校验
        Random.Shared.NextBytes(content);
        var fx = await StartLoopbackAsync("kokona-torrent-test.bin", content);
        var engine = await StartEngineAsync(seedEnabled: false);

        var added = await engine.AddTorrentAsync(fx.Torrent.TorrentBytes,
            new NewTaskRequest { Urls = [fx.TorrentPath], Directory = _downloadDir });
        Assert.True(added.IsBt);

        var bitFieldSeen = false;
        // 直接添加 .torrent 没有元数据阶段：真实任务就是 add 返回的 gid，按 gid 匹配
        var final = await PollBtTaskAsync(engine, added.Gid, fx.Torrent.Name,
            t => t.State == TaskState.Completed,
            t => { if (t.BitField != null) bitFieldSeen = true; },
            timeoutMs: 90_000, expectFollowedBy: false);

        Assert.Equal(TaskState.Completed, final.State);   // seed-time=0 → 完成即 Completed，不进入 Seeding
        Assert.True(final.IsBt);
        Assert.Equal(fx.Torrent.NumPieces, final.NumPieces);
        Assert.Equal(content.Length, final.TotalLength);
        Assert.True(bitFieldSeen);

        var downloaded = await File.ReadAllBytesAsync(Path.Combine(_downloadDir, fx.Torrent.Name));
        Assert.True(content.AsSpan().SequenceEqual(downloaded));

        // 回归（阶段 11 实机 + 阶段 13 返工）：aria2.addTorrent 会把上传的种子以 SHA-1(种子字节).torrent
        // 落盘到任务目录；该文件是会话恢复所需，不能关闭落盘，由客户端在任务进入终态后清理，
        // 完成后目录只应留下目标文件。
        var files = Directory.GetFiles(_downloadDir).Select(Path.GetFileName).ToArray();
        Assert.Equal([fx.Torrent.Name], files);
    }

    [Fact]
    public async Task 种子任务暂停重启后可恢复_完成时清理元数据文件()
    {
        // 阶段 13 审查回归：不能靠 --rpc-save-upload-metadata=false 消除残留——该文件是 aria2 保存/恢复
        // 未完成 .torrent 任务所必需的；正确做法是保留落盘，等任务终态后由客户端清理。
        var content = new byte[512 * 1024];
        Random.Shared.NextBytes(content);
        var fx = await StartLoopbackAsync("kokona-torrent-restart.bin", content);
        // aria2 把 RPC 上传的种子按 SHA-1(种子字节).torrent 落盘到任务目录
        var metaFile = Path.Combine(_downloadDir,
            Convert.ToHexString(SHA1.HashData(fx.Torrent.TorrentBytes)).ToLowerInvariant() + ".torrent");

        var engine1 = await StartEngineAsync(seedEnabled: false);
        long taskNumber;
        try
        {
            var added = await engine1.AddTorrentAsync(fx.Torrent.TorrentBytes,
                new NewTaskRequest { Urls = [fx.TorrentPath], Directory = _downloadDir, SpeedLimit = 64 * 1024 });
            taskNumber = added.TaskNumber;
            Assert.True(taskNumber > 0);

            // 等任务注册且元数据已落盘，然后在完成前暂停（限速 64KB/s，512KB 约 8 秒，足够暂停）
            DownloadTaskInfo? row = null;
            var deadline = DateTime.Now.AddSeconds(20);
            while (DateTime.Now < deadline)
            {
                row = await engine1.GetTaskAsync(added.Gid);
                if (row is { State: TaskState.Active or TaskState.Waiting or TaskState.Paused } && File.Exists(metaFile))
                    break;
                await Task.Delay(100);
            }
            Assert.True(row is { State: TaskState.Active or TaskState.Waiting or TaskState.Paused }, "任务应在暂停前已注册");
            Assert.True(File.Exists(metaFile), "未完成的 .torrent 任务应保留 aria2 元数据文件以支持会话恢复");

            await engine1.PauseAsync(added.Gid);
            deadline = DateTime.Now.AddSeconds(20);
            while (DateTime.Now < deadline)
            {
                row = await engine1.GetTaskAsync(added.Gid);
                if (row is { State: TaskState.Paused }) break;
                await Task.Delay(100);
            }
            Assert.True(row is { State: TaskState.Paused }, "任务应已暂停");
        }
        finally
        {
            _engines.Remove(engine1);
            await engine1.DisposeAsync();
        }

        // 退出时未完成任务所需的元数据必须保留，且 aria2.session 仍引用它
        Assert.True(File.Exists(metaFile), "暂停的 .torrent 任务退出时应保留元数据文件");
        var sessionFile = Path.Combine(_workDir, "engine", "aria2.session");
        Assert.Contains(Path.GetFileName(metaFile), File.ReadAllText(sessionFile), StringComparison.OrdinalIgnoreCase);

        // 重启引擎：任务应从 aria2 会话恢复，随后继续下载至完成
        var engine2 = await StartEngineAsync(seedEnabled: false);
        DownloadTaskInfo? restored = null;
        var waitDeadline = DateTime.Now.AddSeconds(30);
        while (DateTime.Now < waitDeadline)
        {
            var all = await engine2.GetAllTasksAsync();
            restored = all.FirstOrDefault(t => t.IsBt && t.TaskNumber == taskNumber);
            if (restored != null) break;
            await Task.Delay(150);
        }
        Assert.True(restored != null, "重启后暂停的 .torrent 任务应从 aria2 会话恢复");
        if (restored!.State == TaskState.Paused)
            await engine2.ResumeAsync(restored.Gid);

        var final = await PollBtTaskAsync(engine2, restored.Gid, fx.Torrent.Name,
            t => t.State == TaskState.Completed, timeoutMs: 90_000, expectFollowedBy: false);
        Assert.Equal(TaskState.Completed, final.State);
        Assert.Equal(taskNumber, final.TaskNumber);

        var downloaded = await File.ReadAllBytesAsync(Path.Combine(_downloadDir, fx.Torrent.Name));
        Assert.True(content.AsSpan().SequenceEqual(downloaded));

        // 完成后元数据文件应被清理，目录只剩目标文件
        Assert.False(File.Exists(metaFile), "完成后应清理 aria2 元数据 .torrent 文件");
        var files = Directory.GetFiles(_downloadDir).Select(Path.GetFileName).ToArray();
        Assert.Equal([fx.Torrent.Name], files);
    }

    [Fact]
    public async Task 限速下载中分片位图渐进填充_方块矩阵数据源()
    {
        // 8MB = 16 片 × 512KB；512KB/s 限速拉长下载窗口至约 16s，轮询可稳定采到中间位图
        var pieceLength = 512 * 1024;
        var content = new byte[pieceLength * 16];
        Random.Shared.NextBytes(content);
        var fx = await StartLoopbackAsync("kokona-bitfield-test.bin", content, pieceLength);
        var engine = await StartEngineAsync(seedEnabled: false);

        var magnet = BuildMagnet(fx.Torrent, _tracker.AnnounceUrl);
        var added = await engine.AddTaskAsync(new NewTaskRequest
        {
            Urls = [magnet],
            Directory = _downloadDir,
            SpeedLimit = 512 * 1024   // max-download-limit 对 BT 同样生效
        });

        // 仅记录真实任务的位图（元数据任务的 numPieces 不同，据此过滤）
        var samples = new List<string>();
        var final = await PollBtTaskAsync(engine, added.Gid, fx.Torrent.Name,
            t => t.State == TaskState.Completed,
            t => { if (t.BitField != null && t.NumPieces == 16) samples.Add(t.BitField); },
            timeoutMs: 150_000);

        Assert.Equal(TaskState.Completed, final.State);
        Assert.Equal(16, final.NumPieces);

        // 中途确实存在“部分完成”的位图：长度正确且非全 1 → 方块矩阵可渲染渐进过程
        Assert.NotEmpty(samples);
        Assert.Contains(samples, bf => bf.Length == 4 && bf != FullBitField(16));
        // 位图按时间单调不减（已完成分片不会回退）→ 矩阵只会向前点亮
        var counts = samples.Select(BitCount).ToList();
        Assert.Equal(counts, counts.OrderBy(x => x));

        var downloaded = await File.ReadAllBytesAsync(Path.Combine(_downloadDir, fx.Torrent.Name));
        Assert.True(content.AsSpan().SequenceEqual(downloaded));
    }

    [Fact]
    public async Task SetBtTrackersAsync_热更新不抛异常()
    {
        var engine = await StartEngineAsync(seedEnabled: false);
        var ex = await Record.ExceptionAsync(() => engine.SetBtTrackersAsync("http://127.0.0.1:9/announce"));
        Assert.Null(ex);
    }

    // ---- 夹具与辅助 ----

    private sealed record LoopbackFixture(TorrentBuilder Torrent, string TorrentPath, string DataDir, Aria2Seeder Seeder);

    /// <summary>搭建回环做种源：构造 .torrent → 落盘源数据 → 启动做种进程 → 等 tracker 注册。</summary>
    private async Task<LoopbackFixture> StartLoopbackAsync(string name, byte[] content, int pieceLength = 256 * 1024)
    {
        var dataDir = Path.Combine(_workDir, "seeder");
        Directory.CreateDirectory(dataDir);
        var torrent = new TorrentBuilder(name, content, pieceLength, announceUrl: _tracker.AnnounceUrl);
        var torrentPath = Path.Combine(_workDir, $"{name}.torrent");
        await File.WriteAllBytesAsync(torrentPath, torrent.TorrentBytes);
        await File.WriteAllBytesAsync(Path.Combine(dataDir, name), content);

        var seeder = Aria2Seeder.Start(TestEnv.Aria2Path, torrentPath, dataDir, _tracker.AnnounceUrl,
            TestEnv.GetFreePort(), Path.Combine(_workDir, "seeder.log"));
        _seeders.Add(seeder);

        if (!await _tracker.WaitForPeerAsync(torrent.InfoHashHex, 20_000))
            throw new TimeoutException($"做种进程 20s 内未注册到 tracker。做种进程日志:\n{seeder.ReadLog()}");
        return new LoopbackFixture(torrent, torrentPath, dataDir, seeder);
    }

    private async Task<DownloadEngine> StartEngineAsync(bool seedEnabled)
    {
        var workDir = Path.Combine(_workDir, "engine");
        Directory.CreateDirectory(workDir);
        var config = new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = workDir,
            DefaultDownloadDir = _downloadDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "test-secret-123",
            MaxConcurrentDownloads = 3,
            DefaultConnections = 4,
            PollIntervalMs = 300,
            BtListenPort = TestEnv.GetFreePort(),
            BtSeedEnabled = seedEnabled,
            // 做种开启时给一个测试期内永远达不到的分享率，保证 Seeding 状态稳定
            SeedRatio = seedEnabled ? 9999 : 1.0
        };
        var engine = new DownloadEngine(config, new TaskStore(Path.Combine(workDir, "tasks.json")));
        await engine.StartAsync();
        _engines.Add(engine);
        return engine;
    }

    private static string BuildMagnet(TorrentBuilder torrent, string announceUrl) =>
        $"magnet:?xt=urn:btih:{torrent.InfoHashHex}&dn={Uri.EscapeDataString(torrent.Name)}&tr={Uri.EscapeDataString(announceUrl)}";

    /// <summary>numPieces 个分片全部完成时的位图（每片 1 bit，高位在前，按字节对齐）。</summary>
    private static string FullBitField(int numPieces)
    {
        var bytes = new byte[(numPieces + 7) / 8];
        for (var i = 0; i < numPieces; i++) bytes[i / 8] |= (byte)(0x80 >> (i % 8));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static int BitCount(string hex)
    {
        var count = 0;
        foreach (var c in hex)
        {
            count += c switch
            {
                '1' or '2' or '4' or '8' => 1,
                '3' or '5' or '6' or '9' or 'a' or 'c' => 2,
                '7' or 'b' or 'd' or 'e' => 3,
                'f' => 4,
                _ => 0
            };
        }
        return count;
    }

    /// <summary>
    /// 按谓词轮询 BT 任务。
    ///
    /// 磁力是两阶段：addUri 返回的是 <c>[METADATA]</c> 元数据任务的 gid，真实任务由 followedBy 派生（**gid 不同**）。
    /// 元数据任务在拿到元数据后同样会上报 Completed 并短暂留在 tellStopped（引擎随后才移除它），
    /// 而此时它的 <c>bittorrent.info.name</c> 已等于种子名、<c>numPieces</c> 仍是 1。
    /// 历史实现"真实任务找不到就回退按 gid 匹配"，会在这个窗口里把**元数据任务**当成结果返回，
    /// 于是 `NumPieces == 16` 之类的断言随机失败（4 次全量运行中失败 2 次）。
    ///
    /// 因此：磁力用例（<paramref name="expectFollowedBy"/>=true）**只认真实任务**，绝不回退；
    /// 直接添加 .torrent 的用例没有元数据阶段，真实任务就是 add 返回的那个 gid，才允许按 gid 匹配。
    /// </summary>
    private static async Task<DownloadTaskInfo> PollBtTaskAsync(
        DownloadEngine engine, string metaGid, string torrentName,
        Func<DownloadTaskInfo, bool> done, Action<DownloadTaskInfo>? observe = null, int timeoutMs = 60_000,
        bool expectFollowedBy = true)
    {
        var deadline = DateTime.Now.AddMilliseconds(timeoutMs);
        DownloadTaskInfo? last = null;
        while (DateTime.Now < deadline)
        {
            var tasks = await engine.GetAllTasksAsync();
            var real = tasks.FirstOrDefault(t => t.Gid != metaGid && t.IsBt && t.Name == torrentName)
                       ?? (expectFollowedBy ? null : tasks.FirstOrDefault(t => t.Gid == metaGid));
            last = real;
            if (real != null)
            {
                observe?.Invoke(real);
                if (done(real)) return real;
            }
            await Task.Delay(300);
        }
        throw new TimeoutException($"BT 任务未在 {timeoutMs}ms 内达到预期状态。当前快照: {Describe(last)}");
    }

    private static string Describe(DownloadTaskInfo? t) =>
        t == null ? "(未发现任务)" : $"Gid={t.Gid} Name={t.Name} State={t.State} 进度={t.Progress:P0} 分片={t.NumPieces} BitField={t.BitField} 错误={t.ErrorMessage}";
}

/// <summary>
/// PROTO-M9：做种“不限”设置（SeedRatio=0 / SeedTimeMinutes=0）未显式下发时，
/// aria2 会回落到默认 --seed-ratio=1.0，分享率达到 1.0 即停止做种。
/// </summary>
public class BtSeedOptionRegressionTests
{
    private static EngineConfig SeedConfig(double ratio, double minutes) => new()
    {
        Aria2Path = "aria2c.exe",
        WorkDir = "work",
        DefaultDownloadDir = "dl",
        RpcPort = 16801,
        RpcSecret = "s",
        BtEnabled = true,
        BtSeedEnabled = true,
        SeedRatio = ratio,
        SeedTimeMinutes = minutes
    };

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    public void Aria2启动参数_做种分享率不限时显式下发seed_ratio_0_0(double ratio)
    {
        var args = Aria2Process.BuildArgs(SeedConfig(ratio, 0), "s", "l");
        Assert.Contains("--seed-ratio=0.0", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--seed-time=", StringComparison.Ordinal));
    }

    [Fact]
    public void Aria2启动参数_做种时长不限时不下发seed_time_分享率仍按设置下发()
    {
        var args = Aria2Process.BuildArgs(SeedConfig(1.5, 0), "s", "l");
        Assert.Contains("--seed-ratio=1.5", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--seed-time=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BT任务RPC选项_做种分享率不限时显式下发seed_ratio_0_0()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            var config = new EngineConfig
            {
                Aria2Path = "aria2c.exe",
                WorkDir = Path.Combine(work, "engine"),
                DefaultDownloadDir = Path.Combine(work, "dl"),
                RpcPort = TestEnv.GetFreePort(),
                RpcSecret = "s",
                BtEnabled = true,
                BtSeedEnabled = true,
                SeedRatio = 0,
                SeedTimeMinutes = 0
            };
            await using var engine = new DownloadEngine(config, new TaskStore(Path.Combine(work, "tasks.json")));
            var mi = typeof(DownloadEngine).GetMethod("BuildBtSeedOptions",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
            var opts = Assert.IsType<Dictionary<string, string>>(mi.Invoke(engine, null));
            Assert.Equal("0.0", opts["seed-ratio"]);
            Assert.False(opts.ContainsKey("seed-time"));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }
}

/// <summary>
/// PROTO-M8：aria2c 默认会加载用户全局 aria2.conf（本机内置 aria2 1.37 的默认路径为
/// %USERPROFILE%\.config\aria2\aria2.conf），其中 daemon=true / on-download-complete /
/// rpc-allow-origin-all / max-overall-download-limit / seed-ratio / bt-tracker 等会污染我们托管的子进程，
/// 因此命令行必须用 --no-conf=true 彻底关掉这份配置加载；把它放在首位只是便于发现，功能上不依赖顺序。
/// </summary>
public class Aria2UserConfIsolationRegressionTests
{
    private static EngineConfig ConfConfig() => new()
    {
        Aria2Path = "aria2c.exe",
        WorkDir = "work",
        DefaultDownloadDir = "dl",
        RpcPort = 16801,
        RpcSecret = "s",
        MaxConcurrentDownloads = 3,
        DefaultConnections = 4,
        GlobalSpeedLimit = 1024 * 1024,
        BtEnabled = true,
        BtSeedEnabled = true,
        SeedRatio = 1.5,
        SeedTimeMinutes = 60,
        BtTrackers = "http://127.0.0.1:9/announce"
    };

    [Fact]
    public void Aria2启动参数_首项必须关闭用户全局aria2_conf()
    {
        var args = Aria2Process.BuildArgs(ConfConfig(), "s", "l");

        // 断言它是第一个元素是"可见性/防回退"守卫：防止以后被删掉或被条件化（如只在某开关下才下发）。
        // 真正起作用的是这个参数存在且仅出现一次，与它在参数表中的位置无关。
        Assert.Equal("--no-conf=true", args[0]);
        Assert.Contains("--no-conf=true", args);

        // 反向守卫：关掉 BT 与全局限速后仍必须下发——防止以后有人把它挪进 BT/限速分支，
        // 那样默认配置下用户 conf 就又会被加载。
        // EngineConfig 是 sealed class（init 属性，无 with 表达式），关掉两个开关只能重新构造一份。
        var plain = new EngineConfig
        {
            Aria2Path = "aria2c.exe",
            WorkDir = "work",
            DefaultDownloadDir = "dl",
            RpcPort = 16801,
            RpcSecret = "s",
            MaxConcurrentDownloads = 3,
            DefaultConnections = 4,
            GlobalSpeedLimit = 0,
            BtEnabled = false
        };
        var plainArgs = Aria2Process.BuildArgs(plain, "s", "l");
        Assert.Equal("--no-conf=true", plainArgs[0]);
        Assert.Equal(1, plainArgs.Count(a => a == "--no-conf=true"));
    }

    [Fact]
    public void Aria2启动参数_开启BT做种与限速时仍只下发一次no_conf()
    {
        var args = Aria2Process.BuildArgs(ConfConfig(), "s", "l");

        // BT/限速分支只追加选项，不允许重复下发 --no-conf
        Assert.Equal(1, args.Count(a => a == "--no-conf=true"));
        Assert.Contains("--seed-ratio=1.5", args);
        Assert.Contains("--seed-time=60", args);
        Assert.Contains("--max-overall-download-limit=1048576", args);
        Assert.Contains("--bt-tracker=http://127.0.0.1:9/announce", args);
    }
}

/// <summary>
/// PROTO-M10（M8 隔离之后的连带缺口）：aria2 内置默认 --enable-dht=true、--enable-peer-exchange=true、
/// --bt-enable-lpd=false（本机 vendor\aria2\aria2c.exe 1.37 的 --help=#all 实测）。
/// M8 之后我们加了 --no-conf=true 不再读用户 conf，若 BtEnabled=false 时一个 BT 参数都不下发，
/// 用户"关掉 BT"后 aria2 仍会开 DHT、在 UDP 监听并对外宣告。因此关闭分支必须显式关掉这些项。
/// </summary>
public class BtDisabledIsolationRegressionTests
{
    private static EngineConfig IsolationConfig(bool btEnabled) => new()
    {
        Aria2Path = "aria2c.exe",
        WorkDir = "work",
        DefaultDownloadDir = "dl",
        RpcPort = 16801,
        RpcSecret = "s",
        MaxConcurrentDownloads = 3,
        DefaultConnections = 4,
        BtEnabled = btEnabled,
        BtSeedEnabled = true,
        SeedRatio = 1.5,
        SeedTimeMinutes = 60,
        BtTrackers = "http://127.0.0.1:9/announce"
    };

    [Fact]
    public void 关闭BT时必须显式关掉DHT与PEX()
    {
        var args = Aria2Process.BuildArgs(IsolationConfig(btEnabled: false), "s", "l");

        Assert.Contains("--enable-dht=false", args);
        Assert.Contains("--enable-dht6=false", args);
        Assert.Contains("--enable-peer-exchange=false", args);
        Assert.Contains("--bt-enable-lpd=false", args);
        // PROTO-M10：aria2 默认 --follow-torrent=true、--seed-ratio=1.0；
        // 关闭 BT 时必须显式关掉"展开 .torrent 直链"与"做种"，否则 HTTP 的 .torrent 直链仍会变成 BT 任务
        Assert.Contains("--follow-torrent=false", args);
        Assert.Contains("--seed-time=0", args);

        // 反向守卫：关闭分支不允许残留任何开启 BT 的参数
        Assert.DoesNotContain("--enable-dht=true", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--peer-id-prefix", StringComparison.Ordinal));
        // --follow-torrent 只允许 false 这一种取值（mem/true/裸开关都会开启 BT 语义）
        Assert.DoesNotContain(args, a => a.StartsWith("--follow-torrent", StringComparison.Ordinal) && a != "--follow-torrent=false");
        // 关闭分支除了 --seed-time=0 不得下发任何其他做种时长
        Assert.DoesNotContain(args, a => a.StartsWith("--seed-time=", StringComparison.Ordinal) && a != "--seed-time=0");
        // 以下参数都带取值（如 --bt-tracker=<url>），逐字比较永远不命中，故按参数名前缀匹配；
        // 防止以后有人把 BT 参数重构成公共列表后无条件下发。
        string[] btOnlyPrefixes =
        [
            "--bt-tracker=",
            "--listen-port=",
            "--dht-listen-port=",
            "--bt-max-peers=",
            "--bt-detach-seed-only",
            "--user-agent=Transmission",
            "--seed-ratio="
        ];
        foreach (var prefix in btOnlyPrefixes)
            Assert.DoesNotContain(args, a => a.StartsWith(prefix, StringComparison.Ordinal));
    }

    [Fact]
    public void 开启BT时不得出现互相冲突的false参数()
    {
        var args = Aria2Process.BuildArgs(IsolationConfig(btEnabled: true), "s", "l");

        Assert.DoesNotContain("--enable-dht=false", args);
        Assert.DoesNotContain("--enable-dht6=false", args);
        Assert.DoesNotContain("--enable-peer-exchange=false", args);
        Assert.DoesNotContain("--bt-enable-lpd=false", args);

        Assert.Contains("--enable-dht=true", args);
        Assert.Contains("--enable-peer-exchange=true", args);

        // 开启分支仍走 follow-torrent=mem 与设置里的做种策略，不得混入关闭分支的 false/立即完成参数
        Assert.Contains("--follow-torrent=mem", args);
        Assert.DoesNotContain("--follow-torrent=false", args);
        Assert.DoesNotContain("--seed-time=0", args);
        Assert.Contains("--seed-ratio=1.5", args);
        Assert.Contains("--seed-time=60", args);
    }

    [Fact]
    public void 开启BT时必须保留RPC上传种子元数据落盘以支持会话恢复()
    {
        // 阶段 13 审查：--rpc-save-upload-metadata=false 会让 aria2 写不出未完成 .torrent 任务的会话条目，
        // 重启后任务丢失；必须显式保持 true（aria2 默认值），残留元数据由客户端在终态后清理。
        var args = Aria2Process.BuildArgs(IsolationConfig(btEnabled: true), "s", "l");
        Assert.Contains("--rpc-save-upload-metadata=true", args);
        Assert.DoesNotContain("--rpc-save-upload-metadata=false", args);

        // 关闭 BT 时不存在 addTorrent 路径，不携带该 BT 分支参数
        var disabled = Aria2Process.BuildArgs(IsolationConfig(btEnabled: false), "s", "l");
        Assert.DoesNotContain("--rpc-save-upload-metadata=true", disabled);
        Assert.DoesNotContain("--rpc-save-upload-metadata=false", disabled);
    }
}

/// <summary>阶段 13 返工：上传种子元数据 .torrent 的跟踪与安全清理。</summary>
public class TorrentMetadataTrackerRegressionTests
{
    [Fact]
    public void 元数据文件名按种子字节SHA1生成()
    {
        var data = new byte[] { 1, 2, 3, 4 };
        Assert.Equal(Convert.ToHexString(SHA1.HashData(data)).ToLowerInvariant() + ".torrent",
            TorrentMetadataTracker.MetadataFileName(data));
        Assert.Null(TorrentMetadataTracker.MetadataPath("   ", data));
        Assert.NotNull(TorrentMetadataTracker.MetadataPath("dl", data));
    }

    [Fact]
    public void 清理删除aria2元数据文件并持久化_内容不符的文件不删()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            var data = new byte[1024];
            Random.Shared.NextBytes(data);
            var dir = Path.Combine(work, "dl");
            Directory.CreateDirectory(dir);
            var metaPath = Path.Combine(dir, TorrentMetadataTracker.MetadataFileName(data));
            File.WriteAllBytes(metaPath, data);

            var tracker1 = new TorrentMetadataTracker(work, _ => { });
            tracker1.Track(101, metaPath);
            // 新实例从 torrent-meta.json 恢复映射（模拟重启）
            var tracker2 = new TorrentMetadataTracker(work, _ => { });
            Assert.Equal(new long[] { 101 }, tracker2.TaskNumbers().ToArray());
            tracker2.Cleanup(101);
            Assert.False(File.Exists(metaPath));
            Assert.Empty(tracker2.TaskNumbers());

            // 同名文件但内容不是 aria2 写出的元数据（SHA-1 不符）：不得删除
            var other = new byte[] { 9, 8, 7 };
            var fakePath = Path.Combine(dir, TorrentMetadataTracker.MetadataFileName(other));
            File.WriteAllText(fakePath, "user file");
            var tracker3 = new TorrentMetadataTracker(work, _ => { });
            tracker3.Track(102, fakePath);
            tracker3.Cleanup(102);
            Assert.True(File.Exists(fakePath));
            Assert.Empty(tracker3.TaskNumbers());
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }
}
