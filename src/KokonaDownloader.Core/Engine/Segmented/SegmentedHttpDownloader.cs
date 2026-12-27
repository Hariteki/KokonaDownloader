using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace KokonaDownloader.Core.Engine.Segmented;

public enum SegmentedTaskState { Waiting, Active, Paused, Completed, Failed }

public sealed record SegmentedDownloadOptions
{
    public required string Url { get; init; }
    /// <summary>
    /// 备用地址（同一文件的镜像）。主地址连接失败/不返回 206 时自动切换，
    /// 与 aria2 的多 URI 任务同语义。只接受与主地址同协议的条目。
    /// </summary>
    public IReadOnlyList<string>? Mirrors { get; init; }
    public required string Directory { get; init; }
    public string? FileName { get; init; }
    /// <summary>
    /// 断点目录（.kdpart 与状态文件）。为空时退回 Directory（旧行为）。
    /// 生产上由 DownloadEngine 指向 %APPDATA%\KokonaDownloader\parts，避免下载目录里出现中间文件。
    /// </summary>
    public string? PartsDirectory { get; init; }
    /// <summary>
    /// 断点文件主键（生产上就是 gid）。必须稳定且唯一：同名不同 URL 的两个下载才不会互相踩。
    /// 为空时退回净化后的文件名。
    /// </summary>
    public string? PartKey { get; init; }
    /// <summary>最大并发连接数（沿用同类分段下载器的常见默认值 8）。</summary>
    public int MaxConnections { get; init; } = 8;
    /// <summary>允许切分的最小剩余量；小于它就值得再开连接了。</summary>
    public long MinSplitSize { get; init; } = 256 * 1024;
    /// <summary>早期版本曾默认伪装成 Win7 上的 IE11，这里保持一致。</summary>
    public string UserAgent { get; init; } =
        "Mozilla/5.0 (Windows NT 6.1; Trident/7.0; rv:11.0) like Gecko";
    public string? Referer { get; init; }
    public string? Cookies { get; init; }
    /// <summary>
    /// 额外请求头，语义与 aria2 的 <c>header</c> 选项一致：每项是 "Name: Value"。
    /// 浏览器扩展把 Cookie/UA/Authorization 放在这里，丢掉就会 403。
    /// </summary>
    public IReadOnlyList<string>? Headers { get; init; }
    public long SpeedLimit { get; init; }
    /// <summary>
    /// 目标文件已存在时是否覆盖。默认 false：与 aria2 路径（allow-overwrite=false）一致，
    /// 自动改成 "name (1).ext" 而不是把用户原有文件抹掉。
    /// </summary>
    public bool OverwriteTarget { get; init; }

    /// <summary>
    /// 期望的 HTTP 版本（null = 自动：https 试 2.0，http 用 1.1）。
    /// h2 的意义是**单连接多路复用**：多分段不再各占一个 TCP 连接，
    /// 高延迟/TLS 线路上省掉多次握手与慢启动；但单连接遇到丢包会互相拖累，
    /// 所以策略是"能协商就用，协商不到就退回 1.1"，绝不强求。
    /// </summary>
    public Version? RequestVersion { get; init; }

    /// <summary>版本协商策略，默认"协商不到就降级"。</summary>
    public HttpVersionPolicy VersionPolicy { get; init; } = HttpVersionPolicy.RequestVersionOrLower;

    /// <summary>
    /// 断点文件是否标记为稀疏（默认开）：这样"逻辑长度 = 总大小"但磁盘占用只随实际下载增长，
    /// 不会出现"一下载 10G 的文件，盘里瞬间少 10G"。不支持稀疏的文件系统自动退回按需增长。
    /// </summary>
    public bool SparsePreallocation { get; init; } = true;

    /// <summary>
    /// 多久没有收到任何字节就判定卡死（默认 60 秒）。null 用默认值。
    /// 测试里会调到 1 秒左右，否则一个用例要等一分钟。
    /// </summary>
    public TimeSpan? StallTimeout { get; init; }

    /// <summary>
    /// 连续多少次连接失败就放弃（默认 12）。任何字节增长都会把计数清零，
    /// 所以正常下载不受影响；只有"每次连上都立刻失败"才会触发。
    /// </summary>
    public int MaxRetries { get; init; } = 12;
}

public sealed record SegmentedProgress(
    long TotalLength,
    long CompletedLength,
    int Connections,
    long Speed,
    SegmentedTaskState State,
    long Segments,
    string? FilePath);

/// <summary>续传状态，落盘为 .kdstate.json；分段区间原样保存。</summary>
internal sealed class SegmentedStateFile
{
    public string Url { get; set; } = "";
    public string FilePath { get; set; } = "";
    public long TotalLength { get; set; }
    public bool RangesSupported { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public List<ChunkTable.Segment> Segments { get; set; } = new();
}

/// <summary>
/// 分段下载器（HTTP/HTTPS）。
/// 行为对齐同类分段下载工具的实测结果：
///   1. C0 发**不带 Range** 的裸 GET，边收边从响应头学 Content-Length / Accept-Ranges；
///   2. 建 chunk 链表，C0 独占 [0, total)；
///   3. 连接数未满时，把「剩余最多且已有进度」的段的剩余区间对半切开，新连接发 Range 接走尾段；
///   4. 每连接单区间，不发 multipart/byteranges；
///   5. 切点取「剩余区间中点」而不是当前写入位置：切在当前位置会截断在传连接，
///      退化成单连接吞吐（见 MonitorAsync 里的注释与实测数据）。
/// </summary>
public sealed class SegmentedHttpDownloader : IAsyncDisposable
{
    private readonly HttpClient _http;
    private readonly ChunkTable _chunks = new();
    private readonly List<Task> _workers = new();
    private SafeFileHandle? _handle;
    private long _completed;
    private int _connections;
    private bool _ranges;
    private long _lastSampleTicks;
    private long _lastSampleBytes;
    private long _speed;
    private SegmentedTaskState _state = SegmentedTaskState.Waiting;
    private AsyncRateLimiter _limiter = new(0);
    private Action<string>? _log;
    private string _url = "";
    private string? _statePath;
    /// <summary>已完成：检查点循环据此停止写状态文件。</summary>
    private volatile bool _finished;
    /// <summary>远端的强校验器：续传前用它判断"内容是否已经换了"。</summary>
    /// <summary>实际协商到的协议版本（"2.0"/"1.1"），供日志与测试观察。</summary>
    public string? NegotiatedProtocol { get; private set; }
    private string? _etag;
    private string? _lastModified;
    /// <summary>
    /// 中止本次传输（看门狗判定卡死后调用），与"用户暂停"区分开。
    /// 存 Action 而不是 CancellationTokenSource 字段：CTS 由 DownloadAsync 里的 using 释放，
    /// 放字段会触发 CA2213（"持有 IDisposable 却不在 Dispose 里释放"）。
    /// </summary>
    private volatile Action? _abortRun;
    /// <summary>本次运行是否被看门狗判定为卡死（决定失败还是暂停）。</summary>
    private volatile bool _stalled;
    /// <summary>失败原因由看门狗/重试上限给出（卡死是超时，连续失败是 IO 错误）。</summary>
    private Exception? _failError;
    /// <summary>
    /// 未知总长度（chunked / 动态生成的文件）：单连接顺序写，读到 EOF 即完成。
    /// 分段与断点续传都以"已知总长"为前提，这条路径两者都不做。
    /// </summary>
    private bool _unknownLength;
    private volatile bool _reachedEof;
    /// <summary>连续失败次数：只要字节有增长就清零，达到上限立刻失败而不是干等看门狗。</summary>
    private int _consecutiveFailures;
    /// <summary>
    /// 丢掉用户/扩展传来的 User-Agent，改用内置默认值。
    /// 触发条件：探测收到 403 且请求里确实带了自定义 UA。
    /// 现实案例：清华 / 中科大镜像站会拒绝现代浏览器 UA（返回 403），而 curl、IE11 UA 都放行——
    /// 浏览器扩展接管下载时恰好会透传 Edge 的 UA，于是"浏览器里能下、接管后 403"。
    /// </summary>
    private volatile bool _dropUserAgent;
    /// <summary>
    /// 多久没有任何字节增长就判定卡死。默认 60 秒：
    /// 网络抖动/慢启动不该被误杀，但"永远停在 99%"必须有个终点。
    /// </summary>
    private static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(60);
    /// <summary>可用地址列表（主地址 + 镜像），失败时轮转。</summary>
    private IReadOnlyList<string> _urls = Array.Empty<string>();
    private int _mirror;
    /// <summary>状态文件保存串行化：检查点循环与取消/失败/终态保存不能同时写同一路径。</summary>
    private readonly SemaphoreSlim _stateSaveLock = new(1, 1);
    /// <summary>最近一次收到网络字节的时间戳（Stopwatch）。200 回退跳过前缀期间也计入活性。</summary>
    private long _lastActivityTicks;
    /// <summary>续传/分片 Range 请求的 If-Range 校验器（强 ETag 优先，其次 Last-Modified）。</summary>
    private string? _ifRangeValidator;
    /// <summary>最近一次分片连接失败的原始异常，用于任务最终失败文案。</summary>
    private Exception? _lastWorkerError;

