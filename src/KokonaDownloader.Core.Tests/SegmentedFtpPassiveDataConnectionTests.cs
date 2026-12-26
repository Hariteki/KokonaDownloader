using System.Net;
using System.Net.Sockets;
using System.Text;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// PROTO-M6：FTP 数据连接先试 EPSV（IPv4/IPv6 通用），失败再退回 PASV；
/// PASV 里的 host 在 NAT 后常不可路由，应忽略并使用控制连接对端地址；
/// 端口畸形或越界统一抛 FtpException。
/// </summary>
public sealed class SegmentedFtpPassiveDataConnectionTests
{
    /// <summary>可配置 EPSV/PASV 的最小 FTP 服务器，数据监听始终绑在回环地址。</summary>
    private sealed class PassiveFtpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly byte[] _payload;
        private readonly bool _supportEpsv;
        private readonly string _pasvHost;
        private readonly IPAddress _dataAddress;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();
        private readonly List<string> _commands = new();

        public PassiveFtpServer(byte[] payload, bool supportEpsv, string pasvHost, bool ipv6 = false)
        {
            _payload = payload;
            _supportEpsv = supportEpsv;
            _pasvHost = pasvHost;
            _dataAddress = ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
            _listener = new TcpListener(_dataAddress, 0);
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string[] SnapshotCommands()
        {
            lock (_lock) return _commands.ToArray();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }
                _ = Task.Run(() => HandleControlAsync(client));
            }
        }

        private async Task HandleControlAsync(TcpClient control)
        {
            using var _ = control;
            var stream = control.GetStream();
            var utf8 = new UTF8Encoding(false);
            var reader = new StreamReader(stream, utf8, false, 1024, leaveOpen: true);
            var writer = new StreamWriter(stream, utf8, 1024, leaveOpen: true)
            {
                NewLine = "\r\n",
                AutoFlush = true,
            };

            TcpListener? dataListener = null;
            long restOffset = 0;

            await writer.WriteLineAsync("220 PassiveFTP ready");

            try
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    int sp = line.IndexOf(' ');
                    string cmd = (sp < 0 ? line : line[..sp]).ToUpperInvariant();
                    string arg = sp < 0 ? "" : line[(sp + 1)..];
                    lock (_lock) _commands.Add(cmd);

                    switch (cmd)
                    {
                        case "USER": await writer.WriteLineAsync("331 need password"); break;
                        case "PASS": await writer.WriteLineAsync("230 logged in"); break;
                        case "OPTS": await writer.WriteLineAsync("200 utf8 on"); break;
                        case "TYPE": await writer.WriteLineAsync("200 type set"); break;
                        case "SIZE": await writer.WriteLineAsync($"213 {_payload.Length}"); break;
                        case "EPSV":
                            if (!_supportEpsv) { await writer.WriteLineAsync("500 EPSV not understood"); break; }
                            dataListener?.Stop();
                            dataListener = new TcpListener(_dataAddress, 0);
                            dataListener.Start();
                            int epsvPort = ((IPEndPoint)dataListener.LocalEndpoint).Port;
                            await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{epsvPort}|)");
                            break;
                        case "PASV":
                            dataListener?.Stop();
                            dataListener = new TcpListener(_dataAddress, 0);
                            dataListener.Start();
                            var ep = (IPEndPoint)dataListener.LocalEndpoint;
                            await writer.WriteLineAsync(
                                $"227 Entering Passive Mode ({_pasvHost},{ep.Port / 256},{ep.Port % 256})");
                            break;
                        case "REST":
                            restOffset = long.TryParse(arg.Trim(), out var off) ? off : 0;
                            await writer.WriteLineAsync("350 restarting at " + restOffset);
                            break;
                        case "RETR":
                            if (dataListener is null) { await writer.WriteLineAsync("425 no passive listener"); break; }
                            await writer.WriteLineAsync("150 opening data connection");
                            await SendDataAsync(dataListener, restOffset);
                            await writer.WriteLineAsync("226 transfer complete");
                            restOffset = 0;
                            break;
                        case "QUIT":
                            await writer.WriteLineAsync("221 bye");
                            return;
                        default:
                            await writer.WriteLineAsync("502 not implemented");
                            break;
                    }
                }
            }
            catch { /* 客户端提前断开是常态 */ }
            finally { dataListener?.Stop(); }
        }

        private async Task SendDataAsync(TcpListener listener, long offset)
        {
            TcpClient data;
            try { data = await listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }

            try
            {
                using (data)
                {
                    var s = data.GetStream();
                    long pos = Math.Clamp(offset, 0, _payload.Length);
                    if (pos < _payload.Length)
                    {
                        await s.WriteAsync(_payload.AsMemory((int)pos));
                        await s.FlushAsync(_cts.Token);
                    }
                }
            }
            catch { /* 客户端读够就断开 */ }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }
    }

    private static byte[] Payload(int size)
    {
        var buf = new byte[size];
        new Random(4242).NextBytes(buf);
        return buf;
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    [Fact]
    public async Task OpenReadAsync_PrefersEpsv_WhenServerSupportsIt()
    {
        var payload = Payload(32 * 1024);
        using var server = new PassiveFtpServer(payload, supportEpsv: true, pasvHost: "192,0,2,1");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var conn = await FtpConnection.ConnectAsync(new Uri($"ftp://127.0.0.1:{server.Port}/file.bin"), cts.Token);
        await using var stream = await conn.OpenReadAsync("/file.bin", 0, cts.Token);
        byte[] data = await ReadAllAsync(stream, cts.Token);

        Assert.Equal(payload, data);
        Assert.Contains("EPSV", server.SnapshotCommands());
        Assert.DoesNotContain("PASV", server.SnapshotCommands());
    }

    [Fact]
    public async Task OpenReadAsync_PasvUnroutableHost_FallsBackToControlAddress()
    {
        // EPSV 不支持 → 退回 PASV；PASV 返回 TEST-NET 不可路由地址（NAT 后常见），真实数据监听在回环
        var payload = Payload(32 * 1024);
        using var server = new PassiveFtpServer(payload, supportEpsv: false, pasvHost: "192,0,2,1");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var conn = await FtpConnection.ConnectAsync(new Uri($"ftp://127.0.0.1:{server.Port}/file.bin"), cts.Token);
        await using var stream = await conn.OpenReadAsync("/file.bin", 0, cts.Token);
        byte[] data = await ReadAllAsync(stream, cts.Token);

        Assert.Equal(payload, data);
        Assert.Contains("EPSV", server.SnapshotCommands());
        Assert.Contains("PASV", server.SnapshotCommands());
    }

    [Fact]
    public async Task OpenReadAsync_IPv6ControlConnection_UsesEpsvOnSameAddress()
    {
        var payload = Payload(32 * 1024);
        using var server = new PassiveFtpServer(payload, supportEpsv: true, pasvHost: "127,0,0,1", ipv6: true);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var conn = await FtpConnection.ConnectAsync(new Uri($"ftp://[::1]:{server.Port}/file.bin"), cts.Token);
        await using var stream = await conn.OpenReadAsync("/file.bin", 0, cts.Token);
        byte[] data = await ReadAllAsync(stream, cts.Token);

        Assert.Equal(payload, data);
        Assert.Contains("EPSV", server.SnapshotCommands());
    }

    [Theory]
    [InlineData("Entering Passive Mode (127,0,0,1,0,0)")]
    [InlineData("Entering Passive Mode (127,0,0,1,300,1)")]
    [InlineData("Entering Passive Mode (127,0,0,1,1,300)")]
    [InlineData("Entering Passive Mode (127,0,0,1,-1,80)")]
    [InlineData("Entering Passive Mode (127,0,0,1,abc,80)")]
    [InlineData("Entering Passive Mode (127,0,0,1,999999999999,80)")]
    public void ParsePasv_InvalidPort_ThrowsFtpException(string text)
    {
        Assert.Throws<FtpException>(() => FtpConnection.ParsePasv(text));
    }
}
