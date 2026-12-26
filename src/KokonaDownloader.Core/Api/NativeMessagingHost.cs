using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KokonaDownloader.Core.Settings;
using Microsoft.Win32;

namespace KokonaDownloader.Core.Api;

/// <summary>
/// 浏览器扩展自动配对用的 Native Messaging（本机消息传递）宿主。
///
/// 链路：扩展调 chrome.runtime.sendNativeMessage('com.kokona.downloader') →
/// 浏览器按 HKCU 注册表找到宿主清单并拉起本程序 → 本程序在 stdin/stdout 上
/// 以「4 字节小端长度 + UTF-8 JSON」协议应答 get-config → 扩展拿到回环地址与密钥后
/// 用 /api/stats 校验并落盘。全程不需要用户复制粘贴。
///
/// 安全边界：
/// - 宿主清单的 allowed_origins 只写本扩展的固定 ID（manifest.json 的 key 决定），
///   浏览器只会为白名单里的 origin 拉起宿主；宿主只回本机回环配置，不提供任何高权限命令。
/// - 不新增任何免鉴权的 HTTP 接口：密钥只经浏览器与宿主的 stdio 管道传递。
/// </summary>
public static class NativeMessagingHost
{
    public const string HostName = "com.kokona.downloader";

    /// <summary>扩展固定 ID（extension-v2/manifest.json 的 key 推导），不能改成通配。</summary>
    public const string ExtensionOrigin = "chrome-extension://oppjgcopibccjaoahhmbjogfknfbdoad/";

    /// <summary>入站单帧上限：协议里客户端到宿主最多 64MiB，但这里只受理极小的命令帧。</summary>
    public const int MaxInboundFrameBytes = 1024 * 1024;

    /// <summary>会读取 NativeMessagingHosts 注册表项的浏览器（HKCU，无需管理员）。</summary>
    private static readonly string[] HostRegistryRoots =
    {
        @"Software\Google\Chrome\NativeMessagingHosts",
        @"Software\Microsoft\Edge\NativeMessagingHosts",
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts",
        @"Software\Chromium\NativeMessagingHosts",
    };

    private static readonly JsonSerializerOptions ManifestJsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions RequestJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private sealed class HostSettings
    {
        public int ApiPort { get; set; } = 16800;
        public string ApiSecret { get; set; } = string.Empty;
    }

    private sealed class HostRequest
    {
        public string? Type { get; set; }
        public int V { get; set; }
    }

