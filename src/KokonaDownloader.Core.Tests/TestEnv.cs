using System.Net;
using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>测试辅助：定位 aria2c.exe、启动本地 HTTP 文件服务器。</summary>
internal static class TestEnv
{
    public static string Aria2Path
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                var candidate = Path.Combine(dir.FullName, "vendor", "aria2", "aria2c.exe");
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            throw new FileNotFoundException("找不到 vendor/aria2/aria2c.exe");
        }
    }

    public static string NewWorkDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kokona_dl_test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>获取一个当前空闲的端口（测试类并行运行时避免随机端口撞车）。</summary>
    public static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>简易本地文件服务器，用于真实下载测试。支持为每个文件附加响应头（如 Content-Disposition），
    /// 以及把某个路径配置成 302 重定向（模拟"编号链接 → 真实文件名"的下载站）。
    /// 支持 HTTP Range（206 Partial Content）——断点续传/多线程分片都依赖它：
    /// 缺少 206 时 aria2 的续传请求会因"服务端返回整文件 200"报 errorCode=8 Invalid range header，
    /// 这也是历史上"暂停与恢复"用例偶发失败（而非产品缺陷）的根因。</summary>
    public sealed class FileServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, (byte[] Content, Dictionary<string, string> Headers, int ChunkBytes, int ChunkDelayMs, bool IgnoreRange, int FailRangeStatus, int StallAfterBytes, bool Chunked, string? ForbidUa, int DropFirstAfterBytes)> _files = new();
        /// <summary>已经触发过"首次请求中途断线"的路径（每个路径只断一次）。</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _droppedOnce = new();

        /// <summary>P0 审计回归用的可选故障注入（不改动默认行为）。</summary>
        private sealed class ExtraBehavior
        {
            public int ContentRangeStartBias;
            public int HeaderDelayMs;
            public int FailProbeStatus;
            public byte[]? IfRangeMismatchContent;
            public string? RangeETag;
            public byte[]? RangeContent;
            public int RangeTransientRemaining;
        }
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ExtraBehavior> _behaviors = new();

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _plainCounts = new();
        /// <summary>不带 Range 的请求次数（C0 裸 GET）；用于断言续传没有退回整份重下。</summary>
        public int PlainRequestCountFor(string path) =>
            _plainCounts.TryGetValue(path.TrimStart('/'), out var n) ? Volatile.Read(ref n) : 0;

        private static bool IsProbeRangeHeader(string? rangeHeader) =>
            string.Equals(rangeHeader?.Trim().Replace(" ", ""), "bytes=0-0", StringComparison.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _redirects = new();
        public int Port { get; }

        /// <summary>收到的带 Range 头的请求数（用于断言"确实走了分片/续传"）。</summary>
        private int _rangeRequests;
        public int RangeRequestCount => Volatile.Read(ref _rangeRequests);

        /// <summary>每个路径被请求的次数（第十轮：用于断言"文件名预解析真的多发了一次请求"，
        /// 以及带显式文件名时不该多发）。</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _requestCounts = new();
        public int RequestCountFor(string path) =>
            _requestCounts.TryGetValue(path.TrimStart('/'), out var n) ? Volatile.Read(ref n) : 0;

        public FileServer()
        {
            Port = GetFreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            Task.Run(Loop);
        }

        /// <param name="ignoreRange">true 时**收到 Range 也照样回整份 200**（仍声明 Accept-Ranges: bytes）：
        /// 这就是现实里"不支持断点续传的服务器"，aria2 会报 errorCode=8 Invalid range header。
        /// 第八轮 P2-3（失败后留下大小正确、内容损坏的文件）只能靠它复现。</param>
        /// <param name="failRangeStatus">带 Range 的请求直接回这个状态码（0 = 正常）。
        /// 用来复现"首包能探测成功，但所有分片连接都被拒"——例如下载到一半签名过期。
        /// 没有这条，监视器会一直重新认领又失败，任务永远停在"下载中"。</param>
        /// <param name="stallAfterBytes">写出这么多字节后**保持连接但不再发数据**（0 = 正常）。
        /// 复现"服务器吊着不关连接"：客户端 ReadAsync 永远等下去，因为没有读超时。</param>
        /// <param name="chunked">true 时不发 Content-Length，改用 chunked 传输——
        /// 现实里"动态生成的文件"（导出接口、拼装出来的 zip）就是这样，客户端拿不到总长度。</param>
        /// <summary>
        /// 真实镜像站的行为：User-Agent 里含某个片段就回 403。
        /// 清华 / 中科大镜像实测会拒绝现代浏览器 UA，而 curl、IE11 的 UA 放行——
        /// 扩展接管下载时会透传 Edge 的 UA，于是"浏览器能下、接管后 403"。
        /// </summary>
        /// <param name="dropFirstAfterBytes">首次**不带 Range**的请求（首包连接 C0）发出
        /// 这么多字节后直接掐断 TCP（不发完 Content-Length）；之后的请求正常。
        /// 复现"传输中途服务器断流"（测试站 /flaky/drop-once 的本地版）。</param>
        public void AddFile(string path, byte[] content, Dictionary<string, string>? headers = null,
            int chunkBytes = 0, int chunkDelayMs = 0, bool ignoreRange = false,
            int failRangeStatus = 0, int stallAfterBytes = 0, bool chunked = false,
            string? forbidUaSubstring = null, int dropFirstAfterBytes = 0,
            int contentRangeStartBias = 0, int failRangeTransientCount = 0, int headerDelayMs = 0,
            byte[]? ifRangeMismatchContent = null, int failProbeStatus = 0, string? rangeETag = null,
            byte[]? rangeContent = null)
        {
            string key = path.TrimStart('/');
            _files[key] = (content, headers ?? new Dictionary<string, string>(),
                chunkBytes, chunkDelayMs, ignoreRange, failRangeStatus, stallAfterBytes, chunked, forbidUaSubstring,
                dropFirstAfterBytes);
            if (contentRangeStartBias != 0 || failRangeTransientCount > 0 || headerDelayMs > 0
                || ifRangeMismatchContent != null || failProbeStatus != 0 || rangeETag != null || rangeContent != null)
            {
                _behaviors[key] = new ExtraBehavior
                {
                    ContentRangeStartBias = contentRangeStartBias,
                    HeaderDelayMs = headerDelayMs,
                    FailProbeStatus = failProbeStatus,
                    IfRangeMismatchContent = ifRangeMismatchContent,
                    RangeETag = rangeETag,
                    RangeContent = rangeContent,
                    RangeTransientRemaining = failRangeTransientCount,
                };
            }
            else
            {
                _behaviors.TryRemove(key, out _);
            }
        }

        private static bool TryConsume(ref int counter)
        {
            int cur = Volatile.Read(ref counter);
            while (cur > 0)
            {
                int prev = Interlocked.CompareExchange(ref counter, cur - 1, cur);
                if (prev == cur) return true;
                cur = prev;
            }
            return false;
        }

        private int _forbidden;
        /// <summary>因 UA 被拒的次数（断言"确实先撞了一次 403，再回退成功"）。</summary>
        public int ForbiddenCount => Volatile.Read(ref _forbidden);

        // ---- 并发观测：用"服务端视角"量客户端到底同时开了几条连接 ----
        // 客户端自己报的连接数只反映它的意图；真正同时在传的条数只有服务端看得准。
        private int _active;
        private int _maxActive;
        private long _firstRequestTicks = -1;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, long> _firstReachTicks = new();

        public int MaxConcurrent => Volatile.Read(ref _maxActive);

        /// <summary>从第一条请求到"第 n 条连接同时在传"花了多少毫秒；从未达到返回 null。</summary>
        public double? RampMsTo(int n)
        {
            if (!_firstReachTicks.TryGetValue(n, out var at)) return null;
            long first = Interlocked.Read(ref _firstRequestTicks);
            if (first < 0) return null;
            return (at - first) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        private void EnterRequest()
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            Interlocked.CompareExchange(ref _firstRequestTicks, now, -1);
            int active = Interlocked.Increment(ref _active);
            _firstReachTicks.TryAdd(active, now);
            int seen;
            while (active > (seen = Volatile.Read(ref _maxActive)))
                Interlocked.CompareExchange(ref _maxActive, active, seen);
        }

        private void ExitRequest() => Interlocked.Decrement(ref _active);
        public string Url(string path) => $"http://127.0.0.1:{Port}/{path.TrimStart('/')}";
        /// <summary>把 path 配置为 302 重定向到 location（通常是另一个 Url(...)）。</summary>
        public void AddRedirect(string path, string location) => _redirects[path.TrimStart('/')] = location;

        /// <summary>
        /// 该路径的前 <paramref name="times"/> 次请求直接返回 <paramref name="status"/>，
        /// 之后恢复正常。用来复现"CDN 限流 / 边缘节点抖动"——503 是暂时的，
        /// 一次就判失败会让用户看到"下载失败"却什么也没发生。
        /// </summary>
        public void FailFirstRequests(string path, int times, int status)
            => _failFirst[path.TrimStart('/')] = (times, status);

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Times, int Status)> _failFirst = new();

        /// <summary>每条请求的请求头快照（断言"扩展传来的 Cookie/UA 真的发出去了"）。</summary>
        public readonly System.Collections.Concurrent.ConcurrentQueue<Dictionary<string, string>> RequestHeaders = new();

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => HandleAsync(ctx));
            }
        }

        private async Task HandleAsync(HttpListenerContext ctx)
        {
            EnterRequest();
            try { await HandleCoreAsync(ctx).ConfigureAwait(false); }
            finally { ExitRequest(); }
        }

        private async Task HandleCoreAsync(HttpListenerContext ctx)
        {
            try
            {
                var path = ctx.Request.Url!.AbsolutePath.TrimStart('/');
                _requestCounts.AddOrUpdate(path, 1, (_, n) => n + 1);

                // 先处理"前 N 次故意失败"：连重定向/文件都不查，模拟真正的临时故障
                if (_failFirst.TryGetValue(path, out var fail) && fail.Times > 0)
                {
                    _failFirst[path] = (fail.Times - 1, fail.Status);
                    ctx.Response.StatusCode = fail.Status;
                    ctx.Response.Close();
                    return;
                }

                var snapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string? key in ctx.Request.Headers.AllKeys)
                    if (key is not null) snapshot[key] = ctx.Request.Headers[key] ?? "";
                RequestHeaders.Enqueue(snapshot);
                if (_redirects.TryGetValue(path, out var location))
                {
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers["Location"] = location;
                }
                else if (_files.TryGetValue(path, out var entry))
                {
                    if (entry.ForbidUa is { } bad
                        && (ctx.Request.Headers["User-Agent"] ?? "").Contains(bad, StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Increment(ref _forbidden);
                        ctx.Response.StatusCode = 403;
                        ctx.Response.Close();
                        return;
                    }

                    foreach (var kv in entry.Headers)
                        ctx.Response.Headers[kv.Key] = kv.Value;
                    ctx.Response.Headers["Accept-Ranges"] ??= "bytes";

                    // Range: bytes=start-end（end 可省略）→ 206 + Content-Range；无法解析则按整文件 200 返回
                    var rangeHeader = ctx.Request.Headers["Range"];
                    var askedForRange = !string.IsNullOrWhiteSpace(rangeHeader);
                    bool isProbe = IsProbeRangeHeader(rangeHeader);
                    if (!askedForRange) _plainCounts.AddOrUpdate(path, 1, (_, n) => n + 1);
                    if (askedForRange) Interlocked.Increment(ref _rangeRequests);
                    _behaviors.TryGetValue(path, out var behavior);
                    if (behavior is { HeaderDelayMs: > 0 })
                        await Task.Delay(behavior.HeaderDelayMs).ConfigureAwait(false);
                    if (askedForRange && isProbe && behavior is { FailProbeStatus: > 0 })
                    {
                        // 探测请求（Range 0-0）返回错误页并带 Content-Length：旧代码会把错误页长度
                        // 当成远端总长，误判"远端已变化"并清空断点。
                        var errBytes = System.Text.Encoding.UTF8.GetBytes("probe rejected error page");
                        ctx.Response.StatusCode = behavior.FailProbeStatus;
                        ctx.Response.ContentLength64 = errBytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(errBytes).ConfigureAwait(false);
                        ctx.Response.Close();
                        return;
                    }
                    if (askedForRange && !isProbe && behavior?.RangeETag is { } tag)
                        ctx.Response.Headers["ETag"] = tag;
                    if (askedForRange && !isProbe && behavior?.IfRangeMismatchContent is { } mismatch
                        && !string.IsNullOrWhiteSpace(ctx.Request.Headers["If-Range"]))
                    {
                        // 模拟运行期远端变化：数据 Range 带 If-Range 时回整份新内容 + 新 ETag
                        ctx.Response.StatusCode = 200;
                        ctx.Response.Headers["ETag"] = "\"v2\"";
                        ctx.Response.ContentLength64 = mismatch.Length;
                        await ctx.Response.OutputStream.WriteAsync(mismatch).ConfigureAwait(false);
                        ctx.Response.Close();
                        return;
                    }
                    if (askedForRange && !isProbe && behavior is not null && TryConsume(ref behavior.RangeTransientRemaining))
                    {
                        ctx.Response.StatusCode = 503;
                        ctx.Response.Close();
                        return;
                    }
                    if (!askedForRange && entry.DropFirstAfterBytes > 0 && _droppedOnce.TryAdd(path, 0))
                    {
                        // 声明完整长度但只发一部分后 Abort：客户端读到的是"响应提前结束"，
                        // 与真实服务器掐断连接的表现一致（HttpIOException / ResponseEnded）。
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentLength64 = entry.Content.Length;
                        var part = Math.Min(entry.DropFirstAfterBytes, entry.Content.Length);
                        try
                        {
                            await ctx.Response.OutputStream.WriteAsync(entry.Content.AsMemory(0, part)).ConfigureAwait(false);
                            await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
                            await Task.Delay(30).ConfigureAwait(false);
                        }
                        catch { }
                        ctx.Response.Abort();
                        return;
                    }
                    var content = askedForRange && !isProbe && behavior?.RangeContent != null
                        ? behavior.RangeContent : entry.Content;
                    // chunked 的响应没法给 Content-Range，一并不做区间
                    var range = (entry.IgnoreRange || entry.Chunked) ? null : TryParseRange(rangeHeader, content.Length);
                    if (askedForRange && entry.FailRangeStatus > 0)
                    {
                        ctx.Response.StatusCode = entry.FailRangeStatus;
                    }
                    else if (range is { } r)
                    {
                        var len = r.End - r.Start + 1;
                        ctx.Response.StatusCode = 206;
                        int bias = (!isProbe && behavior is not null) ? behavior.ContentRangeStartBias : 0;
                        ctx.Response.Headers["Content-Range"] = $"bytes {r.Start + bias}-{r.End}/{content.Length}";
                        ctx.Response.ContentLength64 = len;
                        await WriteBodyAsync(ctx, content, r.Start, len, entry.ChunkBytes, entry.ChunkDelayMs, entry.StallAfterBytes);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 200;
                        if (entry.Chunked) ctx.Response.SendChunked = true;
                        else ctx.Response.ContentLength64 = content.Length;
                        await WriteBodyAsync(ctx, content, 0, content.Length, entry.ChunkBytes, entry.ChunkDelayMs, entry.StallAfterBytes);
                    }
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                }
                ctx.Response.Close();
            }
            catch { }
        }

        /// <summary>
        /// 写响应体。chunkBytes&gt;0 时按块慢速下发（用于制造"可稳定暂停"的在途下载）。
        /// 全程 async + Task.Delay：**不能用 Thread.Sleep**——处理请求跑在线程池线程上，
        /// 慢速下发一旦阻塞线程，多个并发下载就会把线程池占满，
        /// 连带把同一进程里其它测试的 HTTP 调用一起拖死（表现为大面积超时）。
        /// </summary>
        private static async Task WriteBodyAsync(HttpListenerContext ctx, byte[] content, int offset, int length,
            int chunkBytes, int chunkDelayMs, int stallAfterBytes = 0)
        {
            var outStream = ctx.Response.OutputStream;
            if (chunkBytes <= 0)
            {
                await outStream.WriteAsync(content, offset, length).ConfigureAwait(false);
                return;
            }
            var sent = 0;
            while (sent < length)
            {
                var n = Math.Min(chunkBytes, length - sent);
                await outStream.WriteAsync(content.AsMemory(offset + sent, n)).ConfigureAwait(false);
                await outStream.FlushAsync().ConfigureAwait(false);
                sent += n;
                if (stallAfterBytes > 0 && sent >= stallAfterBytes)
                {
                    // 关键：**不是 return**。返回会让 HttpListener 关闭连接，
                    // 客户端读到的是"正常 EOF"（截断），那是另一个 bug 场景。
                    // 这里保持连接、一个字节都不发，复现真正的"吊死"。
                    await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);
                    return;
                }
                if (chunkDelayMs > 0) await Task.Delay(chunkDelayMs).ConfigureAwait(false);
            }
        }

        /// <summary>解析 "bytes=start-end"（只支持单区间，够 aria2 使用）；越界/非法返回 null（走整文件 200）。</summary>
        private static (int Start, int End)? TryParseRange(string? header, int totalLength)
        {
            if (string.IsNullOrWhiteSpace(header) || totalLength <= 0) return null;
            var h = header.Trim();
            if (!h.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return null;
            h = h["bytes=".Length..];
            if (h.Contains(',')) return null; // 多区间：不实现，退回整文件
            var dash = h.IndexOf('-');
            if (dash < 0) return null;

            var startText = h[..dash].Trim();
            var endText = h[(dash + 1)..].Trim();

            int start, end;
            if (startText.Length == 0)
            {
                // "bytes=-N"：最后 N 字节
                if (!int.TryParse(endText, out var suffix) || suffix <= 0) return null;
                start = Math.Max(0, totalLength - suffix);
                end = totalLength - 1;
            }
            else
            {
                if (!int.TryParse(startText, out start) || start < 0 || start >= totalLength) return null;
                if (endText.Length == 0 || !int.TryParse(endText, out end)) end = totalLength - 1;
                end = Math.Min(end, totalLength - 1);
            }
            if (end < start) return null;
            return (start, end);
        }

        private static int GetFreePort()
        {
            var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            l.Start();
            var port = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return port;
        }

        public void Dispose()
        {
            try { _listener.Stop(); _listener.Close(); } catch { }
        }
    }
}
