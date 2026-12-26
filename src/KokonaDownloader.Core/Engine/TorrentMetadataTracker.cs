using System.Security.Cryptography;
using System.Text.Json;

namespace KokonaDownloader.Core.Engine;

/// <summary>
/// 跟踪 RPC addTorrent 上传的种子被 aria2 落盘的元数据 .torrent 文件（taskNumber → 路径）。
///
/// aria2 的 --rpc-save-upload-metadata=true 会把上传的种子写到任务目录（文件名 = SHA-1(种子字节).torrent），
/// 而该文件同时是 --save-session 保存未完成 .torrent 任务所必需的元数据：关闭落盘会导致重启后任务丢失
/// （阶段 13 审查）。因此落盘必须保留，只能在任务不再需要会话恢复（完成/失败/删除）后由客户端清理。
///
/// 映射持久化到引擎工作目录（torrent-meta.json），与用户下载目录、tasks.json 分开：
/// 不改变 TaskMeta/公开 API；重启后可继续清理历史遗留的元数据文件。
/// </summary>
internal sealed class TorrentMetadataTracker
{
    private sealed class Record
    {
        public long TaskNumber { get; set; }
        public string Path { get; set; } = string.Empty;
    }

    private readonly string _filePath;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly Dictionary<long, string> _entries = new();
    private static readonly JsonSerializerOptions Opts = new() { WriteIndented = true };

    public TorrentMetadataTracker(string workDir, Action<string> log)
    {
        _filePath = Path.Combine(workDir, "torrent-meta.json");
        _log = log;
        Load();
    }

    /// <summary>aria2 保存 RPC 上传种子时使用的文件名：SHA-1(种子字节) 小写十六进制 + ".torrent"。</summary>
    public static string MetadataFileName(byte[] torrentData) =>
        Convert.ToHexString(SHA1.HashData(torrentData)).ToLowerInvariant() + ".torrent";

    /// <summary>元数据 .torrent 的绝对路径；目录为空时返回 null（不跟踪）。</summary>
    public static string? MetadataPath(string? dir, byte[] torrentData)
    {
        if (string.IsNullOrWhiteSpace(dir)) return null;
        try { return Path.GetFullPath(Path.Combine(dir.Trim(), MetadataFileName(torrentData))); }
        catch { return null; }
    }

    public IReadOnlyList<long> TaskNumbers()
    {
        lock (_lock) return _entries.Keys.OrderBy(n => n).ToList();
    }

    /// <summary>登记 taskNumber 对应的元数据文件（AddTorrentAsync 拿到 gid 后调用）。</summary>
    public void Track(long taskNumber, string path)
    {
        if (taskNumber <= 0 || string.IsNullOrWhiteSpace(path)) return;
        lock (_lock)
        {
            _entries[taskNumber] = path;
            SaveNoLock();
        }
    }

    /// <summary>
    /// 任务进入终态/被删除后清理元数据文件。只删除文件名符合 40 位十六进制.torrent
    /// 且文件内容 SHA-1 与文件名一致的文件（即 aria2 自己写出的那份），避免误删用户替换过的文件；
    /// 文件被占用等临时失败保留记录，下次启动再试。
    /// </summary>
    public void Cleanup(long taskNumber)
    {
        if (taskNumber <= 0) return;
        string? path;
        lock (_lock)
        {
            if (!_entries.TryGetValue(taskNumber, out path)) return;
        }
        if (!TryDelete(path)) return;
        lock (_lock)
        {
            if (_entries.TryGetValue(taskNumber, out var current) && string.Equals(current, path, StringComparison.Ordinal))
            {
                _entries.Remove(taskNumber);
                SaveNoLock();
            }
        }
    }

    private bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            var name = Path.GetFileName(path);
            const string suffix = ".torrent";
            if (name.Length != 40 + suffix.Length || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                _log($"跳过清理种子元数据（文件名不符合 aria2 规则）: {path}");
                return true;
            }
            var stem = name[..40];
            if (!stem.All(Uri.IsHexDigit))
            {
                _log($"跳过清理种子元数据（文件名不符合 aria2 规则）: {path}");
                return true;
            }
            string actual;
            using (var fs = File.OpenRead(path))
                actual = Convert.ToHexString(SHA1.HashData(fs));
            if (!string.Equals(actual, stem, StringComparison.OrdinalIgnoreCase))
            {
                _log($"跳过清理种子元数据（内容与文件名 SHA-1 不一致）: {path}");
                return true;
            }
            File.Delete(path);
            return true;
        }
        catch (Exception ex)
        {
            _log($"清理种子元数据失败 {path}: {ex.Message}");
            return false;
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_filePath)) return;
            var list = JsonSerializer.Deserialize<List<Record>>(File.ReadAllText(_filePath));
            if (list == null) return;
            foreach (var r in list)
                if (r.TaskNumber > 0 && !string.IsNullOrWhiteSpace(r.Path))
                    _entries[r.TaskNumber] = r.Path;
        }
        catch { /* 辅助记录损坏时忽略，仅影响残留清理 */ }
    }

    private void SaveNoLock()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var records = _entries.OrderBy(kv => kv.Key)
                .Select(kv => new Record { TaskNumber = kv.Key, Path = kv.Value }).ToList();
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(records, Opts));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch { /* 写盘失败不致命：内存记录仍能清理本次任务，最坏情况是重启后残留一份元数据 */ }
    }
}
