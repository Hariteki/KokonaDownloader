using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// NAME-M7 回归（aria2 路径）：URL 末段伪名 + 畸形 filename* 的组合。
/// 以前先预解析后剔伪名：ShouldPreresolve 看到"已有显式名"跳过探测，伪名随后虽被剔除，
/// aria2 自己又因 ext-value 非法整条头作废 → 最终落盘成 23_700001。
/// 现在先剔伪名再预解析，由宽容解析器把真实名字作为 out 下发。
/// </summary>
public sealed class P1Aria2NameTests : IAsyncLifetime
{
    private TestEnv.FileServer _server = null!;
    private DownloadEngine _engine = null!;
    private string _workDir = null!;
    private string _dlDir = null!;

    public async Task InitializeAsync()
    {
        _server = new TestEnv.FileServer();
        _workDir = TestEnv.NewWorkDir();
        _dlDir = Path.Combine(_workDir, "downloads");
        _engine = new DownloadEngine(new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = Path.Combine(_workDir, "engine"),
            DefaultDownloadDir = _dlDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "p1-name-secret",
            PollIntervalMs = 300,
            UseSegmentedProtocol = false,   // 强制走 aria2 路径
        }, new TaskStore(Path.Combine(_workDir, "tasks.json")));
        await _engine.StartAsync();
    }

    public async Task DisposeAsync()
    {
        try { if (_engine != null) await _engine.DisposeAsync(); } catch { }
        try { _server?.Dispose(); } catch { }
        try { if (_workDir != null) Directory.Delete(_workDir, true); } catch { }
    }

    private static byte[] Payload(int size, int seed)
    {
        var b = new byte[size];
        new Random(seed).NextBytes(b);
        return b;
    }

    private async Task<DownloadTaskInfo> WaitDoneAsync(string gid)
    {
        var deadline = DateTime.Now.AddSeconds(40);
        while (DateTime.Now < deadline)
        {
            var t = await _engine.GetTaskAsync(gid);
            if (t is { State: TaskState.Completed or TaskState.Failed }) return t;
            await Task.Delay(200);
        }
        Assert.Fail($"任务 {gid} 未在超时前结束");
        throw new InvalidOperationException();
    }

    [Fact]
    public async Task 伪文件名加畸形ext值_单任务与批量都落盘真实名()
    {
        const string cd = "attachment; filename*=UTF-8''%E6%8A%A5%E5%91%8A%20(1).pdf";
        const string cd2 = "attachment; filename*=UTF-8''%E6%89%B9%E9%87%8F%20(1).pdf";
        _server.AddFile("23_700001", Payload(48 * 1024, 71), new Dictionary<string, string> { ["Content-Disposition"] = cd });
        _server.AddFile("23_700002", Payload(48 * 1024, 72), new Dictionary<string, string> { ["Content-Disposition"] = cd2 });

        // 单任务路径：外部调用方把 URL 末段当文件名发过来（旧版扩展行为）
        var added = await _engine.AddTaskAsync(new NewTaskRequest
        {
            Urls = new List<string> { _server.Url("23_700001") },
            FileName = "23_700001",
        });
        var done = await WaitDoneAsync(added.Gid);
        Assert.Equal(TaskState.Completed, done.State);
        Assert.Equal("报告 (1).pdf", done.Name);
        Assert.True(File.Exists(Path.Combine(_dlDir, "报告 (1).pdf")),
            $"应落盘响应头真实名，实际目录内容: {string.Join(", ", Directory.GetFiles(_dlDir))}");
        Assert.False(File.Exists(Path.Combine(_dlDir, "23_700001")), "不应落盘为 URL 伪名");

        // 批量路径
        var batch = await _engine.AddTasksAsync(new[]
        {
            new NewTaskRequest
            {
                Urls = new List<string> { _server.Url("23_700002") },
                FileName = "23_700002",
            },
        });
        var done2 = await WaitDoneAsync(batch[0].Gid);
        Assert.Equal(TaskState.Completed, done2.State);
        Assert.Equal("批量 (1).pdf", done2.Name);
        Assert.True(File.Exists(Path.Combine(_dlDir, "批量 (1).pdf")),
            $"批量路径也应落盘真实名，实际目录内容: {string.Join(", ", Directory.GetFiles(_dlDir))}");
        Assert.False(File.Exists(Path.Combine(_dlDir, "23_700002")));
    }
}
