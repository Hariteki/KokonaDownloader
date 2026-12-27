namespace KokonaDownloader.Core.Engine;

/// <summary>下载地址仅规范化协议和主机。路径、查询参数（包括签名）和用户信息区分大小写。</summary>
internal sealed class DownloadUrlComparer : IEqualityComparer<string>
{
    public static DownloadUrlComparer Instance { get; } = new();

    private static string Key(string url)
    {
        url = url.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "ftp"))
            return url;

        // 保留原始后缀，避免 Uri 对路径和转义字符的规范化改变判重结果。
        int separator = url.IndexOf("://", StringComparison.Ordinal);
        if (separator < 0) return url;
        int suffix = url.IndexOfAny(['/', '?', '#'], separator + 3);
        return uri.GetLeftPart(UriPartial.Authority) + (suffix < 0 ? "" : url[suffix..]);
    }

    public bool Equals(string? x, string? y) =>
        ReferenceEquals(x, y) || (x != null && y != null && Key(x) == Key(y));

    public int GetHashCode(string value) => StringComparer.Ordinal.GetHashCode(Key(value));
}
