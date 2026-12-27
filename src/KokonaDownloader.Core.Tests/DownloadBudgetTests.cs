using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

public class DownloadBudgetTests
{
    [Fact]
    public void SharedRateIsProportionalAndNeverAccidentallyUnlimited()
    {
        Assert.Equal(new DownloadBudget(2, 600, 1, 300), DownloadBudget.Split(3, 900, 2, 1));
        Assert.Equal(new DownloadBudget(0, 900, 1, 900), DownloadBudget.Split(1, 900, 1, 1));
        Assert.Equal(new DownloadBudget(3, 900, 1, 900), DownloadBudget.Split(3, 900, 2, 0));
        Assert.Equal(new DownloadBudget(1, 0, 1, 0), DownloadBudget.Split(2, 0, 1, 1));
        Assert.Equal(new DownloadBudget(1, 1, 1, 1), DownloadBudget.Split(2, 1, 1, 1));
    }

    [Fact]
    public async Task OccupiedSlotsQueueNewDownloadsAndRespectManualPause()
    {
        string work = TestEnv.NewWorkDir();
        using var server = new TestEnv.FileServer();
        server.AddFile("slow.bin", new byte[1024 * 1024], chunkBytes: 8192, chunkDelayMs: 100);
        try
        {
            await using var manager = new SegmentedTaskManager(work, 1, maxConcurrent: 1, partsDir: work);
            manager.ApplySharedBudget(1, 0, 1);
            var request = new NewTaskRequest { Urls = new() { server.Url("slow.bin") } };
            var first = manager.Add("seg-1", 1, request);
            Assert.Equal(TaskState.Waiting, first.State);
            Assert.Empty(server.RequestHeaders);
            manager.ApplySharedBudget(1, 0, 0);
            await SegmentedTestEnv.WaitUntilAsync(() => manager.Get(first.Gid)!.CompletedLength > 0);
            manager.ApplySharedBudget(1, 0, 1);
            manager.Pause(first.Gid);
            manager.ApplySharedBudget(1, 0, 0);
            var next = manager.Add("seg-2", 2, request.WithFileName("next.bin"));
            await SegmentedTestEnv.WaitUntilAsync(() => manager.Get(next.Gid)!.CompletedLength > 0);
            Assert.Equal(TaskState.Paused, manager.Get(first.Gid)!.State);
        }
        finally { Directory.Delete(work, true); }
    }

    [Fact]
    public async Task MixedEnginesShareRateAndReturnSlotWhenAriaPauses()
    {
        string work = TestEnv.NewWorkDir();
        using var server = new TestEnv.FileServer();
        server.AddFile("slow.bin", new byte[2 * 1024 * 1024], chunkBytes: 8192, chunkDelayMs: 100);
        var config = SegmentedTestEnv.Config(work, work, maxConcurrent: 2, connections: 1);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        try
        {
            await using var engine = new DownloadEngine(config, new TaskStore(Path.Combine(work, "tasks.json")));
            await engine.StartAsync(ct);
            await engine.SetGlobalSpeedLimitAsync(262144, ct);
            var request = new NewTaskRequest { Urls = new() { server.Url("slow.bin") }, Directory = work };
            var segment = await engine.AddTaskAsync(request.WithFileName("segment.bin"), ct);

            // 通过本地 HTTP 服务器给 aria2 一个活动任务，无需外部种子和对等节点。
            using var rpc = new Aria2RpcClient("127.0.0.1", config.RpcPort, config.RpcSecret);
            var aria = await rpc.AddUriAsync(request.WithFileName("aria.bin"), ct);
            async Task WaitForRate(string rate)
            {
                while ((await rpc.CallAsync("aria2.getGlobalOption", ct: ct))?["max-overall-download-limit"]?.ToString() != rate)
                    await Task.Delay(100, ct);
            }
            await WaitForRate("131072");
            await engine.SetMaxConcurrentDownloadsAsync(1, ct);
            while ((await engine.GetTaskAsync(segment.Gid, ct))?.State != TaskState.Waiting)
                await Task.Delay(100, ct);
            await WaitForRate("262144");
            await rpc.PauseAsync(aria, ct);
            while ((await engine.GetTaskAsync(segment.Gid, ct))?.State != TaskState.Active)
                await Task.Delay(100, ct);
        }
        finally { Directory.Delete(work, true); }
    }
}
