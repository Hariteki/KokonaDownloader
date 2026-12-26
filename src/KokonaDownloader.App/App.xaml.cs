using KokonaDownloader.App.Themes;
using KokonaDownloader.Core;
using KokonaDownloader.Core.Api;
using KokonaDownloader.Core.Settings;
using Microsoft.UI.Xaml;

namespace KokonaDownloader.App;

/// <summary>
/// 应用入口。负责单实例互斥、AppHost 生命周期、全局异常兜底。
/// </summary>
public partial class App : Application
{
    private static Mutex? _mutex;
    public static AppHost? Host { get; private set; }
    public static MainWindow? MainWin { get; private set; }
    public static TrayService? Tray { get; private set; }
    public static TrayMenuHost? TrayMenu { get; private set; }
    public static NotificationService? Notifications { get; private set; }
    public static string Aria2Path { get; private set; } = string.Empty;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            e.Handled = true;
            Log($"未处理异常: {e.Exception}");
        };
    }

    /// <summary>日志大小上限：超过即轮转为 app.log.1（只保留一份历史，防止无限增长）。</summary>
    private const long MaxLogBytes = 5 * 1024 * 1024;

    public static void Log(string msg)
    {
        try
        {
            // aria2 的 stdout 里大量是空白/纯空格行（控制台读数残影）：丢弃。
            // 实测这类行占历史 app.log 的 96%，保留它们只会让文件以 ~8 MB/天 无限膨胀。
            if (string.IsNullOrWhiteSpace(msg)) return;
            var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}";
            RotateLogIfNeeded();
            File.AppendAllText(AppPaths.LogFile, line);
        }
        catch { }
    }

    /// <summary>超过上限时把 app.log 轮转为 app.log.1（覆盖上一份），保证日志有界。</summary>
    private static void RotateLogIfNeeded()
    {
        var path = AppPaths.LogFile;
        var info = new FileInfo(path);
        if (!info.Exists || info.Length < MaxLogBytes) return;
        File.Move(path, path + ".1", overwrite: true);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Native Messaging 宿主模式：浏览器扩展自动配对时由浏览器拉起本进程（参数带调用方 origin 与
        // --parent-window=）。必须在单实例互斥之前处理：只走 stdin/stdout 协议，不建窗口、不碰托盘，
        // 否则会被误判成"第二个实例"而把正在用的界面实例唤醒后直接退出。
        var allArgs = Environment.GetCommandLineArgs();
        if (NativeMessagingHost.IsNativeMessagingInvocation(allArgs))
        {
            try
            {
                if (!NativeMessagingHost.IsAllowedCallerOrigin(allArgs))
                    Log("[native-host] 拒绝未知来源的宿主调用");
                else
                    NativeMessagingHost.RunMain(Log);
            }
            catch (Exception ex)
            {
                Log($"[native-host] 宿主模式异常: {ex.Message}");
            }
            Environment.Exit(0);
            return;
        }

        // 命令行中的磁力链接（magnet: 协议唤起）
        var magnetArg = Environment.GetCommandLineArgs()
            .Skip(1).FirstOrDefault(a => a.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase));

        // 单实例：已运行则激活现有窗口并转发磁力链接
        _mutex = new Mutex(true, @"Local\KokonaDownloader_SingleInstance", out var isNew);
        if (!isNew)
        {
            if (magnetArg != null)
            {
                // 优先经命名管道把磁力链接转发给运行中的实例（内部等待首实例管道就绪）
                if (MagnetIpc.TrySend(magnetArg))
                {
                    Exit();
                    return;
                }
                // 仍失败（首实例卡在启动早期等）：落盘等待首实例或下次启动接管，绝不静默丢链接
                try { MagnetIpc.WritePending(magnetArg); }
                catch (Exception ex) { Log($"磁力链接写入待处理文件失败: {ex.Message}"); }
                Log("[magnet] 转发到已运行实例失败，已写入待处理队列等待接管");
            }
            try
            {
                // 通知已有实例显示窗口（通过命名事件）：首实例可能尚未建好窗口，短暂重试
                var signaled = false;
                Exception? last = null;
                for (var i = 0; i < 15 && !signaled; i++)
                {
                    try
                    {
                        using var ev = System.Threading.EventWaitHandle.OpenExisting(@"Local\KokonaDownloader_ShowWindow");
                        ev.Set();
                        signaled = true;
                    }
                    catch (WaitHandleCannotBeOpenedException ex)
                    {
                        last = ex;
                        Thread.Sleep(200);
                    }
                }
                if (!signaled && last != null) throw last;
            }
            catch (Exception ex)
            {
                // 第八轮 P3-7：这里原先是裸 catch{}，"第二个实例发了唤醒但界面毫无反应"
                // 时无从判断是事件不存在（主窗口还没建起来）、还是主实例根本没在监听
                Log($"唤醒已运行实例失败（{ex.GetType().Name}: {ex.Message}）；若界面未显示，请从托盘手动打开");
            }
            Exit();
            return;
        }

        // 尽早启动磁力转发管道服务：第二实例用 magnet: 唤起时首实例可能还没建好窗口，
        // 先把链接入队/落盘等待，等 MainWin 就绪后统一消费（原实现窗口建好才起服务，启动竞态会丢链接）
        MagnetIpc.StartServer(OnIncomingMagnet);

        Aria2Path = Path.Combine(AppContext.BaseDirectory, "aria2c.exe");
        if (!File.Exists(Aria2Path))
        {
            Log($"未找到 aria2c.exe: {Aria2Path}");
        }

        var settings = new SettingsStore(AppPaths.SettingsFile);
        // 浏览器扩展自动配对：按设置注册/移除 Native Messaging 宿主（HKCU，无需管理员）
        SyncNativeHost(settings.Current.AutoPairBrowserExtension);
        Host = new AppHost(Aria2Path, settings, Log);
        // 显式观察启动结果：异常不再掉进未观察任务（DATA-M9），失败时写日志并托盘气泡提示
        _ = StartHostObservedAsync(Host);

        // 开机自启：以注册表实际状态为准，保证设置与系统一致
        StartupHelper.SetEnabled(settings.Current.LaunchAtStartup);

        Tray = new TrayService();
        Notifications = new NotificationService(Log);
        TrayMenu = new TrayMenuHost();
        Tray.ShowRequested += ShowMainWindow;
        Tray.TrayRightClicked += (x, y) => TrayMenu.Show(x, y);

        // 主题服务：初始化资源覆盖与设置监听（须在创建窗口之前）
        ThemeService.Initialize();

        MainWin = new MainWindow();
        // 启动失败可能发生在窗口创建前：窗口就绪后再把待提示错误弹出来
        if (_startupError != null)
            MainWin.DispatcherQueue.TryEnqueue(ShowStartupError);
        bool startMinimized = Environment.GetCommandLineArgs()
            .Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

        // 托盘菜单预热：把 WinUI 宿主窗口与弹出层的创建从"用户第一次右键"挪到启动时段。
        // 静默开机自启（--minimized）没有主窗口首帧要渲染，用普通优先级尽快预热完，
        // 避免低优先级排队被启动收尾工作拖后、用户点开托盘时还没预热好；
        // 正常启动则仍用低优先级，不拖慢主窗口首帧。
        MainWin.DispatcherQueue.TryEnqueue(
            startMinimized ? Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal
                           : Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => TrayMenu?.Warm());

        // magnet: 协议注册（HKCU，无需管理员）；IPC 服务端已在单实例判定后尽早启动
        MagnetProtocol.Register();

        // 消费首实例启动期间早到的磁力链接（管道队列 + 第二实例落盘的兜底文件）
        FlushIncomingMagnets();
        try
        {
            foreach (var pendingUrl in MagnetIpc.TakePending())
                MainWin.HandleExternalMagnet(pendingUrl);
        }
        catch (Exception ex) { Log($"[magnet] 读取待处理磁力链接失败: {ex.Message}"); }

        if (magnetArg != null)
        {
            // 首实例带磁力链接启动：弹出独立的磁力确认窗口，主窗口保持隐藏
            MainWin.HandleExternalMagnet(magnetArg);
        }
        else if (startMinimized)
        {
            // 开机自启静默启动：只出现在托盘，不显示主窗口，等用户从托盘唤起
            MainWin.AppWindow.Hide();
            MainWin.NotifyHidden(); // 界面刷新定时器随之停摆，别在看不见的窗口上空转
        }
        else
        {
            MainWin.Activate();
        }
    }

    private static volatile string? _startupError;

    /// <summary>早到的磁力链接队列（管道回调可能在 MainWin 创建前到达）。</summary>
    private static readonly System.Collections.Concurrent.ConcurrentQueue<string> _incomingMagnets = new();

    private static void OnIncomingMagnet(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        _incomingMagnets.Enqueue(url);
        FlushIncomingMagnets();
    }

    /// <summary>把队列里的磁力链接投递到主窗口（需主窗口已创建；未创建时留在队列里待后续调用）。</summary>
    private static void FlushIncomingMagnets()
    {
        var win = MainWin;
        if (win == null) return;
        while (_incomingMagnets.TryDequeue(out var url))
        {
            var pending = url;
            win.DispatcherQueue.TryEnqueue(() => win.HandleExternalMagnet(pending));
        }
    }

    /// <summary>启动 AppHost 并观察异常：原先 `_ = Host.StartAsync()` 射后不管，启动失败既无日志也无提示。</summary>
    private static async Task StartHostObservedAsync(AppHost host)
    {
        try
        {
            await host.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _startupError = ex.Message;
            Log($"[app] 后台服务启动失败: {ex}");
            MainWin?.DispatcherQueue.TryEnqueue(ShowStartupError);
        }
    }

    /// <summary>在主窗口线程上把启动失败提示给用户（托盘气泡），只弹一次。</summary>
    private static void ShowStartupError()
    {
        var err = _startupError;
        if (err == null) return;
        _startupError = null;
        try { Tray?.ShowBalloon("海兔下载器", $"后台服务启动失败：{err}"); } catch { }
    }

    /// <summary>同步浏览器扩展自动配对所需的 Native Messaging 宿主注册（注册表 + 清单文件）。</summary>
    public static void SyncNativeHost(bool enabled)
    {
        try { NativeMessagingHost.Sync(enabled, Environment.ProcessPath, Log); }
        catch (Exception ex) { Log($"[native-host] 同步宿主注册失败: {ex.Message}"); }
    }

    /// <summary>显示并激活主窗口（托盘双击 / 单实例唤醒 / 通知点击）。</summary>
    public static void ShowMainWindow()
    {
        var win = MainWin;
        if (win == null) return;
        win.DispatcherQueue.TryEnqueue(() =>
        {
            // WinUI 侧先复位（同步 AppWindow.IsVisible 标记），再交给 Win32 做真正的显示/还原/置顶，
            // 最后由 RevealAndActivate 核对窗口是否真的出来了（第八轮 P3-7）
            try { win.AppWindow.Show(); } catch (Exception ex) { Log($"显示主窗口失败: {ex.Message}"); }
            try
            {
                if (win.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter p) p.Restore();
            }
            catch (Exception ex) { Log($"还原主窗口失败: {ex.Message}"); }
            // 隐藏期间界面刷新定时器已停摆，显示后立刻拉回（Activated 事件也兜底，双保险）
            win.ResumeRefreshTimer();
            // 托盘/第二个实例唤起时焦点常在别的进程窗口上，Activate 受系统前台锁定限制不会置顶，
            // 需 AttachThreadInput 强制拉到前台（与进度小窗/磁力确认窗同一处理）
            win.Activate();
            WindowEffects.RevealAndActivate(win);
        });
    }

    /// <summary>彻底退出（托盘菜单"退出"）。</summary>
    public static void ExitApp()
    {
        MainWin?.RequestExit();
    }
}
