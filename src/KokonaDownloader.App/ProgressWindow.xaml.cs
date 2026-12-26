using KokonaDownloader.App.Themes;
using KokonaDownloader.Core.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace KokonaDownloader.App;

/// <summary>
/// 单任务下载进度小窗：独立窗口，Acrylic 磨砂背景。
/// 由主界面在任务开始下载时弹出，跟踪单个任务进度；完成/失败后保留并显示"打开文件夹"。
/// </summary>
public partial class ProgressWindow : Window
{
    private string _gid;   // 复用时改写（Retarget），不再是 readonly
    /// <summary>Retarget 代次：异步取数/引擎事件捕获代次，落回 UI 时不一致则丢弃，避免旧任务数据覆盖新任务。</summary>
    private int _generation;
    /// <summary>跨线程读取 _gid/_generation 的短锁（引擎线程读、UI 线程 Retarget 写）。</summary>
    private readonly object _targetLock = new();
    private bool _closed;
    private bool _engineSubscribed;
    /// <summary>BT 任务小窗：以方块矩阵替代进度条，窗口更高。</summary>
    public bool IsBt { get; private set; }

    /// <summary>任务是否已结束（结束的小窗可被主界面回收，用于限制同时存在的窗口数）。</summary>
    public bool IsFinished { get; private set; }

    /// <summary>创建时刻：回收时按"最旧的已结束窗口"优先。</summary>
    public DateTime CreatedAt { get; private set; } = DateTime.UtcNow;

    /// <summary>级联槽位（由主界面分配）：决定小窗相对屏幕中心的错开位置，避免并发小窗完全堆叠。</summary>
    public int Slot { get; set; }

    public ProgressWindow(string gid, string taskName, bool isBt = false)
    {
        _gid = gid;
        IsBt = isBt;
        InitializeComponent();

        Title = taskName;
        TitleText.Text = taskName;

        // 沉浸式标题栏：任务名融入内容区（与设置窗口同款样式），Title 仍供任务栏/Alt-Tab 显示
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleDrag);

