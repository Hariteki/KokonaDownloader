using System.ComponentModel;
using System.Runtime.CompilerServices;
using KokonaDownloader.Core.Engine;
using Microsoft.UI.Xaml.Media;

namespace KokonaDownloader.App.ViewModels;

/// <summary>任务列表项视图模型：把引擎快照转成可绑定属性。</summary>
public sealed class TaskItemViewModel : INotifyPropertyChanged
{
    private string _name = string.Empty;
    private TaskState _state;
    private double _progress;
    private string _speedText = string.Empty;
    private string _etaText = string.Empty;
    private string _sizeText = string.Empty;
    private string _statusText = string.Empty;
    private bool _isBt;
    private long _numPieces;
    private string? _bitField;
    /// <summary>是否已收到过首帧数据（首帧必须无条件求值全部文案）。</summary>
    private bool _initialized;

    // 上一帧的标量快照：分段引擎任务在 Snapshot() 里复用同一个 DownloadTaskInfo 实例并原地更新，
    // 不能用对象引用（prev = Model）比较新旧值——新旧引用相同会让条件恒假，状态文字/进度/速度停在首帧。
    private TaskState _lastState;
    private double _lastProgress;
    private long _lastCompletedLength;
    private long _lastTotalLength;
    private long _lastDownloadSpeed;
    private long _lastUploadSpeed;
    private TimeSpan? _lastEta;
    private bool _lastIsBt;
    private long _lastNumSeeders;
    private string? _lastErrorMessage;

    public string Gid { get; private set; } = string.Empty;
    public DownloadTaskInfo Model { get; private set; } = new();

    public string Name { get => _name; private set => Set(ref _name, value); }
    public TaskState State { get => _state; private set { if (Set(ref _state, value)) { Raise(nameof(IsActive)); Raise(nameof(CanPause)); Raise(nameof(CanResume)); Raise(nameof(PauseVisible)); Raise(nameof(ResumeVisible)); Raise(nameof(StatusColor)); Raise(nameof(StatusDotBrush)); Raise(nameof(StatusGlowBrush)); } } }
    public double Progress { get => _progress; private set => Set(ref _progress, value); }
    public string SpeedText { get => _speedText; private set => Set(ref _speedText, value); }
    public string EtaText { get => _etaText; private set => Set(ref _etaText, value); }
    public string SizeText { get => _sizeText; private set => Set(ref _sizeText, value); }
    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    /// <summary>是否为 BT 任务（磁力 / .torrent），决定列表卡片显示方块矩阵还是常规进度条。</summary>
    public bool IsBt { get => _isBt; private set => Set(ref _isBt, value); }
    /// <summary>分片总数（0 = 元数据未就绪）。</summary>
    public long NumPieces { get => _numPieces; private set => Set(ref _numPieces, value); }
    /// <summary>分片位图（aria2 bitfield hex），驱动方块矩阵。</summary>
    public string? BitField { get => _bitField; private set => Set(ref _bitField, value); }

    public bool IsActive => State == TaskState.Active;
    public bool CanPause => State is TaskState.Active or TaskState.Waiting or TaskState.Seeding;
    public bool CanResume => State == TaskState.Paused;

    // 乐观操作：点击暂停/继续的瞬间覆盖按钮可见性（图标立即切换）并显示过渡小字，
    // 引擎真实状态确认后由 Update() 清除；RPC 异常/超时兜底清除，避免乐观状态卡死。
    private string? _pendingAction;
    private DateTime _pendingAt;
    private const double PendingTimeoutSeconds = 8;

    /// <summary>乐观操作：null=无；"pause"=已点暂停待引擎确认；"resume"=已点继续待引擎确认。</summary>
    public string? PendingAction
    {
        get => _pendingAction;
        private set
        {
            if (Set(ref _pendingAction, value))
            {
                Raise(nameof(PauseVisible));
                Raise(nameof(ResumeVisible));
                Raise(nameof(PendingText));
                Raise(nameof(PendingOpacity));
            }
        }
    }

    /// <summary>暂停按钮显示：真实可暂停（未被乐观暂停覆盖），或已乐观继续（预期即将可暂停）。</summary>
    public bool PauseVisible => (CanPause && PendingAction != "pause") || PendingAction == "resume";

