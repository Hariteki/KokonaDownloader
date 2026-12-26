using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// P1 审计回归：分段表并发（ENG-M3/M4）与任务池状态机（ENG-M9/M10）。
///
/// ENG-M3：切分瞬间在途 ReadAsync 可能越过新 End 写入尾段区域 → 现在用 Pending 窗口挡住切点，
///         并在提交时按当前 End 裁剪可写长度。
/// ENG-M4：Snapshot / CompletedLength / 切分/认领全部走分段表内部锁，检查点线程不再读到撕裂状态。
/// ENG-M9：排队队列加锁、Pause 同步改 State、Task.Run 不再传已取消的 token。
/// ENG-M10：Resume 只接受 Paused，超并发转 Waiting，并发 Resume 只允许一个启动，
///          等待旧 runner 期间被删除/再次暂停则放弃。
/// </summary>
public class P1EngineConcurrencyTests
{
    // ───────────────────────── ChunkTable ─────────────────────────

    [Fact]
    public void 切分点不得落进在途读取窗口()
    {
        var table = new ChunkTable();
        table.Initialize(4 * 1024 * 1024);
        table.Claim(0);

        Assert.True(table.BeginRead(0, 256 * 1024, out long pos, out int want));
        Assert.Equal(0, pos);
        Assert.Equal(256 * 1024, want);

        // 在途窗口是 [0,256K)：切在 128K 会把旧连接正在读的数据切给新连接
        Assert.Throws<ArgumentOutOfRangeException>(() => table.Split(0, 128 * 1024));

        Assert.Equal(256 * 1024, table.PrepareCommit(0, pos, 256 * 1024));
        table.CommitRead(0, 256 * 1024);
        Assert.Equal(256 * 1024, table.CompletedLength);

        // 提交后窗口释放，切在已写位置之后是允许的
        var tail = table.Split(0, 512 * 1024);
        Assert.Equal(512 * 1024, tail.Start);
        Assert.Equal(512 * 1024, table.Segments[0].End);
    }

    [Fact]
    public void 提交时按当前End裁剪可写长度()
    {
        var table = new ChunkTable();
        table.Initialize(1024 * 1024);
        table.Claim(0);

        Assert.True(table.BeginRead(0, 128 * 1024, out long pos, out _));
        // 模拟极端时序：End 在读取期间被截短到 64 KB
        table.Segments[0].End = 64 * 1024;

        int usable = table.PrepareCommit(0, pos, 128 * 1024);
        Assert.Equal(64 * 1024, usable);
        table.CommitRead(0, usable);

        Assert.True(table.Segments[0].IsComplete);
        Assert.Equal(64 * 1024, table.CompletedLength);   // 不允许 >100%
    }

    [Fact]
    public async Task 并发切分与快照不会抛异常且分段始终首尾相接()
    {
        const long total = 8L * 1024 * 1024;
        var table = new ChunkTable();
        table.Initialize(total);

        // 先让头段有已写字节（PickSplittable 只切已经开工的段），再铺成 8 段并全部认领
        table.Claim(0);
        Assert.True(table.BeginRead(0, 100 * 1024, out long p0, out int w0));
        table.CommitRead(0, table.PrepareCommit(0, p0, w0));

        var tails = table.SplitForIdle(7, 64 * 1024, evenSpread: true);
        Assert.Equal(7, tails.Count);
        foreach (int id in tails) table.Claim(id);

        var workers = new List<Task>();
        for (int id = 0; id < 8; id++)
        {
            int segId = id;
            workers.Add(Task.Run(() =>
            {
                var rnd = new Random(segId);
                while (table.BeginRead(segId, 64 * 1024, out long pos, out int want))
                {
                    int read = Math.Min(want, rnd.Next(1, 64 * 1024));
                    int usable = table.PrepareCommit(segId, pos, read);
                    if (usable <= 0) break;
                    table.CommitRead(segId, usable);
                }
            }));
        }

        // 检查点线程：反复拍快照并计算完成度
        var snapshots = new List<List<ChunkTable.Segment>>();
        for (int i = 0; i < 200; i++)
        {
            snapshots.Add(table.Snapshot());
            _ = table.CompletedLength;
            _ = table.IsComplete;
        }

        await Task.WhenAll(workers);
        Assert.True(table.IsComplete);
        Assert.Equal(total, table.CompletedLength);

        // 每个快照都必须是合法的连续覆盖（检查点写盘依赖这个不变量）
        foreach (var snap in snapshots)
        {
            long cursor = 0;
            foreach (var s in snap)
            {
                Assert.Equal(cursor, s.Start);
                Assert.True(s.End > s.Start);
                Assert.InRange(s.Written, 0, s.Length);
                cursor = s.End;
            }
            Assert.Equal(total, cursor);
        }
    }

    // ───────────────────────── SegmentedTaskManager ─────────────────────────

    private static async Task<string> WaitStateAsync(SegmentedTaskManager m, string gid, TaskState want,
        int timeoutMs = 8000)
    {
        for (int i = 0; i < timeoutMs / 50; i++)
        {
            var info = m.Get(gid);
            if (info?.State == want) return gid;
            await Task.Delay(50);
        }
        throw new TimeoutException($"任务 {gid} 未进入 {want}，当前 {m.Get(gid)?.State}");
    }

