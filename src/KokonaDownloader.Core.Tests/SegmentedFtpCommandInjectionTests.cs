using System.Net;
using System.Net.Sockets;
using System.Text;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// SEC-M6：FTP 路径与 UserInfo 百分号解码后不得把 CR/LF 等控制字符拼进控制命令，
/// 否则可借 URL 向 FTP 控制连接注入任意命令（如 DELE / SITE CHMOD）。
/// </summary>
public sealed class SegmentedFtpCommandInjectionTests
{
    /// <summary>记录每条原始控制命令的本地 FTP 服务器；只绑回环随机端口。</summary>
    private sealed class RecordingFtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly byte[] _payload;
        private readonly string? _expectedPath;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();
        private readonly List<string> _commands = new();
        private int _active;

        public RecordingFtpServer(byte[] payload, string? expectedPath = null)
        {
            _payload = payload;
            _expectedPath = expectedPath;
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string[] SnapshotCommands()
        {
            lock (_lock) return _commands.ToArray();
        }

        /// <summary>等所有控制连接处理完并关闭，避免客户端断开后还有缓冲命令未记录。</summary>
        public async Task WaitIdleAsync(TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                lock (_lock) { if (_active == 0) return; }
                await Task.Delay(20);
            }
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
            lock (_lock) _active++;
            TcpListener? dataListener = null;
            try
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

                long restOffset = 0;
                await writer.WriteLineAsync("220 RecordingFTP ready");

                while (await reader.ReadLineAsync() is { } line)
                {
                    lock (_lock) _commands.Add(line);
                    int sp = line.IndexOf(' ');
                    string cmd = (sp < 0 ? line : line[..sp]).ToUpperInvariant();
                    string arg = sp < 0 ? "" : line[(sp + 1)..];

                    switch (cmd)
                    {
                        case "USER": await writer.WriteLineAsync("331 need password"); break;
                        case "PASS": await writer.WriteLineAsync("230 logged in"); break;
                        case "OPTS": await writer.WriteLineAsync("200 utf8 on"); break;
                        case "TYPE": await writer.WriteLineAsync("200 type set"); break;
                        case "SIZE":
                            await writer.WriteLineAsync(_expectedPath is not null && arg == _expectedPath
                                ? $"213 {_payload.Length}"
                                : "550 no such file");
                            break;
                        case "EPSV":
                            dataListener?.Stop();
                            dataListener = new TcpListener(IPAddress.Loopback, 0);
                            dataListener.Start();
                            int epsvPort = ((IPEndPoint)dataListener.LocalEndpoint).Port;
                            await writer.WriteLineAsync($"229 Entering Extended Passive Mode (|||{epsvPort}|)");
                            break;
                        case "PASV":
                            dataListener?.Stop();
                            dataListener = new TcpListener(IPAddress.Loopback, 0);
                            dataListener.Start();
                            var ep = (IPEndPoint)dataListener.LocalEndpoint;
                            await writer.WriteLineAsync(
                                $"227 Entering Passive Mode (127,0,0,1,{ep.Port / 256},{ep.Port % 256})");
                            break;
                        case "REST":
                            restOffset = long.TryParse(arg.Trim(), out var off) ? off : 0;
                            await writer.WriteLineAsync("350 restarting at " + restOffset);
                            break;
                        case "RETR":
                            if (_expectedPath is not null && arg != _expectedPath)
                            {
                                await writer.WriteLineAsync("550 no such file");
                                break;
                            }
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
            finally
            {
                dataListener?.Stop();
                lock (_lock) _active--;
            }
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
                        await s.WriteAsync(_payload.AsMemory((int)pos), _cts.Token);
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

    [Fact]
    public async Task FTP路径百分号编码换行不能注入控制命令()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        // 修复前 remotePath 会解码成 "/dir/a\r\nDELE important"，SIZE 会拆成两条命令
        using var server = new RecordingFtpServer(new byte[1024], expectedPath: "/dir/a");
        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = $"ftp://127.0.0.1:{server.Port}/dir/a%0D%0ADELE%20important",
                Directory = dl,
                FileName = "a.bin",
                PartsDirectory = parts,
                PartKey = "seg-ftp-inject-path",
                MaxConnections = 1,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Exception? error = null;
            SegmentedProgress? result = null;
            try { result = await downloader.DownloadAsync(opts, null, cts.Token); }
            catch (Exception ex) { error = ex; }

            await server.WaitIdleAsync(TimeSpan.FromSeconds(3));
            var commands = server.SnapshotCommands();
            string detail = $"error={error?.Message ?? "无"}，result={result?.State.ToString() ?? "无"}，"
                + $"服务器收到命令: {string.Join(" | ", commands)}";
            Assert.True(error is FtpException, $"含控制字符的 FTP 路径应在发命令前被拒绝；{detail}");
            Assert.True(error!.Message.Contains("非法") && error.Message.Contains("控制字符"),
                $"错误信息应说明非法控制字符；{detail}");
            Assert.DoesNotContain(commands,
                line => line.StartsWith("DELE", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task FTP用户名密码百分号编码换行不能注入控制命令()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        // 修复前 uri.UserInfo 解码成 "user\r\nSITE CHMOD 777 x:pass"，USER 命令后会被注入 SITE
        using var server = new RecordingFtpServer(new byte[1024], expectedPath: "/expected.bin");
        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = $"ftp://user%0D%0ASITE%20CHMOD%20777%20x:pass@127.0.0.1:{server.Port}/file.bin",
                Directory = dl,
                FileName = "file.bin",
                PartsDirectory = parts,
                PartKey = "seg-ftp-inject-user",
                MaxConnections = 1,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Exception? error = null;
            SegmentedProgress? result = null;
            try { result = await downloader.DownloadAsync(opts, null, cts.Token); }
            catch (Exception ex) { error = ex; }

            await server.WaitIdleAsync(TimeSpan.FromSeconds(3));
            var commands = server.SnapshotCommands();
            string detail = $"error={error?.Message ?? "无"}，result={result?.State.ToString() ?? "无"}，"
                + $"服务器收到命令: {string.Join(" | ", commands)}";
            Assert.True(error is FtpException, $"含控制字符的 FTP 用户名应在登录前被拒绝；{detail}");
            Assert.True(error!.Message.Contains("控制字符"),
                $"错误信息应说明非法控制字符；{detail}");
            Assert.DoesNotContain(commands,
                line => line.StartsWith("SITE", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(commands,
                line => line.StartsWith("USER", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task FtpConnection发送前拒绝含控制字符的命令()
    {
        using var server = new RecordingFtpServer(new byte[64], expectedPath: "/ok.bin");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var conn = await FtpConnection.ConnectAsync(
            new Uri($"ftp://127.0.0.1:{server.Port}/ok.bin"), cts.Token);

        // 出口兜底：即使调用方传入未过滤路径，也不得把换行后的 DELE 写到控制连接
        Exception? error = null;
        try { await conn.SizeAsync("/ok.bin\r\nDELE important", cts.Token); }
        catch (Exception ex) { error = ex; }

        conn.Dispose();
        await server.WaitIdleAsync(TimeSpan.FromSeconds(3));
        var commands = server.SnapshotCommands();
        string detail = $"error={error?.Message ?? "无"}，服务器收到命令: {string.Join(" | ", commands)}";
        Assert.True(error is FtpException, $"含控制字符的 FTP 命令应在写流前被拒绝；{detail}");
        Assert.True(error!.Message.Contains("控制字符"), $"错误信息应说明非法控制字符；{detail}");
        Assert.DoesNotContain(commands,
            line => line.StartsWith("DELE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task 普通中文与空格及百分号2F路径仍可正常下载()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(32 * 1024);
        const string remotePath = "/目录/a b%2Fc.bin";
        using var server = new RecordingFtpServer(payload, expectedPath: remotePath);
        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = $"ftp://127.0.0.1:{server.Port}/%E7%9B%AE%E5%BD%95/a%20b%2Fc.bin",
                Directory = dl,
                FileName = "c.bin",
                PartsDirectory = parts,
                PartKey = "seg-ftp-normal-encoding",
                MaxConnections = 1,
                MinSplitSize = 64 * 1024,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "c.bin")));
            var commands = server.SnapshotCommands();
            Assert.Contains($"SIZE {remotePath}", commands);
            Assert.Contains($"RETR {remotePath}", commands);
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData("\0")]
    [InlineData("\u0001")]
    [InlineData("\u007F")]
    [InlineData("/dir/a\r\nDELE important")]
    public void ContainsControlChar_RejectsControlCharacters(string value)
    {
        Assert.True(FtpConnection.ContainsControlChar(value));
    }

    [Theory]
    [InlineData("/中文 文件/数据.bin")]
    [InlineData("/dir/a b%2Fc.bin")]
    [InlineData("user@example.com")]
    [InlineData("p:ss")]
    [InlineData("file.zip;type=i")]
    [InlineData("")]
    public void ContainsControlChar_AllowsNormalText(string value)
    {
        Assert.False(FtpConnection.ContainsControlChar(value));
    }
}
