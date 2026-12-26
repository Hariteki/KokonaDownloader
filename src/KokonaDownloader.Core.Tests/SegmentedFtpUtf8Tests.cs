using System.Net;
using System.Net.Sockets;
using System.Text;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// PROTO-M4：FTP 控制命令按 UTF-8 发送，且 userinfo 先 URL 解码再登录。
/// </summary>
public sealed class SegmentedFtpUtf8Tests
{
    /// <summary>只接受指定账号和路径的最小 FTP 服务器；命令按 UTF-8 解码。</summary>
    private sealed class StrictFtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly byte[] _payload;
        private readonly string _expectedUser;
        private readonly string _expectedPass;
        private readonly string _expectedPath;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();

        public readonly List<string> RequestedPaths = new();

        public StrictFtpServer(byte[] payload, string expectedPath,
            string expectedUser = "anonymous", string expectedPass = "anonymous@")
        {
            _payload = payload;
            _expectedPath = expectedPath;
            _expectedUser = expectedUser;
            _expectedPass = expectedPass;
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string[] SnapshotRequestedPaths()
        {
            lock (_lock) return RequestedPaths.ToArray();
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
            bool userOk = false;

            await writer.WriteLineAsync("220 StrictFTP ready");

            try
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    int sp = line.IndexOf(' ');
                    string cmd = (sp < 0 ? line : line[..sp]).ToUpperInvariant();
                    string arg = sp < 0 ? "" : line[(sp + 1)..];

                    switch (cmd)
                    {
                        case "USER":
                            userOk = arg == _expectedUser;
                            await writer.WriteLineAsync(userOk ? "331 need password" : "530 bad user");
                            break;
                        case "PASS":
                            if (!userOk || arg != _expectedPass)
                            {
                                await writer.WriteLineAsync("530 bad password");
                                return;
                            }
                            await writer.WriteLineAsync("230 logged in");
                            break;
                        case "OPTS":
                            await writer.WriteLineAsync("200 utf8 on");
                            break;
                        case "TYPE":
                            await writer.WriteLineAsync("200 type set");
                            break;
                        case "SIZE":
                            lock (_lock) RequestedPaths.Add(arg);
                            await writer.WriteLineAsync(arg == _expectedPath
                                ? $"213 {_payload.Length}"
                                : "550 no such file");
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
                            lock (_lock) RequestedPaths.Add(arg);
                            if (dataListener is null) { await writer.WriteLineAsync("425 no PASV"); break; }
                            if (arg != _expectedPath)
                            {
                                await writer.WriteLineAsync("550 no such file");
                                break;
                            }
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

    [Fact]
    public async Task FtpDownload_NonAsciiPath_SendsUtf8PathAndCompletes()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(128 * 1024);
        const string remotePath = "/中文 文件/数据.bin";
        using var server = new StrictFtpServer(payload, remotePath);

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = $"ftp://127.0.0.1:{server.Port}/%E4%B8%AD%E6%96%87%20%E6%96%87%E4%BB%B6/%E6%95%B0%E6%8D%AE.bin",
                Directory = dl,
                FileName = "数据.bin",
                PartsDirectory = parts,
                PartKey = "seg-ftp-utf8-path",
                MaxConnections = 1,
                MinSplitSize = 64 * 1024,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "数据.bin")));
            Assert.All(server.SnapshotRequestedPaths(), p => Assert.Equal(remotePath, p));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task FtpDownload_EscapedCredentials_DecodesUserInfoBeforeLogin()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(64 * 1024);
        using var server = new StrictFtpServer(payload, "/file.bin",
            expectedUser: "user@example.com", expectedPass: "p:ss");

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = $"ftp://user%40example.com:p%3Ass@127.0.0.1:{server.Port}/file.bin",
                Directory = dl,
                FileName = "file.bin",
                PartsDirectory = parts,
                PartKey = "seg-ftp-utf8-auth",
                MaxConnections = 1,
                MinSplitSize = 64 * 1024,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "file.bin")));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }
}
