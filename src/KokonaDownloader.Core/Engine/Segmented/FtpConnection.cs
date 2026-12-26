using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace KokonaDownloader.Core.Engine.Segmented;

/// <summary>
/// 最小 FTP 客户端：只实现分段下载需要的那几个动词。
/// 分段下载在 FTP 上没有 Range 头，等价能力是 REST（设置偏移）+ RETR（从这里取到文件尾），
/// 因此每条连接 = 一条独立控制连接 + 一次 REST/RETR，取够本段字节数就断开。
/// </summary>
public sealed class FtpConnection : IDisposable
{
    private readonly TcpClient _control;
    private readonly NetworkStream _stream;
    private readonly byte[] _buffer = new byte[4096];
    private int _bufLen;
    private int _bufPos;

    private FtpConnection(TcpClient control)
    {
        _control = control;
        _stream = control.GetStream();
    }

    public static async Task<FtpConnection> ConnectAsync(Uri uri, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true };
        int port = uri.Port > 0 ? uri.Port : 21;
        await client.ConnectAsync(uri.Host, port, ct).ConfigureAwait(false);

        var conn = new FtpConnection(client);
        var (code, text) = await conn.ReadResponseAsync(ct).ConfigureAwait(false);
        if (code != 220) throw new FtpException($"FTP 握手失败: {code} {text}");

        string user = string.IsNullOrEmpty(uri.UserInfo) ? "anonymous" : Uri.UnescapeDataString(uri.UserInfo.Split(':')[0]);
        string pass = uri.UserInfo.Contains(':') ? Uri.UnescapeDataString(uri.UserInfo.Split(':', 2)[1]) : "anonymous@";
        // 解码后的 userinfo 里若混入 CR/LF 会拆出额外命令，登录前就拒绝
        if (ContainsControlChar(user) || ContainsControlChar(pass))
        {
            conn.Dispose();
            throw new FtpException("FTP 用户名或密码包含非法控制字符");
        }

        code = (await conn.SendAsync($"USER {user}", ct).ConfigureAwait(false)).Code;
        if (code == 331)
            code = (await conn.SendAsync($"PASS {pass}", ct).ConfigureAwait(false)).Code;
        if (code != 230 && code != 202) throw new FtpException($"FTP 登录失败: {code}");

        // 控制命令按 RFC 2640 使用 UTF-8，并请求服务器开启 UTF-8 路径解析
        await conn.SendAsync("OPTS UTF8 ON", ct).ConfigureAwait(false);

