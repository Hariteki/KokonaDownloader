using System.Text.Json;
using KokonaDownloader.Core.Storage;

namespace KokonaDownloader.Core.Notifications;

/// <summary>
/// 已通知任务 gid 持久化记录：防止进程重启后对同一任务重复弹通知。
/// 保留最近 1000 条，足够覆盖会话恢复窗口。
/// </summary>
public sealed class NotifiedStore
{
    private readonly string _path;
    private readonly List<string> _gids = new();
    private readonly object _lock = new();

    /// <summary>写盘/加载失败日志（AppHost 构造时注入；未注入则静默）。</summary>
    internal Action<string>? Log { get; set; }

    public NotifiedStore(string path)
    {
        _path = path;
        Load();
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        List<string>? list = null;
        try { list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_path)); }
        catch { list = null; }
        if (list == null)
        {
            var corruptBackup = AtomicFile.BackupCorrupt(_path);
            var bak = AtomicFile.ReadBackup(_path);
            if (bak != null)
            {
                try { list = JsonSerializer.Deserialize<List<string>>(bak); } catch { list = null; }
                if (list != null)
                {
                    Log?.Invoke($"[notified] notified.json 损坏，已从 .bak 恢复（损坏文件另存为 {corruptBackup ?? "备份失败"}）");
                }
            }
            if (list == null)
            {
                Log?.Invoke($"[notified] notified.json 损坏，已另存损坏文件（{corruptBackup ?? "备份失败"}），从头积累");
                return;
            }
        }
        foreach (var gid in list)
            if (!string.IsNullOrWhiteSpace(gid)) _gids.Add(gid);
    }

    public bool Contains(string gid)
    {
        lock (_lock) return _gids.Contains(gid);
    }

    public void Mark(string gid)
    {
        lock (_lock)
        {
            if (_gids.Contains(gid)) return;
            _gids.Add(gid);
            if (_gids.Count > 1000) _gids.RemoveRange(0, _gids.Count - 1000);
            try
            {
                // 原子替换：不再直接覆盖目标文件，断电/崩溃不会把已通知记录截断成半份
                AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(_gids));
            }
            catch (Exception ex)
            {
                Log?.Invoke($"[notified] notified.json 写盘失败: {ex.Message}");
            }
        }
    }
}
