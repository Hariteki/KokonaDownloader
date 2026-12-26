using System.Text.Json;
using System.Text.Json.Serialization;

namespace KokonaDownloader.Core.Engine.Segmented;

/// <summary>
/// 分段表：一条记录对应一个 HTTP 区间请求。
/// 记录语义复刻自同类分段下载工具任务日志中的 "chunk registry"（startPos / nextID）：
///   - 记录按 id 单链表串联，nextID = -1 表示链尾；
///   - 新连接到来时，把「当前正在下载且剩余最多」的段的**剩余区间对半切开**，
///     前段留给原连接继续读，后段交给新连接；
///   - 切点必须落在剩余区间的中间，不能落在"当前已写入位置"：后者会把正在传输的连接
///     当场截断（剩余归零→立刻退出），槽位被新连接顶替，实际只有单连接在传
///     （实测 6MB 只跑出 744KB/s ≈ 单连接限速）。
///
/// 并发：分段表由监视器线程（切分/认领）、各 worker 线程（推进 Written）和检查点线程
/// （Snapshot）同时访问，因此所有读写都必须经过本类的锁。唯一例外是 <see cref="Segments"/>
/// 这个活视图——它只给单线程调用方（测试/初始化）用，跨线程访问请走下面的线程安全方法。
/// </summary>
public sealed class ChunkTable
{
    /// <summary>段：区间为 [Start, End)，End 不含。</summary>
    public sealed class Segment
    {
        public int Id { get; init; }
        public long Start { get; set; }
        /// <summary>
        /// 区间结束（不含）。管理员会截短它，worker 每轮重读，故用字段而非属性。
        /// 必须标 [JsonInclude]：System.Text.Json 默认只序列化属性，漏了这个字段会导致
        /// 续传状态里 End 全是 0 —— 恢复后所有段都被判成"已完成"，直接产出损坏文件。
        /// </summary>
        [JsonInclude]
        public long End;
        /// <summary>本段已写入字节数。</summary>
        public long Written { get; set; }
        public int NextId { get; set; } = -1;
        public bool Owned { get; set; }

        /// <summary>
        /// 本段当前有一个读请求在途，最多还会写入这么多字节（不持久化）。
        /// 切分点必须避开这段"在途窗口"：读请求发出时按旧 End 定好长度，若期间管理员把 End
        /// 截短到窗口内，旧连接会把新尾段的数据覆盖掉（Written 也会超过 Length）。
        /// </summary>
        [JsonIgnore] public int Pending;

        [JsonIgnore] public long Length => End - Start;
        [JsonIgnore] public long Remaining => Length - Written;
        [JsonIgnore] public bool IsComplete => Remaining <= 0;
        /// <summary>允许切分的最左位置：已写字节 + 在途字节都不能被切走。</summary>
        [JsonIgnore] public long Cursor => Start + Written + Pending;
    }

    private readonly object _gate = new();
    private readonly Dictionary<int, Segment> _segments = new();
    private int _nextId;
    private long _totalLength;

    /// <summary>活视图：仅限单线程调用方（测试、初始化阶段）。跨线程请用线程安全方法。</summary>
    public IReadOnlyDictionary<int, Segment> Segments => _segments;

    public int HeadId { get; private set; } = 0;

    public long TotalLength { get { lock (_gate) return _totalLength; } }

    public long CompletedLength
    {
        get { lock (_gate) return CompletedLengthLocked(); }
    }

    public long Remaining
    {
        get { lock (_gate) return _totalLength - CompletedLengthLocked(); }
    }

    public int ActiveCount
    {
        get { lock (_gate) return _segments.Values.Count(s => s.Owned && !s.IsComplete); }
    }

    public int SegmentCount
    {
        get { lock (_gate) return _segments.Count; }
    }

    public bool IsComplete
    {
        get
        {
            lock (_gate) return _segments.Count > 0 && _segments.Values.All(s => s.IsComplete);
        }
    }

    private long CompletedLengthLocked() =>
        _segments.Values.Sum(s => Math.Min(s.Written, Math.Max(0, s.Length)));

    /// <summary>建初始状态：整个文件是单段，等价于 同类下载工具日志里的 "record 0: startPos 0, nextID -1"。</summary>
    public void Initialize(long totalLength)
    {
        lock (_gate)
        {
            _segments.Clear();
            _totalLength = totalLength;
            _nextId = 0;
            var head = new Segment { Id = 0, Start = 0, End = totalLength, NextId = -1 };
            _segments[0] = head;
            HeadId = 0;
            _nextId = 1;   // 关键：0 已被头段占用，新段必须从 1 开始，否则会覆盖头段
        }
    }

    /// <summary>恢复已有分段（续传）。</summary>
    public void Restore(long totalLength, IEnumerable<Segment> segments)
    {
        lock (_gate)
        {
            _segments.Clear();
            _totalLength = totalLength;
            foreach (var s in segments)
            {
                s.Owned = false;
                s.Pending = 0;
                _segments[s.Id] = s;
            }
            HeadId = _segments.Count == 0 ? -1 : _segments.Keys.Min();
            _nextId = _segments.Count == 0 ? 0 : _segments.Keys.Max() + 1;
        }
    }

