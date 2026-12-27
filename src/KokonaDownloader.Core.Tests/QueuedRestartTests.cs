using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

public class QueuedRestartTests
{
    [Fact]
    public async Task RestartKeepsNeverStartedTasksButNotMissingCheckpoints()
    {
        using var server = new TestEnv.FileServer();
        server.AddFile("slow.bin", new byte[1024 * 1024], chunkBytes: 8192, chunkDelayMs: 100);
        string work = TestEnv.NewWorkDir();
        string path = Path.Combine(work, "tasks.json");
        var config = new EngineConfig
        {
            WorkDir = work,
            DefaultDownloadDir = work,
            SegmentedPartsDir = Path.Combine(work, "parts"),
            MaxConcurrentDownloads = 1,
            Aria2Path = "unused",
            UseSegmentedProtocol = true
        };
        var req = new NewTaskRequest { Urls = new() { server.Url("slow.bin") }, Connections = 1 };
        try
        {
            string queued;
            var store = new TaskStore(path);
            await using (var engine = new DownloadEngine(config, store))
            {
                await engine.AddTaskAsync(req);
                var task = await engine.AddTaskAsync(req.WithFileName("queued.bin"));
                Assert.Equal(TaskState.Waiting, task.State);
                queued = task.Gid;
                Assert.True(store.GetMeta(queued)!.AwaitingFirstStart);
            }
            string part = Path.Combine(config.SegmentedPartsDir, queued + ".kdpart");
            Assert.False(File.Exists(part));

            store = new TaskStore(path);
            await using (var engine = new DownloadEngine(config, store))
            {
                var restored = await engine.GetTaskAsync(queued);
                Assert.Equal(TaskState.Paused, restored?.State);
                Assert.Equal("queued.bin", restored?.Name);
                Assert.Equal(1, restored?.Split);
                await engine.ResumeAsync(queued);
                await SegmentedTestEnv.WaitUntilAsync(() => File.Exists(part));
                Assert.False(store.GetMeta(queued)!.AwaitingFirstStart);
            }

            // 启动过的任务若丢失断点，不能再当作未开始的排队项。
            File.Delete(part);
            await using var restarted = new DownloadEngine(config, new TaskStore(path));
            Assert.Null(await restarted.GetTaskAsync(queued));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }
}