    public SegmentedHttpDownloader(Action<string>? log = null)
    {
_log = log;
#pragma warning disable CA2000 // 由 HttpClient 持有并在 Dispose 时释放
        var handler = new SocketsHttpHandler
        {
            // 重定向改为手动逐跳处理：自动重定向无法在跨主机时剥离 Cookie/Referer 等敏感头
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxConnectionsPerServer = 32,
            // h2 下默认只用一条 TCP 连接做多路复用；服务端 MAX_CONCURRENT_STREAMS 很小时
            // 允许运行时再开连接，避免"8 个分段排队等 2 个流"。
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
#pragma warning restore CA2000
    }

    /// <summary>
    /// 外部显式设置过的限速（-1 = 尚未设置，用 DownloadAsync 的 opts.SpeedLimit）。
    /// SegmentedTaskManager 在启动前（以及多任务重新平分额度时）会调用 UpdateLimit；
    /// 这些值可能比 opts.SpeedLimit 更新，DownloadAsync 入口不能再把它覆盖回旧值。
    /// </summary>
    private long _explicitLimit = -1;

    /// <summary>运行期更新本任务限速（字节/秒，0 = 不限速）。</summary>
    public void UpdateLimit(long bytesPerSecond)
    {
        long v = Math.Max(0, bytesPerSecond);
        Interlocked.Exchange(ref _explicitLimit, v);
        _limiter.UpdateRate(v);
    }

    public long TotalLength
    {
        get
        {
            // 未知长度（chunked）下载时确实不知道总量，只能报 0；但**下完就知道了**。
            // 不回填的话，任务在界面上永远是 "0 B / 0 B、0%"，明明已成功还像个坏任务
            // （真实站点实测撞到过：254 KB 的文件下载完成，列表里显示 0/0）。
            if (_unknownLength) return IsReallyComplete ? CompletedLength : 0;
            return _chunks.TotalLength;
        }
    }

    /// <summary>
    /// 真正的完成判定：未知长度看"读到 EOF"，其余看分段表是否填满。
    /// 所有"完成/未完成"的判断都必须走这里，避免两套语义打架。
    /// </summary>
    private bool IsReallyComplete => _unknownLength ? _reachedEof : _chunks.IsComplete;
    public long CompletedLength => Interlocked.Read(ref _completed);
    public int Connections => Volatile.Read(ref _connections);
    /// <summary>最终落盘路径：只在 ClaimTargetPath 成功（下载完成）后赋值，未完成阶段为 null。</summary>
    public string? FilePath { get; private set; }
    /// <summary>
    /// 期望目标路径（未完成阶段只在私有字段里）：数据此时还在 .kdpart，
    /// 公开 FilePath 若提前暴露期望路径，删除任务可能误删目录里同名的用户已有文件。
    /// </summary>
    private string? _desiredPath;

    /// <summary>下载（含续传）。progress 会被高频调用，调用方自行节流。</summary>
    public async Task<SegmentedProgress> DownloadAsync(SegmentedDownloadOptions opts,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(LongSafe(opts.Directory));
        _urls = BuildUrlList(opts);
        _mirror = 0;

        // 目标名未必现在就知道：像 /download?id=123 这种地址，真名只在响应头 Content-Disposition 里。
        // 断点文件按 gid 命名，不依赖文件名，所以这里可以先留空、拿到响应头再定。
        string? target = null;
        if (!string.IsNullOrWhiteSpace(opts.FileName))
            target = Path.Combine(opts.Directory, Sanitize(opts.FileName!));

        string key = Sanitize(opts.PartKey ?? opts.FileName ?? GuessName(opts.Url));
        string preferredParts = opts.PartsDirectory ?? opts.Directory;
        string partsDir = ResolvePartsDirectory(opts.PartsDirectory, opts.Directory);
        // 跨卷时断点会被挪到目标盘，这里记一笔：完成/删除时要把那个临时目录一起收掉
        bool relocatedParts = !string.Equals(partsDir, preferredParts, StringComparison.OrdinalIgnoreCase);
        Directory.CreateDirectory(LongSafe(partsDir));
        if (relocatedParts) TryHideDirectory(partsDir);
        string part = Path.Combine(partsDir, $"{key}.kdpart");
        string statePath = part + ".state.json";

        // 旧版把 .kdpart 写在下载目录里：升级后把断点搬过去，否则用户"昨天下的 90%"会凭空消失。
        // 旧版 GuessName 不做 URL 解码（My%20File.zip），新版会解码成 "My File.zip"：
        // 无显式文件名时两个大小都要找，避免升级后找不到旧断点而丢失续传进度。
        if (!File.Exists(part))
        {
            var legacyNames = new List<string> { Sanitize(opts.FileName ?? GuessName(opts.Url)) };
            if (string.IsNullOrWhiteSpace(opts.FileName))
            {
                string oldName = Sanitize(LegacyGuessName(opts.Url));
                if (!legacyNames.Contains(oldName, StringComparer.OrdinalIgnoreCase)) legacyNames.Add(oldName);
            }
            foreach (var legacyName in legacyNames)
            {
                string legacy = Path.Combine(opts.Directory, $"{legacyName}.kdpart");
                if (string.Equals(legacy, part, StringComparison.OrdinalIgnoreCase) || !File.Exists(legacy)) continue;
                try
                {
                    File.Move(legacy, part);
                    if (File.Exists(legacy + ".state.json") && !File.Exists(statePath))
                        File.Move(legacy + ".state.json", statePath);
                    _log?.Invoke($"[seg] 断点已迁移到应用数据目录: {Path.GetFileName(part)}");
                }
                catch (Exception ex) { _log?.Invoke($"[seg] 断点迁移失败（将重新下载）: {ex.Message}"); }
                break;
            }
        }

        SegmentedStateFile? state = TryLoadState(statePath);
        if (state is not null && (!File.Exists(LongSafe(part))
            || !_urls.Contains(state.Url, StringComparer.OrdinalIgnoreCase)
            || state.TotalLength <= 0))
            state = null;
        if (state is not null)
        {
            // 状态文件声称的写入进度必须真的有对应数据：断电/强杀/文件被截断导致 .kdpart
            // 实际长度小于进度时继续续传，稀疏文件缺失的页会被当零填充，最终"大小正确、内容损坏"。
            long required = 0;
            foreach (var s in state.Segments)
                required = Math.Max(required, s.Start + Math.Min(s.Written, s.End - s.Start));
            long actual = 0;
            try
            {
                using var fs = new FileStream(LongSafe(part), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                actual = fs.Length;
            }
            catch { actual = 0; }
            if (actual < required)
            {
                _log?.Invoke($"[seg] 断点文件长度不足（{actual} < {required}），丢弃断点重新下载");
                state = null;
            }
        }

        long total = 0;
        bool fresh = true;

        if (state is not null)
        {
            total = state.TotalLength;
            _ranges = state.RangesSupported;
            _chunks.Restore(total, state.Segments);
            fresh = false;
            _etag = state.ETag;
            _lastModified = state.LastModified;
            // 续传沿用上次解析出的落盘名：否则 URL 末段是 token 的文件会在续传后改名
            if (!string.IsNullOrWhiteSpace(state.FilePath)) target = state.FilePath;
        }

        // FileOptions.Asynchronous：让 RandomAccess.WriteAsync 走真正的重叠 I/O。
        // 默认的同步句柄会把每次写排到线程池线程上；周期刷盘 FlushFileBuffers 阻塞时，
        // 所有写 worker 会占满线程池线程，连本地 API 都跟着无响应（实测 16 连接时 /api/tasks 卡 2.3 秒）。
        _handle = File.OpenHandle(part, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, FileOptions.Asynchronous);

        // 下载期间每 2 秒把脏页刷一次，把写回成本摊到整个下载过程里。
        //
        // 起因（2026-11-16 实测）：512MB 的下载，数据收齐后还要等 6–14 秒才变"已完成"。
        // 取证结论是写回，不是改名——收尾显式刷盘要 10.7 秒（这台机器 512MB 写回约 43MB/s），
        // 刷完再改名只要 120ms；不刷的话这份成本会藏在 File.Move 里，表现成"进度 100% 却卡住"。
        // 周期刷盘后：收尾刷盘 10.7s → 1.1s，整单 20.0s → 17.2s。
        // 环境变量可调（0 = 关闭），方便在快盘上验证开销。
        int flushEveryMs = int.TryParse(Environment.GetEnvironmentVariable("KOKONA_FLUSH_MS"), out var __fm) ? __fm : 2000;
        if (flushEveryMs > 0)
        {
            _flushCts = new CancellationTokenSource();
            _flushLoop = Task.Run(async () =>
            {
                while (!_flushCts.IsCancellationRequested)
                {
                    try { await Task.Delay(flushEveryMs, _flushCts.Token).ConfigureAwait(false); }
                    catch { return; }
                    var h = _handle;
                    if (h is null || h.IsClosed || h.IsInvalid) return;
                    try
                    {
                        if (!FlushFileBuffers(h))
                        {
                            int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                            AbortWithFatal(new IOException($"周期刷盘失败（Win32 错误 {err}），已停止下载（断点已保留）"));
                            return;
                        }
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (Exception ex)
                    {
                        AbortWithFatal(new IOException($"周期刷盘失败：{ex.Message}", ex));
                        return;
                    }
                }
            });
        }
        if (_chunks.TotalLength <= 0)
            RandomAccess.SetLength(_handle, 0);

        // 续传前确认远端没变：同长度换了内容时，拼出来的文件"大小正确但内容是两代混杂的"，
        // 而且不会再有任何报错 —— 只能靠 ETag / Last-Modified / 总长度这三个信号拦下来。
        if (!fresh && !CurrentUrl.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var now = await ProbeValidatorsAsync(opts, ct).ConfigureAwait(false);
                if (ValidatorsChanged(state!, now))
                {
                    _log?.Invoke("[seg] 远端文件已变化（ETag/Last-Modified/总长度），丢弃断点重新下载");
                    fresh = true;
                    _completed = 0;
                    _chunks.Initialize(0);
                    RandomAccess.SetLength(_handle, 0);
                    TryDelete(statePath);
                    _etag = now.ETag;
                    _lastModified = now.LastModified;
                    // 远端换了文件：旧落盘名可能已经过时（new.pdf 被忽略、旧的 old.pdf 还会被改名），
                    // 交给 fresh 路径按新响应的 Content-Disposition 重新取名（显式 opts.FileName 仍优先）。
                    target = null;
                    _desiredPath = null;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // 探测失败不该阻断续传：没有校验器的站点本来就无法判断
                _log?.Invoke($"[seg] 续传前校验失败，按原断点继续: {ex.Message}");
            }
        }
        // 运行期 Range 请求的 If-Range：运行中远端变化时服务器会回 200 而不是新旧混杂的 206。
        // 弱 ETag 不能作强校验器，退而使用 Last-Modified。
        _ifRangeValidator = ChooseIfRangeValidator(_etag, _lastModified);

        _desiredPath = target;
        // 复用同一个 downloader 重新下载时，不留上一次的成品路径
        FilePath = null;
        _url = opts.Url;
        // 优先用外部显式下发的限速（可能比构造 opts 时更新，例如多任务平分刚重新计算过）；
        // 直接构造 downloader 的调用方没调用过 UpdateLimit，才采用 opts.SpeedLimit。
        long explicitLimit = Interlocked.Read(ref _explicitLimit);
        _limiter.UpdateRate(explicitLimit >= 0 ? explicitLimit : opts.SpeedLimit);
        _statePath = statePath;
        _lastSampleTicks = Stopwatch.GetTimestamp();
        _state = SegmentedTaskState.Active;
        // 同一个 downloader 会被"暂停 → 继续"复用，这些一次性状态必须复位
        _finished = false;
        _completed = 0;
        _unknownLength = false;
        _reachedEof = false;
        _consecutiveFailures = 0;
        _failError = null;
        _lastWorkerError = null;
        _lastActivityTicks = Stopwatch.GetTimestamp();
        _dropUserAgent = false;
        _life.Restart();

        // 周期性落盘：进程被强杀/崩溃时不会执行 catch 里的保存，只有检查点能保住已下进度。
        // 2 秒一次，代价是每 2 秒写一个几 KB 的 JSON；换来的是"崩了也最多倒退 2 秒"。
        using var checkpointCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var checkpoint = CheckpointLoopAsync(statePath, checkpointCts.Token);

        // 运行期取消源：看门狗取消它表示"卡死"，用户取消的是 ct（暂停，要保住断点）。
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _abortRun = () => { try { runCts.Cancel(); } catch (ObjectDisposedException) { } };
        _stalled = false;

        try
        {
            if (fresh)
            {
                await RunFreshAsync(opts, part, statePath, progress, runCts.Token).ConfigureAwait(false);
            }
            else
            {
                await RunResumeAsync(opts, part, statePath, progress, runCts.Token).ConfigureAwait(false);
            }

            // 取消必须显式转成异常：worker/monitor 的循环条件是 `while (!ct.IsCancellationRequested)`，
            // 取消时它们**正常返回**而不是抛出，于是这里会一路走到 return，调用方把"暂停"当成"下载成功"，
            // 界面显示「已完成 2.12 MB / 6 MB」这种自相矛盾的状态（真机复现过）。
            ct.ThrowIfCancellationRequested();

            // 看门狗可能是在所有 worker 都已"正常返回"之后才收的尾（例如分片全被拒，
            // 每条连接都是 return 而不是抛异常），这时不会有 OCE 传上来，得在这里显式转成失败。
            if (_stalled)
                throw _failError ?? new TimeoutException(
                    $"超过 {(opts.StallTimeout ?? DefaultStallTimeout).TotalSeconds:0} 秒没有收到任何数据，已停止（断点已保留）");

            // 不完整绝不能返回成功：调用方只看"没抛异常"就标已完成，
            // 一旦这条路径被打通（例如监视器提前退出），用户会拿到一个大小对、内容缺的文件。
            if (!IsReallyComplete)
                throw new InvalidOperationException(_unknownLength
                    ? $"下载未完成（已收到 {CompletedLength} 字节），断点已丢弃"
                    : $"下载未完成（{_chunks.CompletedLength} / {_chunks.TotalLength} 字节），断点已保留");

            if (IsReallyComplete)
            {
                // 按需增长模式（不支持稀疏时）文件长度靠最后一次写入撑到 total，这里统一收口，
                // 避免尾段恰好被别处覆盖导致长度差几个字节。
                // 未知长度不需要：顺序写到最后，长度本来就是对的。
                // 先停掉周期刷盘，再做最后一次同步刷盘 + 改名：
                // 数据落稳再改名，用户看到的"已完成"才真的可用。
                await StopPeriodicFlushAsync().ConfigureAwait(false);
                if (!_unknownLength && _handle is not null) RandomAccess.SetLength(_handle, _chunks.TotalLength);
                long flushStartedAt = _life.ElapsedMilliseconds;
                // 刷盘失败必须阻止改名与完成标记：否则用户拿到一份大小正确、数据缺失的正式文件。
                if (_handle is not null) FlushOrThrow(_handle, "收尾刷盘");
                long flushMs = _life.ElapsedMilliseconds - flushStartedAt;
                if (flushMs > 1000)
                    _log?.Invoke($"[seg] 收尾刷盘耗时 {flushMs}ms（还有 {flushMs * 40 / 1024} MB 左右没落盘）");
                _handle?.Dispose();
                _handle = null;

                // 落盘名冲突：默认改名为 "name (1).ext"，绝不静默覆盖用户已有文件。
                // aria2 路径靠 allow-overwrite=false 拿到同样的语义，这里必须自己实现。
                //
                // 注意不能"先 File.Exists 判断再 Move"：两个同名任务同时完成时都会看到"不存在"，
                // 于是互相覆盖（真机复现：批量下同一文件，最后只剩一个，两个任务都指向它）。
                // 正确做法是让 Move 自己当原子占位：目标已存在就抛 IOException，换下一个候选名重试。
                _desiredPath ??= Path.Combine(opts.Directory, Sanitize(opts.FileName ?? GuessName(CurrentUrl)));
                long moveStartedAt = _life.ElapsedMilliseconds;
                string finalPath = ClaimTargetPath(part, _desiredPath, opts.OverwriteTarget);
                long moveMs = _life.ElapsedMilliseconds - moveStartedAt;
                // 改名正常是微秒级。这里超过 1 秒说明盘忙或被占用：记一条，免得以后又靠猜。
                if (moveMs > 1000)
                    _log?.Invoke($"[seg] 收尾改名耗时 {moveMs}ms（目标盘繁忙或被占用）");
                // 先停检查点并等它退出：否则最后一拍可能在删掉状态文件后又把它写回来
                await StopCheckpointAsync(checkpointCts, checkpoint).ConfigureAwait(false);
                FilePath = finalPath;      // 上报给管理器 → 元数据 → 历史行
                _finished = true;          // 置位后再删状态，避免检查点把文件又写回来
                TryDelete(statePath);
                // 跨卷时这个目录是我们建的，任务完成后不该留在用户的下载目录里
                if (relocatedParts) TryRemoveEmptyDirectory(partsDir);
                _state = SegmentedTaskState.Completed;
            }
        }
        catch (OperationCanceledException) when (_stalled && !ct.IsCancellationRequested)
        {
            // 卡死/致命错误（刷盘失败、远端变化、Content-Range 不符等）：报失败但保留断点
            _state = SegmentedTaskState.Failed;
            await StopCheckpointAsync(checkpointCts, checkpoint).ConfigureAwait(false);
            await SaveStateAsync(statePath).ConfigureAwait(false);
            throw _failError ?? new TimeoutException(
                $"超过 {(opts.StallTimeout ?? DefaultStallTimeout).TotalSeconds:0} 秒没有收到任何数据，已停止（断点已保留）");
        }
        catch (OperationCanceledException)
        {
            _state = SegmentedTaskState.Paused;
            await StopCheckpointAsync(checkpointCts, checkpoint).ConfigureAwait(false);
            await SaveStateAsync(statePath).ConfigureAwait(false);
            throw;
        }
        catch
        {
            _state = SegmentedTaskState.Failed;
            await StopCheckpointAsync(checkpointCts, checkpoint).ConfigureAwait(false);
            await SaveStateAsync(statePath).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await StopPeriodicFlushAsync().ConfigureAwait(false);
            await StopCheckpointAsync(checkpointCts, checkpoint).ConfigureAwait(false);
            _abortRun = null;
            // 句柄必须在这里释放：暂停后「继续」会复用同一个 downloader 重新打开同一个 .kdpart，
            // 旧句柄不放就是「文件正被另一个进程使用」（真机 + 用例都复现过）。
            _handle?.Dispose();
            _handle = null;
        }

        return Report(progress);
    }

    private const int CheckpointIntervalMs = 2000;

    /// <summary>临时诊断：收尾各阶段耗时（定位"数据下完到状态完成"的空档）。</summary>
    private readonly Stopwatch _life = new();

    private async Task CheckpointLoopAsync(string statePath, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(CheckpointIntervalMs, ct).ConfigureAwait(false);
                await SaveStateAsync(statePath).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* 正常退出 */ }
    }

    /// <summary>停止检查点循环并等它彻底退出（幂等：完成/失败/暂停与 finally 都会调用）。</summary>
    private static async Task StopCheckpointAsync(CancellationTokenSource cts, Task checkpoint)
    {
        try { cts.Cancel(); } catch { }
        try { await checkpoint.ConfigureAwait(false); } catch { }
    }

    private async Task RunFreshAsync(SegmentedDownloadOptions opts, string part, string statePath,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        if (CurrentUrl.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase))
        {
            await RunFtpAsync(opts, part, statePath, progress, ct).ConfigureAwait(false);
            return;
        }

        // C0：裸 GET（不带 Range），响应头即探测结果。
        // 主地址挂了就换镜像——这是"多 URL 任务只有一个能用"场景的唯一出路。
        HttpResponseMessage? resp = null;
        Exception? lastError = null;
        for (int attempt = 0; attempt < Math.Max(1, _urls.Count); attempt++)
        {
            try
            {
                // 临时 5xx 必须重试：CDN 限流、边缘节点抖动都是常态，一次 503 就判失败
                // 会让用户看到"下载失败"却什么也没发生（aria2 路径有 --max-tries=5，
                // 换成分段引擎后这段能力没跟过来，属于能力回退）。
                for (int retry = 0; ; retry++)
                {
                    resp = await SendWithRedirectsAsync(opts, CurrentUrl, null, useRange: false, ct)
                        .ConfigureAwait(false);

                    // 403 且带了自定义 UA：换回内置 UA 再试一次。
                    // 有些站点的反爬规则恰好拒绝浏览器 UA（镜像站常见），而下载器默认 UA 是放行的。
                    if (resp.StatusCode == HttpStatusCode.Forbidden && !_dropUserAgent && HasUserAgentHeader(opts))
                    {
                        _log?.Invoke("[seg] 403：去掉自定义 User-Agent 重试一次");
                        _dropUserAgent = true;
                        resp.Dispose();
                        resp = await SendWithRedirectsAsync(opts, CurrentUrl, null, useRange: false, ct)
                            .ConfigureAwait(false);
                    }

                    if (!IsTransientStatus(resp.StatusCode) || retry >= MaxProbeRetries - 1)
                        break;

                    TimeSpan wait = RetryDelayOf(resp, retry);
                    _log?.Invoke($"[seg] 探测收到 {(int)resp.StatusCode}，{wait.TotalMilliseconds:0} ms 后重试（第 {retry + 1} 次）");
                    resp.Dispose();
                    resp = null;
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                }

                // 401/403 且请求里没有 Cookie：多半是"需要登录"的站点，或浏览器里该站点的扩展访问权限被关闭，
                // 扩展读不到 Cookie 而静默降级为空——只报一句 HTTP 401 用户不知道该做什么。
                if (!resp!.IsSuccessStatusCode)
                {
                    bool needsLogin = resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        && !HasCookieHeader(opts);
                    string hint = needsLogin
                        ? "（该站点可能需要登录。若这是浏览器扩展接管的下载：请确认已登录该站点，"
                          + "并在浏览器扩展设置中允许扩展访问本站点；若刚更新过扩展，请重新加载扩展）"
                        : "";
                    throw new HttpRequestException(
                        $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}{hint}", null, resp.StatusCode);
                }
                break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastError = ex;
                resp?.Dispose();
                resp = null;
                RotateMirror(ex.Message);
            }
        }
        if (resp is null)
            throw lastError ?? new InvalidOperationException("所有下载地址都不可用");

        using (resp)
        {
            long total = resp.Content.Headers.ContentLength ?? -1;
            // .NET 可能把 Accept-Ranges 归到响应头也可能归到内容头，两处都查
            _ranges = total > 0 && (HasBytesRange(resp.Headers) || HasBytesRange(resp.Content.Headers));
            NegotiatedProtocol = resp.Version.ToString();
            _log?.Invoke($"[seg] HTTP 版本 {NegotiatedProtocol}");
            _etag = resp.Headers.ETag?.ToString();
            _lastModified = resp.Content.Headers.LastModified?.ToString("R");
            _ifRangeValidator = ChooseIfRangeValidator(_etag, _lastModified);

            // 真名优先取 Content-Disposition（下载站点的 URL 常常只是 /download?id=123）
            if (_desiredPath is null)
                _desiredPath = Path.Combine(opts.Directory, Sanitize(PickName(opts, CurrentUrl, resp)));

            if (total <= 0)
            {
                // 服务器没给总长度（chunked / 动态生成的文件）。
                // 分段和续传都以"已知总长"为前提，这里退回"单连接顺序写、读到 EOF 即完成"。
                // 直接报错是不对的：aria2 时代这类地址能下，不能因为换了引擎就下不了。
                _unknownLength = true;
                _ranges = false;
                _log?.Invoke("[seg] 服务器未提供 Content-Length，改为单连接顺序下载（不支持断点续传）");
                await RunUnknownLengthAsync(opts, resp, progress, ct).ConfigureAwait(false);
                return;
            }

            EnsureFreeSpace(opts.Directory, total);

            // 声明了 Accept-Ranges 不等于真的兑现 Range。实测有服务器对区间请求回整份 200，
            // 此时每条 worker 都会各自"整份读取 + 跳过前缀"，文件虽然正确但下载量翻倍（实测 2.02x）。
            // 用一个 1 字节的区间请求确认真实能力：不兑现就找能兑现的镜像，都没有才退回单连接。
            if (_ranges && opts.MaxConnections > 1 && total >= opts.MinSplitSize * 2
                && !await VerifyRangeAsync(opts, ct))
            {
                string? capable = await FindRangeCapableMirrorAsync(opts, ct).ConfigureAwait(false);
                if (capable is not null)
                {
                    // 把能兑现 Range 的镜像排到最前：分段连接从它开始试，
                    // 不必每条都先撞一遍主地址那份"整份 200"。
                    var reordered = new List<string> { capable };
                    reordered.AddRange(_urls.Where(u => !string.Equals(u, capable, StringComparison.OrdinalIgnoreCase)));
                    _urls = reordered;
                    _mirror = 0;
                    _log?.Invoke($"[seg] 主地址忽略 Range，分段改走镜像: {capable}");
                }
                else
                {
                    _ranges = false;
                    _log?.Invoke("[seg] 服务器声明 Accept-Ranges 但忽略 Range 请求，改为单连接顺序下载");
                }
            }

            _chunks.Initialize(total);
            PreparePartFile(_handle!, total, opts.SparsePreallocation);
            _chunks.Claim(0);

            // 第一条连接直接当 worker 0 用（与 C0 行为一致）
            _workers.Add(RunWorkerAsync(opts, 0, resp, progress, ct));
            var monitor = MonitorAsync(opts, statePath, total, progress,
                id => RunRangeWorkerAsync(opts, id, progress, ct), ct);

            // 必须等管理员退出（= 全部分段完成或取消），否则会漏掉后续连接开出来的段
            await Task.WhenAll(_workers).ConfigureAwait(false);
            await monitor.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 未知总长度：单连接顺序写，读到 EOF 即完成。
    /// 没有监视器在跑，所以进度要自己按 250ms 的节奏上报（与监视器一致）。
    /// </summary>
    private async Task RunUnknownLengthAsync(SegmentedDownloadOptions opts, HttpResponseMessage resp,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        Interlocked.Increment(ref _connections);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        long pos = 0;
        long lastReport = Environment.TickCount64;
        var stallTimeout = opts.StallTimeout ?? DefaultStallTimeout;
        // 未知长度路径没有监视器看门狗：每次 ReadAsync 单独套"无进展超时"，
        // 否则服务器发一半吊住时任务会永远停在"下载中"。
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                stallCts.CancelAfter(stallTimeout);
                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), stallCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"超过 {stallTimeout.TotalSeconds:0} 秒没有收到任何数据，已停止（断点已保留）");
                }
                if (read <= 0) { _reachedEof = true; break; }
                Volatile.Write(ref _lastActivityTicks, Stopwatch.GetTimestamp());

                try
                {
                    await RandomAccess.WriteAsync(_handle!, buffer.AsMemory(0, read), pos, ct).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    throw new LocalIoException($"写入本地文件失败：{ex.Message}", ex);
                }
                pos += read;
                Interlocked.Add(ref _completed, read);
                await _limiter.ThrottleAsync(read, ct).ConfigureAwait(false);

                long now = Environment.TickCount64;
                if (now - lastReport >= 250)
                {
                    lastReport = now;
                    SampleSpeed();
                    Report(progress);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
            ArrayPool<byte>.Shared.Return(buffer);
            resp.Dispose();
        }
    }