    /// <summary>挑一个可切的段：正在下载、剩余最多、且剩余量足以切成两半。</summary>
    public Segment? PickSplittable(long minTailBytes)
    {
        lock (_gate) return PickSplittableLocked(minTailBytes);
    }

    private Segment? PickSplittableLocked(long minTailBytes)
    {
        Segment? best = null;
        foreach (var s in _segments.Values)
        {
            if (!s.Owned || s.IsComplete) continue;
            // 只能用「已写到位置」当切点；在途读取窗口也算已占用，切不得
            if (s.Written <= 0) continue;
            long cursor = s.Cursor;
            if (s.End - cursor < Math.Max(minTailBytes, 64 * 1024)) continue;
            if (best is null || s.Remaining > best.Remaining) best = s;
        }
        return best;
    }

    /// <summary>
    /// 把指定段的**剩余区间**（已写位置之后）均分成 <paramref name="parts"/> 份：原段保留最前一份，
    /// 其余以尾段形式返回（按 Start 升序）。用于起步阶段一次性把空闲连接槽位铺满：
    /// 先前逐次“对半切同一条段”且新尾段还没写字节、不可再切，会切出 64/32/16/8… 的失衡分段，
    /// 先完成的连接只能等待，收尾平均并发明显掉下来。
    /// 每份至少 <paramref name="minPiece"/> 字节（且原段首份必须容纳已写字节），不够就自动减少份数。
    /// 不修改 Owned 状态（由调用方决定是否认领）。
    /// </summary>
    public List<Segment> SplitRemainingEvenly(int segmentId, int parts, long minPiece)
    {
        lock (_gate) return SplitRemainingEvenlyLocked(segmentId, parts, minPiece);
    }

    private List<Segment> SplitRemainingEvenlyLocked(int segmentId, int parts, long minPiece)
    {
        var tails = new List<Segment>();
        if (!_segments.TryGetValue(segmentId, out var seg) || parts < 2) return tails;
        long cursor = seg.Cursor;
        long remaining = seg.End - cursor;
        if (remaining <= 0) return tails;

        // 首份必须同时容纳「已写字节 + 在途字节」，否则切点会落进正在传输的窗口
        long need = Math.Max(1, Math.Max(minPiece, cursor - seg.Start));
        long maxParts = remaining / need;
        int n = (int)Math.Min((long)parts, Math.Min(int.MaxValue, maxParts));
        if (n < 2) return tails;

        long part = remaining / n;
        if (part <= 0) return tails;

        // 从最右侧的边界往左切：每次 Split 都在当前 seg.End 左侧，切下的尾段彼此首尾相接。
        long origEnd = seg.End;
        for (int t = 1; t < n; t++)
        {
            long pos = origEnd - (long)t * part;
            tails.Add(SplitLocked(segmentId, pos));
        }
        tails.Sort((a, b) => a.Start.CompareTo(b.Start));
        return tails;
    }

    /// <summary>
    /// 在 pos 处切开一个段，返回新建的尾段（由新连接领走）。
    /// 原段被截断到 pos —— 这正是分段引擎让旧连接"读到自己边界就停"的做法。
    /// pos 必须落在「已写 + 在途」之后，否则会切走旧连接正在读取的数据。
    /// </summary>
    public Segment Split(int segmentId, long pos)
    {
        lock (_gate) return SplitLocked(segmentId, pos);
    }

    private Segment SplitLocked(int segmentId, long pos)
    {
        var seg = _segments[segmentId];
        long floor = seg.Cursor;
        if (pos <= seg.Start || pos >= seg.End || pos < floor)
            throw new ArgumentOutOfRangeException(nameof(pos),
                $"pos={pos} 不在段 [{floor},{seg.End}) 内（Start={seg.Start} Written={seg.Written} Pending={seg.Pending}）");

        var tail = new Segment
        {
            Id = _nextId++,
            Start = pos,
            End = seg.End,
            NextId = seg.NextId,
            Written = 0,
        };
        seg.End = pos;
        seg.NextId = tail.Id;
        _segments[tail.Id] = tail;
        return tail;
    }

    /// <summary>把没下完的段重新标记为未领取，供下一轮连接接手（用于断线重连）。</summary>
    public void Release(int segmentId)
    {
        lock (_gate)
        {
            if (_segments.TryGetValue(segmentId, out var s)) s.Owned = false;
        }
    }

    /// <summary>把续传恢复出来的所有未完成段统一置为未领取。</summary>
    public void ReleaseIncomplete()
    {
        lock (_gate)
        {
            foreach (var s in _segments.Values)
                if (!s.IsComplete) s.Owned = false;
        }
    }

    public void Claim(int segmentId)
    {
        lock (_gate)
        {
            if (_segments.TryGetValue(segmentId, out var s)) s.Owned = true;
        }
    }

    /// <summary>按顺序取下一个未完成且无人认领的段。</summary>
    public Segment? ClaimNextUnfinished()
    {
        lock (_gate) return ClaimNextUnfinishedLocked();
    }

