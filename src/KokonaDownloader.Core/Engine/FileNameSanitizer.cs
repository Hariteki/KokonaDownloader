using System.Text;

namespace KokonaDownloader.Core.Engine;

/// <summary>
/// 文件名规则统一入口（审计 NAME-M1/M3/M5）。
///
/// 以前三处实现各管各的：解析器遇到非法字符/保留名直接丢名回退 URL，分段引擎替换成 '_' 但只查
/// 单扩展名前的基名（CON.tar.gz 漏网），API 完全不查保留名也不限长度。结果是同一个名字在
/// 不同入口表现不同，有的在 100% 收尾 File.Move 时才失败。
///
/// 这里统一为：
///   - 保留设备名：取**第一个点之前**的基名、去掉尾随空格/点、不区分大小写后比对（含 CONIN$/CONOUT$、
///     COM0-9/LPT0-9 及上标数字），命中统一加 '_' 前缀；
///   - 非法字符：外部声明名（响应头/URL/查询参数）替换为 '_' 保留名字，而不是整名丢弃；
///   - 长度：按 UTF-16 单元截断（保留扩展名、不拆代理对），给 " (1)" 后缀与目录预算留余量；
///   - Content-Type → 扩展名的保守白名单，以及 filename/fn 查询参数的文件名解析。
/// </summary>
public static class FileNameSanitizer
{
    /// <summary>名字长度上限：NTFS 单段 255，留余量给 " (1)" 这类改名后缀。</summary>
    public const int MaxNameLength = 200;

