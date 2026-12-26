using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace KokonaDownloader.App;

/// <summary>
/// 单文件独立运行引导。
/// .NET 单文件发布管线只打包主程序集与原生库，不会搬运 XBF/PRI/aria2c.exe/图标等散文件
/// （见 csproj 的 EmbedStandalonePayload 目标：这些文件被嵌入 exe 作为资源）。
/// 启动时（[ModuleInitializer]，先于 XAML 生成的 Main、早于 Application.Start 加载 XAML）：
/// 1) exe 旁已有 resources.pri（完整目录布局，如 dist / 桌面文件夹）→ 什么都不做；
/// 2) 否则把嵌入载荷解压到 %LOCALAPPDATA%\KokonaDownloader\Standalone\&lt;payloadHash&gt;\，
///    复制 exe 过去并从那里带原参数重新拉起本程序。
///
/// 完整性、并发与升级（2026-12-19 审计 P0 UI-C1）：
/// - 运行时目录按**载荷哈希**分目录：新版本解压到新目录，不会覆盖旧实例正在映射的
///   resources.pri/XBF（旧行为直接覆盖 → 共享冲突 → 引导异常被吞 → 新版本启动即崩）。
/// - 先解压到同父目录的临时 staging 目录，完成后 Directory.Move 原子切换到正式目录；
///   旧版本/残缺目录不会被就地改写。
/// - 引导失败不再继续进入必然 XAML 崩溃的初始化，而是记录日志 + 弹错误框 + 退出码 1。
/// - 目录带一份清单（载荷哈希 + 逐文件"大小 + SHA256" + exe 哈希/大小/mtime），
///   内容不符即用 staging 重建自愈；exe 未变化时跳过 318MB 复制。
/// - 引导用命名互斥锁串行化：并发冷启动时后到者等锁后复查完整性直接复用。
/// </summary>
internal static class StandaloneBootstrap
{
    private const string ResourcePrefix = "standalone/";
    private const string ManifestFileName = ".kokona_bootstrap.json";
    private const string BootstrapMutexName = @"Local\KokonaDownloader_Standalone_Bootstrap";

    [ModuleInitializer]
    internal static void InitializeStandaloneBootstrap()
    {
        try
        {
            EnsureRuntimeFiles();
        }
        catch (Exception ex)
        {
            // 不能继续进入 XAML：缺 resources.pri 必然在初始化处抛 XamlParseException 一闪而退。
            // 记录日志 + 明确错误框 + 非零退出码（自动化测试可据此判失败而不是干等）。
            App.Log($"[bootstrap] 单文件引导失败: {ex}");
            ShowFatalError($"启动失败：无法准备运行所需文件。\n\n{ex.Message}\n\n日志：%APPDATA%\\KokonaDownloader\\app.log");
            Environment.Exit(1);
        }
    }

