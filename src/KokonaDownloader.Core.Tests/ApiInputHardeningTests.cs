using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using KokonaDownloader.Core.Api;
using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Settings;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// API 不可信输入加固回归：
///  - 非法/不可创建的 dir 返回既有 400 bad_request，且响应不回显原始路径或异常文本；
///  - HandleSafe 的 500 只返回固定文案，不回显异常消息（避免泄露本地路径/内部细节）；
///  - 合法 dir 经规范化后仍能正常建任务并落盘；
///  - headers 数组里的 null/空白元素被剔除（不混入元数据），合法头仍随请求生效。
/// </summary>
public class ApiInputHardeningTests : IAsyncLifetime
{
    private TestEnv.FileServer _fileServer = null!;
    private DownloadEngine _engine = null!;
    private TaskStore _store = null!;
    private ApiService _api = null!;
    private SettingsStore _settings = null!;
    private string _workDir = null!;
    private HttpClient _http = null!;
    private const string Secret = "api-hardening-secret";

    public async Task InitializeAsync()
    {
        _fileServer = new TestEnv.FileServer();
        _workDir = TestEnv.NewWorkDir();
        var apiPort = TestEnv.GetFreePort();

        _settings = new SettingsStore(Path.Combine(_workDir, "settings.json"));
        _settings.Update(s =>
        {
            s.ApiSecret = Secret;
            s.ApiPort = apiPort;
            s.DefaultDownloadDir = Path.Combine(_workDir, "downloads");
            return true;
        });

        var engineConfig = new EngineConfig
        {
            Aria2Path = TestEnv.Aria2Path,
            WorkDir = Path.Combine(_workDir, "engine"),
            DefaultDownloadDir = _settings.Current.DefaultDownloadDir,
            RpcPort = TestEnv.GetFreePort(),
            RpcSecret = "engine-secret",
            BtEnabled = false,
            SegmentedPartsDir = Path.Combine(_workDir, "parts"),
            PollIntervalMs = 300
        };
        _store = new TaskStore(Path.Combine(_workDir, "tasks.json"));
        _engine = new DownloadEngine(engineConfig, _store);
        await _engine.StartAsync();

        _api = new ApiService(_engine, _settings, apiPort);
        _api.Start();

        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{apiPort}") };
    }

    public async Task DisposeAsync()
    {
        // 与 ApiServiceTests 一致：初始化中途失败时后续字段可能为 null，逐项判空清理
        try { _http?.Dispose(); } catch { }
        try { _api?.Dispose(); } catch { }
        if (_engine != null) { try { await _engine.DisposeAsync(); } catch { } }
        try { _fileServer?.Dispose(); } catch { }
        try { if (_workDir != null) Directory.Delete(_workDir, true); } catch { }
    }

    private Task<HttpResponseMessage> PostJsonAsync(object body)
        => PostRawAsync(JsonSerializer.Serialize(body));