        // 固定窗口大小：去掉调整边框与最大化能力（尺寸由主界面统一设定为 400×192）
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }

        // Acrylic 磨砂背景；失败则退回纯色
        if (!WindowEffects.TryApplyAcrylic(this))
            RootGrid.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        WindowEffects.SetDarkTitleBar(this, true);
        ThemeService.Register(this);

        // BT 弹窗内容高度随分片数/位图状态变化，尺寸稳定后自适应收放窗口高度
        PieceGrid.SizeChanged += (_, _) => TryAutoFitHeight();
        RootGrid.SizeChanged += (_, _) => TryAutoFitHeight();

        // 不再自己每 500ms 轮询：引擎本来就在轮询（StatsUpdated 带全量快照），订阅即可。
        // 原先每个小窗 2 次/秒 RPC，批量任务（上百个体检窗）时是最大的一笔常驻开销。
        if (App.Host?.Engine != null)
        {
            App.Host.Engine.EngineEvent += OnEngineEvent;
            _engineSubscribed = true;
        }

        Closed += (_, _) =>
        {
            _closed = true;
            // 必须退订：引擎生命周期长于窗口，不退订会让已关闭窗口继续被回调（泄漏 + 无效工作）
            if (_engineSubscribed && App.Host?.Engine != null)
                App.Host.Engine.EngineEvent -= OnEngineEvent;
            ThemeService.Unregister(this);
        };
        _ = RefreshOnceAsync();
    }

    /// <summary>引擎轮询线程回调：只关心本窗口对应的任务（快照里没有 = 任务已被移除）。</summary>
    private void OnEngineEvent(object? sender, EngineEventArgs e)
    {
        if (_closed) return;
        string gid;
        int gen;
        lock (_targetLock) { gid = _gid; gen = _generation; }
        switch (e.Type)
        {
            case "StatsUpdated" when e.Tasks != null:
                var t = e.Tasks.FirstOrDefault(x => x.Gid == gid);
                if (t == null)
                {
                    // 任务不在快照里 → 藏进池子等复用（不再区分是否已结束：下完立即被删时，
                    // IsFinished 可能还没被引擎事件置位，按状态分会漏掉复用，实测 15 轮又建了 14 个）
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!_closed && gen == _generation) Park();
                    });
                    return;
                }
                DispatcherQueue.TryEnqueue(() =>
                {
                    // 入队到执行期间窗口可能已被 Retarget 指向新任务：代次不符直接丢弃旧事件
                    if (!_closed && gen == _generation && !IsParked) UpdateUi(t);
                });
                break;
            case "TaskRemoved" when e.Task?.Gid == gid:
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_closed && gen == _generation) Park();
                });
                break;
        }
    }

    /// <summary>一次性取当前状态（开窗首帧、点击暂停/继续后立即反馈用）。</summary>
    private async Task RefreshOnceAsync()
    {
        var engine = App.Host?.Engine;
        if (engine == null || !engine.IsRunning) return;
        string gid;
        int gen;
        lock (_targetLock) { gid = _gid; gen = _generation; }
        try
        {
            // 优先复用引擎快照，取不到再单查一次
            var t = engine.TryGetRecentSnapshot(5000)?.FirstOrDefault(x => x.Gid == gid)
                    ?? await engine.GetTaskAsync(gid);
            if (t == null)
            {
                // 任务已被删除：藏进池子等复用
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_closed && gen == _generation) Park();
                });
                return;
            }
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_closed && gen == _generation && !IsParked) UpdateUi(t);
            });
        }
        catch { /* 引擎异常忽略，后续由引擎事件驱动刷新 */ }
    }

    private void UpdateUi(DownloadTaskInfo t)
    {
        if (_closed || IsParked || !string.Equals(t.Gid, _gid, StringComparison.Ordinal)) return;
        // 终态小窗保留"打开文件夹"，但会被主界面回收（腾出窗口配额），见 MainWindow.ShouldCreateProgressWindow
        IsFinished = t.State is TaskState.Completed or TaskState.Failed or TaskState.Removed;

        // 任务名可能在下载开始后才确定（URL 是 /download?id=123 时，真名要等响应头 Content-Disposition），
        // 建窗时拿到的是 URL 猜测名，这里跟随最新名字刷新，否则浮窗会一直显示 "dl" 这类占位名。
        if (!string.IsNullOrEmpty(t.Name) && !string.Equals(TitleText.Text, t.Name, StringComparison.Ordinal))
        {
            TitleText.Text = t.Name;
            Title = t.Name;
        }

        // 所有文本/进度赋值先判等：引擎每 800ms 推一次快照，值没变时重复写 DP 会白白触发
        // 文本布局与进度条重绘（多个小窗同时开着时是可见的一笔 UI 开销）。
        var percent = Math.Round(t.Progress * 100, 1);
        if (Math.Abs(Bar.Value - percent) > 0.001) Bar.Value = percent;
        SetText(PercentText, $"{percent:0.#}%");

        // BT 任务：方块矩阵替代进度条；分片位图/总数随轮询同步刷新
        var btVisibility = t.IsBt ? Visibility.Visible : Visibility.Collapsed;
        var barVisibility = t.IsBt ? Visibility.Collapsed : Visibility.Visible;
        if (PieceGrid.Visibility != btVisibility) PieceGrid.Visibility = btVisibility;
        if (Bar.Visibility != barVisibility) Bar.Visibility = barVisibility;
        if (t.IsBt)
        {
            PieceGrid.BitField = t.BitField;
            PieceGrid.NumPieces = t.NumPieces;
            PieceGrid.IsActive = t.State == TaskState.Active;
        }

        // BT 下载/做种时叠加上传速率展示
        SetText(SpeedText, t.State switch
        {
            TaskState.Active when t.UploadSpeed > 0 => $"↓{FormatBytes(t.DownloadSpeed)} · ↑{FormatBytes(t.UploadSpeed)}/s",
            TaskState.Active => $"{FormatBytes(t.DownloadSpeed)}/s",
            TaskState.Seeding when t.UploadSpeed > 0 => $"↑{FormatBytes(t.UploadSpeed)}/s",
            _ => "0 B/s"
        });
        SetText(SizeText, t.TotalLength > 0
            ? $"{FormatBytes(t.CompletedLength)} / {FormatBytes(t.TotalLength)}"
            : FormatBytes(t.CompletedLength));
        var eta = t.State == TaskState.Active && t.Eta.HasValue ? $"剩余 {FormatTime(t.Eta.Value)}" : "";
        SetText(EtaText, eta);
        // 空 ETA 折叠掉：空 TextBlock 会被 UIA 以 x:Name "EtaText" 暴露为名称（读屏会念出占位名）
        var etaVisibility = eta.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (EtaText.Visibility != etaVisibility) EtaText.Visibility = etaVisibility;

        switch (t.State)
        {
            case TaskState.Active:
                StatusText.Text = "下载中";
                SetPauseButton(pause: true);
                break;
            case TaskState.Seeding:
                StatusText.Text = "做种中";
                SetPauseButton(pause: true);
                break;
            case TaskState.Waiting:
                StatusText.Text = "排队中";
                SetPauseButton(pause: true);
                break;
            case TaskState.Paused:
                StatusText.Text = "已暂停";
                SetPauseButton(pause: false);
                break;
            case TaskState.Completed:
                StatusText.Text = "已完成";
                BtnPause.Visibility = Visibility.Collapsed;
                BtnOpenFolder.Visibility = Visibility.Visible;
                break;
            case TaskState.Failed:
                StatusText.Text = string.IsNullOrEmpty(t.ErrorMessage) ? "下载失败" : $"失败: {t.ErrorMessage}";
                BtnPause.Visibility = Visibility.Collapsed;
                break;
        }

        if (t.IsBt) TryAutoFitHeight();
    }

    private double _lastAppliedContentHeight = -1;

    /// <summary>
    /// BT 弹窗高度自适应：按当前窗口宽度测量内容期望高度并 Resize 窗口，
    /// 高度变化时向上/下微调位置保持视觉居中；期望高度未变化时直接跳过，防止 Resize 回调死循环。
    /// </summary>
    private void TryAutoFitHeight()
    {
        if (!IsBt) return;
        try
        {
            var scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
            if (scale <= 0) scale = 1.0;
            var size = AppWindow.Size;
            if (size.Width <= 0) return;

            RootGrid.Measure(new Windows.Foundation.Size(size.Width / scale, double.PositiveInfinity));
            var desired = RootGrid.DesiredSize.Height;
            if (desired <= 0 || Math.Abs(desired - _lastAppliedContentHeight) < 1.0) return;

            var minH = (int)Math.Round(160 * scale);
            var newH = Math.Max((int)Math.Round(desired * scale), minH);
            _lastAppliedContentHeight = desired;
            if (Math.Abs(newH - size.Height) < 2) return;

            AppWindow.Resize(new Windows.Graphics.SizeInt32(size.Width, newH));
            var pos = AppWindow.Position;
            AppWindow.Move(new Windows.Graphics.PointInt32(pos.X, Math.Max(0, pos.Y - (newH - size.Height) / 2)));
        }
        catch { /* 窗口已关闭等场景忽略 */ }
    }

    /// <summary>文本只在真的变了才写（避免每拍触发文本布局）。</summary>
    private static void SetText(Microsoft.UI.Xaml.Controls.TextBlock block, string text)
    {
        if (!string.Equals(block.Text, text, StringComparison.Ordinal)) block.Text = text;
    }

    private void SetPauseButton(bool pause)
    {
        // pause=true 表示当前可暂停（显示"暂停"）；否则显示"继续"
        PauseIcon.Glyph = pause ? "\uE769" : "\uE768";
        PauseLabel.Text = pause ? "暂停" : "继续";
    }

    private async void OnPauseClick(object sender, RoutedEventArgs e)
    {
        if (App.Host?.Engine == null) return;
        try
        {
            var t = await App.Host.Engine.GetTaskAsync(_gid);
            if (t == null) return;
            if (t.State is TaskState.Active or TaskState.Waiting or TaskState.Seeding)
                await App.Host.Engine.PauseAsync(_gid);
            else if (t.State == TaskState.Paused)
                await App.Host.Engine.ResumeAsync(_gid);
            await RefreshOnceAsync();
        }
        catch { }
    }

    private async void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var t = await GetLastTaskAsync();
            if (t != null)
            {
                var dir = !string.IsNullOrEmpty(t.FilePath) ? Path.GetDirectoryName(t.FilePath) : t.Dir;
                Shell.OpenFolder(dir, t.FilePath);
            }
        }
        catch (Exception ex) { App.Log($"[ui] 打开文件夹失败: {ex.Message}"); }
    }

    /// <summary>取本任务当前状态（异步，不阻塞 UI 线程）。
    /// 原先用 GetAwaiter().GetResult() 同步等 RPC：aria2 无响应时 UI 线程会冻结至超时。</summary>
    private async Task<DownloadTaskInfo?> GetLastTaskAsync()
    {
        var engine = App.Host?.Engine;
        if (engine == null || !engine.IsRunning) return null;
        try
        {
            return await engine.GetTaskAsync(_gid);
        }
        catch { return null; }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    /// <summary>窗口已隐藏进池（等待复用）。</summary>
    public bool IsParked { get; private set; }

    /// <summary>
    /// 隐藏而不是销毁。
    ///
    /// 起因：实测（2026-11-16）每"建窗→关窗"一轮，进程就多约 35 个句柄、1.4 MB 内存，
    /// 60 轮后句柄 3571 → 4094 且静置不回落；同负载下纯引擎路径句柄完全平稳（466 → 469）。
    /// 所以改成"用完藏进池子"，让窗口对象活过任务生命周期。
    /// </summary>
    public void Park()
    {
        if (_closed) return;
        IsParked = true;
        try { AppWindow.Hide(); } catch { }
    }

    /// <summary>把窗口重新指向一个新任务并重置全部视觉状态（不销毁、不重建）。</summary>
    public void Retarget(string gid, string taskName, bool isBt)
    {
        if (_closed) return;
        lock (_targetLock)
        {
            _generation++;
            _gid = gid;
        }
        IsBt = isBt;
        IsParked = false;
        IsFinished = false;
        CreatedAt = DateTime.UtcNow;
        _lastAppliedContentHeight = -1;

        Title = taskName;
        TitleText.Text = taskName;

        // 在引擎下一拍刷新前，先把上一个任务的痕迹清干净，避免"新任务长得像上一个"
        Bar.Value = 0;
        PercentText.Text = "0%";
        SpeedText.Text = "0 B/s";
        SizeText.Text = "";
        EtaText.Text = "";
        EtaText.Visibility = Visibility.Collapsed;
        StatusText.Text = "下载中";
        SetPauseButton(pause: true);
        BtnPause.Visibility = Visibility.Visible;
        BtnOpenFolder.Visibility = Visibility.Collapsed;
        PieceGrid.BitField = null;
        PieceGrid.NumPieces = 0;
        PieceGrid.IsActive = false;
        PieceGrid.Visibility = isBt ? Visibility.Visible : Visibility.Collapsed;
        Bar.Visibility = isBt ? Visibility.Collapsed : Visibility.Visible;

        try { AppWindow.Show(); } catch { }
        _ = RefreshOnceAsync();
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var i = 0;
        double v = bytes;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.##} {units[i]}";
    }

    private static string FormatTime(TimeSpan t)
    {
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} 小时 {t.Minutes} 分";
        if (t.TotalMinutes >= 1) return $"{t.Minutes} 分 {t.Seconds} 秒";
        return $"{t.Seconds} 秒";
    }
}
