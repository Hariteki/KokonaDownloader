using System.Net;
using System.Net.Sockets;
using System.Text;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// FTP 分段验收。以前这条只能靠外部 pyftpdlib，回环太快抓不到分段，等于没测。
/// 这里用**进程内** FTP 服务器（支持 REST + 限速 + 并发计数），可以确定性地证明
/// "FTP 确实开了多条连接、各自从不同偏移开始取"。
/// </summary>
public sealed class SegmentedFtpDownloaderTests
{
    /// <summary>最小 FTP 服务器：USER/PASS/TYPE/SIZE/PASV/REST/RETR，数据按块慢速下发。</summary>
    private sealed class MiniFtpServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly byte[] _payload;
        private readonly int _chunkBytes;
        private readonly int _chunkDelayMs;
        private readonly string? _expectedPath;
        private readonly CancellationTokenSource _cts = new();
        private readonly object _lock = new();

        public readonly List<long> RestOffsets = new();
        private readonly List<string> _sizePaths = new();
        private readonly List<string> _retrPaths = new();
        public int MaxConcurrentRetr;
        private int _activeRetr;

        public MiniFtpServer(byte[] payload, int chunkBytes = 8 * 1024, int chunkDelayMs = 40,
            string? expectedPath = null)
        {
            _payload = payload;
            _chunkBytes = chunkBytes;
            _chunkDelayMs = chunkDelayMs;
            _expectedPath = expectedPath;
            _listener.Start();
            _ = AcceptLoopAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public string Url(string name) => $"ftp://127.0.0.1:{Port}/{name}";

        public long[] SnapshotRestOffsets()
        {
            lock (_lock) return RestOffsets.ToArray();
        }

        public string[] SnapshotSizePaths()
        {
            lock (_lock) return _sizePaths.ToArray();
        }

        public string[] SnapshotRetrPaths()
        {
            lock (_lock) return _retrPaths.ToArray();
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
            var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            var writer = new StreamWriter(stream, Encoding.ASCII, 1024, leaveOpen: true)
            {
                NewLine = "\r\n",
                AutoFlush = true,
            };

            TcpListener? dataListener = null;
            long restOffset = 0;

            await writer.WriteLineAsync("220 MiniFTP ready");

            try
            {
                while (await reader.ReadLineAsync() is { } line)
                {
                    int sp = line.IndexOf(' ');
                    string cmd = (sp < 0 ? line : line[..sp]).ToUpperInvariant();
                    string arg = sp < 0 ? "" : line[(sp + 1)..];

                    switch (cmd)
                    {
                        case "USER": await writer.WriteLineAsync("331 need password"); break;
                        case "PASS": await writer.WriteLineAsync("230 logged in"); break;
                        case "TYPE": await writer.WriteLineAsync("200 type set"); break;
                        case "SIZE":
                            lock (_lock) _sizePaths.Add(arg);
                            if (_expectedPath is not null && !string.Equals(arg, _expectedPath, StringComparison.Ordinal))
                            {
                                await writer.WriteLineAsync("550 file not found");
                                break;
                            }
                            await writer.WriteLineAsync($"213 {_payload.Length}");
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
                            lock (_lock) RestOffsets.Add(restOffset);
                            await writer.WriteLineAsync("350 restarting at " + restOffset);
                            break;
                        case "RETR":
                            lock (_lock) _retrPaths.Add(arg);
                            if (_expectedPath is not null && !string.Equals(arg, _expectedPath, StringComparison.Ordinal))
                            {
                                await writer.WriteLineAsync("550 file not found");
                                break;
                            }
                            if (dataListener is null) { await writer.WriteLineAsync("425 no PASV"); break; }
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

            lock (_lock)
            {
                _activeRetr++;
                if (_activeRetr > MaxConcurrentRetr) MaxConcurrentRetr = _activeRetr;
            }
            try
            {
                using (data)
                {
                    var s = data.GetStream();
                    long pos = Math.Clamp(offset, 0, _payload.Length);
                    while (pos < _payload.Length)
                    {
                        int n = (int)Math.Min(_chunkBytes, _payload.Length - pos);
                        await s.WriteAsync(_payload.AsMemory((int)pos, n), _cts.Token);
                        await s.FlushAsync(_cts.Token);
                        pos += n;
                        if (_chunkDelayMs > 0) await Task.Delay(_chunkDelayMs, _cts.Token);
                    }
                }
            }
            catch { /* 客户端读够本段就断开，服务器会收到 RST */ }
            finally
            {
                lock (_lock) _activeRetr--;
            }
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
    public async Task FtpDownload_SplitsIntoMultipleConnections_AndIsByteExact()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(2 * 1024 * 1024);
        using var server = new MiniFtpServer(payload);

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("file.bin"),
                Directory = dl,
                FileName = "file.bin",
                PartsDirectory = parts,
                PartKey = "seg-ftp1",
                MaxConnections = 4,
                MinSplitSize = 64 * 1024,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "file.bin")));

            // 真·分段：至少两条数据连接同时开着
            Assert.True(server.MaxConcurrentRetr >= 2,
                $"并发数据连接峰值 {server.MaxConcurrentRetr}，FTP 分段没生效");

            // 且各自从不同偏移开始取（REST 0 是首段，不算）
            var offsets = server.RestOffsets.Where(o => o > 0).Distinct().OrderBy(o => o).ToList();
            Assert.True(offsets.Count >= 2,
                $"只出现了 {offsets.Count} 个非零 REST 偏移，说明只有一条连接在搬数据");
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task FtpPauseThenResume_CompletesByteExact()
    {
        // 审计 P0 PROTO-C1：恢复/续传路径以前统一走 HTTP Range（SocketsHttpHandler 对 ftp://
        // 必然失败），FTP 暂停→继续/重启恢复完全不可用；修复后按协议分流到 RunFtpResumeAsync。
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(512 * 1024);
        using var server = new MiniFtpServer(payload, chunkBytes: 8 * 1024, chunkDelayMs: 20);

        try
        {
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("resume.bin"),
                Directory = dl,
                FileName = "resume.bin",
                PartsDirectory = parts,
                PartKey = "seg-ftp-resume",
                MaxConnections = 2,
                MinSplitSize = 64 * 1024,
            };

            // 下一小段就取消，制造可续传的 FTP 断点
            await using (var d = new SegmentedHttpDownloader())
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var running = d.DownloadAsync(opts,
                    p => { if (p.CompletedLength > 96 * 1024) cts.Cancel(); }, cts.Token);
                try { await running; } catch (OperationCanceledException) { }
            }
            Assert.True(File.Exists(Path.Combine(parts, "seg-ftp-resume.kdpart")));
            int offsetsBefore = server.SnapshotRestOffsets().Length;

            await using var resume = new SegmentedHttpDownloader();
            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var result = await resume.DownloadAsync(opts, null, cts2.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "resume.bin")));
            var resumedOffsets = server.SnapshotRestOffsets().Skip(offsetsBefore).Where(o => o > 0).ToArray();
            Assert.NotEmpty(resumedOffsets);   // 续传确实从断点偏移 REST 继续，而不是从头下
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public void ParsePasv_ParsesHostAndPort()
    {
        var (host, port) = FtpConnection.ParsePasv("Entering Passive Mode (127,0,0,1,195,80)");
        Assert.Equal("127.0.0.1", host);
        Assert.Equal(195 * 256 + 80, port);
    }