    private async Task RunResumeAsync(SegmentedDownloadOptions opts, string part, string statePath,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        // FTP 没有 HTTP Range：续传/重启恢复必须走 FTP 自己的 REST 分支，
        // 否则会拿 SocketsHttpHandler 去请求 ftp://，连续失败后整单不可用。
        if (CurrentUrl.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase))
        {
            await RunFtpResumeAsync(opts, part, statePath, progress, ct).ConfigureAwait(false);
            return;
        }
        PreparePartFile(_handle!, _chunks.TotalLength, opts.SparsePreallocation);
        _completed = _chunks.CompletedLength;

        _chunks.ReleaseIncomplete();

        // 续传时只有一条空闲连接：先领第一个未完成段，再交给监视器继续分裂
        var firstSegs = _chunks.ClaimUnfinished(1);
        if (firstSegs.Count > 0)
            _workers.Add(RunRangeWorkerAsync(opts, firstSegs[0], progress, ct));

        var monitor = MonitorAsync(opts, statePath, _chunks.TotalLength, progress,
            id => RunRangeWorkerAsync(opts, id, progress, ct), ct);
        await Task.WhenAll(_workers).ConfigureAwait(false);
        await monitor.ConfigureAwait(false);
    }

    /// <summary>
    /// 解码 FTP URL 路径得到远端路径：逐段解码并保留 %2F 转义，避免把文件名里的编码斜杠
    /// 还原成路径分隔符；RFC 1738 末尾的 ;type=a/i/d 不属于远端路径。
    /// 解码后若含控制字符（如 %0D%0A）会拼进 FTP 命令，必须在发任何命令前拒绝。
    /// </summary>
    private static string BuildFtpRemotePath(Uri uri)
    {
        // 逐段解码并保留 %2F 转义，避免把文件名里的编码斜杠还原成路径分隔符
        string remotePath = string.Join("/", uri.AbsolutePath.Split('/')
            .Select(seg => Uri.UnescapeDataString(seg).Replace("/", "%2F")));
        // RFC 1738：FTP URL 末尾的 ;type=a/i/d 是传输类型后缀，不属于远端路径
        if (remotePath.EndsWith(";type=i", StringComparison.OrdinalIgnoreCase)
            || remotePath.EndsWith(";type=a", StringComparison.OrdinalIgnoreCase)
            || remotePath.EndsWith(";type=d", StringComparison.OrdinalIgnoreCase))
            remotePath = remotePath[..^7];
        if (FtpConnection.ContainsControlChar(remotePath))
            throw new FtpException("FTP 路径包含非法控制字符");
        return remotePath;
    }

