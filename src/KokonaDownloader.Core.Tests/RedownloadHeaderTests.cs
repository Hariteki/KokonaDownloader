using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// PROTO-M11(a) 回归：aria2 路径添加任务必须把请求头写进元数据，重新下载必须从元数据回填请求头，
/// 否则带自定义 UA/Cookie/鉴权头的链接重新下载会丢头（403）。
/// </summary>
public class RedownloadHeaderTests : IAsyncLifetime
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

    private DownloadEngine NewEngine(string downloadDir, string storeFile, out TaskStore store,
        bool useSegmented = false, int connections = 1)
    {
        Directory.CreateDirectory(downloadDir);
        store = new TaskStore(storeFile);
        var config = new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = _workDir,
            DefaultDownloadDir = downloadDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "m11-secret",
            MaxConcurrentDownloads = 3,
            DefaultConnections = connections,
            BtEnabled = false,
            UseSegmentedProtocol = useSegmented,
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

    [Fact]
    public async Task aria2单任务添加会持久化请求头()
    {
        var dir = Path.Combine(_workDir, "dl-single");
        var storeFile = Path.Combine(_workDir, "tasks-single.json");
        var content = new byte[512 * 1024];
        new Random(311).NextBytes(content);
        // 放慢下发：断言发生在任务进入终态脱敏（剥离 Cookie）之前
        _server.AddFile("single-header.bin", content, chunkBytes: 16 * 1024, chunkDelayMs: 40);

        var engine = NewEngine(dir, storeFile, out var store);
        await engine.StartAsync();
        try
        {
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { _server.Url("single-header.bin") },
                Directory = dir,
                FileName = "single-header.bin",
                Connections = 1,
                Headers = new List<string>
                {
                    "User-Agent: KokonaHeaderTest/1.0",
                    "X-Custom: abc",
                    "Cookie: session=x"
                }
            });

            var meta = store.GetMeta(task.Gid);
            Assert.NotNull(meta);
            Assert.NotNull(meta!.Headers);
            Assert.Contains("User-Agent: KokonaHeaderTest/1.0", meta.Headers!);
            Assert.Contains("X-Custom: abc", meta.Headers!);
            Assert.Contains("Cookie: session=x", meta.Headers!);

            // 落盘后再从文件读回（模拟重启后仍能拿到请求头）
            store.SaveNow();
            var reloaded = new TaskStore(storeFile).GetMeta(task.Gid);
            Assert.NotNull(reloaded?.Headers);
            Assert.Contains("User-Agent: KokonaHeaderTest/1.0", reloaded!.Headers!);
            Assert.Contains("X-Custom: abc", reloaded.Headers!);
            Assert.Contains("Cookie: session=x", reloaded.Headers!);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task aria2批量添加会持久化请求头()
    {
        var dir = Path.Combine(_workDir, "dl-batch");
        var storeFile = Path.Combine(_workDir, "tasks-batch.json");
        var content = new byte[512 * 1024];
        new Random(312).NextBytes(content);
        _server.AddFile("batch-h1.bin", content, chunkBytes: 16 * 1024, chunkDelayMs: 40);
        _server.AddFile("batch-h2.bin", content, chunkBytes: 16 * 1024, chunkDelayMs: 40);

        var engine = NewEngine(dir, storeFile, out var store);
        await engine.StartAsync();
        try
        {
            var tasks = await engine.AddTasksAsync(new[]
            {
                new NewTaskRequest
                {
                    Urls = new List<string> { _server.Url("batch-h1.bin") },
                    Directory = dir,
                    FileName = "batch-h1.bin",
                    Connections = 1,
                    Headers = new List<string> { "User-Agent: KokonaBatch/1.0", "X-Custom: one", "Cookie: a=1" }
                },
                new NewTaskRequest
                {
                    Urls = new List<string> { _server.Url("batch-h2.bin") },
                    Directory = dir,
                    FileName = "batch-h2.bin",
                    Connections = 1,
                    Headers = new List<string> { "User-Agent: KokonaBatch/2.0", "X-Custom: two" }
                }
            });
            Assert.Equal(2, tasks.Count);

            var meta1 = store.GetMeta(tasks[0].Gid);
            var meta2 = store.GetMeta(tasks[1].Gid);
            Assert.NotNull(meta1?.Headers);
            Assert.Contains("User-Agent: KokonaBatch/1.0", meta1!.Headers!);
            Assert.Contains("X-Custom: one", meta1.Headers!);
            Assert.Contains("Cookie: a=1", meta1.Headers!);
            Assert.NotNull(meta2?.Headers);
            Assert.Contains("User-Agent: KokonaBatch/2.0", meta2!.Headers!);
            Assert.Contains("X-Custom: two", meta2.Headers!);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 重新下载会回填元数据里的请求头()
    {
        var dir = Path.Combine(_workDir, "dl-redownload");
        var storeFile = Path.Combine(_workDir, "tasks-redownload.json");
        var content = new byte[128 * 1024];
        new Random(313).NextBytes(content);
        _server.AddFile("redl-header.bin", content);

        var engine = NewEngine(dir, storeFile, out var store);
        await engine.StartAsync();
        try
        {
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { _server.Url("redl-header.bin") },
                Directory = dir,
                // 显式文件名（且与 URL 末段不同，避免被当伪文件名丢弃并触发预解析探测）：
                // 保证每次下载只有 aria2 自身的请求，便于端到端断言请求头
                FileName = "explicit-redownload.bin",
                Connections = 1,
                Headers = new List<string> { "User-Agent: KokonaHeaderTest/1.0", "X-Custom: abc" }
            });
            var done = await WaitTerminalAsync(engine, task.Gid);
            Assert.Equal(TaskState.Completed, done.State);
            Assert.True(await WaitUntilAsync(() => store.GetMeta(task.Gid)?.FinalState == "Completed"),
                "引擎应已写入终态快照");
            // 终态脱敏只剥离 Cookie/Authorization 等敏感头，非敏感头必须保留供重新下载
            var finishedMeta = store.GetMeta(task.Gid);
            Assert.NotNull(finishedMeta?.Headers);
            Assert.Contains("User-Agent: KokonaHeaderTest/1.0", finishedMeta!.Headers!);
            Assert.Contains("X-Custom: abc", finishedMeta.Headers!);

            var before = _server.RequestHeaders.Count;
            var re = await engine.RedownloadAsync(task.Gid);
            Assert.NotEqual(task.Gid, re.Gid);
            var again = await WaitTerminalAsync(engine, re.Gid);
            Assert.Equal(TaskState.Completed, again.State);

            // (a) 新任务元数据带回了原任务的非敏感请求头
            var reMeta = store.GetMeta(re.Gid);
            Assert.NotNull(reMeta?.Headers);
            Assert.Contains("User-Agent: KokonaHeaderTest/1.0", reMeta!.Headers!);
            Assert.Contains("X-Custom: abc", reMeta.Headers!);

            // (b) 端到端：重新下载期间服务器收到的 aria2 请求确实带了这些头
            var during = _server.RequestHeaders.Skip(before).ToList();
            Assert.NotEmpty(during);
            Assert.All(during, h =>
            {
                Assert.Equal("KokonaHeaderTest/1.0", h.GetValueOrDefault("User-Agent"));
                Assert.Equal("abc", h.GetValueOrDefault("X-Custom"));
            });
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 分段引擎路径重新下载也会回填请求头()
    {
        var dir = Path.Combine(_workDir, "dl-seg-redownload");
        var storeFile = Path.Combine(_workDir, "tasks-seg-redownload.json");
        var content = new byte[256 * 1024];
        new Random(314).NextBytes(content);
        _server.AddFile("seg-redl-header.bin", content);

        var engine = NewEngine(dir, storeFile, out var store, useSegmented: true);
        await engine.StartAsync();
        try
        {
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { _server.Url("seg-redl-header.bin") },
                Directory = dir,
                Connections = 1,
                Headers = new List<string> { "User-Agent: KokonaHeaderTest/1.0", "X-Custom: abc" }
            });
            Assert.StartsWith("seg-", task.Gid);
            var done = await WaitTerminalAsync(engine, task.Gid);
            Assert.Equal(TaskState.Completed, done.State);
            Assert.True(await WaitUntilAsync(() => store.GetMeta(task.Gid)?.FinalState == "Completed"),
                "引擎应已写入终态快照");

            var before = _server.RequestHeaders.Count;
            var re = await engine.RedownloadAsync(task.Gid);
            Assert.NotEqual(task.Gid, re.Gid);
            var again = await WaitTerminalAsync(engine, re.Gid);
            Assert.Equal(TaskState.Completed, again.State);

            var during = _server.RequestHeaders.Skip(before).ToList();
            Assert.NotEmpty(during);
            Assert.All(during, h =>
            {
                Assert.Equal("KokonaHeaderTest/1.0", h.GetValueOrDefault("User-Agent"));
                Assert.Equal("abc", h.GetValueOrDefault("X-Custom"));
            });
        }
        finally { await engine.DisposeAsync(); }
    }
}
