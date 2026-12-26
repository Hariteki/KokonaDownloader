using System.Net;
using System.Net.Sockets;
using System.Reflection;
using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;
using KokonaDownloader.Core.Notifications;
using KokonaDownloader.Core.Settings;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// DATA-M4/M5/M6/M7/M9/M10 回归：持久化健壮性（损坏备份/原子写/锁）、设置容错、
/// 失败分段任务断点恢复与清理、AppHost 启动回滚与目录回退、墓碑目录规范化。
/// </summary>
public sealed class DataM4M10RegressionTests
{
    // ================= DATA-M4：存储损坏/备份/原子写 =================

    [Fact]
    public void 任务元数据_数组含null元素时保留其余条目()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string path = Path.Combine(work, "tasks.json");
            File.WriteAllText(path,
                "[null,{\"Gid\":\"gid-1\",\"Name\":\"a.bin\"},null,{\"Gid\":\"\",\"Name\":\"bad\"},null]");

            var store = new TaskStore(path);
            var meta = store.GetMeta("gid-1");
            Assert.NotNull(meta);
            Assert.Equal("a.bin", meta!.Name);
            Assert.NotNull(meta.Urls);
            Assert.Single(store.All());
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 任务元数据_损坏时从备份恢复并另存损坏文件()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string path = Path.Combine(work, "tasks.json");
            var store = new TaskStore(path);
            store.AddMeta("gid-1", new TaskMeta { Gid = "gid-1", Name = "a.bin", AddedAt = DateTime.Now });
            store.SaveNow();
            Assert.True(File.Exists(path + ".bak"), "保存后应保留 .bak 备份");

