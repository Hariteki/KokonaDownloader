using System.Diagnostics;
using System.Text;
using KokonaDownloader.Core.Engine;
using KokonaDownloader.Core.Engine.Segmented;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// P1 审计回归：文件名链路（NAME-M1..M9）。
/// 覆盖统一净化（保留名/非法字符/长度）、带引号 filename*、GBK 裸字节与 U+FFFD、
/// 同名目录自动编号、远端变化重新取名、Content-Type/查询参数兜底。
/// </summary>
public sealed class P1NameFixTests
{
    private static byte[] Payload(int size, int seed)
    {
        var buf = new byte[size];
        new Random(seed).NextBytes(buf);
        return buf;
    }

    private static SegmentedDownloadOptions Options(TestEnv.FileServer server, string urlPath, string dl, string parts,
        string key, string? fileName = null, int conns = 1) => new()
    {
        Url = server.Url(urlPath),
        Directory = dl,
        FileName = fileName,
        PartsDirectory = parts,
        PartKey = key,
        MaxConnections = conns,
    };

    private static async Task PartialDownloadAsync(SegmentedDownloadOptions opts, long stopAt)
    {
        await using var d = new SegmentedHttpDownloader();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var running = d.DownloadAsync(opts, p => { if (p.CompletedLength > stopAt) cts.Cancel(); }, cts.Token);
        try { await running; } catch (OperationCanceledException) { }
    }

    // ───────────────────────── NAME-M1：保留设备名 ─────────────────────────

    [Theory]
    [InlineData("CON", true)]
    [InlineData("con", true)]
    [InlineData("CON.", true)]
    [InlineData("CON.txt", true)]
    [InlineData("CON.tar.gz", true)]
    [InlineData("con .txt", true)]
    [InlineData("NUL", true)]
    [InlineData("AUX.bin", true)]
    [InlineData("PRN.pdf", true)]
    [InlineData("COM0.log", true)]
    [InlineData("LPT9", true)]
    [InlineData("CONIN$", true)]
    [InlineData("conout$.txt", true)]
    [InlineData("COM¹.txt", true)]
    [InlineData("COM10.txt", false)]
    [InlineData("LPT10.txt", false)]
    [InlineData("CON_ok.txt", false)]
    [InlineData("CONSOLE.exe", false)]
    [InlineData("xCON.txt", false)]
    public void 保留设备名按第一个点前基名判定(string name, bool expected)
    {
        Assert.Equal(expected, FileNameSanitizer.IsReservedDeviceName(name));
    }

    [Theory]
    [InlineData("CON.tar.gz", "_CON.tar.gz")]
    [InlineData("com2.log", "_com2.log")]
    [InlineData("a<b>.pdf", "a_b_.pdf")]
    [InlineData("NUL", "_NUL")]
    [InlineData("a..b.txt", "a..b.txt")]
    public void 三处净化规则一致(string input, string expected)
    {
        // API / 分段引擎落盘名 / 响应头解析 走同一套规则
        Assert.Equal(expected, FileNameSanitizer.Sanitize(input));
        Assert.Equal(expected, ContentDispositionParser.ParseFileName($"attachment; filename=\"{input}\""));
    }

    [Fact]
    public async Task 保留名显式文件名下载能完成且落盘名带下划线前缀()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        var payload = Payload(32 * 1024, 61);
        using var server = new TestEnv.FileServer();
        server.AddFile("f", payload);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            // CON.tar.gz：旧实现只查单扩展名前的基名（CON.tar 不是保留名），收尾改名才会失败
            var result = await d.DownloadAsync(Options(server, "f", dl, parts, "seg-name-m1", "CON.tar.gz"), null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("_CON.tar.gz", Path.GetFileName(result.FilePath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "_CON.tar.gz")));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ───────────────────────── NAME-M2：带引号的 filename* ─────────────────────────

