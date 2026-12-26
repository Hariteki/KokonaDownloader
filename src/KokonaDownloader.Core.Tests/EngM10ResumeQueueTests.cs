using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// ENG-M10 残留竞态回归：活动任务刚被暂停（旧 runner 仍在取消收尾、尚未落盘断点）时，
/// 若此时并发槽位已满，ResumeAsync 必须先等旧 runner 退出，再把任务转为 Waiting 排队；
/// 旧 runner 的取消 catch 也不得把已排队的 Waiting 覆盖回 Paused
/// （PumpQueue 会跳过非 Waiting 的队列项，任务将永久卡在 Paused 且槽位释放后也不会被拉起）。
/// </summary>
public class EngM10ResumeQueueTests
{
    private static async Task WaitAsync(SegmentedTaskManager m, string gid, Func<DownloadTaskInfo, bool> predicate,
        int timeoutMs, string because)
    {
        DownloadTaskInfo? last = null;
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            last = m.Get(gid);
            if (last is not null && predicate(last)) return;
            await Task.Delay(25);
        }
        throw new TimeoutException(
            $"等待超时（{timeoutMs}ms）：{because}；{gid} 最后状态={last?.State} 进度={last?.CompletedLength}/{last?.TotalLength}");
    }

    [Fact]
    public async Task 活动任务暂停后立即继续且槽位已满_继续排队不被旧runner回写覆盖()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        string parts = Path.Combine(work, "parts");
        Directory.CreateDirectory(dl);
        Directory.CreateDirectory(parts);
        var manager = new SegmentedTaskManager(dl, 1, null, maxConcurrent: 2, parts);
        try
        {
            using var server = new TestEnv.FileServer();
            byte[] payload = new byte[3 * 1024 * 1024];
            new Random(10).NextBytes(payload);
            // 3MB / 16KB * 40ms ≈ 7.7s：保证暂停/排队期间任务不会自己跑完
            server.AddFile("slow-a.bin", payload, chunkBytes: 16 * 1024, chunkDelayMs: 40);
            server.AddFile("slow-b.bin", payload, chunkBytes: 16 * 1024, chunkDelayMs: 40);
            server.AddFile("slow-c.bin", payload, chunkBytes: 16 * 1024, chunkDelayMs: 40);

            manager.Add("seg-A", 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("slow-a.bin") },
                Directory = dl,
                Connections = 1,
            });
            manager.Add("seg-B", 2, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("slow-b.bin") },
                Directory = dl,
                Connections = 1,
            });
            await WaitAsync(manager, "seg-A", t => t.State == TaskState.Active && t.CompletedLength > 0,
                15000, "A 未进入活动下载");
            await WaitAsync(manager, "seg-B", t => t.State == TaskState.Active && t.CompletedLength > 0,
                15000, "B 未进入活动下载");
            // 多攒一些已写数据，让旧 runner 取消收尾时 SaveStateAsync 的刷盘窗口更稳定可观察
            await WaitAsync(manager, "seg-A", t => t.CompletedLength >= 256 * 1024,
                10000, "A 进度未增长到 256KB");
            Assert.Equal(TaskState.Active, manager.Get("seg-B")!.State);

            // 暂停立即返回：A 的 State 已是 Paused、Cts 已取消，但旧 runner 仍在取消收尾
            manager.Pause("seg-A");
            Assert.Equal(TaskState.Paused, manager.Get("seg-A")!.State);

            // A 已 Paused 不计入并发：B 占 1/2，C 会被拉起为 Active → 并发 2/2 已满，同时 A 旧 runner 还在收尾
            manager.Add("seg-C", 3, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("slow-c.bin") },
                Directory = dl,
                Connections = 1,
            });
            Assert.Equal(TaskState.Active, manager.Get("seg-C")!.State);

            Assert.True(await manager.ResumeAsync("seg-A"), "并发已满时 ResumeAsync 应把 A 转入等待排队并返回 true");

            // 旧 runner 的取消 catch（SyncInfo + 置 Paused）应在 1.5s 内结束；
            // 修复前它会把 A 的 Waiting 覆盖回 Paused，这里首次轮询即可命中。
            long watchUntil = Environment.TickCount64 + 1500;
            while (Environment.TickCount64 < watchUntil)
            {
                var st = manager.Get("seg-A")!.State;
                Assert.True(st == TaskState.Waiting, $"排队中的 A 被旧 runner 取消收尾覆盖成了 {st}");
                await Task.Delay(50);
            }

            // 释放 B、C 槽位：暂停会取消 runner，其 finally 调 PumpQueue；排队的 A 必须被重新拉起
            manager.Pause("seg-B");
            manager.Pause("seg-C");
            await WaitAsync(manager, "seg-A",
                t => t.State == TaskState.Active || t.State == TaskState.Completed,
                10000, "释放槽位后排队中的 A 未被 PumpQueue 拉起");
        }
        finally
        {
            await manager.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }
}
