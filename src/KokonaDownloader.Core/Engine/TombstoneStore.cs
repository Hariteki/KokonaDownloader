using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KokonaDownloader.Core.Storage;

namespace KokonaDownloader.Core.Engine;

/// <summary>
/// 删除任务墓碑：记录"用户明确删除过的 URL+目录"哈希。
/// aria2 会话文件每 10 秒落盘，异常退出（断电/强杀/系统重启）时已删除任务仍留在其中，
/// 下次启动 --input-file 会把它们重新加载回来（任务复活）。
/// 引擎启动 aria2 前用墓碑过滤会话文件阻断回流；同 URL+目录被再次添加时自动撤销，
/// 不影响正常重新下载。仅存哈希不存明文，并设条目上限防止无限增长。
/// </summary>
public sealed class TombstoneStore
{
    private sealed class Record
    {
        public string Hash { get; set; } = string.Empty;
        public DateTime RemovedAt { get; set; }
    }

    private const int MaxRecords = 1000;
    private readonly string _filePath;
    private readonly object _lock = new();
    private Dictionary<string, DateTime> _hashes = new();
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    /// <summary>写盘/加载失败日志（DownloadEngine 构造时注入；未注入则静默）。</summary>
    internal Action<string>? Log { get; set; }

    public TombstoneStore(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    /// <summary>
    /// 目录规范化（DATA-M10）：统一大小写、斜杠方向、去尾分隔符并转绝对路径，
    /// 避免 aria2 上报的目录与设置/元数据里的目录写法不同导致墓碑哈希静默失配。
    /// </summary>
    internal static string NormalizeDir(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return string.Empty;
        var d = dir.Trim();
        try { d = Path.GetFullPath(d); } catch { /* 非法路径：退回原串继续归一 */ }
        d = d.Replace('/', '\\').TrimEnd('\\', '/');
        if (d.Length == 0) return string.Empty;
        return OperatingSystem.IsWindows() ? d.ToLowerInvariant() : d;
    }

    internal static string HashOf(string url, string? dir)
    {
        var raw = $"{url.Trim()}|{NormalizeDir(dir)}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    /// <summary>旧版未规范化哈希：仅用于兼容升级前写入的 tombstones.json，避免已删任务复活。</summary>
    private static string LegacyHashOf(string url, string? dir)
    {
        var raw = $"{url.Trim()}|{dir ?? string.Empty}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    /// <summary>任务被删除时登记墓碑。</summary>
    public void Mark(IEnumerable<string> urls, string? dir)
    {
        lock (_lock)
        {
            var now = DateTime.Now;
            var any = false;
            foreach (var u in urls)
            {
                if (string.IsNullOrWhiteSpace(u)) continue;
                _hashes[HashOf(u, dir)] = now;
                any = true;
            }
            if (!any) return;
            TrimLocked();
        }
        Save();
    }

    /// <summary>
    /// 批量登记墓碑：一次加锁、一次落盘。
    /// 「清空任务列表」原先对每个任务调用一次 Mark，每条都要把整份墓碑文件重写一遍——
    /// 几百个任务时光同步写盘就要几百毫秒，而且会占着调用线程（UI 调用时就是卡界面）。
    /// </summary>
    public void MarkMany(IEnumerable<(IEnumerable<string> Urls, string? Dir)> entries)
    {
        lock (_lock)
        {
            var now = DateTime.Now;
            var any = false;
            foreach (var (urls, dir) in entries)
            {
                foreach (var u in urls)
                {
                    if (string.IsNullOrWhiteSpace(u)) continue;
                    _hashes[HashOf(u, dir)] = now;
                    any = true;
                }
            }
            if (!any) return;
            TrimLocked();
        }
        Save();
    }

    /// <summary>超出上限时只保留最近的 N 条（必须在 _lock 内调用）。</summary>
    private void TrimLocked()
    {
        if (_hashes.Count <= MaxRecords) return;
        _hashes = _hashes.OrderByDescending(kv => kv.Value).Take(MaxRecords)
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /// <summary>同 URL+目录被再次添加时撤销墓碑。</summary>
    public void Unmark(IEnumerable<string> urls, string? dir)
    {
        var any = false;
        lock (_lock)
        {
            // 必须逐个移除：Any(predicate) 在首个命中处短路，
            // 批量撤销时第一个命中之后的墓碑都不会被撤销。
            foreach (var u in urls)
            {
                if (string.IsNullOrWhiteSpace(u)) continue;
                if (_hashes.Remove(HashOf(u, dir))) any = true;
            }
        }
        if (any) Save();
    }

    /// <summary>
    /// 启动 aria2 前过滤会话文件：按条目块（URI 首行 + 缩进选项行）解析，
    /// 命中墓碑的块整块移除，返回清除的条目数。
    /// <paramref name="extra"/> 允许调用方临时追加"也要一并过滤"的 URL+目录（不落盘、不记墓碑），
    /// 用于挡掉客户端已知早就下载完成、却仍留在会话文件里的条目。
    /// </summary>
    public int PurgeSessionFile(string sessionFile, ICollection<(string Url, string? Dir)>? extra = null)
        => PurgeSessionFile(sessionFile, extra, defaultDir: null);

    /// <summary>
    /// 带默认目录的重载：aria2 会话条目可能没有 dir= 行（使用启动 --dir 即默认下载目录），
    /// 此时用 <paramref name="defaultDir"/> 参与匹配，避免"墓碑记了默认目录、会话条目缺 dir= 却永不命中"。
    /// </summary>
    internal int PurgeSessionFile(string sessionFile, ICollection<(string Url, string? Dir)>? extra, string? defaultDir)
    {
        lock (_lock)
        {
            if (!File.Exists(sessionFile)) return 0;
            if (_hashes.Count == 0 && (extra is null || extra.Count == 0)) return 0;
            var hits = new HashSet<string>(_hashes.Keys);
            if (extra != null)
                foreach (var (url, dir) in extra)
                    if (!string.IsNullOrWhiteSpace(url)) hits.Add(HashOf(url, dir));
            try
            {
                var lines = File.ReadAllLines(sessionFile);
                var kept = new List<string>(lines.Length);
                var purged = 0;
                var i = 0;
                while (i < lines.Length)
                {
                    var block = new List<string> { lines[i] };
                    i++;
                    while (i < lines.Length && (lines[i].StartsWith(' ') || lines[i].StartsWith('\t')))
                    {
                        block.Add(lines[i]);
                        i++;
                    }
                    var dirLine = block.Select(l => l.TrimStart())
                        .FirstOrDefault(l => l.StartsWith("dir=", StringComparison.OrdinalIgnoreCase));
                    var dir = dirLine is null ? null : dirLine["dir=".Length..].Trim();
                    if (block.Any(l => Matches(l, dir, defaultDir, hits)))
                    {
                        purged++;
                        continue;
                    }
                    kept.AddRange(block);
                }
                if (purged > 0)
                {
                    var content = kept.Count == 0 ? string.Empty : string.Join("\n", kept) + "\n";
                    AtomicFile.WriteAllText(sessionFile, content, keepBackup: false);
                }
                return purged;
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[tombstone] 过滤会话文件失败: {ex.Message}");
                return 0;
            }
        }
    }

    private static bool Matches(string line, string? dir, string? defaultDir, HashSet<string> hits)
    {
        var trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith('#')) return false;
        foreach (var token in trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (hits.Contains(HashOf(token, dir))) return true;
            // 兼容升级前按原始目录字符串计算的旧墓碑哈希
            if (hits.Contains(LegacyHashOf(token, dir))) return true;
            // 会话条目缺 dir= 行：aria2 实际使用启动时的默认目录
            if (string.IsNullOrWhiteSpace(dir) && !string.IsNullOrWhiteSpace(defaultDir))
            {
                if (hits.Contains(HashOf(token, defaultDir)) || hits.Contains(LegacyHashOf(token, defaultDir))) return true;
            }
        }
        return false;
    }

    private void Load()
    {
        if (!File.Exists(_filePath)) return;
        List<Record>? list = null;
        bool recoveredFromBackup = false;
        try { list = JsonSerializer.Deserialize<List<Record>>(File.ReadAllText(_filePath)); }
        catch { list = null; }
        if (list == null)
        {
            // 主文件损坏：先另存损坏文件（Load 末尾的 Save 会重写主文件），再尝试 .bak 恢复
            var corruptBackup = AtomicFile.BackupCorrupt(_filePath);
            var bak = AtomicFile.ReadBackup(_filePath);
            if (bak != null)
            {
                try { list = JsonSerializer.Deserialize<List<Record>>(bak); } catch { list = null; }
                if (list != null) recoveredFromBackup = true;
            }
            if (list == null)
            {
                Log?.Invoke($"[tombstone] tombstones.json 损坏，已另存损坏文件（{corruptBackup ?? "备份失败"}），从空记录重新开始");
                return;
            }
            Log?.Invoke($"[tombstone] tombstones.json 损坏，已从 .bak 恢复（损坏文件另存为 {corruptBackup ?? "备份失败"}）");
        }
        bool cleaned = recoveredFromBackup;
        foreach (var r in list)
        {
            if (r == null || string.IsNullOrEmpty(r.Hash))
            {
                cleaned = true;
                continue;
            }
            _hashes[r.Hash] = r.RemovedAt;
        }
        if (cleaned) Save();
    }

    private void Save()
    {
        lock (_lock)
        {
            try
            {
                var records = _hashes.OrderBy(kv => kv.Value)
                    .Select(kv => new Record { Hash = kv.Key, RemovedAt = kv.Value }).ToList();
                AtomicFile.WriteAllText(_filePath, JsonSerializer.Serialize(records, Opts));
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[tombstone] tombstones.json 写盘失败: {ex.Message}");
            }
        }
    }
}
