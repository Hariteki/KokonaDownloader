using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using KokonaDownloader.Core.Engine;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// PROTO-M2 回归：system.multicall 单个子调用 fault 不再让批量添加整体抛异常，
/// 成功项照常落元数据、失败项不写任何本地状态并记录可读原因；全部失败时抛带逐项原因的统一异常。
/// </summary>
public class BatchPartialSuccessTests
{
    /// <summary>假的 aria2 JSON-RPC：固定回包 + 记录请求体（参考 RpcParsePathTests.FakeRpc）。</summary>
    private sealed class FakeRpc : IDisposable
    {
        private readonly HttpListener _listener = new();
        public int Port { get; }
        public string Body = "{}";
        public readonly List<string> RequestBodies = new();

        public FakeRpc()
        {
            Port = TestEnv.GetFreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(Loop);
        }

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); } catch { break; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var body = await new StreamReader(ctx.Request.InputStream).ReadToEndAsync();
                        lock (RequestBodies) RequestBodies.Add(body);
                        var bytes = Encoding.UTF8.GetBytes(Body);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.ContentLength64 = bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(bytes);
                    }
                    catch { }
                    finally { try { ctx.Response.Close(); } catch { } }
                });
            }
        }

        public void Dispose() { try { _listener.Stop(); _listener.Close(); } catch { } }
    }

    /// <summary>system.multicall 响应：成功子调用包成单元素数组 [value]，失败子调用是 fault 对象。</summary>
    private static string MultiCallResult(params JsonNode?[] subResults) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = "1",
        ["result"] = new JsonArray(subResults)
    }.ToJsonString();

    private static JsonArray Ok(string gid) => new(gid);

    private static JsonObject Fault(int code, string message) => new()
    {
        ["faultCode"] = code,
        ["faultString"] = message
    };

    /// <summary>不调用 StartAsync 的引擎 + 假 RPC：批量添加直接打到假 RPC。</summary>
    private sealed class TestContext : IAsyncDisposable
    {
        public FakeRpc Rpc { get; } = new();
        public string WorkDir { get; }
        public string DownloadDir { get; }
        public TaskStore Store { get; }
        public List<string> Logs { get; } = new();
        public DownloadEngine Engine { get; }

        public TestContext()
        {
            WorkDir = TestEnv.NewWorkDir();
            DownloadDir = Path.Combine(WorkDir, "downloads");
            Directory.CreateDirectory(DownloadDir);
            Store = new TaskStore(Path.Combine(WorkDir, "tasks.json"));
            var config = new EngineConfig
            {
                Aria2Path = TestEnv.Aria2Path,
                WorkDir = Path.Combine(WorkDir, "engine"),
                DefaultDownloadDir = DownloadDir,
                RpcPort = Rpc.Port,
                RpcSecret = "secret",
                BtEnabled = true,
                UseSegmentedProtocol = false,
                SegmentedPartsDir = Path.Combine(WorkDir, "parts"),
                PollIntervalMs = 200
            };
            Engine = new DownloadEngine(config, Store, s => { lock (Logs) Logs.Add(s); });
        }

        public string LogText { get { lock (Logs) return string.Join("\n", Logs); } }

        public async ValueTask DisposeAsync()
        {
            try { await Engine.DisposeAsync(); } catch { }
            try { Rpc.Dispose(); } catch { }
            // TaskStore 的防抖写盘定时器 500ms 后仍可能触发（SaveNow 会重建目录）：等它跑完再删临时目录
            try { await Task.Delay(700); } catch { }
            try { if (Directory.Exists(WorkDir)) Directory.Delete(WorkDir, true); } catch { }
        }
    }

    private static NewTaskRequest Req(string url, string dir, string fileName, string? referer = null,
        List<string>? headers = null) => new()
    {
        Urls = new List<string> { url },
        Directory = dir,
        FileName = fileName,
        Referer = referer,
        Headers = headers
    };

    [Fact]
    public async Task 批量中单个子调用fault不抛异常_成功项逐个落元数据()
    {
        await using var ctx = new TestContext();
        ctx.Rpc.Body = MultiCallResult(Ok("gid-ok-1"), Fault(1, "boom"), Ok("gid-ok-3"));

        var reqs = new List<NewTaskRequest>
        {
            Req("http://example.invalid/dl/1/x", ctx.DownloadDir, "explicit-a.bin",
                referer: "http://example.invalid/ref",
                headers: new List<string> { "User-Agent: KokonaBatchTest/1.0", "X-Test: one" }),
            Req("http://example.invalid/dl/2/x", ctx.DownloadDir, "explicit-b.bin"),
            Req("http://example.invalid/dl/3/x", ctx.DownloadDir, "explicit-c.bin",
                headers: new List<string> { "X-Test: three" })
        };

        var tasks = await ctx.Engine.AddTasksAsync(reqs);

        // 部分成功：不抛异常，只返回成功项
        Assert.Equal(2, tasks.Count);
        Assert.Equal(new[] { "gid-ok-1", "gid-ok-3" }, tasks.Select(t => t.Gid).ToArray());
        Assert.All(tasks, t => Assert.True(t.TaskNumber > 0));

        var meta1 = ctx.Store.GetMeta("gid-ok-1");
        Assert.NotNull(meta1);
        Assert.Equal(new[] { "http://example.invalid/dl/1/x" }, meta1!.Urls.ToArray());
        Assert.Equal(new[] { "User-Agent: KokonaBatchTest/1.0", "X-Test: one" }, meta1.Headers!.ToArray());
        Assert.Equal("http://example.invalid/ref", meta1.Referer);
        Assert.Equal("explicit-a.bin", meta1.Name);
        Assert.Equal(ctx.DownloadDir, meta1.Dir);
        Assert.Equal(tasks[0].TaskNumber, meta1.TaskNumber);
        Assert.False(meta1.IsBt);
        Assert.Null(meta1.SourceMagnet);

        var meta3 = ctx.Store.GetMeta("gid-ok-3");
        Assert.NotNull(meta3);
        Assert.Equal(new[] { "http://example.invalid/dl/3/x" }, meta3!.Urls.ToArray());
        Assert.Equal(new[] { "X-Test: three" }, meta3.Headers!.ToArray());
        Assert.Equal("explicit-c.bin", meta3.Name);
        Assert.Equal(tasks[1].TaskNumber, meta3.TaskNumber);
        Assert.Equal(ctx.DownloadDir, meta3.Dir);

        // 失败项不落任何本地状态
        Assert.Equal(2, ctx.Store.All().Count);
        Assert.Null(ctx.Store.GetMeta(""));
        Assert.DoesNotContain(ctx.Store.All(), m => m.Gid == string.Empty);

        // 日志写明失败项 URL 与原因
        var logs = ctx.LogText;
        Assert.Contains("boom", logs);
        Assert.Contains("http://example.invalid/dl/2/x", logs);

        // 三个 aria2.addUri 子调用都发出去了
        string body;
        lock (ctx.Rpc.RequestBodies) body = Assert.Single(ctx.Rpc.RequestBodies);
        var marker = "\"methodName\":\"aria2.addUri\"";
        Assert.Equal(3, body.Split(marker).Length - 1);
    }

    [Fact]
    public async Task 批量全部子调用fault时抛统一异常且不落任何元数据()
    {
        await using var ctx = new TestContext();
        ctx.Rpc.Body = MultiCallResult(Fault(1, "bad url"), Fault(2, "denied"));

        var reqs = new List<NewTaskRequest>
        {
            Req("http://example.invalid/dl/1/x", ctx.DownloadDir, "explicit-a.bin"),
            Req("http://example.invalid/dl/2/x", ctx.DownloadDir, "explicit-b.bin")
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.Engine.AddTasksAsync(reqs));
        Assert.Contains("bad url", ex.Message);
        Assert.Contains("denied", ex.Message);
        Assert.Empty(ctx.Store.All());
    }

    [Fact]
    public async Task Aria2RpcClient批量接口遇fault返回空字符串而不是抛异常()
    {
        using var rpc = new FakeRpc();
        rpc.Body = MultiCallResult(Ok("g1"), Fault(1, "x"), Ok("g3"));
        using var client = new Aria2RpcClient("127.0.0.1", rpc.Port, "secret");

        var reqs = new List<NewTaskRequest>
        {
            new() { Urls = new List<string> { "http://example.invalid/dl/1/x" }, FileName = "a.bin" },
            new() { Urls = new List<string> { "http://example.invalid/dl/2/x" }, FileName = "b.bin" },
            new() { Urls = new List<string> { "http://example.invalid/dl/3/x" }, FileName = "c.bin" }
        };

        var gids = await client.AddUriBatchAsync(reqs);

        Assert.Equal(new[] { "g1", "", "g3" }, gids);
    }

    [Fact]
    public async Task 批量响应缺项时按失败处理_全部失败时可触发统一异常()
    {
        await using var ctx = new TestContext();

        // 请求 2 个但只回 1 个子结果：成功 1 失败 1，部分成功不抛
        ctx.Rpc.Body = MultiCallResult(Ok("gid-only-1"));
        var partial = await ctx.Engine.AddTasksAsync(new List<NewTaskRequest>
        {
            Req("http://example.invalid/dl/1/x", ctx.DownloadDir, "explicit-a.bin"),
            Req("http://example.invalid/dl/2/x", ctx.DownloadDir, "explicit-b.bin")
        });
        Assert.Single(partial);
        Assert.Equal("gid-only-1", partial[0].Gid);
        Assert.NotNull(ctx.Store.GetMeta("gid-only-1"));
        Assert.Single(ctx.Store.All());
        Assert.Contains("http://example.invalid/dl/2/x", ctx.LogText);

        // 请求 1 个且 fake 回空 result：全部失败，抛带可读原因的统一异常，且不新增元数据
        ctx.Rpc.Body = MultiCallResult();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.Engine.AddTasksAsync(
            new List<NewTaskRequest>
            {
                Req("http://example.invalid/dl/9/x", ctx.DownloadDir, "explicit-z.bin")
            }));
        Assert.Contains("http://example.invalid/dl/9/x", ex.Message);
        Assert.Contains("未返回", ex.Message);
        Assert.Single(ctx.Store.All());
        Assert.Null(ctx.Store.GetMeta(""));
    }
}