            const string corrupt = "]]]broken[[[";
            File.WriteAllText(path, corrupt);
            var reloaded = new TaskStore(path);
            Assert.NotNull(reloaded.GetMeta("gid-1"));
            Assert.Contains(Directory.GetFiles(work, "tasks.json.corrupt-*.bak"),
                f => File.ReadAllText(f) == corrupt);
        }
        finally
        {
            // 恢复后的防抖保存会写盘，等它结束再删目录
            await Task.Delay(700);
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public void 墓碑_损坏时从备份恢复并另存损坏文件()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string path = Path.Combine(work, "tombstones.json");
            var store = new TombstoneStore(path);
            store.Mark(new[] { "http://a.example/x.bin" }, @"C:\Downloads");
            Assert.True(File.Exists(path + ".bak"), "保存后应保留 .bak 备份");

            const string corrupt = "{ not json";
            File.WriteAllText(path, corrupt);
            var reloaded = new TombstoneStore(path);

            string session = Path.Combine(work, "aria2.session");
            File.WriteAllText(session, "http://a.example/x.bin\n  dir=C:\\Downloads\n");
            Assert.Equal(1, reloaded.PurgeSessionFile(session));
            Assert.Contains(Directory.GetFiles(work, "tombstones.json.corrupt-*.bak"),
                f => File.ReadAllText(f) == corrupt);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public void 已通知记录_原子写入且损坏时从备份恢复()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string path = Path.Combine(work, "notified.json");
            var store = new NotifiedStore(path);
            store.Mark("gid-a");
            Assert.True(File.Exists(path));
            Assert.Empty(Directory.GetFiles(work, "notified.json.*.tmp"));

            const string corrupt = "not json";
            File.WriteAllText(path, corrupt);
            var reloaded = new NotifiedStore(path);
            Assert.True(reloaded.Contains("gid-a"));
            Assert.Contains(Directory.GetFiles(work, "notified.json.corrupt-*.bak"),
                f => File.ReadAllText(f) == corrupt);

            reloaded.Mark("gid-b");
            Assert.Empty(Directory.GetFiles(work, "notified.json.*.tmp"));
            Assert.True(new NotifiedStore(path).Contains("gid-b"));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    // ================= DATA-M5 / DATA-M6：设置容错与并发 =================

    [Fact]
    public void 设置_未知主题枚举只回退该字段()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string path = Path.Combine(work, "settings.json");
            File.WriteAllText(path,
                "{\"ApiPort\":19999,\"DefaultConnections\":12,\"ApiSecret\":\"known-secret-1234567890\",\"Theme\":\"Rainbow\"}");
            var store = new SettingsStore(path);
            Assert.Equal(19999, store.Current.ApiPort);
            Assert.Equal(12, store.Current.DefaultConnections);
            Assert.Equal("known-secret-1234567890", store.Current.ApiSecret);
            Assert.Equal(ThemeMode.Dark, store.Current.Theme);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public void 设置_损坏且无备份时抢救密钥并备份原文件()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string path = Path.Combine(work, "settings.json");
            const string raw = "{\"ApiSecret\":\"salvage-secret-1234567890\",\"ApiPort\":19999,";
            File.WriteAllText(path, raw);

            var store = new SettingsStore(path);
            Assert.Equal("salvage-secret-1234567890", store.Current.ApiSecret);
            Assert.Contains(Directory.GetFiles(work, "settings.json.corrupt-*.bak"),
                f => File.ReadAllText(f) == raw);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public void 设置_Update与Save在专用锁内串行化()
    {
        string work = TestEnv.NewWorkDir();
        ManualResetEventSlim? release = null;
        Task? holder = null;
        try
        {
            string path = Path.Combine(work, "settings.json");
            var store = new SettingsStore(path);
            var field = typeof(SettingsStore).GetField("_lock", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            var lockObj = field!.GetValue(store)!;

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
            Assert.True(held.Wait(TimeSpan.FromSeconds(5)), "未能占住 SettingsStore 专用锁");

            var update = Task.Run(() => store.Update(s => { s.ApiPort = 17999; return true; }));
            Assert.False(WaitCompleted(update, 200), "Update/Save 未在设置专用锁内串行化");

            release.Set();
            Assert.True(WaitCompleted(update, 5000), "释放锁后 Update 应尽快完成");
            Assert.True(WaitCompleted(holder, 5000));

            Assert.Equal(17999, new SettingsStore(path).Current.ApiPort);
            Assert.Empty(Directory.GetFiles(work, "settings.json.*.tmp"));
        }
        finally
        {
            try { release?.Set(); } catch { }
            WaitQuietly(holder);
            try { release?.Dispose(); } catch { }
            try { Directory.Delete(work, true); } catch { }
        }
    }

    // 通过辅助方法做阻塞等待，避免测试方法直接调用 Task.Wait 触发 xUnit1031 告警
    private static bool WaitCompleted(Task task, int milliseconds) => task.Wait(milliseconds);

    private static void WaitQuietly(Task? task)
    {
        try { task?.Wait(5000); } catch { /* 测试清理阶段忽略 */ }
    }

    // ================= DATA-M7：失败分段任务恢复 / 断点清理 =================

    [Fact]
    public async Task 失败分段任务重启时恢复断点并清除终态标记()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        string parts = Path.Combine(work, "parts");
        Directory.CreateDirectory(dl);
        Directory.CreateDirectory(parts);
        try
        {
            const string gid = "seg-20261221000000001";
            string part = Path.Combine(parts, gid + ".kdpart");
            File.WriteAllBytes(part, new byte[128]);

            var meta = new TaskMeta
            {
                Gid = gid,
                TaskNumber = 20261221000000001,
                Name = "f.bin",
                Urls = new List<string> { "http://example.invalid/f.bin" },
                AddedAt = DateTime.Now.AddMinutes(-5),
                Dir = dl,
                FinishedAt = DateTime.Now.AddMinutes(-1),
                FinalState = "Failed",
                ErrorCode = 8,
                ErrorMessage = "boom",
            };

            await using var manager = new SegmentedTaskManager(dl, 1, null, 3, parts);
            Assert.Equal(1, manager.Restore(new[] { meta }));

            var restored = manager.Get(gid);
            Assert.NotNull(restored);
            Assert.Equal(TaskState.Paused, restored!.State);
            Assert.Null(meta.FinishedAt);
            Assert.Null(meta.FinalState);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 孤儿断点清理覆盖历史终态与跨卷目录()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        string parts = Path.Combine(work, "parts");
        string cross = Path.Combine(dl, SegmentedHttpDownloader.RelocatedPartsDirName);
        Directory.CreateDirectory(parts);
        Directory.CreateDirectory(cross);
        try
        {
            string historyPart = Path.Combine(parts, "seg-history.kdpart");
            string crossPart = Path.Combine(cross, "seg-cross.kdpart");
            string livePart = Path.Combine(parts, "seg-live.kdpart");
            foreach (var f in new[] { historyPart, crossPart, livePart })
                File.WriteAllBytes(f, new byte[16]);
            var old = DateTime.UtcNow.AddDays(-2);
            foreach (var f in new[] { historyPart, crossPart, livePart })
                File.SetLastWriteTimeUtc(f, old);

            var metas = new[]
            {
                new TaskMeta
                {
                    Gid = "seg-history", FinishedAt = DateTime.Now.AddDays(-2),
                    FinalState = "Failed", Dir = dl,
                },
                new TaskMeta { Gid = "seg-live", AddedAt = DateTime.Now.AddHours(-1), Dir = dl },
            };

            await using var manager = new SegmentedTaskManager(dl, 1, null, 3, parts);
            int removed = manager.SweepOrphanParts(metas, TimeSpan.FromHours(1));

            Assert.Equal(2, removed);
            Assert.False(File.Exists(historyPart), "历史终态任务的断点不应永久豁免清理");
            Assert.False(File.Exists(crossPart), "跨卷 .kokona-parts 里的孤儿断点应被扫描清理");
            Assert.True(File.Exists(livePart), "未完成任务断点必须保留");
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 删除历史分段任务清理断点与状态文件()
    {
        string work = TestEnv.NewWorkDir();
        string dl = Path.Combine(work, "dl");
        string parts = Path.Combine(work, "parts");
        Directory.CreateDirectory(dl);
        Directory.CreateDirectory(parts);
        try
        {
            const string gid = "seg-20261220000000009";
            string part = Path.Combine(parts, gid + ".kdpart");
            var store = new TaskStore(Path.Combine(work, "tasks.json"));
            store.AddMeta(gid, new TaskMeta
            {
                Gid = gid,
                TaskNumber = 20261220000000009,
                Name = "f.bin",
                Urls = new List<string> { "https://example.invalid/f.bin" },
                Dir = dl,
                AddedAt = DateTime.Now.AddMinutes(-10),
                FinishedAt = DateTime.Now.AddMinutes(-9),
                FinalState = "Failed",
                TotalLength = 64,
                CompletedLength = 10,
            });
            store.SaveNow();

            var config = new EngineConfig
            {
                Aria2Path = Path.Combine(work, "aria2c-missing.exe"),
                WorkDir = Path.Combine(work, "engine"),
                DefaultDownloadDir = dl,
                SegmentedPartsDir = parts,
                UseSegmentedProtocol = true,
                RpcPort = TestEnv.GetFreePort(),
                RpcSecret = "data-m7-secret",
                BtEnabled = false,
                PollIntervalMs = 200,
            };
            await using var engine = new DownloadEngine(config, store);
            // 引擎构造后再落断点：模拟"历史行还在、断点残留但不在内存池"的场景
            File.WriteAllBytes(part, new byte[64]);
            File.WriteAllText(part + ".state.json", "{}");

            await engine.RemoveAsync(gid);

            Assert.False(File.Exists(part), "删除历史行应清理残留断点");
            Assert.False(File.Exists(part + ".state.json"), "删除历史行应清理残留状态文件");
            Assert.Null(store.GetMeta(gid));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    // ================= DATA-M9：启动失败回滚 / 目录回退 =================

    [Fact]
    public async Task AppHost_API端口被占用时回滚并允许重试()
    {
        string work = TestEnv.NewWorkDir();
        var settings = new SettingsStore(Path.Combine(work, "settings.json"));
        settings.Current.DefaultDownloadDir = Path.Combine(work, "downloads");
        settings.Current.RpcPort = TestEnv.GetFreePort();
        int apiPort = TestEnv.GetFreePort();
        settings.Current.ApiPort = apiPort;
        settings.Current.BtEnabled = false;
        settings.Current.BtTrackersEnabled = false;

        var blocker = new TcpListener(IPAddress.Loopback, apiPort);
        blocker.Start();
        AppHost? host = null;
        try
        {
            host = new AppHost(TestEnv.Aria2Path, settings, null, Path.Combine(work, "data"));
            await Assert.ThrowsAnyAsync<Exception>(() => host.StartAsync());
            Assert.False(host.Api.IsListening);
            Assert.True(host.Engine.IsRunning, "API 启动失败不应回滚已启动的引擎");

            blocker.Stop();
            await host.StartAsync();
            Assert.True(host.Api.IsListening, "回滚后再次 StartAsync 应能成功启动 API");
        }
        finally
        {
            try { blocker.Stop(); } catch { }
            if (host != null) { try { await host.DisposeAsync(); } catch { } }
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public async Task AppHost_默认下载目录不可用时回退可用目录()
    {
        string work = TestEnv.NewWorkDir();
        var settings = new SettingsStore(Path.Combine(work, "settings.json"));
        string blockerFile = Path.Combine(work, "not-a-dir");
        File.WriteAllText(blockerFile, "x");
        string invalidDir = Path.Combine(blockerFile, "sub");
        settings.Current.DefaultDownloadDir = invalidDir;
        settings.Current.RpcPort = TestEnv.GetFreePort();
        settings.Current.ApiPort = TestEnv.GetFreePort();
        settings.Current.BtEnabled = false;
        settings.Current.BtTrackersEnabled = false;

        AppHost? host = null;
        try
        {
            host = new AppHost(TestEnv.Aria2Path, settings, null, Path.Combine(work, "data"));
            await host.StartAsync();

            var dir = settings.Current.DefaultDownloadDir;
            Assert.NotEqual(invalidDir, dir);
            Assert.True(Directory.Exists(dir), $"回退后的默认下载目录应存在: {dir}");
            Assert.Equal(dir, host.Engine.DefaultDownloadDir);
            Assert.True(host.Api.IsListening);
        }
        finally
        {
            if (host != null) { try { await host.DisposeAsync(); } catch { } }
            try { Directory.Delete(work, true); } catch { }
        }
    }

    // ================= DATA-M10：墓碑目录规范化 =================

    [Fact]
    public void 墓碑_目录大小写斜杠尾分隔符差异仍命中()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string session = Path.Combine(work, "aria2.session");
            var store = new TombstoneStore(Path.Combine(work, "tombstones.json"));
            store.Mark(new[] { "http://a.example/x.bin" }, @"C:\Downloads\");

            File.WriteAllText(session, "http://a.example/x.bin\n  dir=c:/downloads\n");
            Assert.Equal(1, store.PurgeSessionFile(session));

            // 重新添加时不同写法的目录也必须撤销墓碑，否则会被永久过滤
            store.Unmark(new[] { "http://a.example/x.bin" }, "c:/DOWNLOADS");
            File.WriteAllText(session, "http://a.example/x.bin\n  dir=C:\\Downloads\\\n");
            Assert.Equal(0, store.PurgeSessionFile(session));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public void 墓碑_会话缺少dir行时按默认目录匹配()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string session = Path.Combine(work, "aria2.session");
            var store = new TombstoneStore(Path.Combine(work, "tombstones.json"));
            store.Mark(new[] { "http://a.example/nodir.bin" }, @"C:\Downloads");

            File.WriteAllText(session, "http://a.example/nodir.bin\n  out=nodir.bin\n");
            Assert.Equal(1, store.PurgeSessionFile(session, null, @"C:\Downloads"));
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    // ================= 发布前收尾回归：设置保存失败回滚 / 读取失败不覆盖 / 旧元数据 null 头 =================

    [Fact]
    public void 设置保存失败回滚内存并标记失败_可原样重试()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string path = Path.Combine(work, "settings.json");
            var store = new SettingsStore(path);
            store.Update(s => { s.ApiPort = 17001; return true; });
            Assert.Equal(17001, store.Current.ApiPort);
            Assert.False(store.LastUpdateFailed);

            int changedEvents = 0;
            store.Changed += (_, _) => changedEvents++;
            File.SetAttributes(path, FileAttributes.ReadOnly);
            try
            {
                store.Update(s => { s.ApiPort = 17002; return true; });
                Assert.True(store.LastUpdateFailed, "写盘失败应标记 LastUpdateFailed");
                Assert.False(string.IsNullOrEmpty(store.LastError));
                Assert.Equal(17001, store.Current.ApiPort); // 内存回滚，避免与磁盘分裂
                Assert.Equal(0, changedEvents);
            }
            finally { File.SetAttributes(path, FileAttributes.Normal); }

            // 恢复可写后原样重试应成功写盘并触发事件
            store.Update(s => { s.ApiPort = 17002; return true; });
            Assert.False(store.LastUpdateFailed);
            Assert.Equal(17002, store.Current.ApiPort);
            Assert.Equal(1, changedEvents);
            Assert.Equal(17002, new SettingsStore(path).Current.ApiPort);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }

    [Fact]
    public async Task 设置读取异常时标记LoadFailed且AppHost启动与退出均不覆盖原文件()
    {
        string work = TestEnv.NewWorkDir();
        var settingsPath = Path.Combine(work, "settings.json");
        string original =
            "{\n  \"ApiPort\": 17999,\n  \"ApiSecret\": \"keep-me-secret\",\n" +
            "  \"DefaultDownloadDir\": \"C:\\\\Users\\\\Public\\\\Downloads\"\n}\n";
        File.WriteAllText(settingsPath, original);
        AppHost? host = null;
        try
        {
            using (var lockStream = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var settings = new SettingsStore(settingsPath);
                Assert.True(settings.LoadFailed);
                Assert.False(string.IsNullOrEmpty(settings.LastError));

                settings.Current.DefaultDownloadDir = Path.Combine(work, "downloads");
                settings.Current.RpcPort = TestEnv.GetFreePort();
                settings.Current.ApiPort = TestEnv.GetFreePort();
                settings.Current.BtEnabled = false;
                settings.Current.BtTrackersEnabled = false;

                host = new AppHost(TestEnv.Aria2Path, settings, null, Path.Combine(work, "data"));
                await host.StartAsync();
                Assert.True(host.Api.IsListening);

                // 退出释放路径也会尝试保存：LoadFailed 时必须同样拒绝写入
                await host.DisposeAsync();
                host = null;
            }
            Assert.Equal(original, File.ReadAllText(settingsPath));
        }
        finally
        {
            if (host != null) { try { await host.DisposeAsync(); } catch { } }
            try { Directory.Delete(work, true); } catch { }
        }
    }

    [Fact]
    public void 任务元数据_Headers含null加载时清洗()
    {
        string work = TestEnv.NewWorkDir();
        try
        {
            string path = Path.Combine(work, "tasks.json");
            File.WriteAllText(path,
                "[{\"Gid\":\"gid-h\",\"Name\":\"h.bin\",\"Urls\":[],\"Headers\":[\"User-Agent: X\",null,\"   \"]}]");

            var store = new TaskStore(path);
            var meta = store.GetMeta("gid-h");
            Assert.NotNull(meta);
            Assert.NotNull(meta!.Headers);
            Assert.Single(meta.Headers!);
            Assert.Equal("User-Agent: X", meta.Headers![0]);
        }
        finally { try { Directory.Delete(work, true); } catch { } }
    }
}
