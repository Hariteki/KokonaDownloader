using System.Text;
using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// DATA-M1 回归：
///  1. TaskStore.UpdateFinished 只有 Completed 才按总长回填，失败任务保留真实已完成字节（钳制到总长）；
///  2. 未完成的分段任务不再把期望路径当成公开 FilePath，删除下载中任务不会误删目录里同名的用户文件；
///  3. 删除已完成任务仍会删除成品文件（护栏）；
///  4. 历史行 / 结果缺失的 aria2 任务删除文件时只删确认已完成的成品，失败记录里的路径保留。
/// </summary>
public class DataM1RegressionTests
{
    [Fact]
    public void 失败任务持久化保留真实完成长度而非总长()
    {
        string work = TestEnv.NewWorkDir();
        string file = Path.Combine(work, "tasks.json");
        try
        {
            var store = new TaskStore(file);
            foreach (var gid in new[] { "ok", "failed", "clamp", "unknown" })
                store.AddMeta(gid, new TaskMeta { Gid = gid, AddedAt = DateTime.Now });

            store.UpdateFinished(new DownloadTaskInfo
            {
                Gid = "ok", State = TaskState.Completed, TotalLength = 100, CompletedLength = 30
            });
            store.UpdateFinished(new DownloadTaskInfo
            {
                Gid = "failed", State = TaskState.Failed, TotalLength = 100, CompletedLength = 30
            });
            store.UpdateFinished(new DownloadTaskInfo
            {
                Gid = "clamp", State = TaskState.Failed, TotalLength = 100, CompletedLength = 150
            });
            store.UpdateFinished(new DownloadTaskInfo
            {
                Gid = "unknown", State = TaskState.Failed, TotalLength = 0, CompletedLength = 40
            });

            Assert.Equal(100, store.GetMeta("ok")!.CompletedLength);
            Assert.Equal(30, store.GetMeta("failed")!.CompletedLength);
            Assert.Equal(100, store.GetMeta("clamp")!.CompletedLength);
            Assert.Equal(40, store.GetMeta("unknown")!.CompletedLength);
            store.SaveNow();

            // 重开读回：终态字段必须与内存一致
            var reloaded = new TaskStore(file);
            Assert.Equal(100, reloaded.GetMeta("ok")!.CompletedLength);
            Assert.Equal(30, reloaded.GetMeta("failed")!.CompletedLength);
            Assert.Equal(100, reloaded.GetMeta("clamp")!.CompletedLength);
            Assert.Equal(40, reloaded.GetMeta("unknown")!.CompletedLength);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 删除下载中的分段任务不会删除同名已有用户文件()
    {
        string work = TestEnv.NewWorkDir();
        string parts = Path.Combine(work, "parts");
        Directory.CreateDirectory(parts);
        try
        {
            byte[] userData = Encoding.UTF8.GetBytes("用户原有的同名文件，不能被任务删除");
            string existing = Path.Combine(work, "same.bin");
            await File.WriteAllBytesAsync(existing, userData);

            // 2MB 慢速下发（约 1MB/s）：有足够窗口在 Active 中删除
            var payload = new byte[2 * 1024 * 1024];
            using var server = new TestEnv.FileServer();
            server.AddFile("same.bin", payload, chunkBytes: 32 * 1024, chunkDelayMs: 30);

            await using var manager = new SegmentedTaskManager(work, 1, null, 3, parts);
            var info = manager.Add("seg-1", 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("same.bin") },
                Directory = work,
                Connections = 1,
                // 不给显式 FileName：期望落盘名来自响应头/URL（same.bin），与目录里用户文件同名
            });

            string part = Path.Combine(parts, "seg-1.kdpart");
            var deadline = Environment.TickCount64 + 15000;
            while (Environment.TickCount64 < deadline
                   && info.CompletedLength <= 0
                   && !File.Exists(part))
                await Task.Delay(30);
            Assert.True(info.CompletedLength > 0 || File.Exists(part), "任务未进入下载阶段");
            // 给进度回调留一拍：修复前此时 Info.FilePath 已指向期望路径 same.bin
            await Task.Delay(80);
            Assert.NotEqual(TaskState.Completed, info.State);

            Assert.True(manager.Remove("seg-1", deleteFile: true));

            for (int i = 0; i < 100 && (File.Exists(part) || File.Exists(part + ".state.json")); i++)
                await Task.Delay(50);
            Assert.False(File.Exists(part), "断点应被清理");
            Assert.False(File.Exists(part + ".state.json"));

            Assert.True(File.Exists(existing), "删除下载中的任务不应删除目录里同名的用户已有文件");
            Assert.Equal(userData, await File.ReadAllBytesAsync(existing));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 删除已完成的分段任务仍会删除成品文件()
    {
        string work = TestEnv.NewWorkDir();
        string parts = Path.Combine(work, "parts");
        Directory.CreateDirectory(parts);
        try
        {
            var payload = new byte[32 * 1024];
            new Random(7).NextBytes(payload);
            using var server = new TestEnv.FileServer();
            server.AddFile("done.bin", payload);

            await using var manager = new SegmentedTaskManager(work, 1, null, 3, parts);
            var info = manager.Add("seg-1", 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("done.bin") },
                Directory = work,
                Connections = 1,
            });

            var deadline = Environment.TickCount64 + 15000;
            while (Environment.TickCount64 < deadline
                   && !(info.State == TaskState.Completed && info.FilePath != null))
                await Task.Delay(30);

            Assert.Equal(TaskState.Completed, info.State);
            string? finished = info.FilePath;
            Assert.False(string.IsNullOrEmpty(finished), "完成后必须给出最终落盘路径");
            Assert.True(File.Exists(finished), $"成品文件应存在: {finished}");
            Assert.Equal(payload, await File.ReadAllBytesAsync(finished!));

            Assert.True(manager.Remove("seg-1", deleteFile: true));
            Assert.False(File.Exists(finished), "删除已完成任务应删除成品文件");
            string part = Path.Combine(parts, "seg-1.kdpart");
            Assert.False(File.Exists(part));
            Assert.False(File.Exists(part + ".state.json"));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    private static DownloadEngine NewDeadEngine(string work, TaskStore store) => new(new EngineConfig
    {
        Aria2Path = Path.Combine(work, "aria2c-不存在.exe"),
        WorkDir = Path.Combine(work, "engine"),
        DefaultDownloadDir = work,
        SegmentedPartsDir = Path.Combine(work, "parts"),
        UseSegmentedProtocol = true,
        RpcPort = TestEnv.GetFreePort(),
        RpcSecret = "data-m1-secret",
        BtEnabled = false,
        PollIntervalMs = 200,
    }, store);

    [Fact]
    public async Task 历史行删除仅删已完成任务的文件_失败任务记录的文件保留()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            var store = new TaskStore(Path.Combine(work, "tasks.json"));
            string doneFile = Path.Combine(work, "done.bin");
            string failFile = Path.Combine(work, "fail.bin");
            await File.WriteAllBytesAsync(doneFile, new byte[64]);
            await File.WriteAllBytesAsync(failFile, new byte[64]);

            const string doneGid = "seg-20261220000000001";
            const string failGid = "seg-20261220000000002";
            store.AddMeta(doneGid, new TaskMeta
            {
                Gid = doneGid, Name = "done.bin", Urls = new List<string> { "https://example.invalid/done.bin" },
                Dir = work, FilePath = doneFile, TotalLength = 64, CompletedLength = 64,
                AddedAt = DateTime.Now.AddMinutes(-10), FinishedAt = DateTime.Now.AddMinutes(-9),
                FinalState = "Completed",
            });
            store.AddMeta(failGid, new TaskMeta
            {
                Gid = failGid, Name = "fail.bin", Urls = new List<string> { "https://example.invalid/fail.bin" },
                Dir = work, FilePath = failFile, TotalLength = 64, CompletedLength = 10,
                AddedAt = DateTime.Now.AddMinutes(-10), FinishedAt = DateTime.Now.AddMinutes(-9),
                FinalState = "Failed",
            });

            await using var engine = NewDeadEngine(work, store);
            await engine.RemoveAsync(doneGid, deleteFile: true);
            Assert.False(File.Exists(doneFile), "已完成历史任务的成品文件应被删除");
            Assert.Null(store.GetMeta(doneGid));

            await engine.RemoveAsync(failGid, deleteFile: true);
            Assert.True(File.Exists(failFile), "失败历史任务记录里的路径不能当成成品删掉");
            Assert.Null(store.GetMeta(failGid));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task aria2结果缺失时仅删已完成元数据的文件_失败记录保留()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            var store = new TaskStore(Path.Combine(work, "tasks.json"));
            string doneFile = Path.Combine(work, "aria-done.bin");
            string failFile = Path.Combine(work, "aria-fail.bin");
            await File.WriteAllBytesAsync(doneFile, new byte[32]);
            await File.WriteAllBytesAsync(failFile, new byte[32]);

            const string doneGid = "0123456789abcdef0123456789abcdef01234561";
            const string failGid = "0123456789abcdef0123456789abcdef01234562";
            store.AddMeta(doneGid, new TaskMeta
            {
                Gid = doneGid, Name = "aria-done.bin", Urls = new List<string> { "https://example.invalid/aria-done.bin" },
                Dir = work, FilePath = doneFile, TotalLength = 32, CompletedLength = 32,
                AddedAt = DateTime.Now.AddMinutes(-10), FinishedAt = DateTime.Now.AddMinutes(-9),
                FinalState = "Completed",
            });
            store.AddMeta(failGid, new TaskMeta
            {
                Gid = failGid, Name = "aria-fail.bin", Urls = new List<string> { "https://example.invalid/aria-fail.bin" },
                Dir = work, FilePath = failFile, TotalLength = 32, CompletedLength = 8,
                AddedAt = DateTime.Now.AddMinutes(-10), FinishedAt = DateTime.Now.AddMinutes(-9),
                FinalState = "Failed",
            });

            await using var engine = NewDeadEngine(work, store);
            // 引擎不可用：status 为 null，走元数据/本地历史回退分支
            await engine.RemoveAsync(doneGid, deleteFile: true);
            Assert.False(File.Exists(doneFile), "已完成任务的成品文件应被删除");
            Assert.Null(store.GetMeta(doneGid));

            await engine.RemoveAsync(failGid, deleteFile: true);
            Assert.True(File.Exists(failFile), "失败任务记录里的路径不能当成用户成品删掉");
            Assert.Null(store.GetMeta(failGid));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }
}
