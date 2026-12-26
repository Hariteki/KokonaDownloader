using System.Collections.Concurrent;
using System.Net;
using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// ENG-M1 残留边界回归：续传前 0-0 Range 探测遇到非典型响应时不能误判"远端已变化"。
/// - 探测被 302 重定向到登录页（200 text/html，长度与文件不同、无校验器）时不能丢弃断点；
/// - 探测返回 200（忽略 Range）但缺校验器时，不能仅因"新响应缺校验器"就丢弃断点；
/// - 200 非 HTML 显式返回不同校验器 / 长度不同，以及有效 206 缺校验器，仍应判远端已变化。
/// </summary>
public sealed class EngM1ProbeBoundaryTests
{
    private const string LoginHtml = "<html><body>please login</body></html>";

    private enum ProbeMode
    {
        /// <summary>0-0 探测与普通数据请求一样按 Range 返回 206。</summary>
        Normal,
        /// <summary>0-0 探测 302 到 /login，最终 200 text/html 登录页（长度与文件不同、无校验器）。</summary>
        RedirectToLoginHtml,
        /// <summary>0-0 探测返回 200 非 HTML、与文件同长度、不带任何校验器。</summary>
        Ok200NoValidators,
        /// <summary>0-0 探测返回 200 非 HTML、与文件同长度、显式带 ETag。</summary>
        Ok200WithEtag,
    }

    private static byte[] Payload(int size, int seed)
    {
        var buf = new byte[size];
        new Random(seed).NextBytes(buf);
        return buf;
    }

    private static SegmentedDownloadOptions Options(ProbeServer server, string dl, string parts, string key) => new()
    {
        Url = server.Url("v.bin"),
        Directory = dl,
        FileName = "f.bin",
        PartsDirectory = parts,
        PartKey = key,
        MaxConnections = 1,
        MaxRetries = 12,
    };

    /// <summary>下一小段就取消，制造可续传断点。</summary>
    private static async Task PartialDownloadAsync(SegmentedDownloadOptions opts, long stopAt)
    {
        await using var d = new SegmentedHttpDownloader();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var running = d.DownloadAsync(opts, p => { if (p.CompletedLength > stopAt) cts.Cancel(); }, cts.Token);
        try { await running; } catch (OperationCanceledException) { }
    }

    // ---------- 302 → 登录页 200 HTML：探测不可信，保留断点续传 ----------

    [Fact]
    public async Task ProbeRedirectedToLoginHtml_DoesNotDiscardBreakpoint()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var content = Payload(512 * 1024, 101);
        using var server = new ProbeServer(chunkBytes: 8 * 1024, chunkDelayMs: 15);
        server.Configure(content, "\"v1\"", ProbeMode.Normal);

