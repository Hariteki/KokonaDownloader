using System.Text;
using System.Text.Json;
using KokonaDownloader.Core.Api;

namespace KokonaDownloader.Core.Tests;

/// <summary>
/// 浏览器扩展自动配对的 Native Messaging 宿主：清单、协议帧、请求处理的回归测试。
/// 只测纯逻辑（清单文本 / stdio 帧 / 请求应答），不碰真实注册表。
/// </summary>
public class NativeMessagingHostTests
{
    private const string SettingsJson = "{\"ApiPort\":16800,\"ApiSecret\":\"s3cret\"}";

    [Fact]
    public void Manifest_PinsExtensionOriginAndStdioPath()
    {
        var json = NativeMessagingHost.BuildManifestJson(@"C:\Apps\KokonaDownloader.exe");
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal(NativeMessagingHost.HostName, root.GetProperty("name").GetString());
        Assert.Equal("stdio", root.GetProperty("type").GetString());
        Assert.Equal(@"C:\Apps\KokonaDownloader.exe", root.GetProperty("path").GetString());
        var origins = root.GetProperty("allowed_origins").EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Equal(new[] { NativeMessagingHost.ExtensionOrigin }, origins);
        Assert.DoesNotContain("*", origins[0]);
    }

    [Fact]
    public void RegistryPaths_CoverChromeAndEdge()
    {
        var paths = NativeMessagingHost.RegistryKeyPaths;
        Assert.Contains(paths, p => p == @"Software\Google\Chrome\NativeMessagingHosts\" + NativeMessagingHost.HostName);
        Assert.Contains(paths, p => p == @"Software\Microsoft\Edge\NativeMessagingHosts\" + NativeMessagingHost.HostName);
    }

    [Fact]
    public void GetConfig_ReturnsLoopbackPortSecretAndVersion()
    {
        var resp = NativeMessagingHost.HandleRequest("{\"type\":\"get-config\",\"v\":1}", SettingsJson, "1.1.14");
        using var doc = JsonDocument.Parse(resp);
        var root = doc.RootElement;

        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("KokonaDownloader", root.GetProperty("app").GetString());
        Assert.Equal("1.1.14", root.GetProperty("version").GetString());
        Assert.Equal("127.0.0.1", root.GetProperty("host").GetString());
        Assert.Equal(16800, root.GetProperty("port").GetInt32());
        Assert.Equal("s3cret", root.GetProperty("secret").GetString());
    }

    [Theory]
    [InlineData("not json", "bad_request")]
    [InlineData("{}", "bad_request")]
    [InlineData("{\"type\":\"download\"}", "unsupported")]
    public void BadRequests_AreRejected(string request, string expectedCode)
    {
        var resp = NativeMessagingHost.HandleRequest(request, SettingsJson, "1.1.14");
        using var doc = JsonDocument.Parse(resp);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(expectedCode, root.GetProperty("code").GetString());
    }

    [Fact]
    public void MissingOrUnreadableSettings_ReturnsError()
    {
        var missing = JsonDocument.Parse(NativeMessagingHost.HandleRequest("{\"type\":\"get-config\"}", null, "1.1.14"));
        Assert.False(missing.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("no-settings", missing.RootElement.GetProperty("code").GetString());

        var broken = JsonDocument.Parse(NativeMessagingHost.HandleRequest("{\"type\":\"get-config\"}", "{oops", "1.1.14"));
        Assert.Equal("settings-unreadable", broken.RootElement.GetProperty("code").GetString());

        var noSecret = JsonDocument.Parse(NativeMessagingHost.HandleRequest("{\"type\":\"get-config\"}", "{\"ApiPort\":16800}", "1.1.14"));
        Assert.Equal("settings-unreadable", noSecret.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public void RunStdio_RoundTripsLengthPrefixedFrames()
    {
        using var input = new MemoryStream();
        NativeMessagingHost.WriteFrame(input, "{\"type\":\"get-config\",\"v\":1}");
        NativeMessagingHost.WriteFrame(input, "{\"type\":\"get-config\",\"v\":1}");
        input.Position = 0;

        using var output = new MemoryStream();
        NativeMessagingHost.RunStdio(input, output, () => SettingsJson, "1.1.14");

        output.Position = 0;
        var first = NativeMessagingHost.ReadFrame(output, NativeMessagingHost.MaxInboundFrameBytes);
        var second = NativeMessagingHost.ReadFrame(output, NativeMessagingHost.MaxInboundFrameBytes);
        var eof = NativeMessagingHost.ReadFrame(output, NativeMessagingHost.MaxInboundFrameBytes);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(eof);
        Assert.True(JsonDocument.Parse(first!).RootElement.GetProperty("ok").GetBoolean());
        Assert.True(JsonDocument.Parse(second!).RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void RunStdio_BadFrameLength_RespondsWithErrorAndStops()
    {
        using var input = new MemoryStream();
        // 帧头声明 100 MB，远超入站上限
        input.Write(BitConverter.GetBytes(100 * 1024 * 1024), 0, 4);
        input.Position = 0;

        using var output = new MemoryStream();
        NativeMessagingHost.RunStdio(input, output, () => SettingsJson, "1.1.14");

        output.Position = 0;
        var resp = NativeMessagingHost.ReadFrame(output, NativeMessagingHost.MaxInboundFrameBytes);
        Assert.NotNull(resp);
        Assert.Equal("bad_frame", JsonDocument.Parse(resp!).RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public void Invocation_DetectedByOriginOrParentWindowArg()
    {
        Assert.True(NativeMessagingHost.IsNativeMessagingInvocation(new[]
        {
            "KokonaDownloader.exe", "chrome-extension://oppjgcopibccjaoahhmbjogfknfbdoad/", "--parent-window=0",
        }));
        Assert.True(NativeMessagingHost.IsNativeMessagingInvocation(new[] { "KokonaDownloader.exe", "--parent-window=0" }));
        Assert.False(NativeMessagingHost.IsNativeMessagingInvocation(new[] { "KokonaDownloader.exe", "--minimized" }));
        Assert.False(NativeMessagingHost.IsNativeMessagingInvocation(new[] { "KokonaDownloader.exe", "magnet:?xt=urn:btih:x" }));
        Assert.False(NativeMessagingHost.IsNativeMessagingInvocation(null));
    }

    [Fact]
    public void CallerOrigin_MustMatchPinnedExtension()
    {
        Assert.True(NativeMessagingHost.IsAllowedCallerOrigin(new[]
        {
            "KokonaDownloader.exe", "chrome-extension://oppjgcopibccjaoahhmbjogfknfbdoad/",
        }));
        Assert.False(NativeMessagingHost.IsAllowedCallerOrigin(new[]
        {
            "KokonaDownloader.exe", "chrome-extension://aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/",
        }));
        Assert.True(NativeMessagingHost.IsAllowedCallerOrigin(new[] { "KokonaDownloader.exe", "--parent-window=0" }));
    }
}