        // 二进制模式：分段偏移依赖字节精确，ASCII 模式会被行尾转换破坏
        await conn.SendAsync("TYPE I", ct).ConfigureAwait(false);
        return conn;
    }

    /// <summary>SIZE 返回文件字节数；服务器不支持时抛 <see cref="FtpException"/>。</summary>
    public async Task<long> SizeAsync(string path, CancellationToken ct)
    {
        var (code, text) = await SendAsync($"SIZE {path}", ct).ConfigureAwait(false);
        if (code != 213) throw new FtpException($"SIZE 不支持: {code} {text}");
        string digits = text.Trim();
        return long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size)
            ? size
            : throw new FtpException($"SIZE 返回值无法解析: {text}");
    }

    /// <summary>REST offset + RETR，返回数据连接的读取流（调用方读完自行 Dispose）。</summary>
    public async Task<Stream> OpenReadAsync(string path, long offset, CancellationToken ct)
    {
        // EPSV 对 IPv4/IPv6 通用；服务器不支持时再退回 PASV
        int port;
        var (epsvCode, epsvText) = await SendAsync("EPSV", ct).ConfigureAwait(false);
        if (epsvCode == 229)
        {
            port = ParseEpsv(epsvText);
        }
        else
        {
            var (pasvCode, pasvText) = await SendAsync("PASV", ct).ConfigureAwait(false);
            if (pasvCode != 227) throw new FtpException($"PASV 失败: {pasvCode} {pasvText}");
            // PASV 返回的 host 在 NAT 后常是内网地址，不可信；数据连接一律连控制连接对端地址
            port = ParsePasv(pasvText).port;
        }

        var remote = (IPEndPoint)_control.Client.RemoteEndPoint!;
        var data = new TcpClient { NoDelay = true };
        await data.ConnectAsync(remote.Address, port, ct).ConfigureAwait(false);

        if (offset > 0)
        {
            var (restCode, restText) = await SendAsync($"REST {offset}", ct).ConfigureAwait(false);
            if (restCode != 350) throw new FtpException($"REST 失败: {restCode} {restText}");
        }

        var (retrCode, retrText) = await SendAsync($"RETR {path}", ct).ConfigureAwait(false);
        if (retrCode is not (125 or 150))
        {
            data.Dispose();
            throw new FtpException($"RETR 失败: {retrCode} {retrText}");
        }

        return new FtpDataStream(data);
    }

    /// <summary>解析 227 响应里的 (h1,h2,h3,h4,p1,p2)。</summary>
    public static (string host, int port) ParsePasv(string text)
    {
        int l = text.IndexOf('('), r = text.IndexOf(')');
        if (l < 0 || r < l) throw new FtpException($"PASV 响应无法解析: {text}");
        var parts = text[(l + 1)..r].Split(',');
        if (parts.Length < 6) throw new FtpException($"PASV 响应字段不足: {text}");
        string host = string.Join('.', parts[0..4].Select(p => p.Trim()));
        if (!int.TryParse(parts[4].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int p1)
            || !int.TryParse(parts[5].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int p2)
            || p1 > 255 || p2 > 255)
            throw new FtpException($"PASV 端口无法解析: {text}");
        int port = p1 * 256 + p2;
        if (port < 1 || port > 65535) throw new FtpException($"PASV 端口超出范围: {text}");
        return (host, port);
    }

    /// <summary>解析 229 响应里的 (|||port|)，分隔符由服务器指定。</summary>
    private static int ParseEpsv(string text)
    {
        int l = text.IndexOf('('), r = text.IndexOf(')');
        if (l < 0 || r < l) throw new FtpException($"EPSV 响应无法解析: {text}");
        string body = text[(l + 1)..r];
        if (body.Length < 5) throw new FtpException($"EPSV 响应无法解析: {text}");
        var parts = body.Split(body[0]);
        if (parts.Length != 5 || parts[0].Length != 0 || parts[1].Length != 0
            || parts[2].Length != 0 || parts[4].Length != 0)
            throw new FtpException($"EPSV 响应无法解析: {text}");
        if (!int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int port)
            || port < 1 || port > 65535)
            throw new FtpException($"EPSV 端口无效: {text}");
        return port;
    }

    /// <summary>是否含 C0 控制字符或 DEL：这些字符可截断命令行并向服务器注入新命令。</summary>
    internal static bool ContainsControlChar(string value)
    {
        foreach (char c in value)
        {
            if (c < 0x20 || c == 0x7F) return true;
        }
        return false;
    }

    private async Task<(int Code, string Text)> SendAsync(string command, CancellationToken ct)
    {
        // 控制连接唯一出口兜底：无论命令从哪拼出来，含控制字符都不写入流
        if (ContainsControlChar(command)) throw new FtpException("FTP 命令包含非法控制字符");
        var bytes = Encoding.UTF8.GetBytes(command + "\r\n");
        await _stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
        return await ReadResponseAsync(ct).ConfigureAwait(false);
    }

    /// <summary>读一条（可能是多行的）响应，返回最终行状态码。</summary>
    private async Task<(int Code, string Text)> ReadResponseAsync(CancellationToken ct)
    {
        string? firstCode = null;
        while (true)
        {
            string? line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null) throw new FtpException("FTP 控制连接被关闭");
            if (line.Length < 3) continue;

            // 多行响应：首行状态码后紧跟 '-'，中间行可能是任意文本，跳过直到"同码 + 空格"结束
            if (firstCode is not null)
            {
                if (line.StartsWith(firstCode, StringComparison.Ordinal)
                    && (line.Length == 3 || line[3] == ' '))
                {
                    return (int.Parse(firstCode, CultureInfo.InvariantCulture),
                        line.Length > 4 ? line[4..] : "");
                }
                continue;
            }

            // 多行响应：状态码后紧跟 '-'，以"同码 + 空格"结束
            if (line.Length > 3 && line[3] == '-' && int.TryParse(line[..3], out _)) { firstCode = line[..3]; continue; }
            if (int.TryParse(line[..3], out int code)) return (code, line.Length > 4 ? line[4..] : "");
            return (0, line);
        }
    }

    private async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        var sb = new StringBuilder();
        while (true)
        {
            if (_bufPos >= _bufLen)
            {
                _bufLen = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
                _bufPos = 0;
                if (_bufLen <= 0) return sb.Length > 0 ? sb.ToString() : null;
            }
            byte b = _buffer[_bufPos++];
            if (b == (byte)'\n')
            {
                if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                return sb.ToString();
            }
            sb.Append((char)b);
            if (sb.Length > 8192) return sb.ToString();
        }
    }

    public void Dispose()
    {
        // 先关流再关 socket：CA2213 要求自有可释放字段显式释放
        try { _stream.Dispose(); } catch { }
        try { _control.Dispose(); } catch { }
    }
}

/// <summary>把数据连接包装成流：读端由调用方控制，Dispose 时一起关掉 socket。</summary>
internal sealed class FtpDataStream : Stream
{
    private readonly TcpClient _client;
    private readonly NetworkStream _inner;

    public FtpDataStream(TcpClient client)
    {
        _client = client;
        _inner = client.GetStream();
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        => _inner.ReadAsync(buffer, ct);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        => _inner.ReadAsync(buffer, offset, count, ct);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _inner.Dispose(); } catch { }
            try { _client.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}

public sealed class FtpException : Exception
{
    public FtpException(string message) : base(message) { }
}