    public static string ManifestDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "KokonaDownloader", "NativeHost");

    public static string ManifestPath => Path.Combine(ManifestDirectory, HostName + ".json");

    public static string[] RegistryKeyPaths => HostRegistryRoots.Select(r => r + "\\" + HostName).ToArray();

    /// <summary>宿主清单 JSON：path 必须指向真实可执行文件，allowed_origins 精确到扩展 ID。</summary>
    public static string BuildManifestJson(string exePath)
    {
        var manifest = new Dictionary<string, object>
        {
            ["name"] = HostName,
            ["description"] = "Kokona Downloader extension pairing host",
            ["path"] = exePath,
            ["type"] = "stdio",
            ["allowed_origins"] = new[] { ExtensionOrigin },
        };
        return JsonSerializer.Serialize(manifest, ManifestJsonOpts);
    }

    /// <summary>写宿主清单并注册到当前用户的 Chrome / Edge 等 Chromium 浏览器。</summary>
    [SupportedOSPlatform("windows")]
    public static void Register(string exePath, Action<string>? log = null)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return;
        Directory.CreateDirectory(ManifestDirectory);
        var tmp = ManifestPath + ".tmp";
        File.WriteAllText(tmp, BuildManifestJson(exePath), new UTF8Encoding(false));
        File.Move(tmp, ManifestPath, overwrite: true);

        foreach (var keyPath in RegistryKeyPaths)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(keyPath, writable: true);
                key?.SetValue(null, ManifestPath, RegistryValueKind.String);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[native-host] 注册浏览器宿主失败（{keyPath}）: {ex.Message}");
            }
        }
        log?.Invoke($"[native-host] 已注册浏览器扩展自动配对宿主: {ManifestPath} -> {exePath}");
    }

    /// <summary>移除注册表键与宿主清单（关闭自动连接开关时调用）。</summary>
    [SupportedOSPlatform("windows")]
    public static void Unregister(Action<string>? log = null)
    {
        foreach (var keyPath in RegistryKeyPaths)
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(keyPath, throwOnMissingSubKey: false); }
            catch (Exception ex) { log?.Invoke($"[native-host] 清理浏览器宿主注册失败（{keyPath}）: {ex.Message}"); }
        }
        try
        {
            if (File.Exists(ManifestPath)) File.Delete(ManifestPath);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[native-host] 删除宿主清单失败: {ex.Message}");
        }
    }

    /// <summary>按设置同步注册状态：开则注册（每次启动重写，修复 exe 移动后的路径），关则移除。</summary>
    [SupportedOSPlatform("windows")]
    public static void Sync(bool enabled, string? exePath, Action<string>? log = null)
    {
        if (enabled) Register(exePath ?? string.Empty, log);
        else Unregister(log);
    }

    /// <summary>浏览器拉起本机消息宿主时：首参是调用方 origin，Windows 还会带 --parent-window=。</summary>
    public static bool IsNativeMessagingInvocation(string[]? args)
    {
        if (args == null) return false;
        foreach (var a in args)
        {
            if (a.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)) return true;
            if (a.StartsWith("--parent-window=", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 调用方 origin 是否就是白名单里的扩展。手工调试只带 --parent-window 时放行；
    /// 带了其他 chrome-extension:// origin 一律拒绝（纵深防御，正常由浏览器按 allowed_origins 把关）。
    /// </summary>
    public static bool IsAllowedCallerOrigin(string[]? args)
    {
        if (args == null) return false;
        foreach (var a in args)
        {
            if (a.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase))
                return string.Equals(a.TrimEnd('/'), ExtensionOrigin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    /// <summary>宿主模式入口：使用真实 stdin / stdout。</summary>
    public static void RunMain(Action<string>? log = null)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        RunStdio(input, output, TryReadSettingsJson, ApiService.ReadAssemblyVersion(), log);
    }

    /// <summary>每次现读 settings.json，保证客户端改了端口/密钥后下一次协商立即生效。</summary>
    public static string? TryReadSettingsJson()
    {
        try
        {
            return File.Exists(AppPaths.SettingsFile) ? File.ReadAllText(AppPaths.SettingsFile) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>stdio 协议主循环：读一帧 → 处理 → 写一帧，直到 stdin 关闭（浏览器结束连接）。</summary>
    public static void RunStdio(Stream input, Stream output, Func<string?> settingsProvider, string version,
                                Action<string>? log = null)
    {
        while (true)
        {
            string? frame;
            try
            {
                frame = ReadFrame(input, MaxInboundFrameBytes);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[native-host] 读取消息失败: {ex.Message}");
                TryWriteFrame(output, ErrorJson("bad_frame"));
                break;
            }
            if (frame == null) break; // stdin 关闭：正常退出

            var response = HandleRequest(frame, settingsProvider(), version);
            try
            {
                WriteFrame(output, response);
            }
            catch (Exception ex)
            {
                log?.Invoke($"[native-host] 写出响应失败: {ex.Message}");
                break;
            }
        }
    }

    /// <summary>处理一条请求 JSON，返回响应 JSON（纯函数，便于单测）。</summary>
    public static string HandleRequest(string requestJson, string? settingsJson, string version)
    {
        HostRequest? req;
        try
        {
            req = JsonSerializer.Deserialize<HostRequest>(requestJson ?? string.Empty, RequestJsonOpts);
        }
        catch
        {
            return ErrorJson("bad_request");
        }
        if (req == null || string.IsNullOrEmpty(req.Type)) return ErrorJson("bad_request");
        if (!string.Equals(req.Type, "get-config", StringComparison.Ordinal)) return ErrorJson("unsupported");

        if (string.IsNullOrEmpty(settingsJson)) return ErrorJson("no-settings");
        HostSettings? s;
        try
        {
            s = JsonSerializer.Deserialize<HostSettings>(settingsJson, RequestJsonOpts);
        }
        catch
        {
            return ErrorJson("settings-unreadable");
        }
        if (s == null || string.IsNullOrWhiteSpace(s.ApiSecret)) return ErrorJson("settings-unreadable");
        var port = s.ApiPort > 0 && s.ApiPort <= 65535 ? s.ApiPort : 16800;

        return JsonSerializer.Serialize(new
        {
            ok = true,
            app = "KokonaDownloader",
            version,
            host = "127.0.0.1",
            port,
            secret = s.ApiSecret,
        });
    }

    /// <summary>读一帧：4 字节小端长度 + UTF-8 JSON。stdin 已关闭（读不到帧头）返回 null。</summary>
    public static string? ReadFrame(Stream input, int maxBytes)
    {
        var header = new byte[4];
        var gotHeader = ReadAtMost(input, header, 4, allowEofAtStart: true);
        if (gotHeader == 0) return null;
        if (gotHeader < 4) throw new InvalidDataException("帧头不完整");

        var len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len < 0 || len > maxBytes) throw new InvalidDataException($"帧长度非法: {len}");
        if (len == 0) return string.Empty;

        var body = new byte[len];
        if (ReadAtMost(input, body, len, allowEofAtStart: false) < len)
            throw new InvalidDataException("帧体不完整");
        return Encoding.UTF8.GetString(body);
    }

    /// <summary>写一帧：4 字节小端长度 + UTF-8 JSON，写完即 Flush。</summary>
    public static void WriteFrame(Stream output, string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        output.Write(header, 0, 4);
        output.Write(body, 0, body.Length);
        output.Flush();
    }

    private static void TryWriteFrame(Stream output, string json)
    {
        try { WriteFrame(output, json); } catch { /* 管道已断：忽略 */ }
    }

    private static int ReadAtMost(Stream s, byte[] buf, int count, bool allowEofAtStart)
    {
        var total = 0;
        while (total < count)
        {
            int n;
            try
            {
                n = s.Read(buf, total, count - total);
            }
            catch (IOException)
            {
                if (allowEofAtStart && total == 0) return 0;
                throw;
            }
            if (n <= 0)
            {
                if (total == 0 && allowEofAtStart) return 0;
                return total;
            }
            total += n;
        }
        return total;
    }

    private static string ErrorJson(string code) => JsonSerializer.Serialize(new { ok = false, code });
}
