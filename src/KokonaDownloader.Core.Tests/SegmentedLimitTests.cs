using System.Diagnostics;
using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

public sealed class SegmentedLimitTests
{
    [Fact]
    public async Task SegmentedTaskManager_单任务限速_应限制实际下载速率()
    {
        // 真机复现过的 bug：新建下载对话框传下来的 SpeedLimit 没写进 Entry.TaskLimit，
        // 分段引擎路径的单任务限速完全不生效（500KB/s 实测跑了 30+ MB/s）。
        string work = TestEnv.NewWorkDir();
        string parts = Path.Combine(work, "parts");
        Directory.CreateDirectory(parts);
        try
        {
            var payload = new byte[512 * 1024];
            using var server = new TestEnv.FileServer();
            server.AddFile("limited.bin", payload);

            await using var manager = new SegmentedTaskManager(work, 4, null, 3, parts);
            var sw = Stopwatch.StartNew();
            manager.Add("seg-limit-1", 1, new NewTaskRequest
            {
                Urls = new List<string> { server.Url("limited.bin") },
                Directory = work,
                Connections = 4,
                SpeedLimit = 256 * 1024,
            });

            DownloadTaskInfo? info = null;
            for (int i = 0; i < 200; i++)
            {
                await Task.Delay(50);
                info = manager.Get("seg-limit-1");
                if (info?.State is TaskState.Completed or TaskState.Failed) break;
            }
            sw.Stop();

            Assert.Equal(TaskState.Completed, info?.State);
            Assert.True(sw.Elapsed.TotalSeconds > 1.4,
                $"单任务限速未生效：512KB @ 256KB/s 只用了 {sw.Elapsed.TotalSeconds:F2}s");
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }
}
