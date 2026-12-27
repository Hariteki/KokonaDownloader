using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using KokonaDownloader.Core.Storage;

namespace KokonaDownloader.Core.Engine;

/// <summary>任务元数据（aria2 不保存的自定义信息）。</summary>
public sealed class TaskMeta
{
    public string Gid { get; set; } = string.Empty;
    /// <summary>时间戳唯一编号（见 DownloadTaskInfo.TaskNumber），随元数据持久化，重启后按 Gid 恢复关联。</summary>
    public long TaskNumber { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<string> Urls { get; set; } = new();
    public string? Referer { get; set; }
    /// <summary>额外请求头（"Name: Value" 形式）。重启后续传必须带上，否则 403。</summary>
    public List<string>? Headers { get; set; }
    /// <summary>
    /// 创建任务时调用方真正显式指定的文件名（含重名改名后的最终名）；空串表示明确无显式名（名字来自 URL 猜测/响应头）；
    /// 旧版元数据无此字段时为 null。重启恢复靠它区分“显式名”与“初始唯一化显示名”（如 e (1).bin），避免把显示名误当显式名固定下来。
    /// </summary>
    public string? ExplicitFileName { get; set; }
    /// <summary>仅尚未启动过的分段任务允许在没有断点时恢复。旧记录默认为 false。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AwaitingFirstStart { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SegmentConnections { get; set; }
    public DateTime AddedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? FinalState { get; set; }
    /// <summary>单任务限速（字节/秒，0 = 不限速）。重启恢复后要继续生效。</summary>
    public long SpeedLimit { get; set; }
    /// <summary>是否为 BT 任务（磁力/种子）。</summary>
    public bool IsBt { get; set; }
    /// <summary>BT 任务来源磁力链接（删除墓碑匹配、重新下载用）。</summary>
    public string? SourceMagnet { get; set; }

    // ---- 终态快照（第八轮审计 P2-4：本地历史）----
    // aria2 的 --save-session 实测**不会**写入已完成任务（探针：4 个 complete 任务，会话文件 0 字节），
    // 所以重启后"已完成"这一整段列表必然消失。客户端自己把终态关键字段留档，重启后由
    // DownloadEngine 合成历史行，界面与 /api/tasks 才能继续一致地看到它们。
    /// <summary>任务总长度（字节）。0 表示旧版本元数据没记录，历史行按未知处理。</summary>
    public long TotalLength { get; set; }
    /// <summary>已完成长度（字节）。</summary>
    public long CompletedLength { get; set; }
    /// <summary>落盘完整路径（打开文件/打开文件夹/删除文件都要用它）。</summary>
    public string? FilePath { get; set; }
    /// <summary>任务实际所在目录。</summary>
    public string? Dir { get; set; }
    /// <summary>失败时的 aria2 错误码与文案（历史行要能解释"为什么失败"）。</summary>
    public int ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    /// <summary>是否为"由本地历史合成"的行（不落 JSON，仅运行期标记；见 DownloadEngine.HistoryRow）。</summary>
    [JsonIgnore]
    public bool FromHistory { get; set; }
}

/// <summary>
/// 任务元数据持久化：JSON 文件存储，线程安全，变更时防抖写盘。
/// 设计决策：不依赖数据库，单文件 tasks.json 足够且便于排查；
/// 写入采用"先写临时文件再原子替换"避免损坏。
/// </summary>
public sealed class TaskStore
{
    private readonly string _filePath;
    private readonly ConcurrentDictionary<string, TaskMeta> _metas = new();
    private readonly object _writeLock = new();
    private CancellationTokenSource? _debounceCts;
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    /// <summary>写盘/加载失败日志（DownloadEngine 构造时注入；未注入则静默）。</summary>
    internal Action<string>? Log { get; set; }

    public TaskStore(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    // 只有完整读取的任务表才可用于判断断点是否无主。首次启动也不清理来历不明的旧文件。
    internal bool CanSweepOrphanParts { get; private set; }
    internal bool LoadIncomplete { get; private set; }
    private bool _mergeRecovery;
    internal bool RecoveryWriteBlocked { get; private set; }
    private string RecoveryPath => _filePath + ".recovery";

    private static (List<TaskMeta> Rows, bool Missing, bool Damaged) ReadRows(string path)
    {
        var rows = new List<TaskMeta>();
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return (rows, false, true);
            bool damaged = false;
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                try
                {
                    var row = element.Deserialize<TaskMeta>();
                    if (row == null || string.IsNullOrWhiteSpace(row.Gid)) damaged = true;
                    else rows.Add(row);
                }
                catch (JsonException) { damaged = true; }
            }
            return (rows, false, damaged);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (rows, true, false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return (rows, false, true);
        }
    }