    internal static void EnsureRuntimeFiles()
    {
        // 单文件 exe 的 AppContext.BaseDirectory 指向临时解压目录，不是 exe 所在目录。
        // XAML 运行时从 exe 所在目录加载 XBF/PRI，所以必须把运行时文件放到 exe 所在目录。
        // 用户要求：exe 目录必须保持干净（只有 exe 本身），所以运行时文件统一解压到
        // %LOCALAPPDATA%\KokonaDownloader\Standalone\<payloadHash>，并把 exe 复制过去、从那里重新拉起。
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exePath))
            return;
        var baseDir = Path.GetDirectoryName(exePath) + Path.DirectorySeparatorChar;

        var asm = typeof(StandaloneBootstrap).Assembly;
        var names = asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .ToList();
        if (names.Count == 0)
            return; // 未嵌入载荷的开发构建（如 IDE 直接运行），无需处理

        // 目录布局（dist / 桌面文件夹）：exe 只是 apphost，旁边有 <exe名>.runtimeconfig.json 与运行时 DLL；
        // 单文件发布没有该文件。不能只看 resources.pri 存在就放行，否则残缺/旧版目录会带着不匹配的
        // XBF/PRI 直接启动；这里逐个核对嵌入载荷文件，缺失/过期就原地补齐后再运行。
        var isDirectoryLayout = File.Exists(Path.Combine(
            baseDir, Path.GetFileNameWithoutExtension(exePath) + ".runtimeconfig.json"));
        if (isDirectoryLayout)
        {
            RepairLayoutInPlace(asm, names, baseDir);
            return;
        }
        // 单文件 exe 旁若残留完整且内容一致的散文件，也可直接运行；否则走下方 staging 重建自愈。
        if (File.Exists(Path.Combine(baseDir, "resources.pri")) && PayloadMatchesLayout(asm, names, baseDir))
            return;

        var runtimeRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KokonaDownloader", "Standalone");
        Directory.CreateDirectory(runtimeRoot);

        // 串行化并发冷启动：持锁者完成后，等待方复查完整性即复用。
        using var mutex = new Mutex(false, BootstrapMutexName);
        var ownsLock = false;
        try { ownsLock = mutex.WaitOne(TimeSpan.FromSeconds(120)); }
        catch (AbandonedMutexException) { ownsLock = true; } // 持锁者已退出，锁归本进程

        string versionDir;
        try
        {
            // 载荷指纹（全量资源内容哈希）：目录按它分版本，升级时不会覆盖旧实例的文件
            var payloadHash = HashPayload(asm, names);
            versionDir = Path.Combine(runtimeRoot, payloadHash);
            if (ownsLock)
                EnsureRuntimeComplete(asm, names, runtimeRoot, versionDir, payloadHash, exePath);
            else
                throw new IOException("等待单文件引导锁超时（可能有另一个实例正在解压运行时）");
        }
        finally
        {
            if (ownsLock) mutex.ReleaseMutex();
        }

        var targetExe = Path.Combine(versionDir, Path.GetFileName(exePath));
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = targetExe,
            UseShellExecute = false,
        };
        foreach (var arg in Environment.GetCommandLineArgs().Skip(1))
            psi.ArgumentList.Add(arg);
        System.Diagnostics.Process.Start(psi);
        Environment.Exit(0);
    }

    /// <summary>
    /// 目录布局自愈：把缺失或内容过期的嵌入载荷文件原地补齐。
    /// 大小与哈希都一致的文件跳过；每个文件先写同目录临时文件再原子替换，
    /// 失败（例如旧实例占用）时清理临时文件并把异常抛给引导，由引导弹框退出而不是带残缺目录启动。
    /// </summary>
    private static void RepairLayoutInPlace(System.Reflection.Assembly asm, List<string> names, string baseDir)
    {
        foreach (var name in names)
        {
            var rel = name[ResourcePrefix.Length..].Replace('\\', '/');
            var dest = Path.Combine(baseDir, rel.Replace('/', Path.DirectorySeparatorChar));
            using var src = asm.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"缺少嵌入资源 {name}");

            if (File.Exists(dest) && new FileInfo(dest).Length == src.Length)
            {
                using (var existing = File.OpenRead(dest))
                {
                    var actual = SHA256.HashData(existing);
                    var expected = SHA256.HashData(src);
                    if (actual.AsSpan().SequenceEqual(expected))
                        continue;
                }
                src.Position = 0;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            string tmp = $"{dest}.{Guid.NewGuid():N}.tmp";
            try
            {
                using (var dst = File.Create(tmp))
                    src.CopyTo(dst);
                File.Move(tmp, dest, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }
    }

    /// <summary>exe 旁目录布局是否与嵌入载荷完全一致（文件存在且大小一致；任一缺失/过期即判不匹配）。</summary>
    private static bool PayloadMatchesLayout(System.Reflection.Assembly asm, List<string> names, string baseDir)
    {
        try
        {
            foreach (var name in names)
            {
                var rel = name[ResourcePrefix.Length..].Replace('\\', '/');
                var path = Path.Combine(baseDir, rel.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(path)) return false;
                using var src = asm.GetManifestResourceStream(name);
                if (src == null) return false;
                if (new FileInfo(path).Length != src.Length) return false;
                using var existing = File.OpenRead(path);
                if (!SHA256.HashData(existing).AsSpan().SequenceEqual(SHA256.HashData(src))) return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 持引导锁时确保 &lt;runtimeRoot&gt;/&lt;payloadHash&gt; 完整：
    /// 1) 清单与当前嵌入载荷一致且逐文件"大小 + SHA256"匹配 → 跳过解压；
    /// 2) 否则解压到临时 staging 目录 → 校验完整 → 原子改名切换（旧目录挪走后再删）；
    /// 3) exe 仅在目标缺失 / 内容变化时复制（先写临时文件再原子替换）。
    /// </summary>
    private static void EnsureRuntimeComplete(System.Reflection.Assembly asm, List<string> names,
        string runtimeRoot, string versionDir, string payloadHash, string exePath)
    {
        var root = Path.GetFullPath(versionDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var manifest = ReadManifest(root);

        // 逐文件校验：只比大小会放过"同尺寸内容损坏"的 XBF/PRI（损坏即启动崩且永不自愈）
        List<ManifestFile>? verified = manifest != null
            && string.Equals(manifest.PayloadHash, payloadHash, StringComparison.OrdinalIgnoreCase)
            ? VerifyFiles(root, names, manifest)
            : null;

        List<ManifestFile> fileRecords;
        if (verified == null)
        {
            // 解压到同父目录 staging，完成后再原子切换；不覆盖可能正被旧实例映射的文件
            string staging = Path.Combine(runtimeRoot, $"{payloadHash}.staging-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            var stagingRoot = Path.GetFullPath(staging).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            try
            {
                ExtractAll(asm, names, staging);
                fileRecords = names
                    .Select(n => n[ResourcePrefix.Length..].Replace('\\', '/'))
                    .Select(rel => new ManifestFile
                    {
                        Rel = rel,
                        Size = new FileInfo(stagingRoot + rel).Length,
                        Hash = HashFileSafe(stagingRoot + rel),
                    })
                    .ToList();
                // 每个文件都必须成功读到并算出哈希，否则宁可不切换
                if (fileRecords.Any(r => string.IsNullOrEmpty(r.Hash)))
                    throw new IOException("解压后的运行时文件不完整");

                if (Directory.Exists(versionDir))
                {
                    string backup = Path.Combine(runtimeRoot, $"{payloadHash}.old-{Guid.NewGuid():N}");
                    Directory.Move(versionDir, backup);
                    try { Directory.Move(staging, versionDir); }
                    catch
                    {
                        try { Directory.Move(backup, versionDir); } catch { }
                        throw;
                    }
                    try { Directory.Delete(backup, recursive: true); } catch { /* 被旧实例占用：留着，下次清理 */ }
                }
                else
                {
                    Directory.Move(staging, versionDir);
                }
            }
            catch
            {
                try { Directory.Delete(staging, recursive: true); } catch { }
                throw;
            }
            manifest = new Manifest { PayloadHash = payloadHash, Files = fileRecords };
        }
        else
        {
            fileRecords = verified; // 校验过程中已顺带刷新（旧清单缺哈希时在此补齐）
            manifest!.Files = fileRecords;
            manifest.PayloadHash = payloadHash;
        }

        // exe 拷贝判定：大小+mtime 与记录一致 → 同一文件，跳过（不哈希 318 MB）；
        // 不一致 → 哈希比对，内容确实变了才覆盖拷贝。
        var targetExe = root + Path.GetFileName(exePath);
        var srcInfo = new FileInfo(exePath);
        bool exeNeedsCopy = false;
        if (!File.Exists(targetExe))
        {
            exeNeedsCopy = true;
        }
        else if (manifest.ExeSize != srcInfo.Length || manifest.ExeMtimeUtc != srcInfo.LastWriteTimeUtc)
        {
            if (HashFile(exePath) != manifest.ExeHash)
                exeNeedsCopy = true;
            else
                manifest = WithExe(manifest, payloadHash, srcInfo); // 仅 mtime 变化、内容未变：只刷新记录
        }

        if (exeNeedsCopy)
        {
            try
            {
                CopyExeAtomic(exePath, targetExe);
                manifest = WithExe(manifest, payloadHash, srcInfo);
            }
            catch (Exception ex) when (File.Exists(targetExe))
            {
                // 目标 exe 正被同一载荷版本的旧实例占用：沿用现有 exe（单实例机制会激活旧实例）。
                // 不再像旧行为那样静默复用一个"不确定版本"的文件而没有任何记录。
                App.Log($"[bootstrap] 新 exe 无法覆盖（旧实例可能正在运行），沿用现有运行时 exe: {ex.Message}");
            }
        }

        WriteManifest(root, manifest);
        CleanupOtherVersions(runtimeRoot, Path.GetFullPath(versionDir).TrimEnd(Path.DirectorySeparatorChar));
    }

    /// <summary>先复制到同目录唯一临时文件，再原子替换目标；失败只清理临时文件。</summary>
    private static void CopyExeAtomic(string src, string dst)
    {
        string tmp = $"{dst}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.Copy(src, tmp, overwrite: true);
            File.Move(tmp, dst, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    /// <summary>
    /// 清理旧载荷目录：先重命名再删除——目录里只要有文件仍被旧实例映射，重命名就会失败且不产生副作用；
    /// 只有确认没被占用的旧目录才会真正删除。旧版平铺布局的散文件不主动删（可能被旧实例映射）。
    /// </summary>
    private static void CleanupOtherVersions(string runtimeRoot, string currentDir)
    {
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(runtimeRoot))
            {
                if (string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar), currentDir,
                        StringComparison.OrdinalIgnoreCase))
                    continue;
                string trash = dir + ".garbage-" + Guid.NewGuid().ToString("N");
                try { Directory.Move(dir, trash); }
                catch { continue; }   // 旧实例正在使用：保持原样，下次再清
                try { Directory.Delete(trash, recursive: true); } catch { }
            }
        }
        catch { /* 清理失败不影响启动 */ }
    }

    private static Manifest WithExe(Manifest? old, string payloadHash, FileInfo srcInfo) => new()
    {
        PayloadHash = payloadHash,
        Files = old?.Files ?? new List<ManifestFile>(),
        ExeSize = srcInfo.Length,
        ExeMtimeUtc = srcInfo.LastWriteTimeUtc,
        ExeHash = HashFile(srcInfo.FullName),
    };

    private static string HashPayload(System.Reflection.Assembly asm, List<string> names)
    {
        using var sha = SHA256.Create();
        var buf = new byte[81920];
        foreach (var name in names.OrderBy(n => n, StringComparer.Ordinal))
        {
            using var src = asm.GetManifestResourceStream(name);
            if (src == null) continue;
            int read;
            while ((read = src.Read(buf, 0, buf.Length)) > 0)
                sha.TransformBlock(buf, 0, read, buf, 0);
        }
        // 必须先终结再取 Hash：本运行时（.NET 8）未终结时读 .Hash 会抛
        // CryptographicUnexpectedOperationException，曾导致整个引导被静默中止。
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
    }

    private static string HashFile(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>重解压后取实测哈希；极端情况（文件被占用/杀软暂锁）读不到就记空串。</summary>
    private static string HashFileSafe(string path)
    {
        try { return HashFile(path); }
        catch { return string.Empty; }
    }

    /// <summary>逐个载荷文件校验"大小 + 内容"。任一不符即返回 null 触发 staging 重建。</summary>
    private static List<ManifestFile>? VerifyFiles(string root, List<string> names, Manifest manifest)
    {
        if (manifest.Files == null || manifest.Files.Count != names.Count) return null;
        var byRel = new Dictionary<string, ManifestFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in manifest.Files)
            byRel[f.Rel] = f;
        var records = new List<ManifestFile>(names.Count);
        foreach (var name in names)
        {
            var rel = name[ResourcePrefix.Length..].Replace('\\', '/');
            var path = root + rel;
            if (!byRel.TryGetValue(rel, out var rec) || !File.Exists(path)) return null;
            if (new FileInfo(path).Length != rec.Size) return null;
            var actual = HashFile(path);
            if (actual.Length == 0) return null;
            if (!string.IsNullOrEmpty(rec.Hash) && !string.Equals(actual, rec.Hash, StringComparison.OrdinalIgnoreCase))
                return null; // 同尺寸但内容已损坏：判为过期，重解压自愈
            records.Add(new ManifestFile { Rel = rel, Size = rec.Size, Hash = actual });
        }
        return records;
    }

    private static void ExtractAll(System.Reflection.Assembly asm, List<string> names, string destDir)
    {
        var root = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var name in names)
        {
            var rel = name[ResourcePrefix.Length..].Replace('\\', '/');
            var dest = Path.GetFullPath(root + rel);
            // 防路径穿越：解压目标必须位于 destDir 之内
            if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                continue;

            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            using var src = asm.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"缺少嵌入资源 {name}");
            using var dst = File.Create(dest);
            src.CopyTo(dst);
        }
    }

    private sealed class Manifest
    {
        public string PayloadHash { get; set; } = "";
        public long ExeSize { get; set; }
        public DateTime ExeMtimeUtc { get; set; }
        public string ExeHash { get; set; } = "";
        public List<ManifestFile> Files { get; set; } = new();
    }

    private sealed class ManifestFile
    {
        public string Rel { get; set; } = "";
        public long Size { get; set; }
        /// <summary>文件内容 SHA256（小写十六进制）。空串表示来自旧版清单，本轮校验后补齐。</summary>
        public string Hash { get; set; } = "";
    }

    private static Manifest? ReadManifest(string root)
    {
        try
        {
            var p = root + ManifestFileName;
            if (!File.Exists(p)) return null;
            return JsonSerializer.Deserialize<Manifest>(File.ReadAllText(p));
        }
        catch { return null; } // 清单损坏 → 视为过期，重建
    }

    private static void WriteManifest(string root, Manifest m)
    {
        try
        {
            string p = root + ManifestFileName;
            string tmp = $"{p}.{Guid.NewGuid():N}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(m));
            File.Move(tmp, p, overwrite: true);
        }
        catch { /* 写清单失败不致命：下次启动会再校验重建 */ }
    }

    private static void ShowFatalError(string message)
    {
        try
        {
            // MB_OK | MB_ICONERROR | MB_SETFOREGROUND | MB_TOPMOST
            int boxResult = MessageBoxW(IntPtr.Zero, message, "海兔下载器启动失败", 0x00000010u | 0x00010000u | 0x00040000u);
            if (boxResult == 0) { /* 弹框失败：日志与退出码已记录失败信息 */ }
        }
        catch { /* 连对话框都弹不出时至少日志与退出码已记录 */ }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [System.Runtime.InteropServices.DefaultDllImportSearchPaths(
        System.Runtime.InteropServices.DllImportSearchPath.System32)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