    private static readonly char[] ForbiddenChars = { '<', '>', ':', '"', '|', '?', '*', '/', '\\' };
    private static readonly char[] EdgeTrimChars = { ' ', '\t', '\u200B', '\u200C', '\u200D', '\uFEFF' };

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "COM¹", "COM²", "COM³",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>保守白名单：只给确定无歧义的常见类型补扩展名（octet-stream 之类不猜）。</summary>
    private static readonly Dictionary<string, string> ContentTypeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["application/pdf"] = ".pdf",
        ["application/zip"] = ".zip",
        ["application/x-zip-compressed"] = ".zip",
        ["application/x-7z-compressed"] = ".7z",
        ["application/x-rar-compressed"] = ".rar",
        ["application/vnd.rar"] = ".rar",
        ["application/gzip"] = ".gz",
        ["application/x-gzip"] = ".gz",
        ["application/x-tar"] = ".tar",
        ["application/x-bzip2"] = ".bz2",
        ["application/x-xz"] = ".xz",
        ["application/json"] = ".json",
        ["application/xml"] = ".xml",
        ["text/xml"] = ".xml",
        ["text/plain"] = ".txt",
        ["text/csv"] = ".csv",
        ["text/html"] = ".html",
        ["text/css"] = ".css",
        ["text/javascript"] = ".js",
        ["application/javascript"] = ".js",
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/gif"] = ".gif",
        ["image/webp"] = ".webp",
        ["image/bmp"] = ".bmp",
        ["image/svg+xml"] = ".svg",
        ["image/x-icon"] = ".ico",
        ["image/vnd.microsoft.icon"] = ".ico",
        ["audio/mpeg"] = ".mp3",
        ["audio/flac"] = ".flac",
        ["audio/wav"] = ".wav",
        ["audio/ogg"] = ".ogg",
        ["video/mp4"] = ".mp4",
        ["video/webm"] = ".webm",
        ["video/x-matroska"] = ".mkv",
        ["application/msword"] = ".doc",
        ["application/vnd.openxmlformats-officedocument.wordprocessingml.document"] = ".docx",
        ["application/vnd.ms-excel"] = ".xls",
        ["application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"] = ".xlsx",
        ["application/vnd.ms-powerpoint"] = ".ppt",
        ["application/vnd.openxmlformats-officedocument.presentationml.presentation"] = ".pptx",
        ["application/epub+zip"] = ".epub",
        ["application/vnd.android.package-archive"] = ".apk",
        ["application/x-msdownload"] = ".exe",
        ["application/x-msdos-program"] = ".exe",
        ["application/x-dosexec"] = ".exe",
        ["application/vnd.microsoft.portable-executable"] = ".exe",
        ["application/exe"] = ".exe",
        ["application/x-msi"] = ".msi",
        ["application/x-ms-installer"] = ".msi",
        ["application/x-debian-package"] = ".deb",
        ["application/x-rpm"] = ".rpm",
        ["application/vnd.apple.installer+xml"] = ".dmg",
        ["application/x-apple-diskimage"] = ".dmg",
        ["application/x-iso9660-image"] = ".iso",
        ["application/x-bittorrent"] = ".torrent",
        ["font/ttf"] = ".ttf",
        ["font/otf"] = ".otf",
        ["font/woff"] = ".woff",
        ["font/woff2"] = ".woff2",
    };

    private static bool IsControl(char c) => c < 32 || c == 127;

    /// <summary>
    /// Windows 保留设备名判定：按**第一个点之前**的基名比较，忽略尾随空格/点与大小写。
    /// "CON.tar.gz"、"con .txt"、"CON." 都算保留名；"COM10.txt" 不算。
    /// </summary>
    public static bool IsReservedDeviceName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        int dot = name.IndexOf('.');
        string stem = dot >= 0 ? name[..dot] : name;
        stem = stem.Trim().TrimEnd(' ', '.');
        return stem.Length > 0 && ReservedNames.Contains(stem);
    }

    /// <summary>
    /// 落盘/API 边界净化：把 Windows 非法字符（含路径分隔符）替换为 '_'，
    /// 去掉首尾零宽/空白与结尾点，避开保留设备名，并按长度上限截断。
    /// 永远返回一个可用的名字（不可用时回退 <paramref name="fallback"/>）。
    /// </summary>
    public static string Sanitize(string? name, string fallback = "download")
    {
        if (string.IsNullOrWhiteSpace(name)) return fallback;
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(IsControl(c) || Array.IndexOf(ForbiddenChars, c) >= 0 ? '_' : c);
        string s = StripEdges(sb.ToString());
        if (s.Length == 0 || s == "." || s == "..") return fallback;
        if (IsReservedDeviceName(s)) s = "_" + s;
        s = StripEdges(Truncate(s));
        return s.Length == 0 || s == "." || s == ".." ? fallback : s;
    }

    /// <summary>
    /// 外部声明的文件名（Content-Disposition / 查询参数等）→ 可用落盘名；不可用时返回 null。
    /// 路径分隔符先取 basename（防目录穿越）；控制字符与解码失败留下的 U+FFFD 整名拒绝；
    /// 其余 Windows 非法字符替换为 '_' 保留名字（NAME-M5）。
    /// </summary>
    public static string? SanitizeHeaderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string s = name.Replace('\\', '/');
        int slash = s.LastIndexOf('/');
        if (slash >= 0) s = s[(slash + 1)..];
        // 控制字符先判（含 NUL）：必须在 Trim 之前，否则 "%00bad.pdf" 会被 Trim 洗成看起来无害的 "bad.pdf"
        if (s.Any(IsControl)) return null;
        if (s.Contains('\uFFFD')) return null;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
            sb.Append(Array.IndexOf(ForbiddenChars, c) >= 0 ? '_' : c);
        s = StripEdges(sb.ToString());
        if (s.Length == 0 || s == "." || s == "..") return null;
        if (IsReservedDeviceName(s)) s = "_" + s;
        s = StripEdges(Truncate(s));
        return s.Length == 0 || s == "." || s == ".." ? null : s;
    }

    private static string StripEdges(string s)
    {
        while (true)
        {
            string t = s.Trim(EdgeTrimChars).TrimEnd(' ', '.');
            if (t == s) return s;
            s = t;
        }
    }

    /// <summary>
    /// 截断到 <paramref name="maxLength"/> 个 UTF-16 单元：保留扩展名（≤12 字符）、不拆代理对，
    /// 并清掉截断后可能露出的结尾空格/点（否则 Windows 建文件时又被静默吞掉）。
    /// </summary>
    public static string Truncate(string name, int maxLength = MaxNameLength)
    {
        if (maxLength < 1) maxLength = 1;
        if (name.Length <= maxLength) return name;
        string ext = Path.GetExtension(name);
        if (ext.Length > 12) ext = string.Empty;
        int keep = maxLength - ext.Length;
        if (keep <= 0) { keep = maxLength; ext = string.Empty; }
        if (keep < name.Length && keep > 0 && char.IsHighSurrogate(name[keep - 1])) keep--;
        string head = name[..Math.Max(0, keep)];
        while (head.Length > 0 && char.IsHighSurrogate(head[^1])) head = head[..^1];
        string result = (head + ext).TrimEnd(' ', '.');
        return result.Length == 0 ? name[..Math.Min(name.Length, maxLength)] : result;
    }

    /// <summary>MediaType → 扩展名（保守白名单，未知返回 null）。</summary>
    public static string? ExtensionForContentType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType)) return null;
        string key = mediaType.Trim().ToLowerInvariant();
        int semicolon = key.IndexOf(';');
        if (semicolon >= 0) key = key[..semicolon].Trim();   // 容忍调用方传入带参数的完整 Content-Type
        return ContentTypeExtensions.TryGetValue(key, out string? ext) ? ext : null;
    }

    /// <summary>名字没有扩展名时，按 Content-Type 白名单补一个。</summary>
    public static string AddExtensionIfMissing(string name, string? mediaType)
    {
        if (string.IsNullOrEmpty(name)) return name;
        if (Path.GetExtension(name).Length > 1) return name;
        string? ext = ExtensionForContentType(mediaType);
        if (ext is null) return name;
        return Truncate(name + ext);
    }

    /// <summary>
    /// 从 URL 查询串里取 filename / fn 参数并净化成安全文件名；没有或不可用返回 null。
    /// 只认这两个明确的参数名，避免把 ?file=123 这类业务 ID 误当文件名。
    /// </summary>
    public static string? NameFromQuery(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Query)) return null;
            foreach (string pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string key;
                try { key = Uri.UnescapeDataString(pair[..eq]).Trim(); }
                catch { continue; }
                if (!key.Equals("filename", StringComparison.OrdinalIgnoreCase)
                    && !key.Equals("fn", StringComparison.OrdinalIgnoreCase)) continue;
                string raw;
                try { raw = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')); }
                catch { continue; }
                string? clean = SanitizeHeaderName(raw);
                if (clean is not null) return clean;
            }
        }
        catch { /* 畸形 URL：不提供查询参数名 */ }
        return null;
    }
}