    private void Load()
    {
        var primary = ReadRows(_filePath);
        var recovery = ReadRows(RecoveryPath);
        LoadIncomplete = primary.Damaged || recovery.Damaged;
        CanSweepOrphanParts = !LoadIncomplete && !primary.Missing;
        var list = primary.Rows;
        if (primary.Damaged)
        {
            // 保留原件。隔离期间的完整快照包含用户的新增和删除，不能每次启动都从旧表补回删除项。
            if (!recovery.Missing && !recovery.Damaged)
                list = recovery.Rows;
            else
            {
                if (recovery.Missing) AtomicFile.BackupCorrupt(_filePath);
                var backup = ReadRows(_filePath + ".bak");
                list = recovery.Rows.Concat(list).Concat(backup.Rows).DistinctBy(m => m.Gid).ToList();
            }
        }
        else if (!recovery.Missing)
        {
            // 主表修好后合并期间新增的任务，成功落盘后才移除恢复文件。
            list = list.Concat(recovery.Rows).DistinctBy(m => m.Gid).ToList();
            _mergeRecovery = !recovery.Damaged;
        }
        RecoveryWriteBlocked = recovery.Damaged && AtomicFile.BackupCorrupt(RecoveryPath) == null;
        bool cleaned = _mergeRecovery;
        foreach (var m in list)
        {
            m.Urls ??= new List<string>();
            // 旧 metadata 的 Headers 数组可能含 null/空白项：读头时会 NRE，加载时顺手剔除
            if (m.Headers != null)
            {
                var validHeaders = m.Headers.Where(h => !string.IsNullOrWhiteSpace(h)).ToList();
                if (validHeaders.Count != m.Headers.Count)
                {
                    cleaned = true;
                    m.Headers = validHeaders.Count > 0 ? validHeaders : null;
                }
            }
            // 旧版本可能把含 Cookie/Authorization 的终态任务留在文件里：加载时顺手脱敏；
            // Referer 字段保留（历史行重新下载仍需要它通过防盗链）
            if (m.FinishedAt != null || !string.IsNullOrEmpty(m.FinalState))
            {
                var stripped = HeaderOriginPolicy.StripSensitive(m.Headers);
                if (m.Headers != null && (stripped == null || stripped.Count != m.Headers.Count)) cleaned = true;
                m.Headers = stripped;
            }
            _metas[m.Gid] = m;
        }
        if (cleaned) ScheduleSave();
    }

    public TaskMeta? GetMeta(string gid) => _metas.TryGetValue(gid, out var m) ? m : null;

    public IReadOnlyCollection<TaskMeta> All() => _metas.Values.ToList();

    public void AddMeta(string gid, TaskMeta meta)
    {
        lock (_writeLock)
            _metas[gid] = meta;
        ScheduleSave();
    }

    internal void MarkSegmentStarted(string gid)
    {
        lock (_writeLock)
        {
            if (!_metas.TryGetValue(gid, out var m) || !m.AwaitingFirstStart) return;
            m.AwaitingFirstStart = false;
        }
        ScheduleSave();
    }

