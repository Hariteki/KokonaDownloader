using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Settings;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// SEC-M5 第一部分回归：API 密钥与 aria2 RPC 密钥必须分离。
/// 修复前 AppHost.BuildEngineConfig 把 ApiSecret 直接复用为 RpcSecret，
/// 而 RpcSecret 会经命令行 --rpc-secret 传给 aria2c，导致 API 密钥暴露在同用户可见的进程命令行中。
/// </summary>
public class SecM5SecretSeparationTests
{
    [Fact]
    public async Task AppHost的aria2Rpc密钥与API密钥分离且每次独立生成()
    {
        var work = TestEnv.NewWorkDir();
        try
        {
            var settings = new SettingsStore(Path.Combine(work, "settings.json"));
            settings.Update(s =>
            {
                s.ApiSecret = "api-secret-should-not-be-rpc";
                s.ApiPort = TestEnv.GetFreePort();
                s.RpcPort = TestEnv.GetFreePort();
                s.DefaultDownloadDir = Path.Combine(work, "dl");
                s.BtEnabled = false;
                s.BtTrackersEnabled = false;
                return true;
            });

            var aria2Dead = Path.Combine(work, "aria2c-不存在.exe");

            string rpc1;
            var host1 = new AppHost(aria2Dead, settings, null, Path.Combine(work, "data1"));
            try
            {
                rpc1 = host1.Engine.Config.RpcSecret;

                // RPC 密钥非空、不等于 API 密钥，且为 32 位十六进制（GenerateSecret：16 字节 hex）
                Assert.NotEqual(settings.Current.ApiSecret, rpc1);
                Assert.False(string.IsNullOrWhiteSpace(rpc1));
                Assert.Equal(32, rpc1.Length);
                Assert.Matches("^[0-9a-f]{32}$", rpc1);

                // aria2c 命令行携带的是独立的 RPC 密钥，绝不含 API 密钥
                var args = Aria2Process.BuildArgs(host1.Engine.Config, "s", "l");
                Assert.Contains($"--rpc-secret={rpc1}", args);
                Assert.DoesNotContain(args, a => a.Contains(settings.Current.ApiSecret, StringComparison.Ordinal));
            }
            finally
            {
                try { await host1.DisposeAsync(); } catch { }
            }

            // 同一 settings 再构造一个 AppHost：每次独立随机生成，不复用持久化设置里的密钥
            var host2 = new AppHost(aria2Dead, settings, null, Path.Combine(work, "data2"));
            try
            {
                var rpc2 = host2.Engine.Config.RpcSecret;
                Assert.NotEqual(settings.Current.ApiSecret, rpc2);
                Assert.NotEqual(rpc1, rpc2);
            }
            finally
            {
                try { await host2.DisposeAsync(); } catch { }
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }
}
