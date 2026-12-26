using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using KokonaDownloader.Core.Settings;
using Microsoft.Win32;

namespace KokonaDownloader.App;

/// <summary>
/// magnet: 协议注册（HKCU\Software\Classes\magnet）。
/// 未打包应用无法通过 MSIX 声明协议，采用注册表方式，每次启动刷新可执行文件路径（无需管理员权限）。
/// </summary>
public static class MagnetProtocol
{
    public static void Register()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\magnet");
            key.SetValue(null, "URL:magnet", RegistryValueKind.String);
            key.SetValue("URL Protocol", string.Empty, RegistryValueKind.String);
            using var cmd = key.CreateSubKey(@"shell\open\command");
            cmd.SetValue(null, $"\"{exe}\" \"%1\"", RegistryValueKind.String);
            using var icon = key.CreateSubKey("DefaultIcon");
            icon.SetValue(null, $"{exe},0", RegistryValueKind.String);
        }
        catch (Exception ex)
        {
            App.Log($"magnet 协议注册失败: {ex.Message}");
        }
    }
}

/// <summary>
/// 单实例间磁力链接转发：第二个实例写入命名管道后退出，运行中的实例常驻读取并弹出预填的新建任务对话框。
/// </summary>
public static class MagnetIpc
{
    private static string PipeName => $"KokonaDownloader_Magnet_S{Process.GetCurrentProcess().SessionId}";

    /// <summary>第二实例调用：把磁力链接转发给运行中的实例（首实例可能仍在启动，按总超时重试连接）。</summary>
    public static bool TrySend(string url, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + Math.Max(200, timeoutMs);
        while (true)
        {
            var remaining = (int)Math.Max(1, deadline - Environment.TickCount64);
            try
            {
                using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
                client.Connect(Math.Min(remaining, 1000));
                using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
                writer.WriteLine(url);
                return true;
            }
            catch
            {
                if (Environment.TickCount64 >= deadline) return false;
                Thread.Sleep(150);
            }
        }
    }

    private static string PendingFile => Path.Combine(AppPaths.DataDir, "pending_magnets.txt");

    /// <summary>管道转发失败时的兜底：把磁力链接落盘，由首实例启动后或下次启动接管，绝不静默丢链接。</summary>
    public static void WritePending(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        Directory.CreateDirectory(AppPaths.DataDir);
        File.AppendAllText(PendingFile, url.Trim() + "\n", new UTF8Encoding(false));
    }

    /// <summary>首实例读取并清空待处理磁力链接。</summary>
    public static List<string> TakePending()
    {
        try
        {
            if (!File.Exists(PendingFile)) return new List<string>();
            var lines = File.ReadAllLines(PendingFile)
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) && l.Length > 8)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            File.Delete(PendingFile);
            return lines;
        }
        catch
        {
            return new List<string>();
        }
    }

    /// <summary>首实例调用：启动常驻管道服务，收到 magnet: 链接即回调。</summary>
    public static void StartServer(Action<string> onMagnet)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync().ConfigureAwait(false);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    {
                        var url = line.Trim();
                        if (url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) && url.Length > 8)
                            onMagnet(url);
                    }
                }
                catch (Exception ex)
                {
                    App.Log($"magnet 管道服务异常: {ex.Message}");
                    await Task.Delay(1000).ConfigureAwait(false);
                }
            }
        });
    }
}