    public void UpdateFinished(DownloadTaskInfo task)
    {
        // 与 SaveNow 共用 _writeLock：避免序列化落在终态字段写到一半的中间态
        lock (_writeLock)
        {
            if (!_metas.TryGetValue(task.Gid, out var m)) return;
            if (!string.IsNullOrEmpty(task.Name)) m.Name = task.Name;
            // 终态快照：aria2 重启后不会把已完成任务带回来，这些字段就是本地历史的唯一来源
            m.TotalLength = task.TotalLength;
            // 只有真正完成才按总长记满；失败/移除等保留真实已完成字节（不超过总长、不为负）
            m.CompletedLength = task.State == TaskState.Completed
                ? (task.TotalLength > 0 ? task.TotalLength : Math.Max(0, task.CompletedLength))
                : (task.TotalLength > 0
                    ? Math.Clamp(task.CompletedLength, 0, task.TotalLength)
                    : Math.Max(0, task.CompletedLength));
            if (!string.IsNullOrEmpty(task.FilePath)) m.FilePath = task.FilePath;
            if (!string.IsNullOrEmpty(task.Dir)) m.Dir = task.Dir;
            m.ErrorCode = task.ErrorCode;
            m.ErrorMessage = task.ErrorMessage;
            // 终态任务不再续传：把 Cookie/Authorization 等敏感头从持久化元数据中清掉，
            // 避免会话凭据在 tasks.json 中明文长期留存；Referer 单独保留供历史行重新下载时过防盗链
            m.Headers = HeaderOriginPolicy.StripSensitive(m.Headers);
            if (task.IsBt) m.IsBt = true;
            // Urls 保持添加时写入的原值（磁力任务的 aria2 上报会混进 tracker announce 地址，
            // 覆盖掉会让"重新下载"拿到错误的 URI），只在缺失时兜底补一次
            if (m.Urls.Count == 0) m.Urls = task.Urls.ToList();
            // 最后发布终态：先写 FinalState 再写 FinishedAt，避免读者看到 FinishedAt != null 但 FinalState 为空
            m.FinalState = task.State.ToString();
            m.FinishedAt = DateTime.Now;
        }
        ScheduleSave();
    }

    /// <summary>已留下终态快照的元数据（本地历史的数据源），按完成时间倒序。</summary>
    public List<TaskMeta> Finished() => _metas.Values
        .Where(m => m.FinishedAt != null && !string.IsNullOrEmpty(m.FinalState))
        .OrderByDescending(m => m.FinishedAt)
        .ToList();

    /// <summary>删除指定 gid 集合的元数据，返回删除条数（历史修剪 / 失效元数据回收用）。</summary>
    public int RemoveMany(IEnumerable<string> gids)
    {
        var n = 0;
        lock (_writeLock)
        {
            foreach (var g in gids)
                if (_metas.TryRemove(g, out _)) n++;
        }
        if (n > 0) ScheduleSave();
        return n;
    }

    public void RemoveMeta(string gid)
    {
        lock (_writeLock)
            _metas.TryRemove(gid, out _);
        ScheduleSave();
    }

    /// <summary>
    /// 元数据改键（PROTO-M1：aria2 会话恢复分配新 gid 后，把旧 gid 的元数据迁到新 gid）。
    /// 在写盘锁内迁移字典（避免 <see cref="SaveNow"/> 恰在移除旧键与写入新键之间序列化出缺失记录）；
    /// 新 gid 已有元数据时不覆盖、返回 false；旧 gid 不存在也返回 false。
    /// </summary>
    internal bool RekeyMeta(string oldGid, string newGid)
    {
        if (string.IsNullOrEmpty(oldGid) || string.IsNullOrEmpty(newGid) || oldGid == newGid) return false;
        lock (_writeLock)
        {
            if (_metas.ContainsKey(newGid)) return false;
            if (!_metas.TryRemove(oldGid, out var meta)) return false;
            meta.Gid = newGid;
            if (!_metas.TryAdd(newGid, meta))
            {
                // 并发下新 gid 被抢先写入：回退旧键并恢复字段，避免丢元数据或覆盖新记录
                meta.Gid = oldGid;
                _metas.TryAdd(oldGid, meta);
                return false;
            }
        }
        ScheduleSave();
        return true;
    }

    /// <summary>防抖保存：500ms 内多次变更只写一次盘。</summary>
    private void ScheduleSave()
    {
        _debounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _debounceCts = cts;
        Task.Delay(500, cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) SaveNow();
        }, TaskScheduler.Default);
    }

    public void SaveNow()
    {
        if (RecoveryWriteBlocked) return;
        lock (_writeLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(_metas.Values.OrderBy(m => m.AddedAt).ToList(), Opts);
                if (LoadIncomplete)
                    AtomicFile.WriteAllText(RecoveryPath, json, keepBackup: false);
                else
                {
                    AtomicFile.WriteAllText(_filePath, json);
                    if (_mergeRecovery)
                    {
                        File.Delete(RecoveryPath);
                        _mergeRecovery = false;
                    }
                }
            }
            catch (Exception ex)
            {
                // 写盘失败不致命（下次再试），但必须留下日志，不能静默丢元数据
                Log?.Invoke($"[store] tasks.json 写盘失败: {ex.Message}");
            }
        }
    }
}