    [Theory]
    [InlineData("attachment; filename*=\"UTF-8''%E6%8A%A5%E5%91%8A.pdf\"", "报告.pdf")]
    [InlineData("attachment; filename*=\"UTF-8''report%20%281%29.pdf\"", "report (1).pdf")]
    [InlineData("attachment; filename*=\"GBK''%B1%A8%B8%E6.pdf\"", "报告.pdf")]
    [InlineData("attachment; filename*=\"UTF-8''a%20b.pdf\"; size=12", "a b.pdf")]
    public void 带引号的ext值仍能解析(string header, string expected)
    {
        Assert.Equal(expected, ContentDispositionParser.ParseFileName(header));
    }

    [Theory]
    [InlineData("attachment; filename=\"a\\\"b.pdf\"", "a_b.pdf")]
    [InlineData("attachment; filename=\"a\\\"b;c.pdf\"; size=1", "a_b;c.pdf")]
    public void 普通filename里的quotedPair转义正确处理(string header, string expected)
    {
        Assert.Equal(expected, ContentDispositionParser.ParseFileName(header));
    }

    // ───────────────────────── NAME-M6：GBK 裸字节 / U+FFFD ─────────────────────────

    [Fact]
    public void 裸GBK字节的filename不再乱码()
    {
        // "报告.pdf" 的 GBK 字节：服务器没按 RFC 编码直接写进头里，.NET 会读成 Latin-1 乱码
        byte[] gbk = { 0xB1, 0xA8, 0xB8, 0xE6, 0x2E, 0x70, 0x64, 0x66 };
        string raw = Encoding.Latin1.GetString(gbk);
        Assert.Equal("报告.pdf", ContentDispositionParser.ParseFileName($"attachment; filename=\"{raw}\""));
    }

    [Fact]
    public void 声明UTF8实际是GBK的ext值能回退GB18030解码()
    {
        Assert.Equal("报告.pdf", ContentDispositionParser.ParseFileName("attachment; filename*=UTF-8''%B1%A8%B8%E6.pdf"));
    }

    [Theory]
    [InlineData("attachment; filename*=UTF-8''%FF%FE.pdf", null)]
    [InlineData("attachment; filename*=UTF-8''%FF%FE.pdf; filename=\"good.pdf\"", "good.pdf")]
    [InlineData("attachment; filename*=UTF-8''%EF%BF%BD.pdf", null)]
    [InlineData("attachment; filename*=UTF-8''%EF%BF%BD.pdf; filename=\"good.pdf\"", "good.pdf")]
    public void 解出替换符或非法字节时退回filename或URL(string header, string? expected)
    {
        Assert.Equal(expected, ContentDispositionParser.ParseFileName(header));
    }

    // ───────────────────────── NAME-M3：长度上限 ─────────────────────────

    [Fact]
    public void 超长名字截断保留扩展名且不拆代理对()
    {
        var plain = FileNameSanitizer.Sanitize(new string('a', 300) + ".zip");
        Assert.True(plain.Length <= FileNameSanitizer.MaxNameLength);
        Assert.EndsWith(".zip", plain);

        // 截断点正好落在 emoji（UTF-16 代理对）中间：不能留下孤立的高代理
        string name = new string('a', 195) + "😀" + new string('b', 50) + ".bin";
        var cut = FileNameSanitizer.Sanitize(name);
        Assert.True(cut.Length <= FileNameSanitizer.MaxNameLength, $"len={cut.Length}");
        Assert.EndsWith(".bin", cut);
        Assert.DoesNotContain(cut, c => char.IsSurrogate(c));
    }

    [Fact]
    public async Task 超长URL名端到端下载完成而不是收尾失败()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        var payload = Payload(64 * 1024, 62);
        // HTTP.sys 对单个 URL 段有 260 字符上限，这里取 234 字符：超过本项目的 200 上限但能被测试站接收
        string longName = new string('x', 230) + ".zip";
        using var server = new TestEnv.FileServer();
        server.AddFile("files/" + longName, payload);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var opts = Options(server, "files/" + longName, dl, parts, "seg-name-m3");

            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            string fileName = Path.GetFileName(result.FilePath!);
            Assert.True(fileName.Length <= FileNameSanitizer.MaxNameLength, $"落盘名长度 {fileName.Length}");
            Assert.EndsWith(".zip", fileName);
            Assert.Equal(payload, await File.ReadAllBytesAsync(result.FilePath!));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ───────────────────────── NAME-M4：同名目录 ─────────────────────────

