using System.Collections.Concurrent;
using System.Net;


namespace KokonaDownloader.Core.Engine.Segmented;

/// <summary>
/// 分段引擎的任务池：把 <see cref="SegmentedHttpDownloader"/> 包装成 DownloadEngine 认识的
/// <see cref="DownloadTaskInfo"/>，Gid 统一以 <c>seg-</c> 前缀标识，便于与 aria2 任务区分。
/// 只接管 HTTP/HTTPS/FTP；BT/磁力仍然走 aria2（见 DownloadEngine 的路由）。
/// </summary>
public sealed class SegmentedTaskManager : IAsyncDisposable
{
    private sealed class Entry
    {
        public required string Gid;
        public required DownloadTaskInfo Info;
        /// <summary>
        /// 当前这次运行的下载器。每次 Start 都新建一个：文件句柄的生命周期与 runner 完全一致，
        /// 暂停后再继续才能干净地重新打开同一个 .kdpart（复用实例会撞上"文件正被另一个进程使用"）。
        /// </summary>
        public SegmentedHttpDownloader? Downloader;
        public CancellationTokenSource? Cts;
        public Task? Runner;
        public SegmentedTaskState State = SegmentedTaskState.Waiting;
        public long Speed;
        public int Connections;
        public long Completed;
        public long Total;
        /// <summary>单任务限速（0 = 跟随全局）。</summary>
        public long TaskLimit;
        /// <summary>本轮启动/继续已经拿到资格（防止并发 Resume 各起一个 runner 抢同一个 .kdpart）。</summary>
        public bool Starting;
        // 仅调度器让位时设置，手动暂停不得自动恢复。
        public bool RequeueAfterCancel;
        /// <summary>任务已被删除：旧引用不得再启动，等待中的 Resume 也要放弃。</summary>
        public bool Removed;
        /// <summary>暂停代次：Resume 等待旧 runner 期间用户又点了暂停，就放弃这次继续。</summary>
        public int PauseVersion;
        public string? Error;
        /// <summary>额外请求头；排队补位/继续/重启恢复都要原样带上。</summary>
        public List<string>? Headers;
        /// <summary>
        /// 调用方显式指定的文件名（用户手填/API 显式传入）；null 表示交给响应头/地址解析。
        /// 不能拿 <see cref="Info"/>.Name 顶上：它是"URL 猜的显示名"，排队补位/继续时当显式名回传，
        /// 会把 /driverdownload 这种临时名钉死成落盘名，导致 Content-Disposition 里的真名被跳过。
        /// </summary>
        public string? ExplicitFileName;
    }

    private readonly ConcurrentDictionary<string, Entry> _tasks = new();
    private readonly string _defaultDir;
    private int _defaultConnections;   // 可被 UpdateDefaults 热更新
    private readonly Action<string> _log;
    /// <summary>断点目录（%APPDATA%\KokonaDownloader\parts），与下载目录分离。</summary>
    private readonly string _partsDir;
    /// <summary>全局限速（字节/秒，0 = 不限速）；按活动任务数平分。</summary>
    private long _globalLimit;
    /// <summary>最大同时下载数（与 aria2 的 max-concurrent-downloads 对齐）。</summary>
    private int _maxConcurrent;
    private readonly Queue<string> _pending = new();
    /// <summary>任务池/排队队列的唯一锁：状态迁移与补位都在它下面完成（Queue 本身不是线程安全的）。</summary>
    private readonly object _gate = new();
    private bool _disposing;
    /// <summary>HTTPS 上是否尝试 HTTP/2（见 EngineConfig.Http2Enabled 的取舍说明）。</summary>
    private readonly bool _http2;

    public SegmentedTaskManager(string defaultDir, int defaultConnections, Action<string>? log = null,
        int maxConcurrent = 3, string? partsDir = null, bool http2 = false)
    {
        _http2 = http2;
        _defaultDir = defaultDir;
        _defaultConnections = defaultConnections;
        _maxConcurrent = Math.Max(1, maxConcurrent);
        _partsDir = string.IsNullOrWhiteSpace(partsDir) ? defaultDir : partsDir;
        _log = log ?? (_ => { });
    }

    /// <summary>全局限速变更：按当前活动任务数重新平分。</summary>
    public void SetGlobalLimit(long bytesPerSecond)
    {
        Interlocked.Exchange(ref _globalLimit, Math.Max(0, bytesPerSecond));
        ApplyFairShare();
    }

    /// <summary>单任务限速变更：与全局平分取较小值。</summary>
    public void SetTaskLimit(string gid, long bytesPerSecond)
    {
        if (!_tasks.TryGetValue(gid, out var e)) return;
        e.TaskLimit = Math.Max(0, bytesPerSecond);
        ApplyFairShare();
    }

    /// <summary>默认目录/连接数变更后，对后续新任务生效。</summary>
    public void UpdateDefaults(string? dir, int? connections)
    {
        if (!string.IsNullOrWhiteSpace(dir)) _defaultDirOverride = dir;
        if (connections is > 0) _defaultConnections = connections.Value;
    }

    private string? _defaultDirOverride;

    private void ApplyFairShare()
    {
        foreach (var e in _tasks.Values.Where(t => t.State == SegmentedTaskState.Active).ToList())
            e.Downloader?.UpdateLimit(EffectiveLimitFor(e));
    }

