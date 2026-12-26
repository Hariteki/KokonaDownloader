using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// PROTO-M10 余项：BtEnabled=false 时引擎必须在任何副作用之前明确拒绝磁力/种子任务，
/// 不能把任务交给 aria2（否则仍会按 BT 任务下载/做种）。
/// 拒绝发生在任何 RPC/预解析/落库之前，因此这些用例不需要 StartAsync（也不会启动 aria2）。
/// </summary>
public class BtDisabledRejectionTests
{
    private const string Magnet = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=x";

    private static DownloadEngine NewEngine(string workDir, bool btEnabled, bool useSegmented,
        out TaskStore store, out string downloadDir)
    {
        downloadDir = Path.Combine(workDir, "dl");
        store = new TaskStore(Path.Combine(workDir, "tasks.json"));
        var config = new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = workDir,
            DefaultDownloadDir = downloadDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "bt-disabled-reject-secret",
            UseSegmentedProtocol = useSegmented,
            BtEnabled = btEnabled,
            SegmentedPartsDir = Path.Combine(workDir, "parts")
        };
        return new DownloadEngine(config, store, _ => { });
    }

    [Fact]
    public async Task 关闭BT时添加磁力链接被明确拒绝且不落任何状态()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            await using var engine = NewEngine(work, btEnabled: false, useSegmented: false, out var store, out var dir);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => engine.AddTaskAsync(new NewTaskRequest { Urls = new List<string> { Magnet }, Directory = dir }));

            Assert.Equal("BT 下载已在设置中关闭，无法添加磁力链接或种子任务", ex.Message);
            Assert.Empty(store.All());
            // 拒绝必须发生在建目录（WithRuntimeDefaults）等副作用之前
            Assert.False(Directory.Exists(dir), "拒绝前不应创建下载目录");
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 关闭BT时添加种子任务被明确拒绝()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            await using var engine = NewEngine(work, btEnabled: false, useSegmented: false, out var store, out var dir);
            var torrent = new TorrentBuilder("x.bin", new byte[16384], 16384).TorrentBytes;

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => engine.AddTorrentAsync(torrent, new NewTaskRequest
                {
                    Urls = new List<string> { Path.Combine(work, "x.bin.torrent") },
                    Directory = dir
                }));

            Assert.Equal("BT 下载已在设置中关闭，无法添加磁力链接或种子任务", ex.Message);
            Assert.Empty(store.All());
            Assert.False(Directory.Exists(dir), "拒绝前不应创建下载目录");
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 关闭BT时批量添加含磁力的任务整批被拒且不产生任何任务(bool useSegmented)
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            await using var engine = NewEngine(work, btEnabled: false, useSegmented: useSegmented, out var store, out var dir);
            var batch = new List<NewTaskRequest>
            {
                // 不可达地址：若校验没有先于路由/网络探测执行，这个 HTTP 任务会被先收下（走分段引擎或 aria2）
                new() { Urls = new List<string> { "http://127.0.0.1:9/x.bin" }, Directory = dir },
                new() { Urls = new List<string> { Magnet }, Directory = dir }
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => engine.AddTasksAsync(batch));

            Assert.Equal("BT 下载已在设置中关闭，无法添加磁力链接或种子任务", ex.Message);
            // 整批拒绝：既没有 aria2 元数据，也没有先落下的分段任务（也不应建目录）
            Assert.Empty(store.All());
            Assert.DoesNotContain(store.All(), m => m.Gid.StartsWith("seg-", StringComparison.Ordinal));
            Assert.False(Directory.Exists(dir), "整批拒绝前不应创建下载目录");
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }
}
