using System.Net;
using System.Net.Sockets;
using System.Text;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// PROTO-M5：FTP 多行响应必须跳过中间任意行，直到"同码 + 空格"结束行；中间行里的普通文本
/// 或数字开头的行都不能让解析提前返回，否则握手/登录失败且后续响应错位。
/// </summary>
public sealed class SegmentedFtpMultilineResponseTests
{
    /// <summary>按脚本回响应的最小 FTP 服务器：只接受一条控制连接，应答握手/登录/SIZE。</summary>
    private sealed class ScriptedFtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string[] _greetingLines;
        private readonly string[] _userResponseLines;
        private readonly CancellationTokenSource _cts = new();

        public ScriptedFtpServer(string[] greetingLines, string[] userResponseLines)
        {
            _greetingLines = greetingLines;
            _userResponseLines = userResponseLines;
            _listener.Start();
            _ = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        private async Task AcceptLoopAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                var stream = client.GetStream();
                var utf8 = new UTF8Encoding(false);
                var reader = new StreamReader(stream, utf8, false, 1024, leaveOpen: true);
                var writer = new StreamWriter(stream, utf8, 1024, leaveOpen: true)
                {
                    NewLine = "\r\n",
                    AutoFlush = true,
                };

                foreach (string line in _greetingLines) await writer.WriteLineAsync(line);

                while (await reader.ReadLineAsync() is { } line)
                {
                    string cmd = line.Split(' ', 2)[0].ToUpperInvariant();
                    switch (cmd)
                    {
                        case "USER":
                            foreach (string l in _userResponseLines) await writer.WriteLineAsync(l);
                            break;
                        case "PASS": await writer.WriteLineAsync("230 logged in"); break;
                        case "OPTS": await writer.WriteLineAsync("200 utf8 on"); break;
                        case "TYPE": await writer.WriteLineAsync("200 type set"); break;
                        case "SIZE": await writer.WriteLineAsync("213 77"); break;
                        default: await writer.WriteLineAsync("502 not implemented"); break;
                    }
                }
            }
            catch { /* 客户端关闭连接是常态 */ }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
        }
    }

    [Fact]
    public async Task ConnectAsync_MultilineGreetingWithPlainTextMiddleLine_HandshakeAndCommandsSucceed()
    {
        using var server = new ScriptedFtpServer(
            new[] { "220-Welcome to test FTP", "This is a plain text middle line", "220 Ready" },
            new[] { "331 need password" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var conn = await FtpConnection.ConnectAsync(new Uri($"ftp://127.0.0.1:{server.Port}/file.bin"), cts.Token);

        Assert.Equal(77L, await conn.SizeAsync("/file.bin", cts.Token));
    }

    [Fact]
    public async Task ConnectAsync_MultilineUserReplyWithNumericMiddleLine_DoesNotEndEarlyOrDesync()
    {
        using var server = new ScriptedFtpServer(
            new[] { "220 ready" },
            new[] { "331-Need password", "150 bogus middle line", "331 please continue" });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var conn = await FtpConnection.ConnectAsync(new Uri($"ftp://127.0.0.1:{server.Port}/file.bin"), cts.Token);

        Assert.Equal(77L, await conn.SizeAsync("/file.bin", cts.Token));
    }
}
