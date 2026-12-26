using System;
using System.Text;
using KokonaDownloader.App.Themes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace KokonaDownloader.App;

/// <summary>
/// 分片方块矩阵：每个小方块代表一个（或一组）piece，
/// 完成块显示为主题强调色实色，进行中显示为半透明强调色，未完成为半透明黑色。
/// 数据来源为 aria2 的 bitfield（hex，最高位对应 piece 0）。
/// 超过块数上限时自动把相邻 piece 聚合为一个块，控制块数上限；
/// 紧凑模式（Compact=true）用于任务卡片内的单行/两行进度条形态。
///
/// 性能：整张矩阵用 3 个 <see cref="Path"/> 承载（按状态分组的 GeometryGroup，
/// 每块一个 RectangleGeometry），而不是每块一个 SquircleBorder（Grid + Path + 超椭圆几何）。
/// 筛选切换/列表模板重建时原先几百个控件的创建与几何计算会让 UI 线程卡顿约 1 秒。
/// </summary>
public sealed partial class BtPieceGrid : UserControl
{
    private const int MaxBlocks = 400;
    private const double FullSide = 12, FullGap = 3, CompactGap = 2;
    private const double CompactMinSide = 5, CompactMaxSide = 12;

    private bool _forceNext;
    private string? _lastBitField;
    private int _lastNumPieces = -1;
    private bool _lastActive;
    private int _lastBrushVersion = -1;
    private double _lastLayoutWidth = -1;

    public static readonly DependencyProperty BitFieldProperty =
        DependencyProperty.Register(nameof(BitField), typeof(string), typeof(BtPieceGrid),
            new PropertyMetadata(null, OnDataChanged));
    /// <summary>aria2 返回的分片位图（hex 字符串）。</summary>
    public string? BitField
    {
        get => (string?)GetValue(BitFieldProperty);
        set => SetValue(BitFieldProperty, value);
    }

    public static readonly DependencyProperty NumPiecesProperty =
        DependencyProperty.Register(nameof(NumPieces), typeof(long), typeof(BtPieceGrid),
            new PropertyMetadata(0L, OnDataChanged));
    /// <summary>分片总数（0 = 元数据未就绪）。</summary>
    public long NumPieces
    {
        get => (long)GetValue(NumPiecesProperty);
        set => SetValue(NumPiecesProperty, value);
    }

    public static readonly DependencyProperty IsActiveProperty =
        DependencyProperty.Register(nameof(IsActive), typeof(bool), typeof(BtPieceGrid),
            new PropertyMetadata(false, OnDataChanged));
    /// <summary>任务是否处于活动状态（活动时块矩阵才有"部分完成"态）。</summary>
    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public static readonly DependencyProperty MetaVisibleProperty =
        DependencyProperty.Register(nameof(MetaVisible), typeof(bool), typeof(BtPieceGrid),
            new PropertyMetadata(true, OnDataChanged));
    /// <summary>是否显示"n 分片 · 完成率"统计文本。</summary>
    public bool MetaVisible
    {
        get => (bool)GetValue(MetaVisibleProperty);
        set => SetValue(MetaVisibleProperty, value);
    }

    public static readonly DependencyProperty CompactProperty =
        DependencyProperty.Register(nameof(Compact), typeof(bool), typeof(BtPieceGrid),
            new PropertyMetadata(false, OnDataChanged));
    /// <summary>紧凑模式：方块宽度铺满控件、按可用宽度动态排布（可多行）；完整模式 12px、最多 400 块。</summary>
    public bool Compact
    {
        get => (bool)GetValue(CompactProperty);
        set => SetValue(CompactProperty, value);
    }

