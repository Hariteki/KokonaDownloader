using System.Reflection;
using System.Text.Json;
using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// DATA-M3 回归：TaskStore 修改共享 TaskMeta/元数据字典的操作必须与 SaveNow 共用 _writeLock，
/// 避免序列化落到 FinishedAt 已写而 FinalState 未写的中间态，写出撕裂的终态记录。
/// </summary>
public class TaskStoreConcurrencyTests
{
    private static object GetWriteLock(TaskStore store)
    {
        var field = typeof(TaskStore).GetField("_writeLock", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var lockObj = field!.GetValue(store);
        Assert.NotNull(lockObj);
        return lockObj!;
    }

    [Fact]
    public async Task UpdateFinished_必须在写盘锁内修改共享元数据()
    {
        string work = TestEnv.NewWorkDir();
        string file = Path.Combine(work, "tasks.json");
        ManualResetEventSlim? release = null;
        Task? holder = null;
        try
        {
            var store = new TaskStore(file);
            store.AddMeta("g1", new TaskMeta
            {
                Gid = "g1",
                Name = "a.bin",
                AddedAt = DateTime.Now,
                Headers = new List<string> { "Cookie: session=secret", "User-Agent: UA/1.0" },
            });

            var lockObj = GetWriteLock(store);
            using var held = new ManualResetEventSlim(false);
            release = new ManualResetEventSlim(false);
            holder = Task.Run(() =>
            {
                lock (lockObj)
                {
                    held.Set();
                    release.Wait();
                }
            });
            Assert.True(held.Wait(TimeSpan.FromSeconds(5)), "未能占住 TaskStore._writeLock");

            var update = Task.Run(() => store.UpdateFinished(new DownloadTaskInfo
            {
                Gid = "g1",
                Name = "final.bin",
                State = TaskState.Failed,
                TotalLength = 100,
                CompletedLength = 30,
                FilePath = @"C:\D\final.bin",
                Dir = @"C:\D",
                ErrorCode = 8,
                ErrorMessage = "boom",
                Urls = new List<string> { "http://x/final.bin" },
            }));

            // 修复前 UpdateFinished 不拿 _writeLock，会立即完成；修复后必须阻塞到锁释放
            Assert.False(WaitCompleted(update, 200),
                "UpdateFinished 未在 _writeLock 内修改共享 TaskMeta（可能与 SaveNow 并发写出撕裂终态）");

            release.Set();
            Assert.True(WaitCompleted(update, 5000), "释放 _writeLock 后 UpdateFinished 应尽快完成");
            Assert.True(WaitCompleted(holder, 5000), "占锁线程应已退出");

            var m = store.GetMeta("g1")!;
            Assert.NotNull(m.FinishedAt);
            Assert.Equal("Failed", m.FinalState);
            Assert.Equal(100, m.TotalLength);
            Assert.Equal(30, m.CompletedLength);
            Assert.Equal("final.bin", m.Name);
            Assert.Equal(@"C:\D\final.bin", m.FilePath);
            Assert.Equal(@"C:\D", m.Dir);
            Assert.Equal(8, m.ErrorCode);
            Assert.Equal("boom", m.ErrorMessage);
            Assert.Contains("http://x/final.bin", m.Urls);
            Assert.NotNull(m.Headers);
            Assert.Contains("User-Agent: UA/1.0", m.Headers!);
            Assert.DoesNotContain(m.Headers!, h => h.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase));
            Assert.False(string.IsNullOrEmpty(m.FinalState));
        }
        finally
        {
            try { release?.Set(); } catch { }
            WaitQuietly(holder);
            try { release?.Dispose(); } catch { }
            // 等防抖保存定时器（500ms）跑完再删目录，避免残留目录被重建
            await Task.Delay(700);
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task AddMeta与Remove_必须在写盘锁内修改元数据字典()
    {
        string work = TestEnv.NewWorkDir();
        string file = Path.Combine(work, "tasks.json");
        ManualResetEventSlim? release = null;
        Task? holder = null;
        try
        {
            var store = new TaskStore(file);
            store.AddMeta("g1", new TaskMeta { Gid = "g1", AddedAt = DateTime.Now });
            store.AddMeta("g2", new TaskMeta { Gid = "g2", AddedAt = DateTime.Now });
            store.AddMeta("g3", new TaskMeta { Gid = "g3", AddedAt = DateTime.Now });

            var lockObj = GetWriteLock(store);
            using var held = new ManualResetEventSlim(false);
            release = new ManualResetEventSlim(false);
            holder = Task.Run(() =>
            {
                lock (lockObj)
                {
                    held.Set();
                    release.Wait();
                }
            });
            Assert.True(held.Wait(TimeSpan.FromSeconds(5)), "未能占住 TaskStore._writeLock");

            var add = Task.Run(() => store.AddMeta("g4", new TaskMeta { Gid = "g4", AddedAt = DateTime.Now }));
            var removeOne = Task.Run(() => store.RemoveMeta("g1"));
            var removeMany = Task.Run(() => store.RemoveMany(new[] { "g2", "g3" }));

            Assert.False(WaitCompleted(add, 200), "AddMeta 未在 _writeLock 内修改元数据字典");
            Assert.False(WaitCompleted(removeOne, 200), "RemoveMeta 未在 _writeLock 内修改元数据字典");
            Assert.False(WaitCompleted(removeMany, 200), "RemoveMany 未在 _writeLock 内修改元数据字典");

            release.Set();
            Assert.True(WaitAllCompleted(new[] { add, removeOne, removeMany }, 5000),
                "释放 _writeLock 后 AddMeta/RemoveMeta/RemoveMany 应尽快完成");
            Assert.True(WaitCompleted(holder, 5000), "占锁线程应已退出");

            Assert.Null(store.GetMeta("g1"));
            Assert.Null(store.GetMeta("g2"));
            Assert.Null(store.GetMeta("g3"));
            Assert.NotNull(store.GetMeta("g4"));
            Assert.Single(store.All());
        }
        finally
        {
            try { release?.Set(); } catch { }
            WaitQuietly(holder);
            try { release?.Dispose(); } catch { }
            await Task.Delay(700);
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task 并发UpdateFinished与SaveNow不会写出撕裂终态()
    {
        string work = TestEnv.NewWorkDir();
        string file = Path.Combine(work, "tasks.json");
        try
        {
            const int count = 40;
            var store = new TaskStore(file);
            var gids = Enumerable.Range(0, count).Select(i => $"gid-{i}").ToList();
            foreach (var gid in gids)
                store.AddMeta(gid, new TaskMeta { Gid = gid, Name = gid + ".bin", AddedAt = DateTime.Now });

            var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();

            var writer = Task.Run(() =>
            {
                for (int round = 0; round < 300; round++)
                {
                    string gid = gids[round % count];
                    bool completed = round % 2 == 0;
                    store.UpdateFinished(new DownloadTaskInfo
                    {
                        Gid = gid,
                        Name = $"{gid}-{round}.bin",
                        State = completed ? TaskState.Completed : TaskState.Failed,
                        TotalLength = 1000 + round,
                        CompletedLength = completed ? 10 : 100 + round,
                        FilePath = $@"C:\D\{gid}-{round}.bin",
                        Dir = @"C:\D",
                        ErrorCode = completed ? 0 : 8,
                        ErrorMessage = completed ? null : $"err-{round}",
                        Urls = new List<string> { $"http://x/{gid}" },
                    });
                    if (round % 25 == 0) Thread.Yield();
                }
            });

            var saver = Task.Run(() =>
            {
                for (int i = 0; i < 150; i++)
                {
                    store.SaveNow();
                    try
                    {
                        var list = ReadMetas(file);
                        foreach (var m in list)
                        {
                            if (m.FinishedAt != null && string.IsNullOrEmpty(m.FinalState))
                                errors.Enqueue($"撕裂终态：{m.Gid} FinishedAt={m.FinishedAt:O} FinalState=null");
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue("读回 tasks.json 异常：" + ex.Message);
                    }
                }
            });

            await Task.WhenAll(writer, saver);
            Assert.Empty(errors);

            // 最终落盘与重开读回：所有记录都必须是完整终态
            store.SaveNow();
            var reloaded = new TaskStore(file);
            Assert.Equal(count, reloaded.All().Count);
            Assert.Equal(count, reloaded.Finished().Count);
            Assert.All(reloaded.All(), m =>
            {
                Assert.NotNull(m.FinishedAt);
                Assert.False(string.IsNullOrEmpty(m.FinalState));
            });
            Assert.DoesNotContain(store.All(), m => m.FinishedAt != null && string.IsNullOrEmpty(m.FinalState));
            Assert.False(File.Exists(file + ".tmp"));
        }
        finally
        {
            await Task.Delay(700);
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch { }
        }
    }

    // 用辅助方法做阻塞等待，避免测试方法直接调用 Task.Wait 触发 xUnit1031 告警
    private static bool WaitCompleted(Task task, int milliseconds) => task.Wait(milliseconds);

    private static bool WaitAllCompleted(Task[] tasks, int milliseconds) => Task.WaitAll(tasks, milliseconds);

    private static void WaitQuietly(Task? task)
    {
        try { task?.Wait(5000); } catch { /* 测试清理阶段忽略 */ }
    }

    private static List<TaskMeta> ReadMetas(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                var list = JsonSerializer.Deserialize<List<TaskMeta>>(fs);
                if (list != null) return list;
                throw new IOException($"读回空列表：{path}");
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(2);
            }
        }
    }
}
