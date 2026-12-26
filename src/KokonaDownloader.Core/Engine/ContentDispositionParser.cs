using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;

namespace KokonaDownloader.Core.Engine;

/// <summary>
/// Content-Disposition 文件名解析（RFC 6266）。
///
/// 为什么自己写：实测（<c>.verify/nameprobe</c>，同一份打包 aria2c 1.37.0、同一套启动参数、23 种响应头）
/// 得出 aria2 的两条硬行为——
///  1) 只有 <c>filename*=UTF-8''…</c>（不带 <c>filename=</c>）时 aria2 **是能**解析的，
///     CJK、空格、语言标记、<c>inline</c>、小写 charset、跟 302 重定向全部正确；
///  2) 但只要 ext-value 里出现 attr-char 集合之外的字符（最常见的就是把 <c>(1)</c> 直接写进去，
///     RFC 6266 的 attr-char 不含圆括号），aria2 会**把整条 Content-Disposition 判为无效**，
///     连旁边完全合法的 <c>filename=</c> 也不认，于是落回 URL 末段（往往是临时链接的 token）。
/// 浏览器（含 Edge）对第 2 点是宽容的，所以用户看到的现象是"浏览器里名字对、客户端里名字错"。
/// 早先记的"这是上游 aria2 的限制、超出范围"是错的，错在当时的测试夹具自己写了非法 ext-value
/// （见测试报告 §16 的更正）。
///
/// 这里刻意实现成**比 aria2 宽容**：ext-value 非法字符照样收下，只要还能百分号解码出可用名字就用它；
/// 并且优先采用 <c>filename*</c>（RFC 6266 §5 的建议）。解析不出就返回 null，让调用方退回 URL/aria2 决定，
/// 保证最坏情况与修复前完全一致。
/// </summary>
public static class ContentDispositionParser
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static Encoding _strictGb18030 = StrictUtf8;
    private static bool _gb18030Available;

    static ContentDispositionParser()
    {
        // .NET 8 默认只带 Unicode/ASCII/Latin1；GBK、windows-1252 等代码页必须先注册提供程序，
        // 否则 Encoding.GetEncoding 会抛 NotSupportedException（以前 catch(ArgumentException) 接不住，
        // 异常穿透到下载主流程导致整单失败）。
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); }
        catch { /* 注册失败时 ResolveCharset 仍会回退 UTF-8 */ }
        try
        {
            _strictGb18030 = Encoding.GetEncoding("GB18030",
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            _gb18030Available = true;
        }
        catch { /* 提供程序不可用时退化为仅 UTF-8 */ }
    }

    /// <summary>
    /// 从一条 Content-Disposition 头里取出文件名；取不到、或取到的名字不安全/不可用时返回 null。
    /// </summary>
    public static string? ParseFileName(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;

        string? star = null, plain = null;
        foreach (var (key, value) in SplitParameters(header))
        {
            if (key.Equals("filename*", StringComparison.OrdinalIgnoreCase)) star = value;
            else if (key.Equals("filename", StringComparison.OrdinalIgnoreCase) && plain == null) plain = value;
        }

        // filename* 优先；但 star 是空串/解不出可用名字时退回 filename=（有些服务器给的是非法 star + 合法的 plain）
        string? name = null;
        if (star != null)
        {
            try
            {
                string? decoded = DecodeExtValue(star);
                if (decoded != null) name = FileNameSanitizer.SanitizeHeaderName(decoded);
            }
            catch (Exception) { name = null; }   // 畸形/不支持的字符集不能拖垮整次下载，退回 filename=/URL
        }
        if (name == null && plain != null)
        {
            string? decoded = DecodePlainValue(plain);
            if (decoded != null) name = FileNameSanitizer.SanitizeHeaderName(decoded);
        }
        return name;
    }

    /// <summary>
    /// 从一组 Content-Disposition 头值里取第一个可用的文件名。
    /// 个别代理会把多条同名字段用逗号并成一条，这里只把“像新一条 disposition/参数”的
    /// 引号外逗号当作分隔符，避免截断未加引号的文件名（如 Report,Final.pdf）。
    /// </summary>
    public static string? ParseFileName(IEnumerable<string?>? headerValues)
    {
        if (headerValues is null) return null;
        foreach (var raw in headerValues)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var part in SplitDispositionList(raw!))
            {
                var name = ParseFileName(part);
                if (name != null) return name;
            }
        }
        return null;
    }

    /// <summary>
    /// 从 HTTP 响应里读真实文件名：Content-Disposition 在 .NET 里属于实体头，
    /// 正常在 Content.Headers，有些服务器/代理会放到响应头，两处都查。
    ///
    /// 刻意**不用**强类型 <c>ContentDispositionHeaderValue</c>：实测（.NET 8）它遇到
    /// 尾分号（<c>attachment; filename="Installer.exe";</c>）、缺 disposition 类型
    /// （<c>filename="Installer.exe"</c>）、ext-value 里未编码的括号等常见真实响应头
    /// 会直接抛异常/解析成空，于是调用方退回 URL 末段——把 /driverdownload 这种临时入口
    /// 存成没有后缀的临时名。
    /// </summary>
    public static string? ParseFileNameFromResponse(HttpResponseMessage? resp)
    {
        if (resp is null) return null;
        foreach (var bag in new HttpHeaders[] { resp.Content.Headers, resp.Headers })
        {
            if (!bag.TryGetValues("Content-Disposition", out var values)) continue;
            var name = ParseFileName(values);
            if (name != null) return name;
        }
        return null;
    }

    /// <summary>按引号外且后面像新一条 disposition/参数的逗号拆开折叠/合并的 Content-Disposition。</summary>
    private static IEnumerable<string> SplitDispositionList(string header)
    {
        var start = 0;
        var inQuotes = false;
        for (var i = 0; i < header.Length; i++)
        {
            var c = header[i];
            if (c == '\\' && inQuotes && i + 1 < header.Length) { i++; continue; }   // quoted-pair
            if (c == '"') inQuotes = !inQuotes;
            else if (c == ',' && !inQuotes && LooksLikeDispositionStart(header, i + 1))
            {
                var part = header.Substring(start, i - start);
                if (!string.IsNullOrWhiteSpace(part)) yield return part;
                start = i + 1;
            }
        }
        if (start <= header.Length)
        {
            var last = header.Substring(start);
            if (!string.IsNullOrWhiteSpace(last)) yield return last;
        }
    }

    /// <summary>
    /// 逗号后面是否像一条新的 Content-Disposition 开头：
    /// 形如 <c>token=</c> 的参数（后续头里常见的 filename=…），或已知 disposition 类型后接 ;/逗号/结束。
    /// 像 <c>Report,Final.pdf</c> 这种普通值片段返回 false，让逗号留在原参数值里。
    /// </summary>
    private static bool LooksLikeDispositionStart(string header, int index)
    {
        var i = index;
        while (i < header.Length && char.IsWhiteSpace(header[i])) i++;
        if (i >= header.Length) return true; // 末尾多余逗号：按分隔处理，丢弃空段
        var tokenStart = i;
        while (i < header.Length && IsTokenChar(header[i])) i++;
        if (i == tokenStart) return false;
        var token = header.Substring(tokenStart, i - tokenStart);
        while (i < header.Length && char.IsWhiteSpace(header[i])) i++;
        bool isDisposition = token.Equals("attachment", StringComparison.OrdinalIgnoreCase) ||
                             token.Equals("inline", StringComparison.OrdinalIgnoreCase) ||
                             token.Equals("form-data", StringComparison.OrdinalIgnoreCase);
        if (i >= header.Length) return isDisposition; // 尾部裸 disposition（如 ..., inline）也是新一条
        var next = header[i];
        if (next == '=') return true;
        return (next == ';' || next == ',') && isDisposition;
    }

    private static bool IsTokenChar(char c) =>
        char.IsLetterOrDigit(c) || c is '!' or '#' or '$' or '&' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~' or '*';

    /// <summary>
    /// 把 <c>filename</c> 与 <c>filename*</c> 拆成 (参数名, 原始值) 序列。
    /// 按分号切分时**必须跳过双引号内部**——合法文件名里就常有分号（<c>attachment; filename="a;b.bin"</c>）。
    /// </summary>
    private static IEnumerable<(string Key, string Value)> SplitParameters(string header)
    {
        var start = 0;
        var inQuotes = false;
        var pieces = new List<string>();
        for (var i = 0; i <= header.Length; i++)
        {
            var c = i < header.Length ? header[i] : ';';
            if (i < header.Length && c == '\\' && inQuotes && i + 1 < header.Length) { i++; continue; } // quoted-pair
            if (c == '"') inQuotes = !inQuotes;
            else if (c == ';' && !inQuotes)
            {
                pieces.Add(header.Substring(start, i - start));
                start = i + 1;
            }
        }
        foreach (var piece in pieces)
        {
            var eq = piece.IndexOf('=');
            if (eq <= 0) continue;
            var key = piece.Substring(0, eq).Trim();
            var value = piece.Substring(eq + 1).Trim();
            if (key.Length == 0) continue;
            yield return (key, value);
        }
    }

    /// <summary>
    /// 去掉成对的双引号并还原 quoted-pair 转义（\" → "、\\ → \）。
    /// 有些服务器连 filename*= 的值也加引号（filename*="UTF-8''…"），以前整条解析失败（NAME-M2）。
    /// </summary>
    private static string Unquote(string value)
    {
        var s = value.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"')
        {
            var inner = s.Substring(1, s.Length - 2);
            var sb = new StringBuilder(inner.Length);
            for (int i = 0; i < inner.Length; i++)
            {
                // 只还原 \" 与 \\；其余反斜杠原样保留，让带路径的服务端写法（"..\..\evil.txt"）
                // 仍能在后续 basename 提取里被剥掉，而不是被吃成 "....evil.txt" 藏进名字里。
                if (inner[i] == '\\' && i + 1 < inner.Length && (inner[i + 1] == '"' || inner[i + 1] == '\\'))
                {
                    i++;
                    sb.Append(inner[i]);
                }
                else sb.Append(inner[i]);
            }
            return sb.ToString();
        }
        return s;
    }

    /// <summary>
    /// ext-value = "UTF-8" 'lang' 百分号编码串。缺 charset、charset 不认识、甚至整段没引号
    /// 都不放弃：一律按 UTF-8 尽力解码（这正是与 aria2 的差异所在）。
    /// 解码失败或产生 U+FFFD 时返回 null，由调用方退回 filename=/URL（NAME-M6）。
    /// </summary>
    private static string? DecodeExtValue(string extValue)
    {
        var raw = Unquote(extValue);
        var body = raw;
        Encoding encoding = StrictUtf8;
        bool declaredUtf8 = true;
        var first = raw.IndexOf('\'');
        var second = first >= 0 ? raw.IndexOf('\'', first + 1) : -1;
        if (first >= 0 && second > first)
        {
            var charset = raw.Substring(0, first).Trim();
            body = raw.Substring(second + 1);
            (encoding, declaredUtf8) = ResolveCharset(charset);
        }
        else if (first > 0)
        {
            // 畸形写法（只有一个引号，如 filename*=UTF-8'Installer.exe）：前缀确实像字符集名时
            // 才跳过 charset 前缀；否则像 Don't.pdf 这种普通文件名不能被截成 t.pdf
            var prefix = raw.Substring(0, first).Trim();
            if (LooksLikeCharsetPrefix(prefix)) body = raw.Substring(first + 1);
        }
        return DecodeExtBody(body.Trim(), encoding, declaredUtf8);
    }

    private static string? DecodeExtBody(string body, Encoding encoding, bool declaredUtf8)
    {
        byte[] bytes = PercentDecodeToBytes(body, encoding);
        if (TryDecodeStrict(bytes, encoding, out string text) && !text.Contains('\uFFFD')) return text;
        // 声明 UTF-8 但字节解不通：国内站点最常见的"声明 UTF-8 实际 GBK"
        if (declaredUtf8 && _gb18030Available
            && TryDecodeStrict(bytes, _strictGb18030, out string gb) && !gb.Contains('\uFFFD'))
            return gb;
        return null;
    }

    private static readonly HashSet<string> CommonCharsets = new(StringComparer.OrdinalIgnoreCase)
    {
        "utf-8", "utf8", "us-ascii", "ascii", "iso-8859-1", "latin1", "windows-1252",
        "gbk", "gb2312", "gb18030", "big5", "shift_jis", "sjis", "euc-jp", "euc-kr", "koi8-r",
    };

    private static bool LooksLikeCharsetPrefix(string prefix) =>
        prefix.Length is > 0 and <= 24 &&
        (CommonCharsets.Contains(prefix) || prefix.Contains('-') || prefix.Contains('_') || prefix.Any(char.IsDigit));

    /// <summary>
    /// 普通记法：RFC 6266 规定它是"原样字节串"，**不做百分号解码**（与 aria2 一致：
    /// 服务器写 <c>filename="%E6%8A%A5.pdf"</c> 时磁盘上就该是那个字面名）。
    /// 头里的非 ASCII 字节会被 .NET 按 Latin-1 读入，这里还原成 UTF-8（或 GBK 裸字节）再返回
    /// （对应 aria2 的 <c>--content-disposition-default-utf8=true</c> 行为）。
    /// </summary>
    private static string? DecodePlainValue(string plainValue)
    {
        var s = Unquote(plainValue);
        if (s.Length == 0) return null;
        var repaired = RepairMojibake(s);
        return repaired.Contains('\uFFFD') ? null : repaired;
    }

    private static (Encoding Encoding, bool DeclaredUtf8) ResolveCharset(string charset)
    {
        if (string.IsNullOrWhiteSpace(charset)) return (StrictUtf8, true);
        var key = charset.Trim().ToLowerInvariant();
        // us-ascii 实际常被用来标 CJK/latin 混排，按 UTF-8 解更贴近浏览器行为
        if (key is "utf-8" or "utf8" or "us-ascii" or "ascii" or "") return (StrictUtf8, true);
        try
        {
            return (Encoding.GetEncoding(key,
                EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback), false);
        }
        catch (ArgumentException) { return (StrictUtf8, true); }
        catch (NotSupportedException) { return (StrictUtf8, true); }
        catch (Exception) { return (StrictUtf8, true); }
    }

    private static bool TryDecodeStrict(byte[] bytes, Encoding encoding, out string text)
    {
        try { text = encoding.GetString(bytes); return true; }
        catch (DecoderFallbackException) { text = string.Empty; return false; }
        catch (ArgumentException) { text = string.Empty; return false; }
    }

    /// <summary>
    /// 把 .NET 按 Latin-1 读进来的原始字节头还原成真字符；已经是正常文本时原样返回。
    /// 顺序：严格 UTF-8 → 严格 GB18030（仅当解出 CJK 字符才采信）→ 保留原样（即 Latin-1 单字节名）。
    /// 以前 GBK 裸字节按 UTF-8 解失败后直接返回乱码并被当成合法文件名（NAME-M6）。
    /// </summary>
    internal static string RepairMojibake(string s)
    {
        if (s.All(c => c < 0x80)) return s;
        if (s.Any(c => c > 0xFF)) return s;   // 已经是正常 Unicode 文本，不要再按单字节重解
        var bytes = Encoding.Latin1.GetBytes(s);
        if (TryDecodeStrict(bytes, StrictUtf8, out string utf8) && !utf8.Contains('\uFFFD')) return utf8;
        if (_gb18030Available && TryDecodeStrict(bytes, _strictGb18030, out string gb) && !gb.Contains('\uFFFD')
            && gb.Any(c => c >= 0x3400 && c <= 0x9FFF))
            return gb;
        return s;
    }

    /// <summary>百分号解码为原始字节流；遇到非法转义按字面保留，绝不抛异常。</summary>
    internal static byte[] PercentDecodeToBytes(string s, Encoding encoding)
    {
        using var ms = new MemoryStream(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '%' && i + 2 < s.Length &&
                TryHex(s[i + 1], out var hi) && TryHex(s[i + 2], out var lo))
            {
                ms.WriteByte((byte)(hi << 4 | lo));
                i += 2;
            }
            else if (s[i] <= 0xFF)
            {
                ms.WriteByte((byte)s[i]);
            }
            else
            {
                // 已是 Unicode 字符（上游已经解过码）：按目标编码写回字节，交给后面的严格解码
                var raw = encoding.GetBytes(s[i].ToString());
                ms.Write(raw, 0, raw.Length);
            }
        }
        return ms.ToArray();
    }

    private static bool TryHex(char c, out int value)
    {
        value = c switch
        {
            >= '0' and <= '9' => c - '0',
            >= 'a' and <= 'f' => c - 'a' + 10,
            >= 'A' and <= 'F' => c - 'A' + 10,
            _ => -1
        };
        return value >= 0;
    }
}