    /// <summary>
    /// FTP 下载：没有 Range 头，等价能力是 REST(offset) + RETR。
    /// 先用 SIZE 拿总长建表，然后每条连接各开一个控制连接，从自己的 offset 起取够本段字节数。
    /// </summary>
    private async Task RunFtpAsync(SegmentedDownloadOptions opts, string part, string statePath,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        var uri = new Uri(CurrentUrl);
        string remotePath = BuildFtpRemotePath(uri);

        // FTP 没有响应头，名字只能来自 URL
        if (_desiredPath is null)
            _desiredPath = Path.Combine(opts.Directory, Sanitize(opts.FileName ?? GuessName(CurrentUrl)));

        long total;
        using (var probe = await FtpConnection.ConnectAsync(uri, ct).ConfigureAwait(false))
            total = await probe.SizeAsync(remotePath, ct).ConfigureAwait(false);

        if (total <= 0) throw new InvalidOperationException("FTP SIZE 返回 0，无法分段");

        EnsureFreeSpace(opts.Directory, total);
        _chunks.Initialize(total);
        PreparePartFile(_handle!, total, opts.SparsePreallocation);
        _ranges = true;                 // REST 总是可用，允许持续切分
        _chunks.Claim(0);

        _workers.Add(RunFtpWorkerAsync(opts, uri, remotePath, 0, progress, ct));
        var monitor = MonitorAsync(opts, statePath, total, progress,
            id => RunFtpWorkerAsync(opts, uri, remotePath, id, progress, ct), ct);

        await Task.WhenAll(_workers).ConfigureAwait(false);
        await monitor.ConfigureAwait(false);
    }

    /// <summary>
    /// FTP 续传：复用已恢复的分段表，用 REST(Start + Written) 从未完成位置继续，
    /// 而不是走 HTTP Range 路径。
    /// </summary>
    private async Task RunFtpResumeAsync(SegmentedDownloadOptions opts, string part, string statePath,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        var uri = new Uri(CurrentUrl);
        string remotePath = BuildFtpRemotePath(uri);

        if (_desiredPath is null)
            _desiredPath = Path.Combine(opts.Directory, Sanitize(opts.FileName ?? GuessName(CurrentUrl)));

        PreparePartFile(_handle!, _chunks.TotalLength, opts.SparsePreallocation);
        _completed = _chunks.CompletedLength;
        _chunks.ReleaseIncomplete();
        _ranges = true;                 // REST 总是可用，允许继续切分

        var firstSegs = _chunks.ClaimUnfinished(1);
        if (firstSegs.Count > 0)
            _workers.Add(RunFtpWorkerAsync(opts, uri, remotePath, firstSegs[0], progress, ct));

        var monitor = MonitorAsync(opts, statePath, _chunks.TotalLength, progress,
            id => RunFtpWorkerAsync(opts, uri, remotePath, id, progress, ct), ct);
        await Task.WhenAll(_workers).ConfigureAwait(false);
        await monitor.ConfigureAwait(false);
    }