    /// <summary>继续按钮显示：真实可继续（未被乐观继续覆盖），或已乐观暂停（预期即将暂停）。</summary>
    public bool ResumeVisible => (CanResume && PendingAction != "resume") || PendingAction == "pause";

    /// <summary>过渡小字文本："暂停中"/"恢复下载中"，无乐观操作时为空。</summary>
    public string PendingText => PendingAction switch
    {
        "pause" => "暂停中",
        "resume" => "恢复下载中",
        _ => ""
    };

    /// <summary>过渡小字透明度：无乐观操作时 0（常驻占位避免行高跳动），否则 1。</summary>
    public double PendingOpacity => PendingAction == null ? 0 : 1;

    /// <summary>标记乐观操作：点击暂停/继续后立即调用，让 UI 先行反馈。</summary>
    public void MarkPending(string action)
    {
        _pendingAt = DateTime.UtcNow;
        PendingAction = action;
    }

    /// <summary>清除乐观操作（RPC 失败等异常场景兜底）。</summary>
    public void ClearPending() => PendingAction = null;

    // 红绿灯状态色（亮色）：绿=下载中 青=做种中 黄=暂停/排队 蓝=完成 红=失败
    public string StatusColor => State switch
    {
        TaskState.Active => "#4ADE80",
        TaskState.Seeding => "#2DD4BF",
        TaskState.Waiting => "#FACC15",
        TaskState.Paused => "#FACC15",
        TaskState.Completed => "#60A5FA",
        TaskState.Failed => "#F87171",
        _ => "#9CA3AF"
    };

    // 画刷按状态缓存：绑定每次重估都 new 一个渐变刷会让合成层重新上传资源，
    // 列表多行同时变状态时是一笔无谓开销。画刷只在 UI 线程被绑定读取，共享实例安全。
    private static readonly Dictionary<string, SolidColorBrush> DotCache = new();
    private static readonly Dictionary<string, RadialGradientBrush> GlowCache = new();

    /// <summary>任务卡片右上角红绿灯画刷，随状态即时变化。</summary>
    public SolidColorBrush StatusDotBrush
    {
        get
        {
            var key = StatusColor;
            if (DotCache.TryGetValue(key, out var brush)) return brush;
            brush = new SolidColorBrush(FromHex(key));
            DotCache[key] = brush;
            return brush;
        }
    }

