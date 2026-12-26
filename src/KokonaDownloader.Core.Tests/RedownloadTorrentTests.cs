using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// PROTO-M11(b) 回归：由 .torrent 文件添加的种子任务，元数据里记录的是伪 URL（torrent://file/...）。
/// 重新下载必须明确拒绝并提示重新添加种子，而不是把伪 URL 交给 aria2 去失败。
/// </summary>
public class RedownloadTorrentTests : IAsyncLifetime
{
    private string _workDir = null!;

    public Task InitializeAsync()
    {
        _workDir = TestEnv.NewWorkDir();
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        try { if (_workDir != null) Directory.Delete(_workDir, true); } catch { }
        return Task.CompletedTask;
    }

    private DownloadEngine NewEngine(string downloadDir, string storeFile, out TaskStore store, bool btEnabled)
    {
        Directory.CreateDirectory(downloadDir);
        store = new TaskStore(storeFile);
        var config = new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = _workDir,
            DefaultDownloadDir = downloadDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "m11b-secret",
            MaxConcurrentDownloads = 3,
            DefaultConnections = 1,
            BtEnabled = btEnabled,
            BtSeedEnabled = false,
            BtListenPort = TestEnv.GetFreePort(),
            UseSegmentedProtocol = false,
            SegmentedPartsDir = Path.Combine(_workDir, "parts"),
            PollIntervalMs = 200
        };
        return new DownloadEngine(config, store, _ => { });
    }

    [Fact]
    public async Task 活动种子任务重新下载被明确拒绝且不产生新任务()
    {
        var dlDir = Path.Combine(_workDir, "dl-active");
        var storeFile = Path.Combine(_workDir, "tasks-active.json");
        var engine = NewEngine(dlDir, storeFile, out var store, btEnabled: true);
        await engine.StartAsync();
        try
        {
            var torrentBytes = new TorrentBuilder("rt.bin", new byte[16384], 16384).TorrentBytes;
            var task = await engine.AddTorrentAsync(torrentBytes, new NewTaskRequest
            {
                Urls = new List<string> { "torrent://file/redl-torrent.bin" },
                Directory = dlDir
            });
            Assert.False(string.IsNullOrEmpty(task.Gid));
            var originalMeta = Assert.Single(store.All());
            Assert.Equal(task.Gid, originalMeta.Gid);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RedownloadAsync(task.Gid));
            Assert.Contains("种子", ex.Message);
            Assert.Contains("重新添加", ex.Message);

            // 拒绝发生在建新任务之前：元数据仍只有原任务那一条，没有被改写或新建 gid
            var after = Assert.Single(store.All());
            Assert.Same(originalMeta, after);
            Assert.Equal(task.Gid, after.Gid);
        }
        finally { await engine.DisposeAsync(); }
    }

    [Fact]
    public async Task 历史行种子任务重新下载被明确拒绝()
    {
        var dlDir = Path.Combine(_workDir, "dl-history");
        Directory.CreateDirectory(dlDir);
        var storeFile = Path.Combine(_workDir, "tasks-history.json");

        // 预置一条已完成历史元数据：aria2 已不认识该 gid，重新下载只能经 HistoryFallback 还原；
        // URL 故意写成大写 TORRENT:// 以覆盖大小写不敏感匹配
        var now = DateTime.Now;
        var seeded = new TaskStore(storeFile);
        seeded.AddMeta("old-torrent-gid", new TaskMeta
        {
            Gid = "old-torrent-gid",
            TaskNumber = 123,
            Name = "old.torrent",
            Urls = new List<string> { "TORRENT://file/old.torrent" },
            IsBt = true,
            AddedAt = now.AddHours(-1),
            FinishedAt = now.AddMinutes(-10),
            FinalState = "Completed",
            Dir = dlDir,
            FilePath = Path.Combine(dlDir, "old.bin")
        });
        seeded.SaveNow();

        var engine = NewEngine(dlDir, storeFile, out var store, btEnabled: false);
        await engine.StartAsync();
        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RedownloadAsync("old-torrent-gid"));
            Assert.Contains("种子", ex.Message);
            Assert.Contains("重新添加", ex.Message);

            // 没有新建任务：store 仍只有那条原历史 meta
            var only = Assert.Single(store.All());
            Assert.Equal("old-torrent-gid", only.Gid);
        }
        finally { await engine.DisposeAsync(); }
    }
}
