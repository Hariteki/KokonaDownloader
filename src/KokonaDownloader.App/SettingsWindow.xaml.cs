using KokonaDownloader.App.Themes;
using KokonaDownloader.Core;
using KokonaDownloader.Core.Settings;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace KokonaDownloader.App;

/// <summary>独立设置窗口：Win11 原生圆角窗口 + 深色主题，替代旧版 ContentDialog（其圆角无法生效）。</summary>
public sealed partial class SettingsWindow : Window
{
    private readonly AppHost _host;

    public SettingsWindow(AppHost host)
    {
        _host = host;
        InitializeComponent();

        var s = host.Settings.Current;
        DirBox.Text = s.DefaultDownloadDir;
        MaxConcBox.Value = s.MaxConcurrentDownloads;
        ConnBox.Value = s.DefaultConnections;
        // 存储单位为字节/秒，界面按 MB 展示（四舍五入到整数 MB）
        GlobalLimitBox.Text = s.GlobalSpeedLimit > 0
            ? ((long)Math.Round(s.GlobalSpeedLimit / 1048576.0)).ToString()
            : string.Empty;
        NotifySwitch.IsOn = s.NotificationsEnabled;
        InterceptSwitch.IsOn = s.InterceptBrowserDownloads;
        AutoPairSwitch.IsOn = s.AutoPairBrowserExtension;
        MinimizeSwitch.IsOn = s.MinimizeToTrayOnClose;
        StartupSwitch.IsOn = StartupHelper.IsEnabled();
        Http2Switch.IsOn = s.Http2Enabled;
        ApiAddressText.Text = $"http://127.0.0.1:{s.ApiPort}";
        SecretText.Text = s.ApiSecret;

        // 注册到主题服务：改主题色卡后本窗口立即刷新（否则 Apply() 不会遍历到设置窗）
        ThemeService.Register(this);
        Closed += (_, _) => ThemeService.Unregister(this);

        // 标题栏融入内容区：无色带、随主题背景，顶部 40px 为拖拽区
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleDrag);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.IsResizable = false;
            presenter.IsMaximizable = false;
        }

        // 窗口尺寸按 DPI 缩放（AppWindow.Size 是物理像素）：设置页是分组卡片 + 右侧控件，
        // 宽度不足会让卡片描述换行挤压；高度上限贴着工作区，内容超出时在窗口内滚动。
        var scale = 1.0;
        try
        {
            var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (dpi > 0) scale = dpi / 96.0;
        }
        catch { }
        var width = (int)Math.Round(400 * scale);
        var height = (int)Math.Round(480 * scale);
        try
        {
            var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary)?.WorkArea;
            if (work is { } wa)
            {
                width = Math.Min(width, wa.Width - 32);
                height = Math.Min(height, wa.Height - 32);
            }
        }
        catch { }
        AppWindow.Resize(new SizeInt32(width, height));
        CenterOnPrimaryDisplay();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private void CenterOnPrimaryDisplay()
    {
        try
        {
            var area = DisplayArea.Primary;
            var size = AppWindow.Size;
            var x = area.WorkArea.X + (area.WorkArea.Width - size.Width) / 2;
            var y = area.WorkArea.Y + (area.WorkArea.Height - size.Height) / 2;
            AppWindow.Move(new PointInt32(Math.Max(0, x), Math.Max(0, y)));
        }
        catch { }
    }

    // 自定义限速只接受数字：任何非数字字符（含粘贴内容）一律静默取消，不做提示
    private void OnLimitBeforeTextChanging(TextBox sender, TextBoxBeforeTextChangingEventArgs args)
    {
        foreach (var c in args.NewText)
        {
            if (c < '0' || c > '9')
            {
                args.Cancel = true;
                return;
            }
        }
    }

    private async void OnBrowseDir(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
            picker.FileTypeFilter.Add("*");
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder != null) DirBox.Text = folder.Path;
        }
        catch (Exception ex) { App.Log($"[ui] 浏览目录异常: {ex.Message}"); }
    }

    private void OnToggleManualInfo(object sender, RoutedEventArgs e)
    {
        var expand = ManualPanel.Visibility != Visibility.Visible;
        ManualPanel.Visibility = expand ? Visibility.Visible : Visibility.Collapsed;
        ManualChevron.Glyph = expand ? "\uE70E" : "\uE70D";
    }

    private void OnCopySecret(object sender, RoutedEventArgs e)
    {
        var pkg = new DataPackage();
        pkg.SetText(_host.Settings.Current.ApiSecret);
        Clipboard.SetContent(pkg);
        CopySecretBtn.Content = "已复制 ✓";
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        var dir = DirBox.Text.Trim();
        if (string.IsNullOrEmpty(dir))
        {
            ShowError("下载目录不能为空");
            return;
        }
        if (!TryReadRangedInt(MaxConcBox, 1, 32, "最大同时下载任务数", out var maxConcurrent))
            return;
        if (!TryReadRangedInt(ConnBox, 1, 32, "单任务默认线程数", out var connections))
            return;

        // 空 = 不限速（0）；界面 MB 换算回字节/秒存储
        long globalLimit = 0;
        if (long.TryParse(GlobalLimitBox.Text.Trim(), out var mb) && mb > 0)
            globalLimit = mb * 1048576L;

        _host.Settings.Update(s =>
        {
            // 只在真的有字段变化时返回 true：原先无条件 return true，
            // 于是"打开设置窗直接点保存"这种零改动操作也会触发一次全量主题重算
            // （约 120 个资源键 × 2 个字典 + 所有窗口的可视树主题重求值）与一次落盘。
            var changed = s.DefaultDownloadDir != dir
                || s.MaxConcurrentDownloads != maxConcurrent
                || s.DefaultConnections != connections
                || s.GlobalSpeedLimit != globalLimit
                || s.NotificationsEnabled != NotifySwitch.IsOn
                || s.InterceptBrowserDownloads != InterceptSwitch.IsOn
                || s.AutoPairBrowserExtension != AutoPairSwitch.IsOn
                || s.MinimizeToTrayOnClose != MinimizeSwitch.IsOn
                || s.LaunchAtStartup != StartupSwitch.IsOn
                || s.Http2Enabled != Http2Switch.IsOn;

            s.DefaultDownloadDir = dir;
            s.MaxConcurrentDownloads = maxConcurrent;
            s.DefaultConnections = connections;
            s.GlobalSpeedLimit = globalLimit;
            s.NotificationsEnabled = NotifySwitch.IsOn;
            s.InterceptBrowserDownloads = InterceptSwitch.IsOn;
            s.AutoPairBrowserExtension = AutoPairSwitch.IsOn;
            s.MinimizeToTrayOnClose = MinimizeSwitch.IsOn;
            s.LaunchAtStartup = StartupSwitch.IsOn;
            s.Http2Enabled = Http2Switch.IsOn;
            return changed;
        });
        // 保存失败（设置文件只读/被占用等）：留在窗口并提示，避免用户误以为已生效
        if (_host.Settings.LastUpdateFailed)
        {
            var err = _host.Settings.LastError;
            if (string.IsNullOrEmpty(err))
                err = "保存设置失败：未知错误";
            else if (!err.StartsWith("保存设置失败", StringComparison.Ordinal))
                err = $"保存设置失败：{err}";
            ShowError(err);
            return;
        }
        // 注册表立即生效
        StartupHelper.SetEnabled(StartupSwitch.IsOn);
        // 自动连接开关：同步 Native Messaging 宿主注册（写/删 HKCU 注册表与宿主清单）
        App.SyncNativeHost(AutoPairSwitch.IsOn);
        Close();
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// NumberBox 清空后 Value 为 NaN，直接 (int) 强转会得到 int.MinValue 并写入设置
    /// （导致下次启动 aria2c 因负数并发参数启动失败）；这里做范围与整数校验。
    /// </summary>
    private bool TryReadRangedInt(NumberBox box, int min, int max, string label, out int value)
    {
        value = 0;
        var v = box.Value;
        if (double.IsNaN(v) || double.IsInfinity(v)
            || v < min || v > max
            || Math.Abs(v - Math.Round(v)) > 1e-6)
        {
            ShowError($"{label}必须是 {min}-{max} 之间的整数");
            return false;
        }
        value = (int)Math.Round(v);
        return true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();
}
