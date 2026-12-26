namespace KokonaDownloader.Core.Engine;

/// <summary>
/// 敏感请求头的跨域保护：Cookie / Authorization / Referer 等只发往与原始下载地址同主机、
/// 且不发生 https→http 降级的请求目标；跨主机重定向和第三方镜像一律剥离。
/// </summary>
public static class HeaderOriginPolicy
{
    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cookie", "Cookie2", "Authorization", "Proxy-Authorization", "Referer", "Origin",
    };

    public static bool IsSensitiveHeader(string name) => SensitiveNames.Contains(name);

    /// <summary>目标是否仍可携带原始站点的敏感头：同主机且不降级协议。</summary>
    public static bool AllowsSensitiveHeaders(string originalUrl, string targetUrl)
    {
        if (!Uri.TryCreate(originalUrl, UriKind.Absolute, out var origin) ||
            !Uri.TryCreate(targetUrl, UriKind.Absolute, out var target))
            return false;
        if (target.Scheme is not ("http" or "https")) return false;
        if (!origin.Host.Equals(target.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (origin.Scheme == Uri.UriSchemeHttps && target.Scheme == Uri.UriSchemeHttp) return false;
        if (origin.Port != target.Port)
        {
            // 同主机不同端口属于不同服务：除标准的 http:80 → https:443 升级外不携带敏感头
            bool standardUpgrade = origin.Scheme == Uri.UriSchemeHttp && origin.Port == 80 &&
                                   target.Scheme == Uri.UriSchemeHttps && target.Port == 443;
            if (!standardUpgrade) return false;
        }
        return true;
    }

    /// <summary>从 "Name: Value" 头列表中剔除敏感项（用于持久化/历史元数据脱敏）。</summary>
    public static List<string>? StripSensitive(IEnumerable<string>? headers)
    {
        if (headers == null) return null;
        var kept = new List<string>();
        foreach (var raw in headers)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            int colon = raw.IndexOf(':');
            if (colon <= 0) continue;
            string name = raw[..colon].Trim();
            if (name.Length == 0 || IsSensitiveHeader(name)) continue;
            kept.Add(raw);
        }
        return kept.Count == 0 ? null : kept;
    }
}