    private static (SegmentedTaskManager Manager, string Work) NewManager(int maxConcurrent)
    {
        string work = TestEnv.NewWorkDir();
        Directory.CreateDirectory(Path.Combine(work, "parts"));
        return (new SegmentedTaskManager(work, 4, null, maxConcurrent, Path.Combine(work, "parts")),
            work);
    }

    [Fact]
    public async Task 单个任务暂停后_全部继续能重新拉起它()
    {
        // 旧实现 Pause 只改 Info.State、不改 Entry.State，ResumeAll 只认 Entry.State==Paused，
        // 于是"暂停一个任务 → 全部继续"会跳过它，用户看到任务永远停在暂停。
        var (manager, work) = NewManager(maxConcurrent: 3);
        try
        {
            using var server = new TestEnv.FileServer();
            server.AddFile("slow-a.bin", new byte[4 * 1024 * 1024], chunkBytes: 32 * 1024, chunkDelayMs: 8);

            const string gid = "seg-p1-pause";
            manager.Add(gid, 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("slow-a.bin") },
                Directory = work,
                Connections = 4,
            });
            await WaitStateAsync(manager, gid, TaskState.Active);

            manager.Pause(gid);
            Assert.Equal(TaskState.Paused, manager.Get(gid)!.State);

            Assert.Equal(1, await manager.ResumeAllAsync());
            await WaitStateAsync(manager, gid, TaskState.Completed);
        }
        finally
        {
            await manager.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 活动任务继续_返回false且不重启()
    {
        var (manager, work) = NewManager(maxConcurrent: 3);
        try
        {
            using var server = new TestEnv.FileServer();
            server.AddFile("slow-b.bin", new byte[2 * 1024 * 1024], chunkBytes: 32 * 1024, chunkDelayMs: 8);

            const string gid = "seg-p1-active";
            manager.Add(gid, 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("slow-b.bin") },
                Directory = work,
                Connections = 4,
            });
            await WaitStateAsync(manager, gid, TaskState.Active);

            Assert.False(await manager.ResumeAsync(gid));
            Assert.Equal(TaskState.Active, manager.Get(gid)!.State);
            await WaitStateAsync(manager, gid, TaskState.Completed);
        }
        finally
        {
            await manager.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 并发继续只允许一个调用真正启动()
    {
        var (manager, work) = NewManager(maxConcurrent: 3);
        try
        {
            using var server = new TestEnv.FileServer();
            server.AddFile("slow-c.bin", new byte[2 * 1024 * 1024], chunkBytes: 32 * 1024, chunkDelayMs: 8);

            const string gid = "seg-p1-race";
            manager.Add(gid, 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("slow-c.bin") },
                Directory = work,
                Connections = 4,
            });
            await WaitStateAsync(manager, gid, TaskState.Active);
            manager.Pause(gid);

            var results = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => manager.ResumeAsync(gid)));

            Assert.Equal(1, results.Count(ok => ok));
            await WaitStateAsync(manager, gid, TaskState.Completed);
        }
        finally
        {
            await manager.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 超并发上限的继续_转入等待而不是超发()
    {
        var (manager, work) = NewManager(maxConcurrent: 1);
        try
        {
            using var server = new TestEnv.FileServer();
            server.AddFile("a.bin", new byte[2 * 1024 * 1024], chunkBytes: 64 * 1024, chunkDelayMs: 6);
            server.AddFile("b.bin", new byte[2 * 1024 * 1024], chunkBytes: 64 * 1024, chunkDelayMs: 6);

            manager.Add("seg-p1-a", 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("a.bin") },
                Directory = work,
                Connections = 4,
            });
            manager.Add("seg-p1-b", 2, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("b.bin") },
                Directory = work,
                Connections = 4,
            });
            await WaitStateAsync(manager, "seg-p1-a", TaskState.Active);
            Assert.Equal(TaskState.Waiting, manager.Get("seg-p1-b")!.State);

            manager.PauseAll();
            Assert.True(await manager.ResumeAsync("seg-p1-a"));
            // 名额已满：继续 B 只能排队，不能直接变成第二个活动任务
            Assert.True(await manager.ResumeAsync("seg-p1-b"));
            Assert.Equal(TaskState.Waiting, manager.Get("seg-p1-b")!.State);

            await WaitStateAsync(manager, "seg-p1-a", TaskState.Completed);
            await WaitStateAsync(manager, "seg-p1-b", TaskState.Completed);
        }
        finally
        {
            await manager.DisposeAsync();
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 关闭后不会把排队任务拉起来写盘()
    {
        var (manager, work) = NewManager(maxConcurrent: 1);
        try
        {
            using var server = new TestEnv.FileServer();
            server.AddFile("long.bin", new byte[8 * 1024 * 1024], chunkBytes: 32 * 1024, chunkDelayMs: 10);
            server.AddFile("queued.bin", new byte[256 * 1024]);

            manager.Add("seg-p1-run", 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("long.bin") },
                Directory = work,
                Connections = 4,
            });
            manager.Add("seg-p1-queued", 2, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("queued.bin") },
                Directory = work,
                Connections = 4,
            });
            await WaitStateAsync(manager, "seg-p1-run", TaskState.Active);

            await manager.DisposeAsync();
            await Task.Delay(600);

            string queued = Path.Combine(work, "queued.bin");
            Assert.False(File.Exists(queued), "关闭后排队任务不应再启动并写盘");
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }
}