    private Segment? ClaimNextUnfinishedLocked()
    {
        foreach (var s in _segments.Values.OrderBy(s => s.Start))
        {
            if (!s.IsComplete && !s.Owned)
            {
                s.Owned = true;
                return s;
            }
        }
        return null;
    }

    /// <summary>一次认领多个未完成段（监视器补空槽用）。</summary>
    public List<int> ClaimUnfinished(int max)
    {
        var ids = new List<int>();
        if (max <= 0) return ids;
        lock (_gate)
        {
            while (ids.Count < max)
            {
                var s = ClaimNextUnfinishedLocked();
                if (s is null) break;
                ids.Add(s.Id);
            }
        }
        return ids;
    }

    /// <summary>
    /// 供监视器一次性完成「挑段 + 切分 + 认领尾段」：整个过程持同一把锁，
    /// 避免切分途中状态被检查点线程读成撕裂快照。
    /// <paramref name="evenSpread"/> 为 true 时把最大段的剩余区间均分给所有空槽位（起步铺满），
    /// 否则每次切剩余区间的中点。
    /// </summary>
    public List<int> SplitForIdle(int maxNew, long minPiece, bool evenSpread)
    {
        var ids = new List<int>();
        if (maxNew <= 0) return ids;
        lock (_gate)
        {
            if (evenSpread)
            {
                var candidate = PickSplittableLocked(minPiece);
                if (candidate is null) return ids;
                foreach (var tail in SplitRemainingEvenlyLocked(candidate.Id, maxNew + 1, minPiece))
                {
                    tail.Owned = true;
                    ids.Add(tail.Id);
                }
            }
            else
            {
                while (ids.Count < maxNew)
                {
                    var candidate = PickSplittableLocked(minPiece);
                    if (candidate is null) break;
                    long cursor = candidate.Cursor;
                    long pos = cursor + (candidate.End - cursor) / 2;
                    if (pos >= candidate.End) break;
                    var tail = SplitLocked(candidate.Id, pos);
                    tail.Owned = true;
                    ids.Add(tail.Id);
                }
            }
        }
        return ids;
    }

    /// <summary>worker 取本段可读位置与本次请求长度上限；同时登记"在途窗口"。</summary>
    public bool BeginRead(int segmentId, int maxBytes, out long pos, out int want)
    {
        lock (_gate)
        {
            pos = 0;
            want = 0;
            if (!_segments.TryGetValue(segmentId, out var seg)) return false;
            pos = seg.Start + seg.Written;
            long room = seg.End - pos;
            if (room <= 0)
            {
                seg.Pending = 0;
                return false;
            }
            want = (int)Math.Min(maxBytes, room);
            seg.Pending = want;
            return want > 0;
        }
    }

    /// <summary>
    /// 读回数据后计算实际可写字节数（切分可能已经把 End 截短），并继续保留在途窗口直到提交。
    /// 返回值 0 表示本段已被切走全部剩余空间，应停止写入。
    /// </summary>
    public int PrepareCommit(int segmentId, long pos, int read)
    {
        lock (_gate)
        {
            if (!_segments.TryGetValue(segmentId, out var seg)) return 0;
            long usable = Math.Min(read, Math.Max(0, seg.End - pos));
            seg.Pending = (int)usable;
            return (int)usable;
        }
    }

    /// <summary>写入完成后推进 Written 并释放在途窗口。</summary>
    public void CommitRead(int segmentId, int bytes)
    {
        lock (_gate)
        {
            if (!_segments.TryGetValue(segmentId, out var seg)) return;
            long pos = seg.Start + seg.Written;
            seg.Written += Math.Min(bytes, Math.Max(0, seg.End - pos));
            seg.Pending = 0;
        }
    }

    /// <summary>放弃本次在途读取（EOF / 异常 / 取消）。</summary>
    public void CancelRead(int segmentId)
    {
        lock (_gate)
        {
            if (_segments.TryGetValue(segmentId, out var seg)) seg.Pending = 0;
        }
    }

    /// <summary>worker 请求区间：start = 已写位置，end = 段末尾（均为一致快照）。</summary>
    public bool TryGetRange(int segmentId, out long start, out long end)
    {
        lock (_gate)
        {
            start = 0;
            end = 0;
            if (!_segments.TryGetValue(segmentId, out var seg)) return false;
            start = seg.Start + seg.Written;
            end = seg.End;
            return true;
        }
    }

    /// <summary>续传起点（FTP REST / HTTP Range 共用）。</summary>
    public long ResumeOffset(int segmentId)
    {
        lock (_gate)
            return _segments.TryGetValue(segmentId, out var seg) ? seg.Start + seg.Written : 0;
    }

    public bool IsIncomplete(int segmentId)
    {
        lock (_gate) return _segments.TryGetValue(segmentId, out var seg) && !seg.IsComplete;
    }

    public List<Segment> Snapshot()
    {
        lock (_gate)
        {
            return _segments.Values
                .OrderBy(s => s.Start)
                .Select(s => new Segment
                {
                    Id = s.Id, Start = s.Start, End = s.End,
                    Written = s.Written, NextId = s.NextId,
                })
                .ToList();
        }
    }
}