    /// <summary>红绿灯外圈光晕画刷：同色径向渐变，由内向外衰减到透明。</summary>
    public RadialGradientBrush StatusGlowBrush
    {
        get
        {
            var key = StatusColor;
            if (GlowCache.TryGetValue(key, out var cached)) return cached;
            var c = FromHex(key);
            var gb = new RadialGradientBrush
            {
                Center = new Windows.Foundation.Point(0.5, 0.5),
                GradientOrigin = new Windows.Foundation.Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5
            };
            gb.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0xB4, c.R, c.G, c.B), Offset = 0.0 });
            gb.GradientStops.Add(new GradientStop { Color = Windows.UI.Color.FromArgb(0x00, c.R, c.G, c.B), Offset = 1.0 });
            GlowCache[key] = gb;
            return gb;
        }
    }

    private static Windows.UI.Color FromHex(string hex)
    {
        var v = Convert.ToUInt32(hex.TrimStart('#'), 16);
        return Windows.UI.Color.FromArgb(0xFF, (byte)((v >> 16) & 0xFF), (byte)((v >> 8) & 0xFF), (byte)(v & 0xFF));
    }

    public void Update(DownloadTaskInfo info)
    {
        // 乐观操作清除：引擎真实状态到达目标（暂停→Paused / 继续→Active|Waiting，终态视为到达），
        // 或超时兜底（引擎长时间未确认，避免图标与小字卡在过渡状态）
        if (_pendingAction != null)
        {
            var expired = (DateTime.UtcNow - _pendingAt).TotalSeconds > PendingTimeoutSeconds;
            var reached = _pendingAction == "pause"
                ? info.State is TaskState.Paused or TaskState.Removed or TaskState.Completed or TaskState.Failed
                : info.State is TaskState.Active or TaskState.Waiting or TaskState.Removed or TaskState.Completed or TaskState.Failed;
            if (expired || reached) PendingAction = null;
        }

        // 历史行每拍数值完全不变：按组比较底层数值，没变就跳过格式化与赋值，
        // 避免每 900ms 对全部历史任务重复做字符串插值（500 行 ≈ 每拍上千次分配）。
        // 首帧必须无条件求值：默认值恰好与新任务初值相同（State=Active、长度=0）时会漏掉文案
        var first = !_initialized;
        _initialized = true;
        var prevState = _lastState;
        var prevProgress = _lastProgress;
        var prevCompleted = _lastCompletedLength;
        var prevTotal = _lastTotalLength;
        var prevDownloadSpeed = _lastDownloadSpeed;
        var prevUploadSpeed = _lastUploadSpeed;
        var prevEta = _lastEta;
        var prevIsBt = _lastIsBt;
        var prevNumSeeders = _lastNumSeeders;
        var prevErrorMessage = _lastErrorMessage;

        Model = info;
        Gid = info.Gid;
        Name = info.Name;
        State = info.State;
        Progress = Math.Round(info.Progress * 100, 1);
        IsBt = info.IsBt;
        BitField = info.BitField;
        NumPieces = info.NumPieces;

        _lastState = info.State;
        _lastProgress = info.Progress;
        _lastCompletedLength = info.CompletedLength;
        _lastTotalLength = info.TotalLength;
        _lastDownloadSpeed = info.DownloadSpeed;
        _lastUploadSpeed = info.UploadSpeed;
        _lastEta = info.Eta;
        _lastIsBt = info.IsBt;
        _lastNumSeeders = info.NumSeeders;
        _lastErrorMessage = info.ErrorMessage;

        if (first || prevState != info.State || prevDownloadSpeed != info.DownloadSpeed
            || prevUploadSpeed != info.UploadSpeed || prevEta != info.Eta || prevIsBt != info.IsBt)
        {
            // BT 任务同时展示下行/上行；做种中只展示上行
            SpeedText = info.State switch
            {
                TaskState.Active when info.IsBt && info.UploadSpeed > 0
                    => $"↓ {FormatSpeed(info.DownloadSpeed)} · ↑ {FormatSpeed(info.UploadSpeed)}",
                TaskState.Active => $"{FormatSpeed(info.DownloadSpeed)}/s",
                TaskState.Seeding => $"↑ {FormatSpeed(info.UploadSpeed)}",
                _ => ""
            };
            EtaText = info.State == TaskState.Active && info.Eta.HasValue ? $"剩余 {FormatTime(info.Eta.Value)}" : "";
        }

        if (first || prevCompleted != info.CompletedLength || prevTotal != info.TotalLength)
        {
            SizeText = info.TotalLength > 0
                ? $"{FormatSize(info.CompletedLength)} / {FormatSize(info.TotalLength)}"
                : FormatSize(info.CompletedLength);
        }

        if (first || prevState != info.State || prevProgress != info.Progress || prevTotal != info.TotalLength
            || prevNumSeeders != info.NumSeeders || prevErrorMessage != info.ErrorMessage)
        {
            StatusText = State switch
            {
                // 服务器没给 Content-Length 时进度恒为 0，写"下载中 0%"会让人以为卡住了
                TaskState.Active when info.TotalLength <= 0 => $"下载中 · 已下载 {FormatSize(info.CompletedLength)}",
                TaskState.Paused when info.TotalLength <= 0 => "已暂停",
                TaskState.Active when info.IsBt && info.NumSeeders > 0 => $"下载中 {Progress:0.#}% · 连接种子 {info.NumSeeders}",
                TaskState.Active => $"下载中 {Progress:0.#}%",
                TaskState.Waiting => "排队中",
                TaskState.Paused => $"已暂停 {Progress:0.#}%",
                TaskState.Seeding => "做种中",
                TaskState.Completed => "已完成",
                TaskState.Failed => string.IsNullOrEmpty(info.ErrorMessage) ? "失败" : $"失败: {info.ErrorMessage}",
                TaskState.Removed => "已删除",
                _ => ""
            };
        }
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        var i = 0;
        double v = bytes;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return $"{v:0.##} {units[i]}";
    }

    public static string FormatSpeed(long bps) => $"{FormatSize(bps)}";

    public static string FormatTime(TimeSpan t)
    {
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} 小时 {t.Minutes} 分";
        if (t.TotalMinutes >= 1) return $"{t.Minutes} 分 {t.Seconds} 秒";
        return $"{t.Seconds} 秒";
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}