    private async Task RunFtpWorkerAsync(SegmentedDownloadOptions opts, Uri uri, string remotePath, int segId,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        Interlocked.Increment(ref _connections);
        try
        {
            using var conn = await FtpConnection.ConnectAsync(uri, ct).ConfigureAwait(false);
            // 同 HTTP：REST 要落在「本段已写到的位置」，否则续传数据整体错位
            await using var stream = await conn.OpenReadAsync(remotePath, _chunks.ResumeOffset(segId), ct).ConfigureAwait(false);
            await PumpAsync(stream, segId, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (LocalIoException ex)
        {
            AbortWithFatal(ex);
        }
        catch (Exception ex)
        {
            _lastWorkerError = ex;
            _log?.Invoke($"[seg/ftp] 段 {segId} 连接失败: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
            CountIfIncomplete(segId);
            _chunks.Release(segId);
        }
    }

    /// <summary>连接管理员：连接未满时切段并开新连接（同类分段下载工具的 "可选连接"）。</summary>
    private async Task MonitorAsync(SegmentedDownloadOptions opts, string statePath, long total,
        Action<SegmentedProgress>? progress, Func<int, Task> spawn, CancellationToken ct)
    {
        // 100ms 一拍：既控制看门狗/进度上报开销，也把「连接完成 → 监视器发现空槽并补位」的
        // 等待上限从 250ms 压到 100ms（8/16 连接收尾阶段不再成片闲置）。
        var tick = TimeSpan.FromMilliseconds(100);
        // 切分只发生在「监视器醒来」的那一刻，所以 250ms 一拍意味着连接数是"每拍翻一倍"：
        // 16 连接要 4 拍 ≈ 1 秒才铺满。几秒就能下完的文件会被这一秒拖住（实测 16 连接
        // 达成率只有 86%，16 个连接里平均只有 7.9 个在工作）。
        // 起步阶段改用 40ms 的节拍，铺满后立刻落回 250ms；最多加速 40 拍兜底，
        // 避免服务器极慢（每拍都切不动）时一直空转。
        var rampTick = TimeSpan.FromMilliseconds(40);
        const int MaxFastTicks = 40;
        int maxConns = Math.Max(1, opts.MaxConnections);
        bool ramp = _ranges && maxConns > 1;
        int fastTicks = 0;
        long lastWatchdogDone = -1;
        long lastWatchdogAt = Stopwatch.GetTimestamp();
        while (!ct.IsCancellationRequested && !_chunks.IsComplete)
        {
            try { await Task.Delay(ramp ? rampTick : tick, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            int spawned = 0;

            SampleSpeed();

            // 看门狗：只要「已写入字节数」长时间不动就判定卡死。
            // 覆盖两种现实故障——
            //   1) 服务器发了一半就吊着不关连接（ReadAsync 会一直阻塞，而 HttpClient 是无限超时）；
            //   2) 连接反复失败（403 过期、404、磁盘写失败），监视器每 250ms 重新认领、又失败，循环不止。
            // 两种情况都不会有任何异常传出来，没有这条判定，任务会永远停在"下载中"。
            long watchdogDone = CompletedLength;
            if (watchdogDone != lastWatchdogDone)
            {
                lastWatchdogDone = watchdogDone;
                lastWatchdogAt = Stopwatch.GetTimestamp();
                // 有字节进账就说明连接是活的，连续失败计数清零
                Interlocked.Exchange(ref _consecutiveFailures, 0);
            }
            else if (Volatile.Read(ref _connections) == 0 && !IsReallyComplete
                     && Volatile.Read(ref _consecutiveFailures) >= MaxRetriesOf(opts))
            {
                // 连接被持续拒绝（403 过期 / 404 / 磁盘写满）：不必等满看门狗，
                // 否则用户要干等一分钟才看到一个跟真实原因无关的"没有收到数据"。
                int n = Volatile.Read(ref _consecutiveFailures);
                var cause = Volatile.Read(ref _lastWorkerError);
                string baseMsg = $"连续 {n} 次连接失败，已停止（断点已保留）";
                _failError = new IOException(cause is null ? baseMsg : $"{baseMsg}：{cause.Message}", cause);
                _stalled = true;
                _log?.Invoke($"[seg] 连续 {n} 次连接失败，停止重试（{cause?.Message ?? "无详细信息"}）");
                _abortRun?.Invoke();
                return;
            }
            else if (Stopwatch.GetElapsedTime(Math.Max(lastWatchdogAt, Interlocked.Read(ref _lastActivityTicks)))
                     > (opts.StallTimeout ?? DefaultStallTimeout))
            {
                _stalled = true;
                _log?.Invoke($"[seg] {(opts.StallTimeout ?? DefaultStallTimeout).TotalSeconds:0} 秒没有收到任何数据，判定卡死并停止");
                _abortRun?.Invoke();
                return;
            }

            // 先补领无人认领的未完成段：空槽位优先给它们（续传恢复出来的多个段、失败后被释放的段），
            // 不必像旧逻辑那样等到所有连接都掉到 0 才开始回收。
            // 这一步要在 _ranges 判断之前：服务器不支持分段时（_ranges=false）虽然没有"切分"，
            // 但先前切出去、连接又失败的尾段仍得有人取，否则永远下不完。
            int budget = Math.Max(0, maxConns - Volatile.Read(ref _connections));
            if (budget > 0)
            {
                foreach (int id in _chunks.ClaimUnfinished(budget))
                {
                    _workers.Add(spawn(id));
                    spawned++;
                }
            }

            if (!_ranges)
            {
                ramp = false;
                // 未完成段都被"刚 spawn、还没真正开始跑"的连接持有，或连接刚退出下一拍才补：
                // 这里**不能 break**（曾经因此把 4MB 文件下到 1MB 就标成已完成），
                // 继续下一拍，由"无进展看门狗"负责收尾与判失败，无限等待是安全的。
                Report(progress);
                continue;
            }

            // 剩余空槽位：切分已有段看能不能再开连接。
            // budget 直接取自 _connections（worker 入口在返回 Task 前就会同步自增），
            // 不再把 spawned 叠加进去——旧写法双重计数，导致本拍实际只能开一半槽位。
            // 挑段、切分、认领在 ChunkTable 内部同一把锁里完成：切分点会避开在途读窗口，
            // 检查点线程也不会读到"切了一半"的撕裂状态。
            budget = Math.Max(0, maxConns - Volatile.Read(ref _connections));
            if (budget > 0)
            {
                // 起步铺满时每份至少 128 KB，回落稳态后按 MinSplitSize 对半切。
                long minPiece = ramp ? Math.Max(opts.MinSplitSize, 128 * 1024) : opts.MinSplitSize;
                foreach (int id in _chunks.SplitForIdle(budget, minPiece, ramp))
                {
                    _workers.Add(spawn(id));
                    spawned++;
                }
            }

            if (ramp)
            {
                fastTicks++;
                // 起步阶段首几个快拍可能还没收到首字节（候选段 Written=0，PickSplittable 返回 null），
                // 给几次容错再退出快节拍，避免刚启动就退化回慢节拍。
                if (Volatile.Read(ref _connections) >= maxConns || fastTicks >= MaxFastTicks
                    || (spawned == 0 && fastTicks > 3))
                    ramp = false;
            }

            Report(progress);
        }
    }

    private async Task RunWorkerAsync(SegmentedDownloadOptions opts, int segId, HttpResponseMessage resp,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        Interlocked.Increment(ref _connections);
        _chunks.Claim(segId);
        try
        {
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await PumpAsync(stream, segId, progress, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (LocalIoException ex)
        {
            // 磁盘写失败重试多少次都没用：立即终止并保留真实原因
            AbortWithFatal(ex);
        }
        catch (Exception ex)
        {
            // 首包连接中途断流（服务器掐断/网络抖动）不能直接把整个任务判失败：
            // 异常抛到 Task.WhenAll 会绕过监视器的重试/续传（实测 flaky 场景一次断线就整单失败）。
            // 这里吞掉并记录，与 RunRangeWorkerAsync 一致：段在 finally 里被 Release，
            // 下一拍监视器会从已写到的偏移重新开 Range 连接续传；连续失败由看门狗兜底。
            _lastWorkerError = ex;
            _log?.Invoke($"[seg] 首连接传输中断，交由监视器重试: {ex.Message}");
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
            CountIfIncomplete(segId);
            _chunks.Release(segId);
            resp.Dispose();
        }
    }

    /// <summary>分片请求遇到 5xx/429 时在同一地址上的最大尝试次数（含首次）。</summary>
    private const int MaxRangeTransientRetries = 4;

    private async Task RunRangeWorkerAsync(SegmentedDownloadOptions opts, int segId,
        Action<SegmentedProgress>? progress, CancellationToken ct)
    {
        // 每条连接自己按顺序遍历所有地址：不要用全局镜像索引，否则同一个 worker 重试时
        // 可能又被转回那个坏地址（两个地址交替，永远试不到能用的那个）。
        Interlocked.Increment(ref _connections);
        try
        {
            int count = Math.Max(1, _urls.Count);
            for (int i = 0; i < count; i++)
            {
                string url = _urls.Count == 0 ? opts.Url : _urls[i];
                bool lastUrl = i + 1 >= count;
                try
                {
                    // 关键：从「本段已写到的位置」起请求，而不是 seg.Start。
                    // 续传/断线重连时 Written > 0，若仍从 Start 起请求、却按 Start+Written 写盘，
                    // 整段数据会平移，产出大小正确但内容错位的文件（实测在 311296 字节处开始错）。
                    if (!_chunks.TryGetRange(segId, out long start, out long endExclusive)) return;
                    if (start >= endExclusive) return;   // 本段已完成，无需再连

                    for (int retry = 0; ; retry++)
                    {
                        using var resp = await SendWithRedirectsAsync(opts, url, (start, endExclusive - 1),
                            useRange: true, ct, sendIfRange: true).ConfigureAwait(false);

                        // 首连接断流后即使不支持分段，也要防止按旧偏移拼入另一版正文。
                        if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent
                            && IsRemoteChangedResponse(resp))
                        {
                            if (!lastUrl) break;
                            AbortWithFatal(new IOException(
                                "远端文件已变化（响应版本或总长度不符），已停止以避免新旧内容混杂；请重试以重新下载最新内容"));
                            return;
                        }

                        if (resp.StatusCode == HttpStatusCode.PartialContent)
                        {
                            // 206 必须兑现请求的区间：错位 / 整包 206 / 多版本混杂都会静默写坏文件
                            if (!IsValidContentRange(resp, start, endExclusive - 1, _chunks.TotalLength,
                                    out _, out string? crError))
                            {
                                string msg = $"206 响应 Content-Range 校验失败（{url}）：{crError}";
                                _lastWorkerError = new IOException(msg);
                                _log?.Invoke($"[seg] {msg}");
                                if (!lastUrl) break;   // 换下一个地址
                                AbortWithFatal(new IOException($"{msg}；已停止以避免写坏文件（断点已保留）"));
                                return;
                            }
                            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            await PumpAsync(stream, segId, progress, ct).ConfigureAwait(false);
                            return;
                        }

                        // 5xx/429 是瞬时故障：按 Retry-After/指数退避重试，不能 100ms 一拍快速耗尽重试计数
                        if (IsTransientStatus(resp.StatusCode))
                        {
                            if (retry < MaxRangeTransientRetries - 1)
                            {
                                TimeSpan wait = RetryDelayOf(resp, retry);
                                _log?.Invoke($"[seg] 分片请求收到 {(int)resp.StatusCode}，{wait.TotalMilliseconds:0} ms 后重试（{url}，第 {retry + 1} 次）");
                                await Task.Delay(wait, ct).ConfigureAwait(false);
                                continue;
                            }
                            var transientError = new HttpRequestException(
                                $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}", null, resp.StatusCode);
                            _lastWorkerError = transientError;
                            if (!lastUrl)
                            {
                                _log?.Invoke($"[seg] {url} 返回 {(int)resp.StatusCode}，换下一个地址");
                                break;
                            }
                            return;
                        }

                        if (resp.StatusCode == HttpStatusCode.OK)
                        {
                            if (!lastUrl)
                            {
                                _log?.Invoke($"[seg] {url} 返回 200 而非 206，换下一个地址");
                                break;
                            }
                            _ranges = false;
                            // 服务器支持 Range 是运气，不支持也不该下不完：读整份、丢掉前缀、从本段起点写
                            await using var body = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            if (!await CheckPrefixAsync(body, start, ct).ConfigureAwait(false))
                            {
                                AbortWithFatal(new IOException("远端文件已变化（已下载的前缀不符），请重新下载"));
                                return;
                            }
                            await PumpAsync(body, segId, progress, ct).ConfigureAwait(false);
                            return;
                        }

                        // 其余状态（403/404/416 等）：优先换下一个地址；全部失败就交给监视器重领
                        var statusError = new HttpRequestException(
                            $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}", null, resp.StatusCode);
                        _lastWorkerError = statusError;
                        if (!lastUrl)
                        {
                            _log?.Invoke($"[seg] {url} 返回 {(int)resp.StatusCode} 而非 206，换下一个地址");
                            break;
                        }
                        return;
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (LocalIoException ex)
                {
                    // 磁盘满/只读等本地写入错误：重试没有意义，立即失败并保留真实原因
                    AbortWithFatal(ex);
                    return;
                }
                catch (Exception ex)
                {
                    _lastWorkerError = ex;
                    if (lastUrl)
                    {
                        _log?.Invoke($"[seg] {url} 连接失败：{ex.Message}");
                        return;
                    }
                    _log?.Invoke($"[seg] {url} 连接失败，换下一个地址：{ex.Message}");
                    try { await Task.Delay(200, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
            // 只要这段没下完就算一次失败——**不能只在异常里计**：
            // 服务器回 403/404 是正常响应，走的是 return 而不是 throw。
            CountIfIncomplete(segId);
            _chunks.Release(segId);
        }
    }

    private void CountIfIncomplete(int segId)
    {
        if (_chunks.IsIncomplete(segId))
            Interlocked.Increment(ref _consecutiveFailures);
    }

    /// <summary>整份响应回退到续传位置。单段没有版本依据时，逐字节核对将沿用的旧前缀。</summary>
    private async Task<bool> CheckPrefixAsync(Stream stream, long n, CancellationToken ct)
    {
        if (n <= 0) return true;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        // 多段下载的前缀可能有尚未写入的空洞，不能当成已有数据比较。
        var saved = _ifRangeValidator == null && _chunks.SegmentCount == 1
            ? ArrayPool<byte>.Shared.Rent(buffer.Length) : null;
        try
        {
            long left = n;
            while (left > 0)
            {
                int want = (int)Math.Min(buffer.Length, left);
                int read = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                if (read <= 0) throw new IOException("响应体短于分段起点，无法对齐");
                if (saved != null)
                {
                    int offset = 0;
                    while (offset < read)
                    {
                        int count = await RandomAccess.ReadAsync(_handle!, saved.AsMemory(offset, read - offset),
                            n - left + offset, ct).ConfigureAwait(false);
                        if (count == 0) return false;
                        offset += count;
                    }
                    if (!buffer.AsSpan(0, read).SequenceEqual(saved.AsSpan(0, read))) return false;
                }
                // 丢弃阶段也在收数据：刷新活性时间并受限速约束，否则大文件前缀会被看门狗误判卡死
                Volatile.Write(ref _lastActivityTicks, Stopwatch.GetTimestamp());
                await _limiter.ThrottleAsync(read, ct).ConfigureAwait(false);
                left -= read;
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (saved != null) ArrayPool<byte>.Shared.Return(saved);
        }
    }

    /// <summary>
    /// 把响应体写进目标文件；每轮都重新取 seg.End，因为管理员可能刚把本段截短。
    /// 读取 → 写入期间通过 <see cref="ChunkTable.BeginRead"/> / <see cref="ChunkTable.PrepareCommit"/>
    /// 登记"在途窗口"，切分点不会落进这段窗口；即使真的被截短，也只写实际可用的长度。
    /// </summary>
    private async Task PumpAsync(Stream stream, int segId, Action<SegmentedProgress>? progress,
        CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!_chunks.BeginRead(segId, buffer.Length, out long pos, out int want)) break;

                int read;
                try
                {
                    read = await stream.ReadAsync(buffer.AsMemory(0, want), ct).ConfigureAwait(false);
                }
                catch
                {
                    _chunks.CancelRead(segId);
                    throw;
                }
                if (read <= 0)
                {
                    _chunks.CancelRead(segId);
                    break;
                }
                Volatile.Write(ref _lastActivityTicks, Stopwatch.GetTimestamp());

                int usable = _chunks.PrepareCommit(segId, pos, read);
                if (usable <= 0) break;

                try
                {
                    await RandomAccess.WriteAsync(_handle!, buffer.AsMemory(0, usable), pos, ct)
                        .ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    _chunks.CancelRead(segId);
                    // 磁盘满/只读/配额等本地写入错误：包装成独立类型，worker 据此立即失败而不是反复重连
                    throw new LocalIoException($"写入本地文件失败：{ex.Message}", ex);
                }

                _chunks.CommitRead(segId, usable);
                Interlocked.Add(ref _completed, usable);

                // 单任务限速：多连接共享同一速率
                await _limiter.ThrottleAsync(read, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool HasBytesRange(HttpHeaders headers) =>
        headers.TryGetValues("Accept-Ranges", out var values)
        && values.Any(v => v.Contains("bytes", StringComparison.OrdinalIgnoreCase));

    private const int MaxRedirects = 10;

    /// <summary>
    /// 发送 GET 并手动逐跳处理重定向：每一跳都重新构造请求，按目标主机决定是否携带
    /// Cookie / Authorization / Referer 等敏感头（见 <see cref="HeaderOriginPolicy"/>）。
    /// 自动重定向无法在跨主机时剥离手工设置的 Cookie/Referer，会造成会话凭据泄漏。
    /// </summary>
    private async Task<HttpResponseMessage> SendWithRedirectsAsync(SegmentedDownloadOptions opts, string url,
        (long from, long to)? range, bool useRange, CancellationToken ct, bool sendIfRange = false)
    {
        string current = url;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var headerTimeout = opts.StallTimeout ?? DefaultStallTimeout;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!visited.Add(current))
                throw new HttpRequestException("重定向陷入循环");
            using var req = BuildRequest(opts, current, range, useRange, sendIfRange);
            HttpResponseMessage resp;
            using (var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headerCts.CancelAfter(headerTimeout);
                try
                {
                    resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // 无限 HttpClient.Timeout 下，服务器不回响应头会永远挂着；单独给响应头阶段一个期限
                    throw new TimeoutException($"等待响应头超时（{headerTimeout.TotalSeconds:0} 秒），已停止本次请求");
                }
            }
            if (!IsRedirectStatus(resp.StatusCode))
                return resp;

            var location = resp.Headers.Location;
            resp.Dispose();
            if (location == null)
                throw new HttpRequestException("重定向响应缺少 Location 头");
            Uri next;
            try { next = location.IsAbsoluteUri ? location : new Uri(new Uri(current), location); }
            catch (UriFormatException ex) { throw new HttpRequestException("重定向 Location 无效", ex); }
            if (next.Scheme is not ("http" or "https"))
                throw new HttpRequestException($"不支持的重定向协议: {next.Scheme}");
            current = next.AbsoluteUri;
        }
        throw new HttpRequestException($"重定向次数超过 {MaxRedirects} 次");
    }

    private static bool IsRedirectStatus(HttpStatusCode code) => code is
        HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
        or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private HttpRequestMessage BuildRequest(SegmentedDownloadOptions opts, string url, (long from, long to)? range, bool useRange, bool sendIfRange)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        bool allowSensitive = HeaderOriginPolicy.AllowsSensitiveHeaders(opts.Url, url);
        // 只有显式要求 2.0（设置里开启 Http2Enabled）才尝试 h2；默认一律 1.1。
        // 以前 null 被当成"https 用 2.0"，导致默认关闭 h2 的配置实际上仍走单 TCP 多路复用。
        var version = ResolveRequestVersion(opts);
        req.Version = version;
        req.VersionPolicy = version.Major >= 2
            ? opts.VersionPolicy
            : HttpVersionPolicy.RequestVersionOrLower;

        // 先落用户/扩展给的头（Cookie、UA、Authorization…），再补我们的默认值：
        // 反过来的话 UA 会变成两个值，站点按第一个匹配，扩展传的真实 UA 就失效了。
        if (opts.Headers is { Count: > 0 })
        {
            foreach (var raw in opts.Headers)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                int colon = raw.IndexOf(':');
                if (colon <= 0) continue;
                string name = raw[..colon].Trim();
                string value = raw[(colon + 1)..].Trim();
                if (name.Length == 0 || value.Length == 0) continue;
                // 这几个由下载器自己管：透传会破坏 Range/分片语义或分帧
                if (_dropUserAgent && name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                    continue;   // 已判定要丢弃自定义 UA，下面会补内置默认值
                if (name.Equals("Range", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Host", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("Connection", StringComparison.OrdinalIgnoreCase))
                    continue;
                // 跨主机/降级目标不重放 Cookie、Authorization、Referer 等敏感头
                if (!allowSensitive && HeaderOriginPolicy.IsSensitiveHeader(name))
                    continue;
                req.Headers.TryAddWithoutValidation(name, value);
            }
        }

        if (!req.Headers.Contains("User-Agent"))
            req.Headers.TryAddWithoutValidation("User-Agent", opts.UserAgent);
        if (!req.Headers.Contains("Accept"))
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
        // 必须 identity：压缩会改变字节流，按偏移写盘就全错位了
        req.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (allowSensitive && !string.IsNullOrWhiteSpace(opts.Referer) && !req.Headers.Contains("Referer"))
            req.Headers.TryAddWithoutValidation("Referer", opts.Referer);
        if (allowSensitive && !string.IsNullOrWhiteSpace(opts.Cookies) && !req.Headers.Contains("Cookie"))
            req.Headers.TryAddWithoutValidation("Cookie", opts.Cookies);
        if (useRange && range is { } r)
        {
            req.Headers.Range = new RangeHeaderValue(r.from, r.to);
            // 运行期远端变化保护：If-Range 不匹配时服务器回 200 整份新内容，而不是新内容的 206 分片
            if (sendIfRange && !string.IsNullOrWhiteSpace(_ifRangeValidator))
                req.Headers.TryAddWithoutValidation("If-Range", _ifRangeValidator);
        }
        return req;
    }

    private void SampleSpeed()
    {
        long now = Stopwatch.GetTimestamp();
        double seconds = (now - _lastSampleTicks) / (double)Stopwatch.Frequency;
        if (seconds < 0.4) return;
        long bytes = CompletedLength;
        _speed = (long)((bytes - _lastSampleBytes) / seconds);
        _lastSampleTicks = now;
        _lastSampleBytes = bytes;
    }

    private SegmentedProgress Report(Action<SegmentedProgress>? progress)
    {
        var p = new SegmentedProgress(TotalLength, CompletedLength, Connections, _speed,
            IsReallyComplete ? SegmentedTaskState.Completed : _state,
            _chunks.SegmentCount, FilePath ?? _desiredPath);
        progress?.Invoke(p);
        return p;
    }

    private async Task SaveStateAsync(string statePath)
    {
        if (_finished) return;   // 已完成：不能再生成状态文件，否则续传会拿着它重下一遍
        await _stateSaveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_finished) return;
            // 先刷数据再写状态：状态声称写到的字节必须在磁盘上，否则崩溃恢复是把缺失页当零读出来
            var h = _handle;
            if (h is { IsClosed: false, IsInvalid: false })
            {
                try
                {
                    if (!FlushFileBuffers(h))
                    {
                        int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                        _log?.Invoke($"[seg] 状态保存前刷盘失败（Win32 错误 {err}），跳过本次状态保存");
                        return;
                    }
                }
                catch (ObjectDisposedException) { return; }
                catch (Exception ex)
                {
                    _log?.Invoke($"[seg] 状态保存前刷盘异常，跳过本次状态保存: {ex.Message}");
                    return;
                }
            }
            var st = new SegmentedStateFile
            {
                Url = _url,
                FilePath = _desiredPath ?? "",
                TotalLength = _chunks.TotalLength,
                RangesSupported = _ranges,
                ETag = _etag,
                LastModified = _lastModified,
                Segments = _chunks.Snapshot(),
            };
            // 原子写：唯一临时文件 + Flush(true) + 原子替换；半截 JSON 会让下次把整份断点当全新下载
            string tmp = $"{statePath}.{Guid.NewGuid():N}.tmp";
            try
            {
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(st);
                await using (var fs = new FileStream(LongSafe(tmp), FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 4096, FileOptions.Asynchronous))
                {
                    await fs.WriteAsync(bytes).ConfigureAwait(false);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(LongSafe(tmp), LongSafe(statePath), overwrite: true);
            }
            catch (Exception ex)
            {
                TryDelete(tmp);
                _log?.Invoke($"[seg] 状态保存失败: {ex.Message}");
            }
        }
        finally
        {
            _stateSaveLock.Release();
        }
    }

    /// <summary>
    /// 读取并**校验**续传状态。任何越界、空洞或版本不兼容都返回 null（当作全新下载）。
    /// 这里的校验不是洁癖：一旦放行坏状态，分段表会全部"已完成"，续传直接把残缺的
    /// .kdpart 改名成目标文件，用户得到一个大小正常但内容损坏的文件。
    /// </summary>
    internal static SegmentedStateFile? TryLoadState(string path)
    {
        try
        {
            if (!File.Exists(LongSafe(path))) return null;
            var st = JsonSerializer.Deserialize<SegmentedStateFile>(File.ReadAllText(LongSafe(path)));
            if (st is null || st.TotalLength <= 0 || st.Segments is null || st.Segments.Count == 0) return null;

            // 逐段校验：Id 唯一、按 Start 排序后首尾相接、正好铺满 [0, TotalLength)。
            // 旧检查只看"区间长度之和 == 总长"，重叠+空洞互相抵消、或重复 Id（字典覆盖后少一段）
            // 都能蒙混过关，恢复后就会把残缺文件当成已完成。
            var seenIds = new HashSet<int>();
            var sorted = st.Segments.OrderBy(s => s.Start).ToList();
            long cursor = 0;
            foreach (var s in sorted)
            {
                if (s is null) return null;
                if (s.Id < 0 || !seenIds.Add(s.Id)) return null;
                if (s.Start < 0 || s.End <= s.Start || s.End > st.TotalLength) return null;
                if (s.Start != cursor) return null;
                if (s.Written < 0 || s.Written > s.End - s.Start) return null;
                cursor = s.End;
            }
            if (cursor != st.TotalLength) return null;
            st.Segments = sorted;
            return st;
        }
        catch { return null; }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>目录内同名时追加编号：name.ext → name (1).ext → name (2).ext …（与 DownloadEngine 同一套规则）。</summary>
    /// <summary>
    /// 把断点文件原子地落到目标路径，返回最终使用的路径。
    /// 不用"先判断存在再移动"：两个同名任务同时完成时都会判断为"不存在"，随后互相覆盖。
    /// 这里让 Move 充当占位操作——目标已存在会抛 IOException，换下一个候选名重试。
    /// </summary>
    private string ClaimTargetPath(string part, string desired, bool overwrite)
    {
        if (overwrite)
        {
            MoveFile(part, desired, overwrite: true);
            return desired;
        }

        for (int i = 0; i < 1000; i++)
        {
            string candidate = i == 0 ? desired : NamedCandidate(desired, i);
            try
            {
                MoveFile(part, candidate, overwrite: false);
                if (i > 0)
                    _log?.Invoke($"[seg] 目标文件已存在，自动重命名: {Path.GetFileName(desired)} → {Path.GetFileName(candidate)}");
                return candidate;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException)
                                       && Path.Exists(LongSafe(candidate)))
            {
                // 名字被占用（同名文件 **或同名目录**）：换下一个候选
            }
        }
        string fallback = NamedCandidate(desired, -1);
        MoveFile(part, fallback, overwrite: false);
        return fallback;
    }

    /// <summary>name.ext → name (i).ext；i &lt; 0 用时间戳兜底。</summary>
    private static string NamedCandidate(string path, int i)
    {
        string dir = Path.GetDirectoryName(path) ?? "";
        string stem = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        string suffix = i < 0 ? DateTime.Now.ToString("yyyyMMddHHmmssfff") : i.ToString();
        return Path.Combine(dir, $"{stem} ({suffix}){ext}");
    }

    /// <summary>
    /// 跨卷移动：断点放在 %APPDATA%（通常在 C:），下载目录可能在别的盘。
    /// File.Move 在跨卷时依赖 MoveFileEx 的 COPY_ALLOWED，不同 .NET 版本行为不一致，
    /// 这里显式先试 Move，失败再走"复制→删除"，结果一致且可预期。
    /// </summary>
    /// <summary>
    /// 把断点文件改名成目标文件。
    ///
    /// 同卷改名是一次元数据操作（微秒级），跨卷才需要真的搬数据。原来的写法对**任何**
    /// IOException 都退回"复制 → 删除"，于是"刚写完的文件被短暂独占"（杀毒软件扫描、
    /// 缩略图预览、索引服务）会把 128 MB 的改名变成整份复制——实测多花 3.3 秒，
    /// 用户看到的是"进度 100% 但还在等"。
    ///
    /// 现在按卷区分：同卷先重试改名（占用通常是毫秒级），仍失败才退化为复制并留日志；
    /// 跨卷直接复制 + 删除。
    /// </summary>
    internal static void MoveFile(string source, string target, bool overwrite)
    {
        // 目标路径可能超过 MAX_PATH（下载目录深 + 文件名长）：加前缀再做 IO，
        // 对外仍然返回原始路径，界面/元数据不受影响。
        string src = LongSafe(source);
        string dst = LongSafe(target);
        if (!SameVolume(source, target))
        {
            // 跨卷不先试 File.Move（失败可能留下半截目标），直接走可回滚的复制 + 原子替换
            MoveByCopy(src, dst, overwrite);
            return;
        }
        try
        {
            File.Move(src, dst, overwrite);
            return;
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && IsMoveTargetOccupied(dst, overwrite))
        {
            // 名字被占用（同名文件，或同名 **目录** —— 目录在 Windows 上通常体现为 UnauthorizedAccessException）：
            // 交给上层换名，不能在这里 copy 覆盖；目标是目录且 overwrite=true 时等多久也改不进去，立即失败
            throw ToMoveIOException(ex, target);
        }
        catch (IOException)
        {
            // 同卷不可能有"必须搬家"的理由：只可能是瞬时占用（杀毒扫描刚写完的文件、
            // 搜索索引、缩略图预览），或改名时内核正在回刷脏页。
            //
            // 退避策略：**每 100ms 探一次，最多等 8 秒**。
            // 早先用的是几何退避（0/20/40/…/640，累计约 1.9 秒），问题在于
            // 占用一旦在两次探测之间释放，我们还要把手上的睡眠睡完——实测 512MB 文件
            // 收尾改名 6.2 秒，其中约 1.9 秒纯粹是在睡。改成等间隔探测，释放后最迟 100ms 就能走。
            long deadline = Environment.TickCount64 + 8000;
            while (true)
            {
                try
                {
                    File.Move(src, dst, overwrite);
                    return;
                }
                catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && IsMoveTargetOccupied(dst, overwrite))
                {
                    throw ToMoveIOException(ex, target);
                }
                catch (IOException)
                {
                    if (Environment.TickCount64 >= deadline) throw;   // 等不到就按原样报错，绝不静默复制
                    Thread.Sleep(100);
                }
            }
        }
    }

    /// <summary>改名目标是否被占用：同名目录永远算占用；overwrite=false 时同名文件也算。</summary>
    private static bool IsMoveTargetOccupied(string dst, bool overwrite) =>
        Directory.Exists(dst) || (!overwrite && File.Exists(dst));

    private static IOException ToMoveIOException(Exception ex, string target) =>
        ex as IOException ?? new IOException($"目标路径已存在同名目录或无法覆盖: {target}", ex);

    /// <summary>
    /// 跨卷搬运：复制到同目录临时文件，成功后原子替换目标，最后删除源。
    /// overwrite=false 时先用 CreateNew 原子占位（失败说明名字被占），绝不删除已存在的目标文件；
    /// overwrite=true 时复制失败只清理临时文件，也不碰原有目标文件。
    /// </summary>
    internal static void MoveByCopy(string src, string dst, bool overwrite)
    {
        string dir = Path.GetDirectoryName(dst) ?? "";
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (!overwrite)
        {
            // 原子占位：只有确实由我们创建了空文件才允许在失败时删除它；File.Exists 为真时这里会抛
            try
            {
                using var _ = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }
            catch (IOException)
            {
                throw;
            }
            try { File.Copy(src, dst, overwrite: true); }
            catch
            {
                try { File.Delete(dst); } catch { }
                throw;
            }
        }
        else
        {
            string tmp = $"{dst}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(src, tmp, overwrite: false);
                File.Move(tmp, dst, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }
        try { File.Delete(src); }
        catch (IOException) { /* 源删不掉就留着：目标已经完整，用户数据没风险 */ }
        catch (UnauthorizedAccessException) { }
    }

    private const uint FsctlSetSparse = 0x000900C4;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(
        System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle handle, uint code,
        IntPtr inBuffer, uint inSize,
        IntPtr outBuffer, uint outSize,
        out uint bytesReturned, IntPtr overlapped);

    /// <summary>
    /// 预分配断点文件。
    /// 直接 SetLength 到总长会让"10GB 的文件一下载就吃掉 10GB 磁盘"，所以先给文件打上稀疏标记，
    /// 再设长度——逻辑大小仍等于远端大小（写入任意偏移都合法），但物理占用只随真实数据增长。
    /// 文件系统不支持稀疏时**不预分配**，改为按写入进度增长（任何情况下都比一次性占满好）。
    /// </summary>
    private static void PreparePartFile(SafeFileHandle handle, long total, bool sparse)
    {
        if (total <= 0) return;
        if (!sparse || !TryMarkSparse(handle)) return;
        RandomAccess.SetLength(handle, total);
    }

    private static bool TryMarkSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            return DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch { return false; }
    }

    /// <summary>可用地址：主地址 + 同协议镜像（去重，保持顺序）。</summary>
    private static IReadOnlyList<string> BuildUrlList(SegmentedDownloadOptions opts)
    {
        bool ftp = opts.Url.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase);
        var list = new List<string>();
        void Add(string? u)
        {
            if (string.IsNullOrWhiteSpace(u)) return;
            u = u.Trim();
            bool isFtp = u.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase);
            bool isHttp = u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                       || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            if (ftp ? !isFtp : !isHttp) return;                  // 协议必须一致，否则续传语义不同
            if (!list.Contains(u, StringComparer.OrdinalIgnoreCase)) list.Add(u);
        }
        Add(opts.Url);
        foreach (var m in opts.Mirrors ?? Array.Empty<string>()) Add(m);
        return list;
    }

    /// <summary>当前使用的地址（镜像轮转后变化）。</summary>
    private string CurrentUrl => _urls.Count == 0 ? "" : _urls[Math.Abs(_mirror) % _urls.Count];

    private void RotateMirror(string? reason = null)
    {
        if (_urls.Count <= 1) return;
        int next = Interlocked.Increment(ref _mirror);
        _log?.Invoke($"[seg] 切换到镜像 {_urls[Math.Abs(next) % _urls.Count]}" +
                     (reason is null ? "" : $"（原因：{reason}）"));
    }

    /// <summary>
    /// 向服务器要一次"当前版本"的校验信息（Range 0-0，只读响应头）。
    /// 有的站点不支持 HEAD，所以用 GET + Range 而不是 HEAD。
    /// RangeVerified 表示这次探测经过了有效 206 + Content-Range 校验；200 响应一律为 false。
    /// </summary>
    internal sealed record ProbeResult(bool Ok, string? ETag, string? LastModified, long Total, bool RangeVerified);

    private async Task<ProbeResult> ProbeValidatorsAsync(SegmentedDownloadOptions opts, CancellationToken ct)
    {
        using var resp = await SendWithRedirectsAsync(opts, CurrentUrl, (0, 0), useRange: true, ct)
            .ConfigureAwait(false);
        string? etag = resp.Headers.ETag?.ToString();
        string? lastModified = resp.Content.Headers.LastModified?.ToString("R");

        if (resp.StatusCode == HttpStatusCode.PartialContent)
        {
            // 只采信带有效 Content-Range 的 206；错误页/未知总长不能被当成"远端长度变了"
            if (!IsValidContentRange(resp, 0, 0, knownTotal: -1, out long crLength, out string? why))
            {
                _log?.Invoke($"[seg] 续传探测 206 响应无效（{why}），跳过远端变化判定");
                return new ProbeResult(false, etag, lastModified, -1, RangeVerified: false);
            }
            return new ProbeResult(true, etag, lastModified, crLength, RangeVerified: true);
        }
        if (resp.StatusCode == HttpStatusCode.OK)
        {
            string? mediaType = resp.Content.Headers.ContentType?.MediaType;
            if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
            {
                // 0-0 Range 探测被重定向/退化成 HTML：疑似登录页或错误页，长度与响应头不代表文件版本，
                // 不据此判定远端变化（保留断点；后续真实数据请求再按实际状态处理）。
                _log?.Invoke($"[seg] 续传探测返回 200 {mediaType}（疑似登录/错误页），跳过远端变化判定");
                return new ProbeResult(false, etag, lastModified, -1, RangeVerified: false);
            }
            long cl = resp.Content.Headers.ContentLength ?? -1;
            // 200 非 HTML 通常是"不支持 Range、回整份"的服务器：仍用长度/显式校验器发现远端变化，
            // 但 RangeVerified=false —— 不因新响应缺校验器而单独判变化。
            return new ProbeResult(true, etag, lastModified, cl, RangeVerified: false);
        }
        // 403/416/5xx 等：探测失败不是"远端变了"，按原断点继续（后续 Range 请求再按真实状态处理）
        _log?.Invoke($"[seg] 续传探测返回 HTTP {(int)resp.StatusCode}，跳过远端变化判定");
        return new ProbeResult(false, etag, lastModified, -1, RangeVerified: false);
    }

    /// <summary>
    /// 断点是否已经作废。任一信号表明"换了一份内容"就返回 true：
    /// 总长度不同（最容易判断）、ETag 不同、Last-Modified 不同。
    /// 探测失败（Ok=false，含不可信 206 与 200 HTML 疑似登录/错误页）返回 false —— 不拿这类响应误判成远端变化而清空断点。
    /// 状态里本来有校验器、这次探测却两个校验器都缺失时，仅对经过有效 206 + Content-Range 验证的探测
    /// 保守判为已变化；200 探测缺校验器不单独判变化（显式 ETag/Last-Modified 或长度不同仍判）。
    /// </summary>
    internal static bool ValidatorsChanged(SegmentedStateFile state, ProbeResult now)
    {
        if (!now.Ok) return false;
        if (now.Total > 0 && state.TotalLength > 0 && now.Total != state.TotalLength) return true;
        if (!string.IsNullOrEmpty(state.ETag) && !string.IsNullOrEmpty(now.ETag)
            && !string.Equals(state.ETag, now.ETag, StringComparison.Ordinal)) return true;
        if (!string.IsNullOrEmpty(state.LastModified) && !string.IsNullOrEmpty(now.LastModified)
            && !string.Equals(state.LastModified, now.LastModified, StringComparison.Ordinal)) return true;
        bool stateHadValidator = !string.IsNullOrEmpty(state.ETag) || !string.IsNullOrEmpty(state.LastModified);
        bool nowHasNone = string.IsNullOrEmpty(now.ETag) && string.IsNullOrEmpty(now.LastModified);
        if (now.RangeVerified && stateHadValidator && nowHasNone) return true;
        return false;
    }

    /// <summary>If-Range 校验器：强 ETag 优先；弱 ETag（W/"..."）不能作强校验器，退回 Last-Modified。</summary>
    private static string? ChooseIfRangeValidator(string? etag, string? lastModified)
    {
        if (!string.IsNullOrWhiteSpace(etag) && !etag.TrimStart().StartsWith("W/", StringComparison.OrdinalIgnoreCase))
            return etag.Trim();
        if (!string.IsNullOrWhiteSpace(lastModified)) return lastModified.Trim();
        return null;
    }

    /// <summary>
    /// 校验 206 响应头：必须带 bytes 单位的 Content-Range、起点与请求一致、终点不超出请求区间、
    /// 总长与已知总长一致，且拒绝 multipart/byteranges。不满足说明服务器返回了错位/整包/混杂数据。
    /// </summary>
    internal static bool IsValidContentRange(HttpResponseMessage resp, long requestStart, long requestEndInclusive,
        long knownTotal, out long totalLength, out string? error)
    {
        totalLength = -1;
        error = null;
        if (string.Equals(resp.Content.Headers.ContentType?.MediaType, "multipart/byteranges",
                StringComparison.OrdinalIgnoreCase))
        {
            error = "收到 multipart/byteranges（不支持多段响应）";
            return false;
        }
        var cr = resp.Content.Headers.ContentRange;
        if (cr is null || !cr.HasRange || cr.From is null || cr.To is null)
        {
            error = "缺少有效的 Content-Range";
            return false;
        }
        if (!string.Equals(cr.Unit, "bytes", StringComparison.OrdinalIgnoreCase))
        {
            error = $"Content-Range 单位不是 bytes（{cr.Unit}）";
            return false;
        }
        if (cr.From != requestStart)
        {
            error = $"Content-Range 起点 {cr.From} 与请求起点 {requestStart} 不一致";
            return false;
        }
        if (cr.To < cr.From || cr.To > requestEndInclusive)
        {
            error = $"Content-Range 终点 {cr.To} 超出请求区间 {requestStart}-{requestEndInclusive}";
            return false;
        }
        if (cr.Length is null || cr.Length <= 0)
        {
            error = "Content-Range 缺少总长度";
            return false;
        }
        if (knownTotal > 0 && cr.Length != knownTotal)
        {
            error = $"Content-Range 总长 {cr.Length} 与预期 {knownTotal} 不一致";
            return false;
        }
        long expectedLen = cr.To.Value - cr.From.Value + 1;
        if (resp.Content.Headers.ContentLength is { } cl && cl != expectedLen)
        {
            error = $"Content-Length {cl} 与 Content-Range 长度 {expectedLen} 不一致";
            return false;
        }
        totalLength = cr.Length.Value;
        return true;
    }

    /// <summary>HTTP 版本决策：null（未显式开启 HTTP/2）一律走 1.1，只有显式 Version20 才尝试 h2。</summary>
    internal static Version ResolveRequestVersion(SegmentedDownloadOptions opts)
        => opts.RequestVersion ?? HttpVersion.Version11;

    private bool IsRemoteChangedResponse(HttpResponseMessage resp)
    {
        var full = resp.StatusCode == HttpStatusCode.OK;
        if (full && resp.Content.Headers.ContentLength is { } size && size != _chunks.TotalLength)
            return true;

        // 部分 206 会省略校验器，但返回的标识不能与已固定的版本冲突。
        var tag = resp.Headers.ETag?.ToString();
        var modified = resp.Content.Headers.LastModified?.ToString("R");
        if (_etag != null && tag != null && _etag != tag) return true;
        if (_lastModified != null && modified != null && _lastModified != modified) return true;
        if (!full) return false;

        // 200 也可能是 If-Range 失配后返回的整份新文件。必须有对应标识，或至少能核对总长。
        if (_ifRangeValidator != null)
            return _ifRangeValidator != (_ifRangeValidator.StartsWith('"') ? tag : modified);
        return resp.Content.Headers.ContentLength == null || (_etag != null && tag == null);
    }

    /// <summary>致命失败：立刻中止本次运行（不走重试/看门狗），DownloadAsync 会抛出 _failError。</summary>
    private void AbortWithFatal(Exception error)
    {
        Interlocked.CompareExchange(ref _failError, error, null);
        _stalled = true;
        _abortRun?.Invoke();
    }

    /// <summary>
    /// 决定落盘名：显式指定 &gt; Content-Disposition &gt; 最终地址末段。
    /// 下载站点常见 /download?id=123、/driverdownload 这种地址，真名只在响应头或 302 目标里；
    /// Content-Disposition 统一交给宽容版 <see cref="ContentDispositionParser"/>（与 aria2 路径共用）：
    /// 强类型 ContentDispositionHeaderValue 遇到尾分号、缺 disposition 类型、未编码括号的 filename*
    /// 等真实响应头会直接解析失败，导致退回 URL 末段、存成没有后缀的临时名。
    /// </summary>
    private static string PickName(SegmentedDownloadOptions opts, string currentUrl, HttpResponseMessage? resp)
    {
        if (!string.IsNullOrWhiteSpace(opts.FileName)) return opts.FileName!;

        string? fromHeader = ContentDispositionParser.ParseFileNameFromResponse(resp);
        if (fromHeader != null) return fromHeader;

        // 没有响应头文件名时按最终地址猜：跟完 302 后 RequestUri 才是真实地址，
        // 原链接末段可能只是 /driverdownload 这种临时入口。
        string? finalUrl = resp?.RequestMessage?.RequestUri?.ToString();
        string urlForName = string.IsNullOrWhiteSpace(finalUrl) ? currentUrl : finalUrl;
        string guessed = GuessName(urlForName);
        bool hasExtension = Path.GetExtension(guessed).Length > 1;

        if (!hasExtension)
        {
            // URL 末段没有扩展名（/download?id=1、/dl/ 之类）：先看查询参数里点名的文件名
            string? fromQuery = FileNameSanitizer.NameFromQuery(urlForName);
            if (!string.IsNullOrWhiteSpace(fromQuery)) return fromQuery!;
            // 再按 Content-Type 白名单补扩展名，否则落盘成无后缀文件、双击无法用关联程序打开
            string? mediaType = resp?.Content.Headers.ContentType?.MediaType;
            string withExt = FileNameSanitizer.AddExtensionIfMissing(guessed, mediaType);
            if (!string.Equals(withExt, guessed, StringComparison.Ordinal)) return withExt;
        }
        return guessed;
    }

    private static int MaxRetriesOf(SegmentedDownloadOptions opts) => opts.MaxRetries > 0 ? opts.MaxRetries : 12;

    /// <summary>
    /// 探测阶段遇到临时错误时的总尝试次数（含首次）。
    /// 对齐 aria2 的 <c>--max-tries=5</c> 语义但更克制：4 次、退避合计最多 3.5 秒，
    /// 既能扛过 CDN 边缘节点"抖三下"的情况，也不会让死掉的地址把用户拖住十几秒。
    /// </summary>
    private const int MaxProbeRetries = 4;

    /// <summary>临时性错误：值得退避重试；404/401/403 这类是永久错误，重试只会浪费用户时间。</summary>
    private static bool IsTransientStatus(HttpStatusCode code) => code is
        HttpStatusCode.RequestTimeout or
        HttpStatusCode.TooManyRequests or
        HttpStatusCode.InternalServerError or
        HttpStatusCode.BadGateway or
        HttpStatusCode.ServiceUnavailable or
        HttpStatusCode.GatewayTimeout;

    /// <summary>优先服从服务端 Retry-After（上限 10 秒），否则 500ms 起步指数退避、封顶 4 秒。</summary>
    private static TimeSpan RetryDelayOf(HttpResponseMessage resp, int retry)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra?.Delta is { } delta && delta > TimeSpan.Zero && delta <= TimeSpan.FromSeconds(10))
            return delta;
        if (ra?.Date is { } at)
        {
            var wait = at - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero && wait <= TimeSpan.FromSeconds(10)) return wait;
        }
        return TimeSpan.FromMilliseconds(Math.Min(4000, 500 * (1 << Math.Min(retry, 3))));
    }

    /// <summary>
    /// 用 <c>Range: bytes=0-0</c> 确认服务器是否真的兑现区间请求。
    /// 只认 206：200（忽略 Range 回整份）和 416（拒绝区间）都会让"整份读取 + 跳过前缀"
    /// 的分段退化路径产生重复传输，不如一开始就单连接。
    /// 其他状态码/异常保持保守——不能因为一次探测失败就放弃多连接。
    /// </summary>
    private async Task<bool> VerifyRangeAsync(SegmentedDownloadOptions opts, CancellationToken ct)
    {
        try
        {
            using var resp = await SendWithRedirectsAsync(opts, CurrentUrl, (0, 0), useRange: true, ct)
                .ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.PartialContent)
                return IsValidContentRange(resp, 0, 0, knownTotal: -1, out _, out _);
            if (resp.StatusCode is HttpStatusCode.OK or HttpStatusCode.RequestedRangeNotSatisfiable)
                return false;
            // 401/403/404/405 等 4xx 是权限/永久错误：不能当作"支持 Range"，
            // 否则多连接分片全部失败；退回单连接至少还能靠首包 200 下完。
            if ((int)resp.StatusCode is >= 400 and < 500) return false;
            return true;   // 5xx 等瞬时状态保守维持原判断
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log?.Invoke($"[seg] Range 能力校验失败，按服务器声明的能力继续: {ex.Message}");
            return true;
        }
    }

    /// <summary>
    /// 主地址不兑现 Range 时，找一个真正回 206 的镜像，让分段连接改走它。
    /// 主地址仍会作为兜底留在列表里（镜像全挂时靠它的"整份 200"也能下完）。
    /// </summary>
    private async Task<string?> FindRangeCapableMirrorAsync(SegmentedDownloadOptions opts, CancellationToken ct)
    {
        foreach (string url in _urls)
        {
            if (string.Equals(url, CurrentUrl, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using var resp = await SendWithRedirectsAsync(opts, url, (0, 0), useRange: true, ct)
                    .ConfigureAwait(false);
                if (resp.StatusCode == HttpStatusCode.PartialContent
                    && IsValidContentRange(resp, 0, 0, knownTotal: -1, out _, out _))
                    return url;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* 单个镜像探测失败不影响其它候选 */ }
        }
        return null;
    }

    private static bool HasUserAgentHeader(SegmentedDownloadOptions opts)
        => opts.Headers?.Any(h => h != null && h.TrimStart().StartsWith("User-Agent:", StringComparison.OrdinalIgnoreCase)) == true;

    private static bool HasCookieHeader(SegmentedDownloadOptions opts)
        => opts.Headers?.Any(h => h != null && h.TrimStart().StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>跨卷时断点的落点：目标目录下的隐藏子目录。</summary>
    internal const string RelocatedPartsDirName = ".kokona-parts";

    private CancellationTokenSource? _flushCts;
    private Task? _flushLoop;

    private async Task StopPeriodicFlushAsync()
    {
        var cts = _flushCts;
        var loop = _flushLoop;
        _flushCts = null;
        _flushLoop = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { }
        if (loop is not null) { try { await loop.ConfigureAwait(false); } catch { } }
        cts.Dispose();
    }

    /// <summary>把文件脏页同步刷到磁盘（周期刷盘与收尾刷盘都用它）。</summary>
    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(
        System.Runtime.InteropServices.DllImportSearchPath.System32)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(Microsoft.Win32.SafeHandles.SafeFileHandle h);

    /// <summary>刷盘失败必须显式失败（LocalIoException）：静默忽略会让损坏文件被改名成"已完成"。</summary>
    private static void FlushOrThrow(SafeFileHandle handle, string what)
    {
        if (FlushFileBuffers(handle)) return;
        int err = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
        throw new LocalIoException($"{what}失败（Win32 错误 {err}），已保留断点",
            new IOException($"FlushFileBuffers failed with Win32 error {err}"));
    }


    /// <summary>
    /// 决定这次下载的断点目录。
    ///
    /// 同卷就用首选目录（%APPDATA%），跨卷则挪到目标盘。原因在收尾那一步：
    /// 跨卷的 <c>File.Move</c> 会退化成"整份复制 + 删除"——128MB 实测 1.1 秒（最差 5 秒），
    /// 10GB 就是一分半，这段时间界面停在 100%，用户会以为卡死。
    /// 放到目标盘后，收尾只是一次改名。
    /// </summary>
    internal static string ResolvePartsDirectory(string? preferred, string targetDir)
    {
        if (string.IsNullOrWhiteSpace(preferred)) return targetDir;
        try
        {
            return SameVolume(preferred, targetDir)
                ? preferred
                : Path.Combine(targetDir, RelocatedPartsDirName);
        }
        catch
        {
            return preferred;   // 路径非法等异常：不影响下载，退回原行为
        }
    }

    internal static bool SameVolume(string a, string b)
    {
        // 入参可能带 \\?\ 长路径前缀（也可能不带），先去前缀再比盘符，否则同一块盘会被判成"跨卷"。
        static string Root(string p)
        {
            if (p.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) p = @"\\" + p[8..];
            else if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
            return (Path.GetPathRoot(Path.GetFullPath(p)) ?? "").TrimEnd('\\', '/');
        }
        return string.Equals(Root(a), Root(b), StringComparison.OrdinalIgnoreCase);
    }

    private static void TryHideDirectory(string dir)
    {
        try { File.SetAttributes(dir, File.GetAttributes(dir) | FileAttributes.Hidden); }
        catch { /* FAT/网络盘可能不支持隐藏属性，不影响功能 */ }
    }

    /// <summary>目录为空才删；非空（别的任务还在用）就留着。</summary>
    internal static void TryRemoveEmptyDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch { /* 并发创建/占用：下次再来 */ }
    }

    /// <summary>
    /// 磁盘空间预检。写完磁盘之后再失败，用户看到的会是"没有收到数据"这种完全无关的原因；
    /// 提前算一次，能给出"需要 4 GB，D: 只剩 1.2 GB"这种能直接行动的提示。
    /// 取不到容量（网络盘 / 配额 / 权限）就跳过——测不到不代表空间不够，不能因此阻断下载。
    /// </summary>
    internal static void EnsureFreeSpace(string dir, long needed, Func<string, long?>? probe = null)
    {
        if (needed <= 0) return;
        long? free;
        try { free = probe is not null ? probe(dir) : FreeBytes(dir); }
        catch { return; }
        if (free is long f && f < needed)
            throw new IOException($"磁盘空间不足：需要 {Size(needed)}，目标盘只剩 {Size(f)}");
    }

    internal static long? FreeBytes(string dir)
    {
        string root = Path.GetPathRoot(Path.GetFullPath(dir)) ?? "";
        if (string.IsNullOrEmpty(root)) return null;
        var drive = new DriveInfo(root);
        return drive.IsReady ? drive.AvailableFreeSpace : null;
    }

    private static string Size(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.##} GB"
        : $"{bytes / (double)(1L << 20):0.#} MB";

    /// <summary>
    /// 超过 240 字符的路径加 \\?\ 前缀绕开 MAX_PATH。只在真正做文件 IO 的地方用，
    /// 对外（界面/元数据）仍然报原始路径。
    /// </summary>
    internal static string LongSafe(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 240) return path;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + path[2..];
        return @"\\?\" + Path.GetFullPath(path);
    }

    /// <summary>Windows 保留名/非法字符/长度规则统一在 <see cref="FileNameSanitizer"/>。</summary>
    private static string Sanitize(string name) => FileNameSanitizer.Sanitize(name);

    /// <summary>按地址末段猜文件名：URL 解码后再取末段（/Installer%20Pro.exe → Installer Pro.exe）。</summary>
    internal static string GuessName(string url)
    {
        try
        {
            var uri = new Uri(url);
            var seg = uri.Segments.Length > 0 ? uri.Segments[^1] : string.Empty;
            seg = seg.TrimEnd('/');
            // RFC 1738：FTP URL 末尾的 ;type=a/i/d 是传输类型后缀，不属于文件名
            if (uri.Scheme.Equals("ftp", StringComparison.OrdinalIgnoreCase)
                && (seg.EndsWith(";type=i", StringComparison.OrdinalIgnoreCase)
                    || seg.EndsWith(";type=a", StringComparison.OrdinalIgnoreCase)
                    || seg.EndsWith(";type=d", StringComparison.OrdinalIgnoreCase)))
                seg = seg[..^7];
            var name = Path.GetFileName(Uri.UnescapeDataString(seg));
            return string.IsNullOrWhiteSpace(name) ? "download" : name;
        }
        catch { return "download"; }
    }

    /// <summary>旧版 GuessName（不做 URL 解码），仅用于兼容查找旧目录里的 .kdpart 断点。</summary>
    internal static string LegacyGuessName(string url)
    {
        try
        {
            var name = Path.GetFileName(new Uri(url).AbsolutePath);
            return string.IsNullOrWhiteSpace(name) ? "download" : name;
        }
        catch { return "download"; }
    }

    public ValueTask DisposeAsync()
    {
        try { _flushCts?.Cancel(); } catch { }
        _flushCts?.Dispose();
        _flushCts = null;
        _handle?.Dispose();
        _stateSaveLock.Dispose();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>本地文件写入/刷盘失败（磁盘满、只读、配额等）。与网络异常区分：重试没有意义。</summary>
internal sealed class LocalIoException : IOException
{
    public LocalIoException(string message, Exception inner) : base(message, inner) { }
}