    public BtPieceGrid()
    {
        InitializeComponent();
        // 深浅色翻转由 ActualThemeChanged 触发；强调色单独变化（深浅色不变）时它不触发，
        // 需订阅 ThemeService.ThemeChanged 补上刷新（卸载时退订，避免静态事件持有实例）
        ActualThemeChanged += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            ThemeService.ThemeChanged -= OnThemeServiceChanged;
            ThemeService.ThemeChanged += OnThemeServiceChanged;
        };
        Unloaded += (_, _) => ThemeService.ThemeChanged -= OnThemeServiceChanged;
        // 方块排布依赖控件实际宽度（紧凑/完整模式都是），列宽变化时重新计算
        SizeChanged += (_, _) =>
        {
            if (NumPieces > 0 && ActualWidth > 0 && Math.Abs(ActualWidth - _lastLayoutWidth) > 0.5)
            {
                _forceNext = true;
                Refresh();
            }
        };
    }

    private void OnThemeServiceChanged() => DispatcherQueue.TryEnqueue(Refresh);

    /// <summary>
    /// 数据变化时**同步**重算（不走 DispatcherQueue 延后一拍）：
    /// 列表筛选切换会复用卡片容器，若等下一拍才刷新，期间会先露出旧任务的方块/旧尺寸，
    /// 约几十毫秒后再跳成新尺寸/新方块（可见的上下跳变）。
    /// 现在一次 Refresh 只需 1~4ms（3 条 Path + 原生路径解析），同步立刻完成没有明显开销。
    /// 布局类属性（Compact/MetaVisible）额外强制重算。
    /// </summary>
    private static void OnDataChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var grid = (BtPieceGrid)d;
        if (e.Property == CompactProperty || e.Property == MetaVisibleProperty) grid._forceNext = true;
        grid.Refresh();
    }

    private void Refresh()
    {
        // 深浅色环境同步给画刷缓存，立即求值；版本变化说明画刷刚重建，需强制重估全部块的填充
        var brushVersion = EnsureBrushes(ActualTheme == ElementTheme.Dark);
        var brushesChanged = brushVersion != _lastBrushVersion;
        _lastBrushVersion = brushVersion;

        var numPieces = NumPieces > int.MaxValue ? int.MaxValue : (int)NumPieces;
        var active = IsActive;

        // 输入完全没变（相邻两拍 bitfield 相同时常见）就整段跳过，不必重解析位图
        var sameInputs = !brushesChanged && !_forceNext
            && string.Equals(BitField, _lastBitField, StringComparison.Ordinal)
            && numPieces == _lastNumPieces && active == _lastActive;
        _forceNext = false;
        if (sameInputs) return;
        _lastBitField = BitField;
        _lastNumPieces = numPieces;
        _lastActive = active;

        if (numPieces <= 0)
        {
            EmptyPath.Data = null;
            PartialPath.Data = null;
            DonePath.Data = null;
            CanvasHost.Visibility = Visibility.Collapsed;
            MetaText.Text = active ? "正在获取种子元数据…" : "尚未获取到分片信息";
            MetaText.Visibility = MetaVisible ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        double side, gap;
        int blocks, cols;
        var width = ActualWidth;
        _lastLayoutWidth = width;
        if (Compact)
        {
            // 紧凑模式：方块总宽严格铺满控件（与进度条同宽）。
            var w = width > 40 ? width : 720;
            var maxCols = Math.Max((int)Math.Floor((w + CompactGap) / (CompactMinSide + CompactGap)), 1);
            blocks = Math.Min(numPieces, maxCols * 2);
            cols = blocks <= maxCols ? Math.Max(blocks, 1) : (blocks + 1) / 2;
            // 向下取整到 0.01px，保证 cols 个方块 + 间距不超出可用宽（防浮点误差多换一排）
            side = Math.Floor(((w - (cols - 1) * CompactGap) / cols) * 100) / 100;
            gap = CompactGap;
            if (side > CompactMaxSide)
            {
                // 方块较少时：边长封顶后按比例拉开间距补足宽度
                side = CompactMaxSide;
                gap = Math.Clamp((w - cols * side) / Math.Max(cols - 1, 1), CompactGap, 10);
                while (gap > CompactGap && Math.Floor((w + gap) / (side + gap)) < cols) gap -= 0.1;
            }
        }
        else
        {
            side = FullSide;
            gap = FullGap;
            blocks = Math.Min(numPieces, MaxBlocks);
            var w = width > 40 ? width : 720;
            cols = Math.Max((int)Math.Floor((w + gap) / (side + gap)), 1);
        }

        var rows = (blocks + cols - 1) / cols;
        CanvasHost.Width = cols * side + (cols - 1) * gap;
        CanvasHost.Height = rows * side + (rows - 1) * gap;

        var per = (numPieces + blocks - 1) / blocks;
        var bits = ParseBits(BitField, numPieces);
        var emptyStr = new StringBuilder(blocks * 64);
        var partialStr = new StringBuilder();
        var doneStr = new StringBuilder();
        var radius = Math.Min(3.0, side / 3.0);
        var doneTotal = 0;
        for (var b = 0; b < blocks; b++)
        {
            var start = b * per;
            var end = Math.Min(start + per, numPieces);
            var doneCount = 0;
            for (var p = start; p < end; p++)
                if (bits[p]) doneCount++;
            doneTotal += doneCount;

            var state = doneCount == end - start ? 2 : doneCount > 0 ? 1 : 0;
            if (!active && state == 1) state = 0; // 非活动任务不显示进行中态
            var x = (b % cols) * (side + gap);
            var y = (b / cols) * (side + gap);
            AppendRoundedRect(state == 2 ? doneStr : state == 1 ? partialStr : emptyStr, x, y, side, radius);
        }

        SetPath(DonePath, doneStr, _doneBrush!);
        SetPath(PartialPath, partialStr, _partialBrush!);
        SetPath(EmptyPath, emptyStr, _emptyBrush!);
        CanvasHost.Visibility = Visibility.Visible;

        MetaText.Text = $"{numPieces} 分片 · 已完成 {(double)doneTotal * 100 / numPieces:0.#}%";
        MetaText.Visibility = MetaVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>拼接一个圆角方块的路径（SVG 路径语法），整张矩阵一次交给原生解析器。</summary>
    private static void AppendRoundedRect(StringBuilder sb, double x, double y, double s, double r)
    {
        var right = x + s;
        var bottom = y + s;
        sb.Append('M').Append(F(x + r)).Append(',').Append(F(y));
        sb.Append('H').Append(F(right - r));
        sb.Append('A').Append(F(r)).Append(',').Append(F(r)).Append(" 0 0 1 ").Append(F(right)).Append(',').Append(F(y + r));
        sb.Append('V').Append(F(bottom - r));
        sb.Append('A').Append(F(r)).Append(',').Append(F(r)).Append(" 0 0 1 ").Append(F(right - r)).Append(',').Append(F(bottom));
        sb.Append('H').Append(F(x + r));
        sb.Append('A').Append(F(r)).Append(',').Append(F(r)).Append(" 0 0 1 ").Append(F(x)).Append(',').Append(F(bottom - r));
        sb.Append('V').Append(F(y + r));
        sb.Append('A').Append(F(r)).Append(',').Append(F(r)).Append(" 0 0 1 ").Append(F(x + r)).Append(',').Append(F(y));
        sb.Append('Z');
    }

    private static string F(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    private static void SetPath(Microsoft.UI.Xaml.Shapes.Path path, StringBuilder sb, Brush brush)
    {
        if (sb.Length == 0)
        {
            path.Data = null;
            return;
        }
        path.Fill = brush;
        path.Data = ParseGeometry(sb.ToString());
    }

    private static Geometry? ParseGeometry(string data)
    {
        try
        {
            return Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), data) as Geometry;
        }
        catch (Exception ex)
        {
            App.Log("[perf] Geometry parse failed: " + ex.Message);
            return null;
        }
    }

    /// <summary>解析 aria2 bitfield：hex，最高有效位对应 piece 0，依此向后。</summary>
    private static bool[] ParseBits(string? hex, int count)
    {
        var bits = new bool[count];
        if (string.IsNullOrWhiteSpace(hex)) return bits;
        var bytes = Math.Min((count + 7) / 8, hex.Length / 2);
        for (var i = 0; i < bytes; i++)
        {
            var hi = HexVal(hex[i * 2]);
            var lo = i * 2 + 1 < hex.Length ? HexVal(hex[i * 2 + 1]) : 0;
            if (hi < 0 || lo < 0) continue;
            var value = (hi << 4) | lo;
            for (var bit = 0; bit < 8; bit++)
            {
                var piece = i * 8 + bit;
                if (piece < count && (value & (0x80 >> bit)) != 0) bits[piece] = true;
            }
        }
        return bits;
    }

    private static int HexVal(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => -1
    };

    #region 画刷缓存（按主题强调色 / 深浅色）

    private static Brush? _doneBrush;
    private static Brush? _partialBrush;
    private static Brush? _emptyBrush;
    private static bool _brushDark = true;
    private static Color _brushAccent;
    private static int _brushVersion;

    /// <summary>确保静态画刷与当前深浅色/强调色一致；每次重建版本号 +1 并返回。</summary>
    private static int EnsureBrushes(bool dark)
    {
        Color accent;
        try
        {
            accent = ThemeService.ToColor(ThemeService.Current.Accent);
        }
        catch
        {
            try
            {
                accent = new global::Windows.UI.ViewManagement.UISettings()
                    .GetColorValue(global::Windows.UI.ViewManagement.UIColorType.Accent);
            }
            catch
            {
                accent = Color.FromArgb(255, 0, 120, 212);
            }
        }
        if (_doneBrush != null && _brushDark == dark && _brushAccent == accent) return _brushVersion;

        _brushDark = dark;
        _brushAccent = accent;
        _doneBrush = new SolidColorBrush(accent);
        _partialBrush = new SolidColorBrush(Color.FromArgb(0x5A, accent.R, accent.G, accent.B));
        _emptyBrush = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0));
        return ++_brushVersion;
    }

    #endregion
}