    /// <summary>某个任务当前应生效的速率：全局额度按活动任务平分，再与单任务限速取小。</summary>
    private long EffectiveLimitFor(Entry e)
    {
        long global = Interlocked.Read(ref _globalLimit);
        int active = Math.Max(1, _tasks.Values.Count(t => t.State == SegmentedTaskState.Active));
        long share = global > 0 ? Math.Max(1, global / active) : 0;
        return e.TaskLimit > 0
            ? (share > 0 ? Math.Min(e.TaskLimit, share) : e.TaskLimit)
            : share;
    }

    public static bool Handles(string url) =>
        url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        url.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase);

    public static bool IsSegmentedGid(string gid) => gid.StartsWith("seg-", StringComparison.Ordinal);

    /// <summary>
    /// gid 与 taskNumber 由 DownloadEngine 统一分配（与 aria2 路径同源）：
    ///   gid = "seg-" + taskNumber，taskNumber 是 yyyyMMddHHmmssfff 且由 tasks.json 最大值初始化，
    ///   因此跨重启不会撞车，也不会覆盖历史行。
    /// </summary>
    public DownloadTaskInfo Add(string gid, long taskNumber, NewTaskRequest req)
    {
        string url = req.Urls[0];
        string dir = req.Directory ?? _defaultDirOverride ?? _defaultDir;

        var info = new DownloadTaskInfo
        {
            Gid = gid,
            TaskNumber = taskNumber,
            // 文件名来自 URL 猜测（伪名已被丢弃或本来就没给）：若目录里已有同名文件，
            // 初始显示名先显示唯一化后的名字（e.bin → e (1).bin），与最终落盘名一致；
            // 真实响应头到达后 progress 会把 Name 更新为实际落盘名。
            Name = req.FileName ?? UniqueInitialName(dir, GuessName(url)),
            Dir = dir,
            Urls = req.Urls,
            Referer = req.Referer,
            State = TaskState.Waiting,
            AddedAt = DateTime.Now,
            IsBt = false,
            Split = req.Connections > 0 ? req.Connections : _defaultConnections,
            SpeedLimit = Math.Max(0, req.SpeedLimit),
        };

        var entry = new Entry
        {
            Gid = gid,
            Info = info,
            Headers = req.Headers,
            ExplicitFileName = req.FileName,
            TaskLimit = Math.Max(0, req.SpeedLimit),   // 单任务限速：之前漏接导致分段引擎路径限速完全不生效
        };
        lock (_gate)
        {
            _tasks[gid] = entry;

            if (ActiveCount() >= _maxConcurrent || _disposing)
            {
                // 排队：状态保持 Waiting，等前面的任务结束后再启动
                entry.State = SegmentedTaskState.Waiting;
                info.State = TaskState.Waiting;
                _pending.Enqueue(gid);
                _log($"[seg] {gid} 排队中（当前活动 {ActiveCount()}/{_maxConcurrent}）");
            }
            else
            {
                Start(entry, req);
            }
        }
        return info;
    }

    /// <summary>目录内已有同名文件时，为初始显示名追加编号（name.ext → name (1).ext）。</summary>
    private static string UniqueInitialName(string dir, string name)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(dir)) return name;
            if (!Path.Exists(Path.Combine(dir, name))) return name;
            string stem = Path.GetFileNameWithoutExtension(name);
            string ext = Path.GetExtension(name);
            for (int i = 1; i < 1000; i++)
            {
                string candidate = $"{stem} ({i}){ext}";
                if (!Path.Exists(Path.Combine(dir, candidate))) return candidate;
            }
            return $"{stem} ({DateTime.Now:yyyyMMddHHmmssfff}){ext}";
        }
        catch { return name; }
    }

    private void Start(Entry entry, NewTaskRequest req)
    {
        if (entry.Removed || _disposing) return;

        StartedCallback?.Invoke(entry.Gid);
        entry.Cts?.Dispose();
        entry.Cts = new CancellationTokenSource();
        var runCts = entry.Cts;
        var ct = runCts.Token;

        // 每次运行一个新 downloader：文件句柄随 runner 结束而释放，暂停→继续才不会互相踩
        var downloader = new SegmentedHttpDownloader(_log);
        entry.Downloader = downloader;

        // 先把本任务标成活动，再算额度：EffectiveLimitFor 才会把它自己计入"活动任务平分"，
        // 否则第二、第三个任务启动时会按少算一个任务的份额拿额度。
        entry.State = SegmentedTaskState.Active;
        entry.Info.State = TaskState.Active;
        long effectiveLimit = EffectiveLimitFor(entry);
        // 新任务启动时也要吃到全局/单任务额度：原先只下发 entry.TaskLimit（当时还没从 req 接过来，
        // 恒为 0），且 ApplyFairShare 只在限速变更/任务结束时调用，导致"设了限速再下载"完全不生效。
        downloader.UpdateLimit(effectiveLimit);

        var opts = new SegmentedDownloadOptions
        {
            Url = req.Urls[0],
            Mirrors = req.Urls.Count > 1 ? req.Urls.Skip(1).ToList() : null,
            Directory = req.Directory ?? _defaultDirOverride ?? _defaultDir,
            FileName = req.FileName,
            MaxConnections = req.Connections > 0 ? req.Connections : _defaultConnections,
            Referer = req.Referer,
            SpeedLimit = effectiveLimit,
            PartsDirectory = _partsDir,
            PartKey = entry.Gid,   // 按 gid 命名断点：同名不同 URL 的两个任务不会互相踩
            OverwriteTarget = req.AllowOverwriteExisting,   // 与 aria2 的 allow-overwrite 同语义，默认 false
            // 只在 https 上生效：download 侧对明文 http 会强制回 1.1（h2c 需要精确要求，对普通站点会连不上）
            RequestVersion = _http2 ? HttpVersion.Version20 : null,
            Headers = req.Headers ?? entry.Headers,
        };
        entry.Headers ??= req.Headers;

        // 活动数变了：重新平分全局额度（3 个任务先后启动时，第一个不能一直占着整份）
        ApplyFairShare();

        entry.Runner = Task.Run(async () =>
        {
            bool cancelled = false;
            try
            {
                var final = await downloader.DownloadAsync(opts, p =>
                {
                    entry.Total = p.TotalLength;
                    entry.Completed = p.CompletedLength;
                    entry.Speed = p.Speed;
                    entry.Connections = p.Connections;
                    // 进度必须**同时**写进 Info：Info 才是接口/界面读到的那份。
                    // 只写 entry 再由 Snapshot() 惰性同步的话，会有一个致命窗口——
                    // 收尾时 entry.Info.State 立刻变成 Completed，而 Info.CompletedLength
                    // 还停在上一次轮询的数字，于是"已完成 98.31%"（实测 10MB 文件差 177KB）；
                    // 任务比第一轮轮询还快时更糟：已完成，但显示 0 B / 0 B。
                    entry.Info.TotalLength = p.TotalLength;
                    entry.Info.CompletedLength = p.CompletedLength;
                    entry.Info.DownloadSpeed = p.Speed;
                    entry.Info.Connections = p.Connections;
                    // 落盘名可能因防覆盖被改成 "name (1).ext"：列表/历史显示的必须是真实文件名。
                    // 这里只更新显示名；p.FilePath 在未完成阶段只是期望路径，不能写进 Info.FilePath。
                    if (!string.IsNullOrEmpty(p.FilePath)) entry.Info.Name = Path.GetFileName(p.FilePath);
                }, ct).ConfigureAwait(false);

                // 成品路径只在 DownloadAsync 成功返回（ClaimTargetPath 已完成）后写入；
                // 异常/取消不会执行到这里，运行期 Info.FilePath 保持为空。
                if (!string.IsNullOrEmpty(final.FilePath))
                {
                    entry.Info.FilePath = final.FilePath;
                    entry.Info.Name = Path.GetFileName(final.FilePath);
                }
                SyncInfoFromEntry(entry);
                entry.State = SegmentedTaskState.Completed;
                entry.Info.State = TaskState.Completed;
                entry.Info.FinishedAt = DateTime.Now;
                NotifyTerminal(entry);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
            }
            catch (Exception ex)
            {
                SyncInfoFromEntry(entry);
                entry.State = SegmentedTaskState.Failed;
                entry.Info.State = TaskState.Failed;
                entry.Error = ex.Message;
                entry.Info.ErrorMessage = ex.Message;
                entry.Info.ErrorCode = 1;
                entry.Info.FinishedAt = DateTime.Now;
                _log($"[seg] 任务 {entry.Gid} 失败: {ex.Message}");
                NotifyTerminal(entry);
            }
            finally
            {
                entry.Speed = 0;
                entry.Connections = 0;
                try { await downloader.DisposeAsync().ConfigureAwait(false); } catch { }
                // 旧文件句柄释放后才能重新入队。用户的暂停、删除和后续启动优先。
                if (cancelled)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(entry.Cts, runCts) && !entry.Removed)
                        {
                            SyncInfoFromEntry(entry);
                            bool queue = entry.RequeueAfterCancel && !_disposing;
                            entry.RequeueAfterCancel = false;
                            entry.State = queue ? SegmentedTaskState.Waiting : SegmentedTaskState.Paused;
                            entry.Info.State = queue ? TaskState.Waiting : TaskState.Paused;
                            if (queue) _pending.Enqueue(entry.Gid);
                        }
                    }
                }
                PumpQueue();      // 让出名额给排队任务
                ApplyFairShare(); // 活动数变了，全局额度要重新平分
            }
            // 不把 ct 传给 Task.Run：ct 若在调度前已被取消，delegate 根本不会执行，
            // entry 会永久停在 Active、槽位泄漏。让 runner 一定跑起来，由 DownloadAsync 观察取消，
            // finally 也一定归还名额。
        });
    }

    /// <summary>
    /// 终态回调（仅 Completed/Failed 且任务未被删除时触发）：供上层立刻把终态元数据写进 TaskStore，
    /// 不再依赖轮询线程事后发现。回调异常只记日志，不影响 runner 收尾与槽位释放。
    /// </summary>
    internal Action<DownloadTaskInfo>? TerminalCallback { get; set; }
    internal Action<string>? StartedCallback { get; set; }

    internal bool AwaitingFirstStart(string gid)
    {
        lock (_gate) return _tasks.TryGetValue(gid, out var e) && e.Runner == null;
    }

    private void NotifyTerminal(Entry entry)
    {
        if (entry.Removed) return;
        var callback = TerminalCallback;
        if (callback is null) return;
        try { callback(entry.Info); }
        catch (Exception ex) { _log($"[seg] 终态回调异常 {entry.Gid}: {ex.Message}"); }
    }

    /// <summary>
    /// 把 entry 上的实时数字刷进 Info（接口/界面读的那份）。
    /// 终态切换前必须调一次：否则会短暂报出"已完成 + 上一拍的进度"。
    /// </summary>
    private static void SyncInfoFromEntry(Entry e)
    {
        e.Info.TotalLength = e.Total;
        e.Info.CompletedLength = e.Completed;
        e.Info.DownloadSpeed = e.Speed;
        e.Info.Connections = e.Connections;
        if (!string.IsNullOrEmpty(e.Info.FilePath)) e.Info.Name = Path.GetFileName(e.Info.FilePath);
    }

    private int ActiveCount() => _tasks.Values.Count(t => t.State == SegmentedTaskState.Active);

    /// <summary>按 aria2 实际占用调节分段队列。最后一个名额也可让出，释放时自动补位。</summary>
    internal DownloadBudget ApplySharedBudget(int slots, long rate, int ariaActive)
    {
        lock (_gate)
        {
            if (!_disposing)
            {
                _maxConcurrent = Math.Max(0, slots - ariaActive);
                if (ActiveCount() > _maxConcurrent)
                {
                    foreach (var e in _tasks.Values.Where(e => e.State == SegmentedTaskState.Active)
                                 .OrderBy(e => e.Info.TaskNumber).Skip(_maxConcurrent))
                    {
                        if (e.RequeueAfterCancel) continue;
                        e.RequeueAfterCancel = true;
                        e.Cts?.Cancel();
                    }
                }
                PumpQueue();
            }
            var budget = DownloadBudget.Split(slots, rate, ActiveCount(), ariaActive);
            if (budget.SegmentRate != Interlocked.Read(ref _globalLimit))
                SetGlobalLimit(budget.SegmentRate);
            return budget;
        }
    }

    /// <summary>并发上限热更新；放宽时立刻补位。</summary>
    public void SetMaxConcurrent(int value)
    {
        lock (_gate) _maxConcurrent = Math.Max(1, value);
        PumpQueue();
    }

    /// <summary>用任务自身信息重建一次启动请求（排队补位 / 继续共用）。</summary>
    private static NewTaskRequest RequestOf(Entry e) => new()
    {
        Urls = e.Info.Urls,
        Directory = e.Info.Dir,
        // 只传调用方当初明确给的名字；Info.Name 可能是 URL 猜的临时显示名，不能当显式文件名
        FileName = e.ExplicitFileName,
        Referer = e.Info.Referer,
        Connections = e.Info.Split,
        Headers = e.Headers,
    };

    /// <summary>有任务结束时补位。排队项用首次添加时记录的请求重建。</summary>
    private void PumpQueue()
    {
        lock (_gate)
        {
            // 关闭中不再拉起新任务：runner 的 finally 也会调到这里，否则排队任务会在
            // 关闭后继续启动并写盘。
            if (_disposing) return;

            while (ActiveCount() < _maxConcurrent && _pending.Count > 0)
            {
                string gid = _pending.Dequeue();
                if (!_tasks.TryGetValue(gid, out var e)) continue;
                // 排队期间可能被暂停/删除/已被别的路径启动：只有仍处于 Waiting 才能启动
                if (e.State != SegmentedTaskState.Waiting || e.Removed) continue;
                Start(e, RequestOf(e));
            }
        }
    }

    public List<DownloadTaskInfo> Snapshot()
    {
        foreach (var e in _tasks.Values)
        {
            e.Info.TotalLength = e.Total;
            e.Info.CompletedLength = e.Completed;
            e.Info.DownloadSpeed = e.Speed;
            e.Info.Connections = e.Connections;
        }
        return _tasks.Values.Select(e => e.Info).ToList();
    }

    public long TotalSpeed => _tasks.Values.Sum(t => t.Speed);

    /// <summary>该 gid 是否由本管理器持有（区分"形状合法但不存在"与"存在"）。</summary>
    public bool Contains(string gid) => _tasks.ContainsKey(gid);

    public DownloadTaskInfo? Get(string gid)
    {
        if (!_tasks.TryGetValue(gid, out var e)) return null;
        // 与 Snapshot 同步一次：否则 GetTaskAsync 拿到的是"上次轮询时的旧进度"
        e.Info.TotalLength = e.Total;
        e.Info.CompletedLength = e.Completed;
        e.Info.DownloadSpeed = e.Speed;
        e.Info.Connections = e.Connections;
        return e.Info;
    }

    public void Pause(string gid)
    {
        lock (_gate)
        {
            if (!_tasks.TryGetValue(gid, out var e)) return;
            e.PauseVersion++;
            e.RequeueAfterCancel = false;
            if (e.State == SegmentedTaskState.Waiting)
            {
                // 队列里的任务也要真的转成暂停：PumpQueue 只看 State，不改就会"暂停了又自己跑"
                e.State = SegmentedTaskState.Paused;
                e.Info.State = TaskState.Paused;
                return;
            }
            if (e.State != SegmentedTaskState.Active) return;
            // 同步改 State（不只是 Info.State）：ResumeAll 依赖它找出暂停任务，
            // 之前只改 Info，导致"全部暂停后再全部继续"跳过这些任务。
            e.State = SegmentedTaskState.Paused;
            e.Info.State = TaskState.Paused;
            e.Cts?.Cancel();
        }
    }

    /// <summary>
    /// 暂停全部（对应 UI 的「全部暂停」）。排队中的任务也一并转入暂停，
    /// 否则 PumpQueue 会在别的任务结束时把它拉起来——用户看到的就是"暂停了又自己跑了"。
    /// 返回实际暂停的数量。
    /// </summary>
    public int PauseAll()
    {
        lock (_gate)
        {
            // 必须先处理排队项并清空队列，再去取消活动任务：
            // runner 的 finally 会调用 PumpQueue()，此时若队列里还有人、活动数又降到 0，
            // 它会立刻把"刚被暂停的排队任务"重新拉起来 —— 用户看到的就是"暂停了又自己跑"。
            int n = 0;
            _pending.Clear();
            foreach (var e in _tasks.Values)
            {
                // 递增代次：正在等待旧 runner 退出的 Resume 会因此放弃启动
                e.PauseVersion++;
                e.RequeueAfterCancel = false;
                if (e.State == SegmentedTaskState.Waiting)
                {
                    e.State = SegmentedTaskState.Paused;
                    e.Info.State = TaskState.Paused;
                    n++;
                }
            }

            foreach (var e in _tasks.Values)
            {
                if (e.State != SegmentedTaskState.Active) continue;
                e.State = SegmentedTaskState.Paused;
                e.Info.State = TaskState.Paused;
                e.Cts?.Cancel();
                n++;
            }
            return n;
        }
    }

    /// <summary>继续全部（含重启恢复出来的暂停任务）；超出并发上限的排队等待。返回实际启动的数量。</summary>
    public async Task<int> ResumeAllAsync()
    {
        // 先拍快照再逐个调用 ResumeAsync：后者会先等旧 runner 退出，不能攥着锁等。
        List<string> gids;
        lock (_gate)
        {
            gids = _tasks.Values
                .Where(e => e.State == SegmentedTaskState.Paused && !e.Starting && !e.Removed)
                .OrderBy(e => e.Info.TaskNumber)
                .Select(e => e.Gid)
                .ToList();
        }

        int n = 0;
        foreach (string gid in gids)
            if (await ResumeAsync(gid).ConfigureAwait(false)) n++;

        if (n > 0) _log($"[seg] 继续全部：启动 {n} 个任务");
        return n;
    }

    /// <summary>
    /// 继续一个暂停的任务。必须先等上一次 runner 真正退出：它退出前仍持有
    /// `.kdpart` 的文件句柄，急着启动新 runner 会直接失败
    /// （真机表现：「失败: 文件正被另一个进程使用」）。
    /// 等待同时也保证了"暂停时保存的断点"已经落盘，续传才不会从 0 重来。
    ///
    /// 只接受 Paused：Active / Waiting / Completed / Failed 一律返回 false。
    /// 以前不检查状态，UI 连点两下"继续"会起两个 runner 抢同一个 .kdpart，
    /// 或者把正在下载的任务取消重启、超并发上限直接多开。
    /// </summary>
    public async Task<bool> ResumeAsync(string gid)
    {
        Entry e;
        int version;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(gid, out e!)) return false;
            if (e.State != SegmentedTaskState.Paused) return false;
            // 关闭中不得再入队/启动：否则队列满分支会把任务翻回 Waiting 并塞进已清空的队列
            if (e.Starting || e.Removed || _disposing) return false;
            e.Starting = true;
            version = e.PauseVersion;
        }

        await SettleRunnerAsync(e).ConfigureAwait(false);

        lock (_gate)
        {
            e.Starting = false;
            // 等待期间任务可能被删除/被别的调用继续/管理器正在关闭：
            // 必须重新确认仍是同一个 Entry、仍是 Paused 才能启动。
            if (!_tasks.TryGetValue(gid, out var current) || !ReferenceEquals(current, e)
                || e.Removed || _disposing || e.State != SegmentedTaskState.Paused
                || e.PauseVersion != version)
                return false;

            // 旧 runner 已退出，此时仍有并发限制才转入排队（等 PumpQueue 拉起）：
            // 必须在 SettleRunnerAsync 之后判断，否则旧 runner 的取消 catch 会把刚置的 Waiting 覆盖回 Paused。
            if (ActiveCount() >= _maxConcurrent)
            {
                e.State = SegmentedTaskState.Waiting;
                e.Info.State = TaskState.Waiting;
                _pending.Enqueue(gid);
                return true;
            }
            Start(e, RequestOf(e));
        }
        return true;
    }

    /// <summary>取消并等待该任务的 runner 退出（拿不到句柄/断点未落盘的问题一次解决）。</summary>
    private static async Task SettleRunnerAsync(Entry e)
    {
        e.Cts?.Cancel();
        var runner = e.Runner;
        if (runner is null || runner.IsCompleted) return;
        try { await runner.ConfigureAwait(false); } catch { /* 取消导致的异常忽略 */ }
    }

    public bool Remove(string gid, bool deleteFile)
    {
        Entry e;
        bool running;
        lock (_gate)
        {
            if (!_tasks.TryRemove(gid, out e!)) return false;
            e.Removed = true;
            running = e.State is SegmentedTaskState.Active || e.Starting;
            e.Cts?.Cancel();
        }

        // 正在下载的任务此刻还握着 .kdpart 句柄：直接删会静默失败（Windows 不允许删除被占用的文件），
        // 于是列表里没了、盘上却留下几十 MB 的孤儿断点——实测清空一个 16MB 任务就漏 16MB。
        // 这类任务等 runner 退出、句柄释放后再删。
        if (running)
        {
            _ = CleanupAfterRemovalAsync(e, deleteFile);
            return true;
        }

        DeleteFilesNow(e, deleteFile);
        return true;
    }

    private async Task CleanupAfterRemovalAsync(Entry e, bool deleteFile)
    {
        try { if (e.Runner is { } r) await r.ConfigureAwait(false); } catch { /* 取消导致的异常忽略 */ }
        DeleteFilesNow(e, deleteFile);
    }

    /// <summary>删除用户文件（可选）与任务私有的断点/状态文件。</summary>
    private void DeleteFilesNow(Entry e, bool deleteFile)
    {
        // 只有已完成的任务才有"本任务的成品"落盘（Info.FilePath 仅在完成时由 ClaimTargetPath 结果写入）；
        // 未完成时数据还在 .kdpart，不能把 Info.FilePath 当成品删，避免误删目录里同名的用户已有文件。
        if (deleteFile && e.State == SegmentedTaskState.Completed && !string.IsNullOrEmpty(e.Info.FilePath))
        {
            try { if (File.Exists(e.Info.FilePath)) File.Delete(e.Info.FilePath); }
            catch (Exception ex) { _log($"[seg] 删除文件失败 {e.Info.FilePath}: {ex.Message}"); }
        }
        // 断点与状态文件属于任务私有数据：任务被删掉后不该继续占着磁盘
        DeletePartsFor(e.Gid, e.Info.Dir);
    }

    /// <summary>
    /// 按 gid + 目标目录清理任务私有断点/状态文件（含跨卷 .kokona-parts 与旧版 %APPDATA% 遗留位置）。
    /// 供历史行删除/清空/修剪时调用：这类任务已不在内存池里，<see cref="Remove"/> 的清理路径走不到。
    /// </summary>
    internal bool DeletePartsFor(string gid, string? targetDir)
    {
        bool any = false;
        string part;
        try { part = PartPath(gid, targetDir); }
        catch (Exception ex)
        {
            _log($"[seg] 推导断点路径失败 {gid}: {ex.Message}");
            return false;
        }
        var candidates = new List<string> { part };
        // 旧版断点统一在 _partsDir；跨卷/目录缺失时也顺手清一下遗留位置
        try
        {
            var legacy = Path.Combine(_partsDir, $"{gid}.kdpart");
            if (!string.Equals(Path.GetFullPath(legacy), Path.GetFullPath(part), StringComparison.OrdinalIgnoreCase))
                candidates.Add(legacy);
        }
        catch { /* 路径非法：只清推导出的路径 */ }

        foreach (var p in candidates)
        {
            try { if (File.Exists(p)) { File.Delete(p); any = true; } }
            catch (Exception ex) { _log($"[seg] 删除断点失败 {p}: {ex.Message}"); }
            try { if (File.Exists(p + ".state.json")) { File.Delete(p + ".state.json"); any = true; } } catch { }
            // 跨卷时断点放在目标盘的隐藏目录里，空了就一起收掉
            SegmentedHttpDownloader.TryRemoveEmptyDirectory(Path.GetDirectoryName(p) ?? "");
        }
        return any;
    }

    /// <summary>
    /// 启动时清理孤儿断点：磁盘上有 .kdpart、但任务池/未完成元数据里已经没有对应任务。
    ///
    /// 这些是"下载中被删除/清空"留下的（旧版本删除时文件还被占着，删不掉），
    /// 一个 16MB 的任务就漏 16MB，日积月累很可观。启动时没有任务在跑，删除是安全的。
    /// 扫描范围包括 _partsDir 与各已知下载目录下的跨卷 .kokona-parts；
    /// alive 只认任务池与未完成元数据（历史终态行的断点不再永久豁免，DATA-M7）。
    /// </summary>
    public int SweepOrphanParts(IEnumerable<TaskMeta> known, TimeSpan? minAge = null)
    {
        var alive = new HashSet<string>(_tasks.Keys, StringComparer.Ordinal);
        var scanDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(_partsDir))
        {
            roots.Add(_partsDir);
            scanDirs.Add(_partsDir);
        }
        var metaList = known.ToList();
        foreach (var m in metaList)
        {
            if (m.FinishedAt == null && string.IsNullOrEmpty(m.FinalState) && !string.IsNullOrWhiteSpace(m.Gid))
                alive.Add(m.Gid);
            AddRelocatedScanDir(m.Dir, scanDirs, roots);
        }
        foreach (var e in _tasks.Values) AddRelocatedScanDir(e.Info.Dir, scanDirs, roots);
        AddRelocatedScanDir(_defaultDir, scanDirs, roots);
        AddRelocatedScanDir(_defaultDirOverride, scanDirs, roots);

        // 只清"足够旧"的：万一元数据因崩溃没落盘，当天刚下的断点还要留给用户续传
        var cutoff = DateTime.UtcNow - (minAge ?? TimeSpan.FromHours(24));
        int removed = 0;
        string partsRoot = string.Empty;
        try { if (!string.IsNullOrWhiteSpace(_partsDir)) partsRoot = Path.GetFullPath(_partsDir); } catch { }

        foreach (var dir in roots)
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.EnumerateFiles(dir, "seg-*.kdpart*"))
                {
                    string name = Path.GetFileName(f);
                    int dot = name.IndexOf(".kdpart", StringComparison.Ordinal);
                    string gid = dot > 0 ? name[..dot] : "";
                    if (gid.Length == 0 || alive.Contains(gid)) continue;
                    try
                    {
                        if (File.GetLastWriteTimeUtc(f) > cutoff) continue;
                        long size = new FileInfo(f).Length;
                        File.Delete(f);
                        if (name.EndsWith(".kdpart", StringComparison.Ordinal)) removed++;
                        _log($"[seg] 已清理孤儿断点 {name}（{size / 1024 / 1024} MB）");
                    }
                    catch (Exception ex) { _log($"[seg] 清理孤儿断点失败 {name}: {ex.Message}"); }
                }
                // 跨卷隐藏目录清空后顺手收掉（_partsDir 本身保留）
                try
                {
                    var full = Path.GetFullPath(dir);
                    if (!string.Equals(full, partsRoot, StringComparison.OrdinalIgnoreCase))
                        SegmentedHttpDownloader.TryRemoveEmptyDirectory(dir);
                }
                catch { }
            }
            catch (Exception ex) { _log($"[seg] 扫描孤儿断点失败 {dir}: {ex.Message}"); }
        }
        return removed;
    }

    /// <summary>登记某个下载目录下可能存在的跨卷断点目录（.kokona-parts）到扫描集合。</summary>
    private static void AddRelocatedScanDir(string? downloadDir, HashSet<string> seen, List<string> roots)
    {
        if (string.IsNullOrWhiteSpace(downloadDir)) return;
        try
        {
            var relocated = Path.Combine(downloadDir.Trim(), SegmentedHttpDownloader.RelocatedPartsDirName);
            if (seen.Add(relocated)) roots.Add(relocated);
        }
        catch { /* 非法路径忽略 */ }
    }

    /// <summary>
    /// 任务断点路径（与 DownloadAsync 内的命名规则必须一致）。
    /// 必须把目标目录传进来：跨卷时断点会挪到目标盘的隐藏子目录，否则这里会指向一个不存在的路径，
    /// 删除任务时留下孤儿断点、重启恢复时又判断为"断点不存在"而丢掉任务。
    /// </summary>
    private string PartPath(string gid, string? targetDir)
        => Path.Combine(SegmentedHttpDownloader.ResolvePartsDirectory(_partsDir, targetDir ?? _defaultDir), $"{gid}.kdpart");

    /// <summary>
    /// 重启恢复：把上次没下完的任务按「已暂停」重建进任务池。
    /// 刻意不自动开跑 —— 与 aria2 会话恢复一致（重启后不该偷偷占带宽），用户点「继续」才续传。
    /// 只有断点文件仍在时才恢复；否则那只是个永远失败的壳子，不如让用户重新添加。
    /// </summary>
    public int Restore(IEnumerable<TaskMeta> metas)
    {
        int restored = 0;
        foreach (var m in metas)
        {
            if (!IsSegmentedGid(m.Gid) || _tasks.ContainsKey(m.Gid)) continue;
            // Completed/Removed 终态不恢复；Failed（或旧版撕裂的 FinishedAt 非空但 FinalState 为空）
            // 只要断点仍在就恢复为已暂停，允许用户继续续传（DATA-M7）。
            bool terminal = m.FinishedAt is not null || !string.IsNullOrEmpty(m.FinalState);
            if (terminal && m.FinalState is "Completed" or "Removed") continue;

            string part = PartPath(m.Gid, m.Dir ?? _defaultDir);
            if (!File.Exists(part))
            {
                // 跨卷改造前断点统一在 %APPDATA%：先搬过来，否则这个暂停中的任务会被当成
                // "断点丢了"直接丢弃，用户昨天下的 90% 凭空消失。
                // 只发生一次（之后就在目标盘了），启动时没有句柄占用，搬是安全的。
                string legacy = Path.Combine(_partsDir, $"{m.Gid}.kdpart");
                if (File.Exists(legacy))
                {
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
                        File.Move(legacy, part);
                        if (File.Exists(legacy + ".state.json") && !File.Exists(part + ".state.json"))
                            File.Move(legacy + ".state.json", part + ".state.json");
                        _log($"[seg] 断点已迁移到目标盘: {m.Gid}");
                    }
                    catch (Exception ex)
                    {
                        _log($"[seg] 断点迁移失败（该任务将无法续传）: {ex.Message}");
                    }
                }
            }
            bool hasPart = File.Exists(part);
            if (!hasPart && (terminal || !m.AwaitingFirstStart || m.Urls.FirstOrDefault() is not { Length: > 0 } url
                             || !Handles(url))) continue;
            if (terminal)
            {
                // 清除终态标记：恢复后的任务重新成为"未完成"，避免与历史行重复或下次启动又被当成失败记录
                m.FinishedAt = null;
                m.FinalState = null;
                m.ErrorCode = 0;
                m.ErrorMessage = null;
            }

            var st = hasPart ? SegmentedHttpDownloader.TryLoadState(part + ".state.json") : null;
            long total = st?.TotalLength ?? 0;
            long completed = st is null
                ? 0
                : st.Segments.Sum(s => Math.Min(s.Written, Math.Max(0, s.End - s.Start)));

            // 断点状态里记着上次解析出的真实落盘名（可能是响应头里的名字，而不是 URL 末段的临时名）。
            // 恢复出来的行直接显示它；元数据里的名字若只是 URL 猜测/初始唯一化显示名，继续时不能当显式文件名回传。
            string guessed = GuessName(m.Urls.FirstOrDefault() ?? "");
            string? stateName = string.IsNullOrWhiteSpace(st?.FilePath) ? null : Path.GetFileName(st!.FilePath);
            bool nameIsExplicit;
            if (m.ExplicitFileName != null)
            {
                // 新元数据：空串表示明确非显式名；非空时必须与初始显示名一致才算显式名
                nameIsExplicit = m.ExplicitFileName.Length > 0
                    && string.Equals(m.ExplicitFileName, m.Name, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                // 旧版元数据没有 ExplicitFileName 字段，沿用按 URL 末段猜测对比的启发式
                nameIsExplicit = !string.IsNullOrWhiteSpace(m.Name)
                    && !string.Equals(m.Name, guessed, StringComparison.OrdinalIgnoreCase);
            }

            var info = new DownloadTaskInfo
            {
                Gid = m.Gid,
                TaskNumber = m.TaskNumber,
                Name = !string.IsNullOrWhiteSpace(stateName)
                    ? stateName!
                    : (string.IsNullOrWhiteSpace(m.Name) ? guessed : m.Name),
                Dir = m.Dir ?? _defaultDir,
                Urls = m.Urls,
                Referer = m.Referer,
                State = TaskState.Paused,
                AddedAt = m.AddedAt,
                IsBt = false,
                Split = m.SegmentConnections > 0 ? m.SegmentConnections : _defaultConnections,
                TotalLength = total,
                CompletedLength = completed,
                SpeedLimit = Math.Max(0, m.SpeedLimit),
            };

            // 重启恢复：请求头从元数据带回来，否则需要鉴权的下载会 403

            _tasks[m.Gid] = new Entry
            {
                Gid = m.Gid,
                Info = info,
                State = SegmentedTaskState.Paused,
                Total = total,
                Completed = completed,
                Headers = m.Headers,
                TaskLimit = Math.Max(0, m.SpeedLimit),
                ExplicitFileName = nameIsExplicit
                    ? (string.IsNullOrEmpty(m.ExplicitFileName) ? m.Name : m.ExplicitFileName)
                    : null,
            };
            restored++;
        }

        if (restored > 0) _log($"[seg] 已恢复 {restored} 个未完成任务（状态：已暂停）");
        return restored;
    }

    private static string GuessName(string url) => SegmentedHttpDownloader.GuessName(url);

    /// <summary>
    /// 停止所有 runner 的公共前半段：置关闭标志、清空排队队列、递增代次并取消全部任务，
    /// 返回仍需等待的未完成 runner 列表；原本排队中的任务转为 Paused 保留在池中。
    /// </summary>
    private List<Task> BeginStopAll()
    {
        List<Task> runners = new();
        lock (_gate)
        {
            _disposing = true;
            _pending.Clear();
            foreach (var e in _tasks.Values)
            {
                e.PauseVersion++;
                e.RequeueAfterCancel = false;
                if (e.State == SegmentedTaskState.Waiting)
                {
                    e.State = SegmentedTaskState.Paused;
                    e.Info.State = TaskState.Paused;
                }
                e.Cts?.Cancel();
                if (e.Runner is { } r && !r.IsCompleted) runners.Add(r);
            }
        }
        return runners;
    }

    /// <summary>
    /// 优雅停止用：取消所有 runner 并等待它们收尾，再返回。正常取消会走 Paused 并落盘断点状态，
    /// 不触发终态回调；若某个任务恰在取消生效前完成/失败，则其终态回调也会在等待期间执行完。
    /// 不清空任务池，Stop 之后仍可查询到 Paused 状态，直到 <see cref="DisposeAsync"/> 才清空。
    /// </summary>
    internal async Task StopAllForShutdownAsync()
    {
        var runners = BeginStopAll();
        if (runners.Count == 0) return;
        try { await Task.WhenAll(runners).ConfigureAwait(false); }
        catch { /* runner 自身的取消/收尾异常忽略：状态由 runner 自己落定 */ }
    }

    /// <summary>
    /// 快速退出用（同步、有界等待）：取消所有 runner 并最多等 <paramref name="timeoutMs"/> 毫秒，
    /// 让运行中的任务把断点状态写盘（正常取消走 Paused 不触发终态回调；恰在取消前完成/失败的才触发）；
    /// 不在此释放 downloader（runner 的 finally 负责，超时则随进程退出）。
    /// </summary>
    internal void StopAllForExit(int timeoutMs = 1500)
    {
        var runners = BeginStopAll();
        if (runners.Count == 0) return;
        long deadline = Environment.TickCount64 + Math.Max(0, timeoutMs);
        foreach (var runner in runners)
        {
            long remaining = deadline - Environment.TickCount64;
            if (remaining <= 0) break;
            try { runner.Wait((int)Math.Min(remaining, int.MaxValue)); }
            catch { /* 取消/收尾异常或超时忽略 */ }
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposing = true;
            _pending.Clear();   // 关闭后绝不能再拉起排队任务写盘
        }

        foreach (var e in _tasks.Values)
        {
            e.Cts?.Cancel();
            if (e.Runner is not null)
            {
                try { await e.Runner.ConfigureAwait(false); } catch { }
            }
            if (e.Downloader is { } d) { try { await d.DisposeAsync().ConfigureAwait(false); } catch { } }
        }
        _tasks.Clear();
    }
}
