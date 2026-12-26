using System.Text;

namespace KokonaDownloader.Core.Storage;

/// <summary>
/// 持久化文件的原子写入与损坏备份公共辅助（DATA-M4/M5/M6）：
/// 唯一临时文件 → Flush(true) 落盘 → 原子替换 → 保留 .bak 上一份可用内容；
/// 主文件损坏时把原文件另存为 .corrupt-时间戳.bak，避免后续覆盖后无法追查。
/// </summary>
internal static class AtomicFile
{
    /// <summary>原子写入文本。失败时抛出，由调用方决定记录日志或回退。</summary>
    public static void WriteAllText(string path, string content, bool keepBackup = true)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // 临时文件名带唯一后缀：多线程/多进程同时写同一目标也不会互相踩同一份 .tmp
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                writer.Write(content);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
            if (keepBackup)
            {
                // 备份与主文件同内容：主文件日后被外部截断/损坏时可从 .bak 恢复（读取端会校验 JSON 合法性）
                try { File.Copy(path, path + ".bak", overwrite: true); } catch { /* 备份失败不影响主文件已成功落盘 */ }
            }
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>读取 .bak 文本；不存在或读失败返回 null。</summary>
    public static string? ReadBackup(string path)
    {
        try
        {
            var bak = path + ".bak";
            return File.Exists(bak) ? File.ReadAllText(bak) : null;
        }
        catch { return null; }
    }

    /// <summary>把损坏的主文件另存一份（不覆盖已有备份），返回备份路径；失败返回 null。</summary>
    public static string? BackupCorrupt(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var backup = $"{path}.corrupt-{stamp}.bak";
            for (int i = 1; File.Exists(backup) && i < 100; i++)
                backup = $"{path}.corrupt-{stamp}-{i}.bak";
            File.Copy(path, backup, overwrite: false);
            return backup;
        }
        catch { return null; }
    }
}