    [Theory]
    [InlineData("ftp://example.com/dir/file.zip;type=i", "file.zip")]
    [InlineData("ftp://example.com/dir/file.zip;type=a", "file.zip")]
    [InlineData("ftp://example.com/dir/file.zip;type=d", "file.zip")]
    [InlineData("ftp://example.com/dir/file.zip;TYPE=I", "file.zip")]
    [InlineData("ftp://example.com/dir/file.zip;Type=a", "file.zip")]
    public void GuessName_StripsFtpTypeSuffix(string url, string expected)
    {
        Assert.Equal(expected, SegmentedHttpDownloader.GuessName(url));
    }

    [Fact]
    public async Task FtpDownload_WithTypeSuffix_RequestsCleanPathAndSavesCleanName()
    {
        // PROTO-M7：FTP URL 的 ;type=i 是 RFC 1738 的传输类型后缀，不是远端文件名的一部分。
        // SIZE/RETR 必须发 /dir/file.zip，落盘名也必须是 file.zip。
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(32 * 1024);
        using var server = new MiniFtpServer(payload, expectedPath: "/dir/file.zip");

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("dir/file.zip;type=i"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-ftp-type",
                MaxConnections = 1,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "file.zip")));
            Assert.Equal(new[] { "/dir/file.zip" }, server.SnapshotSizePaths());
            Assert.Equal(new[] { "/dir/file.zip" }, server.SnapshotRetrPaths());
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task FtpPauseThenResume_WithTypeSuffix_RequestsCleanPath()
    {
        // 续传分支（RunFtpResumeAsync）也必须剥离 ;type=i，否则 RETR 仍带后缀被服务器拒绝。
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(512 * 1024);
        using var server = new MiniFtpServer(payload, chunkBytes: 8 * 1024, chunkDelayMs: 20,
            expectedPath: "/dir/resume.bin");

        try
        {
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("dir/resume.bin;type=i"),
                Directory = dl,
                PartsDirectory = parts,
                PartKey = "seg-ftp-type-resume",
                MaxConnections = 2,
                MinSplitSize = 64 * 1024,
            };

            await using (var d = new SegmentedHttpDownloader())
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var running = d.DownloadAsync(opts,
                    p => { if (p.CompletedLength > 96 * 1024) cts.Cancel(); }, cts.Token);
                try { await running; } catch (OperationCanceledException) { }
            }
            Assert.True(File.Exists(Path.Combine(parts, "seg-ftp-type-resume.kdpart")));

            await using var resume = new SegmentedHttpDownloader();
            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var result = await resume.DownloadAsync(opts, null, cts2.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "resume.bin")));
            Assert.All(server.SnapshotSizePaths(), p => Assert.Equal("/dir/resume.bin", p));
            Assert.All(server.SnapshotRetrPaths(), p => Assert.Equal("/dir/resume.bin", p));
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    [Fact]
    public async Task FtpDownload_WithEncodedSlash_KeepsEscapeInRemotePath()
    {
        // %2F 不能整体解码成路径分隔符：远端路径层级必须保持原样（保留 %2F 转义）。
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var payload = Payload(32 * 1024);
        using var server = new MiniFtpServer(payload, expectedPath: "/dir/a%2Fb.bin");

        try
        {
            await using var downloader = new SegmentedHttpDownloader();
            var opts = new SegmentedDownloadOptions
            {
                Url = server.Url("dir/a%2Fb.bin"),
                Directory = dl,
                FileName = "a.bin",
                PartsDirectory = parts,
                PartKey = "seg-ftp-encoded-slash",
                MaxConnections = 1,
            };

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await downloader.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "a.bin")));
            Assert.Equal(new[] { "/dir/a%2Fb.bin" }, server.SnapshotSizePaths());
            Assert.Equal(new[] { "/dir/a%2Fb.bin" }, server.SnapshotRetrPaths());
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }
}