    [Fact]
    public async Task 同名目标为目录时自动加编号而不是失败()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        Directory.CreateDirectory(Path.Combine(dl, "report.bin"));   // 同名目录
        var payload = Payload(64 * 1024, 63);
        using var server = new TestEnv.FileServer();
        server.AddFile("report.bin", payload, chunkBytes: 8 * 1024, chunkDelayMs: 2);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var sw = Stopwatch.StartNew();
            var result = await d.DownloadAsync(
                Options(server, "report.bin", dl, parts, "seg-name-m4", "report.bin"), null, cts.Token);
            sw.Stop();

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("report (1).bin", Path.GetFileName(result.FilePath));
            Assert.True(Directory.Exists(Path.Combine(dl, "report.bin")), "同名目录必须原样保留");
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "report (1).bin")));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(6), $"同名目录不应空等 8 秒：{sw.Elapsed.TotalSeconds:F1}s");
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public void 跨卷复制目标为目录时报错且不动原目录和源文件()
    {
        string workDir = TestEnv.NewWorkDir();
        try
        {
            string src = Path.Combine(workDir, "src.kdpart");
            File.WriteAllBytes(src, Payload(64, 73));
            string dst = Path.Combine(workDir, "report.bin");
            Directory.CreateDirectory(dst);
            File.WriteAllText(Path.Combine(dst, "keep.txt"), "keep");

            Assert.ThrowsAny<Exception>(() => SegmentedHttpDownloader.MoveByCopy(src, dst, overwrite: false));

            Assert.True(File.Exists(src), "失败时源断点必须保留");
            Assert.True(Directory.Exists(dst), "同名目录不能被当成目标文件删掉");
            Assert.True(File.Exists(Path.Combine(dst, "keep.txt")), "目录内原有文件不能受影响");
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ───────────────────────── NAME-M8：远端变化后重新取名 ─────────────────────────

    [Fact]
    public async Task 续传发现远端变化后按新响应头重新取名()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        const int size = 512 * 1024;
        var oldContent = Payload(size, 64);
        var newContent = Payload(size, 65);
        using var server = new TestEnv.FileServer();
        server.AddFile("v.bin", oldContent, new Dictionary<string, string>
        {
            ["ETag"] = "\"v1\"",
            ["Content-Disposition"] = "attachment; filename=\"old-name.bin\"",
        }, 8 * 1024, 30);

        try
        {
            var opts = Options(server, "v.bin", dl, parts, "seg-name-m8");
            await PartialDownloadAsync(opts, 96 * 1024);
            Assert.True(File.Exists(Path.Combine(parts, "seg-name-m8.kdpart.state.json")), "应有断点状态");

            // 服务器换了一份等长新内容，而且文件名也变了
            server.AddFile("v.bin", newContent, new Dictionary<string, string>
            {
                ["ETag"] = "\"v2\"",
                ["Content-Disposition"] = "attachment; filename=\"new-name.bin\"",
            });

            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("new-name.bin", Path.GetFileName(result.FilePath));
            Assert.True(File.Exists(Path.Combine(dl, "new-name.bin")));
            Assert.False(File.Exists(Path.Combine(dl, "old-name.bin")), "不应沿用远端变化前的旧名字");
            Assert.Equal(newContent, await File.ReadAllBytesAsync(Path.Combine(dl, "new-name.bin")));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    // ───────────────────────── NAME-M9：Content-Type / 查询参数兜底 ─────────────────────────

    [Theory]
    [InlineData("application/pdf", ".pdf")]
    [InlineData("application/zip", ".zip")]
    [InlineData("application/vnd.android.package-archive", ".apk")]
    [InlineData("text/plain; charset=utf-8", ".txt")]
    [InlineData("application/octet-stream", null)]
    [InlineData("application/x-unknown-thing", null)]
    public void ContentType白名单映射(string mediaType, string? expectedExt)
    {
        Assert.Equal(expectedExt, FileNameSanitizer.ExtensionForContentType(mediaType));
    }

    [Fact]
    public async Task 无头名且URL无扩展名时按ContentType补扩展名()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        var payload = Payload(32 * 1024, 66);
        using var server = new TestEnv.FileServer();
        server.AddFile("download", payload, new Dictionary<string, string> { ["Content-Type"] = "application/pdf" });

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var result = await d.DownloadAsync(Options(server, "download", dl, parts, "seg-name-m9a"), null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("download.pdf", Path.GetFileName(result.FilePath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "download.pdf")));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public async Task URL查询参数里的filename优先于无扩展名末段()
    {
        string workDir = TestEnv.NewWorkDir();
        string dl = Path.Combine(workDir, "dl");
        string parts = Path.Combine(workDir, "parts");
        Directory.CreateDirectory(dl);
        var payload = Payload(32 * 1024, 67);
        using var server = new TestEnv.FileServer();
        server.AddFile("get", payload);

        try
        {
            await using var d = new SegmentedHttpDownloader();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var opts = Options(server, "get?id=123&filename=report.zip", dl, parts, "seg-name-m9b");
            var result = await d.DownloadAsync(opts, null, cts.Token);

            Assert.Equal(SegmentedTaskState.Completed, result.State);
            Assert.Equal("report.zip", Path.GetFileName(result.FilePath));
            Assert.Equal(payload, await File.ReadAllBytesAsync(Path.Combine(dl, "report.zip")));
        }
        finally { try { Directory.Delete(workDir, true); } catch { } }
    }

    [Fact]
    public async Task 预解析在无扩展名链接上按ContentType和查询参数兜底()
    {
        using var server = new TestEnv.FileServer();
        server.AddFile("download", Payload(1024, 68), new Dictionary<string, string> { ["Content-Type"] = "application/pdf" });
        server.AddFile("get", Payload(1024, 69), new Dictionary<string, string> { ["Content-Type"] = "text/plain" });
        server.AddFile("normal.zip", Payload(1024, 70), new Dictionary<string, string> { ["Content-Type"] = "application/pdf" });
        var resolver = new RemoteNameResolver();

        Assert.Equal("download.pdf", await resolver.ResolveAsync(server.Url("download"), null, null));
        Assert.Equal("report.txt", await resolver.ResolveAsync(server.Url("get?id=9&fn=report"), null, null));
        // URL 自带扩展名：不要用 Content-Type 覆盖
        Assert.Null(await resolver.ResolveAsync(server.Url("normal.zip"), null, null));
    }

    // ───────────────────────── NAME-M10：BT 多文件任务名 ─────────────────────────

    [Fact]
    public void BT多文件任务名优先取种子名而不是首个文件basename()
    {
        var raw = new Aria2TaskStatus
        {
            Gid = "bt-1",
            Dir = @"C:\Downloads",
            Files = new List<Aria2File>
            {
                new() { Path = @"C:\Downloads\Ubuntu-24.04\readme.txt" },
                new() { Path = @"C:\Downloads\Ubuntu-24.04\ubuntu.iso" },
            },
            Bittorrent = new Aria2BittorrentInfo { Info = new Aria2BittorrentInfoData { Name = "Ubuntu-24.04" } },
        };
        Assert.Equal("Ubuntu-24.04", DownloadEngine.ResolveBtDisplayName(raw, null));

        // 没有 bittorrent.info.name 时按下载目录的相对路径首段目录名
        raw.Bittorrent = null;
        Assert.Equal("Ubuntu-24.04", DownloadEngine.ResolveBtDisplayName(raw, null));

        // 单文件种子（相对路径没有目录段）：回退文件 basename
        raw.Dir = @"D:\dl";
        raw.Files = new List<Aria2File> { new() { Path = @"D:\dl\single.bin" } };
        Assert.Equal("single.bin", DownloadEngine.ResolveBtDisplayName(raw, null));

        // 连文件路径都没有：最后回退元数据名
        raw.Files = null;
        Assert.Equal("meta-name", DownloadEngine.ResolveBtDisplayName(raw, new TaskMeta { Name = "meta-name" }));
    }
}
