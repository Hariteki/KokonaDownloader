using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// DATA-M8 回归：分段任务终态不再只依赖轮询落盘，优雅停止/快速退出先等 runner 收尾再保存。
/// </summary>
public sealed class DataM8RegressionTests
{
    private static EngineConfig Config(string workDir, string downloadDir, int connections = 1, int pollIntervalMs = 800)
        => new()
        {
            UseSegmentedProtocol = true,
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = workDir,
            DefaultDownloadDir = downloadDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "data-m8-secret",
            MaxConcurrentDownloads = 3,
            DefaultConnections = connections,
            BtEnabled = false,
            SegmentedPartsDir = Path.Combine(workDir, "parts"),
            PollIntervalMs = pollIntervalMs,
        };

    private static async Task<DownloadTaskInfo?> WaitTaskAsync(DownloadEngine engine, string gid,
        Func<DownloadTaskInfo?, bool> predicate, int timeoutMs, string because)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        DownloadTaskInfo? last = null;
        while (Environment.TickCount64 < deadline)
        {
            last = await engine.GetTaskAsync(gid).ConfigureAwait(false);
            if (predicate(last)) return last;
            await Task.Delay(50).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"等待超时（{timeoutMs}ms）：{because}；最后状态={last?.State} 进度={last?.CompletedLength}/{last?.TotalLength} 错误={last?.ErrorMessage}");
    }

    /// <summary>runner 先置任务状态再触发终态回调写 meta，存在微秒级间隔：等 meta 满足条件再断言。</summary>
    private static async Task<TaskMeta> WaitMetaAsync(TaskStore store, string gid,
        Func<TaskMeta?, bool> predicate, int timeoutMs, string because)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        TaskMeta? last = null;
        while (Environment.TickCount64 < deadline)
        {
            last = store.GetMeta(gid);
            if (predicate(last)) return last!;
            await Task.Delay(20).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"等待超时（{timeoutMs}ms）：{because}；最后 FinalState={last?.FinalState} " +
            $"FinishedAt={last?.FinishedAt} ErrorCode={last?.ErrorCode}");
    }

    private static long WrittenBytes(SegmentedStateFile state)
        => state.Segments.Sum(s => Math.Min(s.Written, Math.Max(0, s.End - s.Start)));

    [Fact]
    public async Task 无轮询时分段任务完成终态即刻写入TaskStore()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        Directory.CreateDirectory(dl);
        string storeFile = Path.Combine(work, "tasks.json");
        var store = new TaskStore(storeFile);
        var engine = new DownloadEngine(Config(work, dl, pollIntervalMs: 60_000), store);
        var payload = new byte[64 * 1024];
        new Random(8).NextBytes(payload);
        using var server = new TestEnv.FileServer();
        server.AddFile("fast.bin", payload);

        try
        {
            // 不调用 StartAsync：没有轮询线程，终态只能由 runner 自己写进 TaskStore
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("fast.bin") },
                Directory = dl,
            });
            Assert.StartsWith("seg-", task.Gid, StringComparison.Ordinal);

            await WaitTaskAsync(engine, task.Gid, t => t?.State == TaskState.Completed,
                30000, "未启动轮询时分段小文件任务没有完成");

            var meta = await WaitMetaAsync(store, task.Gid,
                m => m?.FinalState == "Completed" && m.FinishedAt != null,
                5000, "完成终态未写入 TaskStore");
            Assert.Equal("Completed", meta.FinalState);
            Assert.NotNull(meta.FinishedAt);
            Assert.True(meta.TotalLength > 0, $"TotalLength 应大于 0（实际 {meta.TotalLength}）");
            Assert.Equal(meta.TotalLength, meta.CompletedLength);
            Assert.False(string.IsNullOrEmpty(meta.FilePath), "完成终态应记录落盘路径");
            Assert.True(File.Exists(meta.FilePath), $"成品文件应存在: {meta.FilePath}");
            Assert.Equal(payload, await File.ReadAllBytesAsync(meta.FilePath!));

            store.SaveNow();
            var reloaded = new TaskStore(storeFile);
            var rm = reloaded.GetMeta(task.Gid);
            Assert.NotNull(rm);
            Assert.Equal("Completed", rm!.FinalState);
            Assert.NotNull(rm.FinishedAt);
            Assert.Equal(meta.TotalLength, rm.TotalLength);
            Assert.Equal(meta.FilePath, rm.FilePath);
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 无轮询时分段任务失败终态即刻写入TaskStore()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        Directory.CreateDirectory(dl);
        var store = new TaskStore(Path.Combine(work, "tasks.json"));
        var engine = new DownloadEngine(Config(work, dl, pollIntervalMs: 60_000), store);
        using var server = new TestEnv.FileServer();

        try
        {
            // FileServer 对未注册路径回 404，探测阶段直接失败
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("missing-404.bin") },
                Directory = dl,
            });
            Assert.StartsWith("seg-", task.Gid, StringComparison.Ordinal);

            await WaitTaskAsync(engine, task.Gid, t => t?.State == TaskState.Failed,
                30000, "未启动轮询时 404 任务没有进入失败终态");

            var meta = await WaitMetaAsync(store, task.Gid,
                m => m?.FinalState == "Failed" && m.FinishedAt != null,
                5000, "失败终态未写入 TaskStore");
            Assert.Equal("Failed", meta.FinalState);
            Assert.NotEqual(0, meta.ErrorCode);
            Assert.NotNull(meta.FinishedAt);
            Assert.False(string.IsNullOrEmpty(meta.ErrorMessage), "失败终态应保留错误原因");
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 优雅停止StopAsync会取消并等待分段引擎运行器保存断点()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        Directory.CreateDirectory(dl);
        var store = new TaskStore(Path.Combine(work, "tasks.json"));
        var engine = new DownloadEngine(Config(work, dl, connections: 1), store);
        byte[] payload = new byte[2 * 1024 * 1024];
        new Random(8).NextBytes(payload);
        using var server = new TestEnv.FileServer();
        // 2MB / 16KB * 40ms ≈ 5s：有稳定窗口在下载中被 StopAsync 打断
        server.AddFile("slow.bin", payload, chunkBytes: 16 * 1024, chunkDelayMs: 40);

        try
        {
            await engine.StartAsync();
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("slow.bin") },
                Directory = dl,
            });
            Assert.StartsWith("seg-", task.Gid, StringComparison.Ordinal);

            var active = await WaitTaskAsync(engine, task.Gid,
                t => t is { State: TaskState.Active, CompletedLength: > 0 },
                30000, "慢速分段任务没有进入下载");
            Assert.True(active!.CompletedLength < active.TotalLength, "任务不应在停止前完成");

            string partsRoot = SegmentedHttpDownloader.ResolvePartsDirectory(Path.Combine(work, "parts"), dl);
            string part = Path.Combine(partsRoot, $"{task.Gid}.kdpart");
            string statePath = part + ".state.json";

            await engine.StopAsync();

            // StopAsync 返回时 runner 应已取消并收尾：状态 Paused、断点与状态文件已写盘
            var after = await engine.GetTaskAsync(task.Gid);
            Assert.NotNull(after);
            Assert.Equal(TaskState.Paused, after!.State);
            Assert.True(File.Exists(part), $"断点文件应保留: {part}");
            Assert.True(new FileInfo(part).Length > 0, "断点文件应有已下载数据");
            Assert.True(File.Exists(statePath), $"StopAsync 返回时状态文件应已写入: {statePath}");
            var stateFile = SegmentedHttpDownloader.TryLoadState(statePath);
            Assert.NotNull(stateFile);
            Assert.True(WrittenBytes(stateFile!) > 0,
                $"状态文件记录进度应大于 0（实际 {WrittenBytes(stateFile!)}）");

            // 暂停不是终态：不能误写 Failed/Completed
            var meta = store.GetMeta(task.Gid);
            Assert.NotNull(meta);
            Assert.Null(meta!.FinalState);
            Assert.Null(meta.FinishedAt);

            // 关闭中不允许再继续：任务不得被翻回 Active/Waiting
            await engine.ResumeAsync(task.Gid);
            var afterResume = await engine.GetTaskAsync(task.Gid);
            Assert.NotNull(afterResume);
            Assert.Equal(TaskState.Paused, afterResume!.State);
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 快速退出路径同步收尾分段任务并保存断点()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        Directory.CreateDirectory(dl);
        var store = new TaskStore(Path.Combine(work, "tasks.json"));
        var engine = new DownloadEngine(Config(work, dl, connections: 1), store);
        byte[] payload = new byte[2 * 1024 * 1024];
        new Random(8).NextBytes(payload);
        using var server = new TestEnv.FileServer();
        server.AddFile("slow.bin", payload, chunkBytes: 16 * 1024, chunkDelayMs: 40);

        try
        {
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("slow.bin") },
                Directory = dl,
            });
            Assert.StartsWith("seg-", task.Gid, StringComparison.Ordinal);

            await WaitTaskAsync(engine, task.Gid,
                t => t is { State: TaskState.Active, CompletedLength: > 0 },
                30000, "慢速分段任务没有进入下载");

            string partsRoot = SegmentedHttpDownloader.ResolvePartsDirectory(Path.Combine(work, "parts"), dl);
            string part = Path.Combine(partsRoot, $"{task.Gid}.kdpart");
            string statePath = part + ".state.json";

            // 模拟 AppHost.FastShutdown：强杀引擎 → 同步收尾分段引擎 → 同步落盘
            engine.KillNow();
            engine.StopSegmentedForExit();
            store.SaveNow();

            var after = await engine.GetTaskAsync(task.Gid);
            Assert.NotNull(after);
            Assert.Equal(TaskState.Paused, after!.State);
            Assert.True(File.Exists(statePath), $"快速退出前状态文件应已写入: {statePath}");
            var stateFile = SegmentedHttpDownloader.TryLoadState(statePath);
            Assert.NotNull(stateFile);
            Assert.True(WrittenBytes(stateFile!) > 0,
                $"状态文件记录进度应大于 0（实际 {WrittenBytes(stateFile!)}）");

            var meta = store.GetMeta(task.Gid);
            Assert.NotNull(meta);
            Assert.Null(meta!.FinalState);
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 无轮询快速完成后立即快速退出仍保留完成历史()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        Directory.CreateDirectory(dl);
        string storeFile = Path.Combine(work, "tasks.json");
        var store = new TaskStore(storeFile);
        var engine = new DownloadEngine(Config(work, dl, pollIntervalMs: 60_000), store);
        byte[] payload = new byte[64 * 1024];
        new Random(8).NextBytes(payload);
        using var server = new TestEnv.FileServer();
        server.AddFile("quick.bin", payload);

        try
        {
            var task = await engine.AddTaskAsync(new NewTaskRequest
            {
                Urls = new List<string> { server.Url("quick.bin") },
                Directory = dl,
            });
            await WaitTaskAsync(engine, task.Gid, t => t?.State == TaskState.Completed,
                30000, "快速完成的分段任务未进入完成态");

            // 不依赖轮询与 500ms 防抖：runner 终态回调应已写入元数据（等回调写完再断言）
            var persisted = await WaitMetaAsync(store, task.Gid,
                m => m?.FinalState == "Completed" && m.FinishedAt != null,
                5000, "终态回调未写入完成元数据");
            Assert.Equal("Completed", persisted.FinalState);

            engine.KillNow();
            engine.StopSegmentedForExit();
            store.SaveNow();

            var reloaded = new TaskStore(storeFile);
            var meta = reloaded.GetMeta(task.Gid);
            Assert.NotNull(meta);
            Assert.Equal("Completed", meta!.FinalState);
            Assert.NotNull(meta.FinishedAt);
            Assert.True(meta.TotalLength > 0);
            Assert.Equal(meta.TotalLength, meta.CompletedLength);
            Assert.False(string.IsNullOrEmpty(meta.FilePath));
            Assert.True(File.Exists(meta.FilePath));
        }
        finally
        {
            await engine.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }
}