        try
        {
            var opts = Options(server, dl, parts, "engm1-login-1");
            await PartialDownloadAsync(opts, 128 * 1024);

            string partPath = Path.Combine(parts, "engm1-login-1.kdpart");
            Assert.True(File.Exists(partPath + ".state.json"), "未生成断点状态文件");
            Assert.True(new FileInfo(partPath).Length > 0, "断点文件为空");

            int plainBefore = server.PlainRequestCount;
            // 续传时的 0-0 探测被 302 到登录页：200 HTML，长度与文件不同、无校验器
            server.Configure(content, "\"v1\"", ProbeMode.RedirectToLoginHtml);

            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(dl, "f.bin")));
            // 保留断点：续传不退回裸 GET 整份重下
            Assert.Equal(plainBefore, server.PlainRequestCount);
            var dataRanges = server.DataRanges;
            Assert.NotEmpty(dataRanges);
            Assert.All(dataRanges, r => Assert.True(r.From > 0, $"续传数据 Range 起点为 0：{r.From}-{r.To}"));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- 200 探测缺少校验器（原状态有 ETag）：不单独判远端变化 ----------

    [Fact]
    public async Task Probe200WithoutValidators_WithExistingEtag_DoesNotDiscardBreakpoint()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var content = Payload(512 * 1024, 102);
        using var server = new ProbeServer(chunkBytes: 8 * 1024, chunkDelayMs: 15);
        server.Configure(content, "\"v1\"", ProbeMode.Normal);

        try
        {
            var opts = Options(server, dl, parts, "engm1-200noval-1");
            await PartialDownloadAsync(opts, 128 * 1024);

            int plainBefore = server.PlainRequestCount;
            // 0-0 探测返回 200 非 HTML、同长度、无 ETag/Last-Modified；数据 Range 仍正常 206 + ETag v1
            server.Configure(content, "\"v1\"", ProbeMode.Ok200NoValidators);

            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(dl, "f.bin")));
            Assert.Equal(plainBefore, server.PlainRequestCount);
            var dataRanges = server.DataRanges;
            Assert.NotEmpty(dataRanges);
            Assert.All(dataRanges, r => Assert.True(r.From > 0, $"续传数据 Range 起点为 0：{r.From}-{r.To}"));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- 既有保护：200 非 HTML 显式返回不同 ETag 仍应判远端变化并重下 ----------

    [Fact]
    public async Task Probe200NonHtml_WithDifferentExplicitEtag_StillRestarts()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);

        var oldContent = Payload(512 * 1024, 103);
        var newContent = Payload(512 * 1024, 104);   // 同长度、不同内容
        using var server = new ProbeServer(chunkBytes: 8 * 1024, chunkDelayMs: 15);
        server.Configure(oldContent, "\"v1\"", ProbeMode.Normal);

        try
        {
            var opts = Options(server, dl, parts, "engm1-etag-change-1");
            await PartialDownloadAsync(opts, 128 * 1024);

            int plainBefore = server.PlainRequestCount;
            // 远端换成同长度新内容、ETag v2；0-0 探测返回 200 非 HTML 且显式带 ETag v2
            server.Configure(newContent, "\"v2\"", ProbeMode.Ok200WithEtag);

            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal(newContent, await File.ReadAllBytesAsync(Path.Combine(dl, "f.bin")));
            Assert.True(server.PlainRequestCount > plainBefore, "显式 ETag 变化应清空断点并整份重下新内容");
            Assert.Empty(server.DataRanges);
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ---------- 判定矩阵：200 探测与有效 206 的差异 ----------

    [Fact]
    public void ValidatorsChanged_200VsValid206_Matrix()
    {
        var etagState = new SegmentedStateFile { TotalLength = 1000, ETag = "\"v1\"" };
        var lmState = new SegmentedStateFile { TotalLength = 1000, LastModified = "Mon, 01 Jan 2024 00:00:00 GMT" };

        // 200 非 HTML（RangeVerified=false）缺校验器 / 校验器一致：不单独判变化
        Assert.False(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(true, null, null, 1000, RangeVerified: false)));
        Assert.False(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(true, "\"v1\"", null, 1000, RangeVerified: false)));
        Assert.False(SegmentedHttpDownloader.ValidatorsChanged(lmState,
            new SegmentedHttpDownloader.ProbeResult(true, null, null, 1000, RangeVerified: false)));

        // 200 非 HTML 显式校验器不同 / 长度不同：仍判变化（P0 原有防护）
        Assert.True(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(true, "\"v2\"", null, 1000, RangeVerified: false)));
        Assert.True(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(true, "\"v1\"", null, 999, RangeVerified: false)));
        Assert.True(SegmentedHttpDownloader.ValidatorsChanged(lmState,
            new SegmentedHttpDownloader.ProbeResult(true, null, "Tue, 02 Jan 2024 00:00:00 GMT", 1000, RangeVerified: false)));

        // 有效 206（RangeVerified=true）缺校验器：仍判变化；校验器一致不判
        Assert.True(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(true, null, null, 1000, RangeVerified: true)));
        Assert.False(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(true, "\"v1\"", null, 1000, RangeVerified: true)));
        Assert.True(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(true, "\"v1\"", null, 1001, RangeVerified: true)));

        // 探测未采信（Ok=false，含 200 HTML 疑似登录/错误页）：一律不据此判远端变化
        Assert.False(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(false, "\"v2\"", null, -1, RangeVerified: false)));
        Assert.False(SegmentedHttpDownloader.ValidatorsChanged(etagState,
            new SegmentedHttpDownloader.ProbeResult(false, null, null, -1, RangeVerified: false)));
    }

    /// <summary>测试专用本地服务器：可按 0-0 探测请求切换响应形态，其余请求正常支持 Range。</summary>
    private sealed class ProbeServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly object _gate = new();
        private readonly int _chunkBytes;
        private readonly int _chunkDelayMs;
        private readonly int _port;
        private byte[] _content = Array.Empty<byte>();
        private string? _etag;
        private ProbeMode _mode = ProbeMode.Normal;
        private int _plainCount;
        private readonly ConcurrentQueue<(long From, long To)> _dataRanges = new();

        public ProbeServer(int chunkBytes, int chunkDelayMs)
        {
            _chunkBytes = chunkBytes;
            _chunkDelayMs = chunkDelayMs;
            _port = TestEnv.GetFreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{_port}/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string Url(string path) => $"http://127.0.0.1:{_port}/{path.TrimStart('/')}";
        public int PlainRequestCount => Volatile.Read(ref _plainCount);
        public IReadOnlyList<(long From, long To)> DataRanges => _dataRanges.ToArray();

        public void Configure(byte[] content, string? etag, ProbeMode mode)
        {
            lock (_gate)
            {
                _content = content;
                _etag = etag;
                _mode = mode;
            }
        }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            try { await HandleCoreAsync(ctx).ConfigureAwait(false); }
            catch { try { ctx.Response.Abort(); } catch { } }
        }

        private async Task HandleCoreAsync(HttpListenerContext ctx)
        {
            var path = ctx.Request.Url!.AbsolutePath.TrimStart('/');
            if (string.Equals(path, "login", StringComparison.OrdinalIgnoreCase))
            {
                var loginBytes = System.Text.Encoding.UTF8.GetBytes(LoginHtml);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html; charset=utf-8";
                ctx.Response.ContentLength64 = loginBytes.Length;
                await ctx.Response.OutputStream.WriteAsync(loginBytes).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            byte[] content;
            string? etag;
            ProbeMode mode;
            lock (_gate)
            {
                content = _content;
                etag = _etag;
                mode = _mode;
            }

            string? rangeHeader = ctx.Request.Headers["Range"];
            bool askedRange = !string.IsNullOrWhiteSpace(rangeHeader);
            bool isProbe = askedRange
                && string.Equals(rangeHeader!.Trim().Replace(" ", ""), "bytes=0-0", StringComparison.OrdinalIgnoreCase);

            if (isProbe)
            {
                if (mode == ProbeMode.RedirectToLoginHtml)
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = "/login";
                    ctx.Response.Close();
                    return;
                }
                if (mode == ProbeMode.Ok200NoValidators || mode == ProbeMode.Ok200WithEtag)
                {
                    // 忽略 Range 的 200：Content-Length 与文件相同、非 HTML 媒体类型。
                    // Ok200NoValidators 故意不带 ETag/Last-Modified；Ok200WithEtag 显式回当前 ETag。
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentType = "application/octet-stream";
                    ctx.Response.Headers["Accept-Ranges"] = "bytes";
                    if (mode == ProbeMode.Ok200WithEtag && !string.IsNullOrEmpty(etag))
                        ctx.Response.Headers["ETag"] = etag;
                    ctx.Response.ContentLength64 = content.Length;
                    try
                    {
                        await ctx.Response.OutputStream.WriteAsync(content).ConfigureAwait(false);
                        ctx.Response.Close();
                    }
                    catch { try { ctx.Response.Abort(); } catch { } }
                    return;
                }
            }

            ctx.Response.Headers["Accept-Ranges"] = "bytes";
            ctx.Response.ContentType = "application/octet-stream";
            if (!string.IsNullOrEmpty(etag)) ctx.Response.Headers["ETag"] = etag;

            if (!askedRange)
            {
                Interlocked.Increment(ref _plainCount);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = content.Length;
                await WriteRangeAsync(ctx, content, 0, content.Length).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            if (!TryParseRange(rangeHeader, content.Length, out long from, out long to))
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = content.Length;
                await WriteRangeAsync(ctx, content, 0, content.Length).ConfigureAwait(false);
                ctx.Response.Close();
                return;
            }

            if (!isProbe) _dataRanges.Enqueue((from, to));
            long length = to - from + 1;
            ctx.Response.StatusCode = 206;
            ctx.Response.Headers["Content-Range"] = $"bytes {from}-{to}/{content.Length}";
            ctx.Response.ContentLength64 = length;
            await WriteRangeAsync(ctx, content, from, length).ConfigureAwait(false);
            ctx.Response.Close();
        }

        private async Task WriteRangeAsync(HttpListenerContext ctx, byte[] content, long offset, long length)
        {
            if (_chunkBytes <= 0)
            {
                await ctx.Response.OutputStream.WriteAsync(content.AsMemory((int)offset, (int)length)).ConfigureAwait(false);
                return;
            }
            long sent = 0;
            while (sent < length)
            {
                int n = (int)Math.Min(_chunkBytes, length - sent);
                await ctx.Response.OutputStream.WriteAsync(content.AsMemory((int)(offset + sent), n)).ConfigureAwait(false);
                await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
                sent += n;
                if (_chunkDelayMs > 0) await Task.Delay(_chunkDelayMs).ConfigureAwait(false);
            }
        }

        private static bool TryParseRange(string? header, int totalLength, out long from, out long to)
        {
            from = 0;
            to = 0;
            if (string.IsNullOrWhiteSpace(header) || totalLength <= 0) return false;
            var h = header.Trim();
            if (!h.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return false;
            h = h["bytes=".Length..];
            if (h.Contains(',')) return false;
            int dash = h.IndexOf('-');
            if (dash < 0) return false;
            string startText = h[..dash].Trim();
            string endText = h[(dash + 1)..].Trim();
            if (!long.TryParse(startText, out from) || from < 0 || from >= totalLength) return false;
            if (endText.Length == 0)
            {
                to = totalLength - 1;
                return true;
            }
            if (!long.TryParse(endText, out long parsed)) return false;
            to = Math.Min(parsed, totalLength - 1);
            return to >= from;
        }

        public void Dispose()
        {
            try { _listener.Stop(); _listener.Close(); } catch { }
        }
    }
}