    private Task<HttpResponseMessage> PostRawAsync(string rawJson)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, "/api/download")
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        msg.Headers.Add("X-Kokona-Secret", Secret);
        return _http.SendAsync(msg);
    }

    /// <summary>把 JSON 响应里的 \uXXXX 转义还原成原文，用于断言响应体没有泄露中文异常文案。</summary>
    private static string DecodeJsonUnicode(string json) =>
        Regex.Replace(json, @"\\u([0-9a-fA-F]{4})",
            m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());

    private static async Task<DownloadTaskInfo?> WaitTaskCompletedAsync(DownloadEngine engine, string gid, int timeoutSeconds = 20)
    {
        var deadline = DateTime.Now.AddSeconds(timeoutSeconds);
        DownloadTaskInfo? row = null;
        while (DateTime.Now < deadline)
        {
            row = (await engine.GetAllTasksAsync()).FirstOrDefault(t => t.Gid == gid);
            if (row is { State: TaskState.Completed }) return row;
            await Task.Delay(200);
        }
        return row;
    }

    [Fact]
    public async Task 非法dir返回400且不回显路径()
    {
        _fileServer.AddFile("bad-dir.bin", new byte[4096]);
        var url = _fileServer.Url("bad-dir.bin");

        // \0 是 Windows 非法路径字符；JsonSerializer 会把它编码成 JSON 里的 \u0000
        var resp = await PostJsonAsync(new { urls = new[] { url }, dir = "C:\\bad\0dir" });
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.DoesNotContain("C:", body);
        var decoded = DecodeJsonUnicode(body);
        Assert.DoesNotContain("C:\\bad", decoded);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("bad_request", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal("下载目录无效或无法创建", doc.RootElement.GetProperty("message").GetString());
        Assert.Empty(await _engine.GetAllTasksAsync());
    }

    [Fact]
    public async Task dir指向已存在文件之下返回400且不回显路径()
    {
        _fileServer.AddFile("dir-under-file.bin", new byte[4096]);
        var blocker = Path.Combine(_workDir, "blocker");
        await File.WriteAllTextAsync(blocker, "x");
        var badDir = Path.Combine(blocker, "sub");

        var resp = await PostJsonAsync(new { urls = new[] { _fileServer.Url("dir-under-file.bin") }, dir = badDir });
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.DoesNotContain("blocker", body);
        var decoded = DecodeJsonUnicode(body);
        Assert.DoesNotContain("kokona_dl_test", decoded);
        Assert.DoesNotContain("blocker", decoded);
        Assert.DoesNotContain("IOException", decoded);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("bad_request", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal("下载目录无效或无法创建", doc.RootElement.GetProperty("message").GetString());
        Assert.Empty(await _engine.GetAllTasksAsync());
    }

    [Fact]
    public async Task HandleSafe500不回显异常文本()
    {
        // 两条不同磁力，避免走单磁力的 confirm 分支；BtEnabled=false 时引擎抛
        // InvalidOperationException("BT 下载已在设置中关闭，无法添加磁力链接或种子任务")
        var m1 = "magnet:?xt=urn:btih:" + new string('1', 40);
        var m2 = "magnet:?xt=urn:btih:" + new string('2', 40);
        var raw = "{\"urls\":[\"" + m1 + "\",\"" + m2 + "\"]}";

        var resp = await PostRawAsync(raw);
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
        var decoded = DecodeJsonUnicode(body);
        Assert.DoesNotContain("BT 下载已在设置中关闭", decoded);
        Assert.DoesNotContain("kokona_dl_test", decoded);
        // "BT" 是 ASCII，若异常原文被直接回显在 JSON 里，未解码的响应体也会命中
        Assert.DoesNotContain("BT", body);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("internal_error", doc.RootElement.GetProperty("error").GetString());
        Assert.Equal("服务内部错误", doc.RootElement.GetProperty("message").GetString());

        // 500 之后服务仍可正常响应
        var ping = await _http.GetAsync("/api/ping");
        Assert.Equal(HttpStatusCode.OK, ping.StatusCode);
    }

    [Fact]
    public async Task 合法dir仍成功并创建目录()
    {
        var content = new byte[32 * 1024];
        _fileServer.AddFile("custom-dir.bin", content);
        var dir = Path.Combine(_workDir, "custom-dir");
        Assert.False(Directory.Exists(dir));

        var resp = await PostJsonAsync(new { urls = new[] { _fileServer.Url("custom-dir.bin") }, dir = dir });
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), body);
        var gid = doc.RootElement.GetProperty("gid").GetString();
        Assert.False(string.IsNullOrEmpty(gid));
        Assert.True(Directory.Exists(dir), "合法目录应被规范化并创建");

        // 等下载完成，确认规范后的目录真正用于落盘
        var row = await WaitTaskCompletedAsync(_engine, gid!);
        Assert.NotNull(row);
        Assert.Equal(TaskState.Completed, row!.State);
        Assert.NotNull(row.FilePath);
        Assert.Equal(Path.GetFullPath(dir), Path.GetDirectoryName(Path.GetFullPath(row.FilePath!)), ignoreCase: true);
        Assert.True(File.Exists(row.FilePath!));
    }

    [Fact]
    public async Task headers含null元素被过滤且合法头生效()
    {
        // 慢速下发：保证断言元数据时任务仍在下载中（终态脱敏会掩盖 null 是否混入）
        _fileServer.AddFile("null-header.bin", new byte[512 * 1024], chunkBytes: 16 * 1024, chunkDelayMs: 50);
        var url = _fileServer.Url("null-header.bin");
        // 原始 JSON：headers 首元素为 null（List<string> 可反序列化出 null 元素）
        var raw = "{\"urls\":[\"" + url + "\"],\"headers\":[null,\"User-Agent: KokonaNullHeader/1.0\"]}";

        var resp = await PostRawAsync(raw);
        var body = await resp.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var doc = JsonDocument.Parse(body);
        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean(), body);
        var gid = doc.RootElement.GetProperty("gid").GetString();
        Assert.False(string.IsNullOrEmpty(gid));

        // null 不得混入任务元数据；合法头原样保留
        var meta = _store.GetMeta(gid!);
        Assert.NotNull(meta);
        Assert.NotNull(meta!.Headers);
        Assert.DoesNotContain(meta.Headers!, h => string.IsNullOrWhiteSpace(h));
        Assert.Contains("User-Agent: KokonaNullHeader/1.0", meta.Headers!);

        // 等下载完成：合法请求头必须随 aria2 请求真实发出
        var row = await WaitTaskCompletedAsync(_engine, gid!);
        Assert.NotNull(row);
        Assert.Equal(TaskState.Completed, row!.State);
        // 预解析探测固定使用 aria2 UA，不携带调用方 UA；这里断言真实下载请求带上了合法 UA
        Assert.Contains(_fileServer.RequestHeaders,
            h => h.GetValueOrDefault("User-Agent") == "KokonaNullHeader/1.0");

        // 过滤后为空时规范为 null
        _fileServer.AddFile("null-only-header.bin", new byte[4096]);
        var rawEmpty = "{\"urls\":[\"" + _fileServer.Url("null-only-header.bin") + "\"],\"headers\":[null,\"   \"]}";
        var resp2 = await PostRawAsync(rawEmpty);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
        using var doc2 = JsonDocument.Parse(await resp2.Content.ReadAsStringAsync());
        var gid2 = doc2.RootElement.GetProperty("gid").GetString();
        Assert.False(string.IsNullOrEmpty(gid2));
        Assert.Null(_store.GetMeta(gid2!)?.Headers);
    }

    // ================= SEC-M4 残留：headers CRLF/逐跳头、Referer、settings 目录校验 =================

    private Task<HttpResponseMessage> PostSettingsAsync(object body)
    {
        var msg = new HttpRequestMessage(HttpMethod.Post, "/api/settings")
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };
        msg.Headers.Add("X-Kokona-Secret", Secret);
        return _http.SendAsync(msg);
    }

    [Fact]
    public async Task headers含控制字符或逐跳头返回400且不建任务()
    {
        _fileServer.AddFile("hdr-bad.bin", new byte[4096]);
        var url = _fileServer.Url("hdr-bad.bin");
        var cases = new[]
        {
            new[] { "X-Test: a\r\nInjected: b" },
            new[] { "X-Test: a\nInjected: b" },
            new[] { "Connection: keep-alive" },
            new[] { "Host: evil.example" },
            new[] { "Transfer-Encoding: chunked" },
            new[] { "Bad Name: x" },
            new[] { "NoColon" }
        };
        foreach (var headers in cases)
        {
            var resp = await PostJsonAsync(new { urls = new[] { url }, headers });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
        Assert.Empty(await _engine.GetAllTasksAsync());

        // 合法自定义头仍可用
        var ok = await PostJsonAsync(new { urls = new[] { url }, headers = new[] { "X-Custom: fine" } });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task Referer非法返回400()
    {
        _fileServer.AddFile("ref-bad.bin", new byte[4096]);
        var url = _fileServer.Url("ref-bad.bin");
        foreach (var referer in new[] { "not-a-url", "javascript:alert(1)", "http://ok.example/\r\nX: y" })
        {
            var resp = await PostJsonAsync(new { urls = new[] { url }, referer });
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        }
        Assert.Empty(await _engine.GetAllTasksAsync());

        var ok = await PostJsonAsync(new { urls = new[] { url }, referer = "http://127.0.0.1:18090/page" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task 设置下载目录非法返回400且不改设置()
    {
        var before = _settings.Current.DefaultDownloadDir;

        // JSON 里以 \u0000 转义携带 NUL 字节
        var badRaw = JsonSerializer.Serialize(new { defaultDownloadDir = "C:\\bad\0dir" });
        var msg = new HttpRequestMessage(HttpMethod.Post, "/api/settings")
        {
            Content = new StringContent(badRaw, Encoding.UTF8, "application/json")
        };
        msg.Headers.Add("X-Kokona-Secret", Secret);
        var resp = await _http.SendAsync(msg);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal(before, _settings.Current.DefaultDownloadDir);

        var empty = await PostSettingsAsync(new { defaultDownloadDir = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Equal(before, _settings.Current.DefaultDownloadDir);

        var goodDir = Path.Combine(_workDir, "patched-dir");
        var ok = await PostSettingsAsync(new { defaultDownloadDir = goodDir });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(Path.GetFullPath(goodDir), _settings.Current.DefaultDownloadDir);
    }
}
