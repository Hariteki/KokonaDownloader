using KokonaDownloader.Core;
using KokonaDownloader.Core.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace KokonaDownloader.App;

public partial class NewDownloadDialog : ContentDialog
{
    private readonly AppHost _host;
    private byte[]? _torrentData;
    private string? _torrentName;

    public NewDownloadDialog(AppHost host, string? initialUrl = null)
    {
        _host = host;
        InitializeComponent();
        if (!string.IsNullOrEmpty(initialUrl)) UrlBox.Text = initialUrl;
        DirBox.Text = host.Settings.Current.DefaultDownloadDir;
        ConnBox.Value = host.Settings.Current.DefaultConnections;
        PrimaryButtonClick += OnPrimary;
    }

    private async void OnBrowseDir(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
        picker.FileTypeFilter.Add("*");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var folder = await picker.PickSingleFolderAsync();
        if (folder != null) DirBox.Text = folder.Path;
    }

    private async void OnBrowseTorrent(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
        picker.FileTypeFilter.Add(".torrent");
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        try
        {
            var buf = await Windows.Storage.FileIO.ReadBufferAsync(file);
            _torrentData = new byte[buf.Length];
            using var reader = Windows.Storage.Streams.DataReader.FromBuffer(buf);
            reader.ReadBytes(_torrentData);
            _torrentName = file.Name;
            TorrentFileText.Text = file.Name;
            TorrentFileText.Visibility = Visibility.Visible;
            ClearTorrentBtn.Visibility = Visibility.Visible;
            TorrentHint.Visibility = Visibility.Visible;
            FileNamePanel.Visibility = Visibility.Collapsed;
            UrlBox.IsEnabled = false;
        }
        catch (Exception ex)
        {
            ShowError($"读取种子文件失败: {ex.Message}");
        }
    }

    private void OnClearTorrent(object sender, RoutedEventArgs e)
    {
        _torrentData = null;
        _torrentName = null;
        TorrentFileText.Visibility = Visibility.Collapsed;
        ClearTorrentBtn.Visibility = Visibility.Collapsed;
        TorrentHint.Visibility = Visibility.Collapsed;
        FileNamePanel.Visibility = Visibility.Visible;
        UrlBox.IsEnabled = true;
    }

    private async void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // 手动关闭，避免提前消失
        App.Log($"[dialog] OnPrimary 触发 torrent={(_torrentData != null ? _torrentName : "无")}");
        long limit = 0;
        if (LimitBox.SelectedItem is ComboBoxItem item && item.Tag is string tag && long.TryParse(tag, out var l))
            limit = l;
        var dir = string.IsNullOrWhiteSpace(DirBox.Text) ? null : DirBox.Text.Trim();

        try
        {
            // .torrent 文件优先
            if (_torrentData != null)
            {
                await _host.Engine.AddTorrentAsync(_torrentData, new NewTaskRequest
                {
                    Urls = new List<string> { $"torrent://file/{Uri.EscapeDataString(_torrentName ?? "task.torrent")}" },
                    Directory = dir,
                    SpeedLimit = limit
                });
                Hide();
                return;
            }

            // 必须同时按 \r 和 \n 切：WinUI 的 TextBox 把换行存成 '\r'（粘贴 \r\n 会被归一化），
            // 只按 '\n' 切会把整个地址栏当成一个 URL——多行输入会被静默合并成一条（老 bug）。
            var urls = UrlBox.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(u => u.Length > 0).Distinct().ToList();
            if (urls.Count == 0)
            {
                ShowError("请输入至少一个下载地址，或选择 .torrent 文件");
                return;
            }

            foreach (var u in urls)
            {
                if (u.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!u.Contains("xt=", StringComparison.OrdinalIgnoreCase))
                    {
                        ShowError($"磁力链接缺少 xt 参数（无效）: {Truncate(u, 60)}");
                        return;
                    }
                    continue;
                }
                if (!Uri.TryCreate(u, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != "http" && uri.Scheme != "https" && uri.Scheme != "ftp"))
                {
                    App.Log($"[dialog] 校验失败 不支持: {Truncate(u, 60)}");
                    ShowError($"不支持的地址: {Truncate(u, 60)}");
                    return;
                }
            }

            var magnets = urls.Where(u => u.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase)).ToList();
            var normal = urls.Except(magnets).ToList();
            App.Log($"[dialog] 解析 urls={urls.Count} normal={normal.Count} mirrors={MirrorToggle.IsChecked}");

            // 重复预检：相同链接仍在下载中/排队/暂停时弹窗提醒并跳过，不重复添加；
            // 已完成/失败的历史任务不算重复（用户可能已删除文件，需要再次下载）
            if (normal.Count > 0)
            {
                var dups = await _host.Engine.FindActiveDuplicatesAsync(normal);
                if (dups.Count > 0)
                {
                    var dupUrls = dups.SelectMany(t => t.Urls)
                        .Where(u => !string.IsNullOrWhiteSpace(u))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    normal = normal.Where(u => !dupUrls.Contains(u)).ToList();
                    ShowDuplicateNotice(
                        $"以下 {dups.Count} 个任务已在下载列表中，无需重复添加：\n{string.Join("\n", dups.Select(FormatTaskLine))}");
                    if (normal.Count == 0 && magnets.Count == 0) return;
                }
            }

            // 镜像模式：多行 = 同一个文件的多个地址，合成一个任务（主地址失败自动切换）
            // 校验必须先于任何任务创建：否则磁力任务已入库、随后镜像校验失败会留下半成品状态
            if (MirrorToggle.IsChecked == true && normal.Count < 2)
            {
                ShowError("勾选了镜像模式，请至少填两个下载地址（每行一个）");
                return;
            }
            bool asMirrors = MirrorToggle.IsChecked == true && normal.Count > 1;
            if (asMirrors &&
                normal.Select(u => u.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase) ? "ftp" : "http")
                      .Distinct().Count() > 1)
            {
                // 引擎只接受与主地址同协议的镜像（HTTP 与 FTP 的续传语义不同），混用会被静默丢掉
                ShowError("镜像地址的协议必须一致：不能把 HTTP 与 FTP 地址混在一起");
                return;
            }

            // 磁力链接逐个走 AddTaskAsync（引擎内做 BT 参数特判），不与普通 URL 混批
            foreach (var m in magnets)
            {
                await _host.Engine.AddTaskAsync(new NewTaskRequest
                {
                    Urls = new List<string> { m },
                    Directory = dir,
                    SpeedLimit = limit
                });
            }

            if (asMirrors || normal.Count == 1)
            {
                await _host.Engine.AddTaskAsync(new NewTaskRequest
                {
                    Urls = normal,          // 1 个地址，或 N 个镜像地址
                    Directory = dir,
                    FileName = string.IsNullOrWhiteSpace(FileNameBox.Text) ? null : FileNameBox.Text.Trim(),
                    Connections = (int)ConnBox.Value,
                    SpeedLimit = limit
                });
                App.Log(asMirrors
                    ? $"[dialog] 镜像任务 {normal.Count} 个地址 → 单任务"
                    : "[dialog] 单地址任务");
            }
            else if (normal.Count > 1)
            {
                await _host.Engine.AddTasksAsync(normal.Select(u => new NewTaskRequest
                {
                    Urls = new List<string> { u },
                    Directory = dir,
                    Connections = (int)ConnBox.Value,
                    SpeedLimit = limit
                }));
            }
            App.Log("[dialog] 提交完成 → Hide");
            Hide();
        }
        catch (KokonaDownloader.Core.Engine.DuplicateTaskException dex)
        {
            App.Log($"[dialog] 重复任务被拦截: {dex.Message}");
            ShowDuplicateNotice(dex.Message);
        }
        catch (Exception ex)
        {
            App.Log($"[dialog] OnPrimary 异常: {ex.Message}");
            ShowError($"添加失败: {ex.Message}");
        }
    }

    /// <summary>重复任务提示：WinUI 同一时刻只允许一个 ContentDialog 打开，在本对话框之上再弹一个
    /// 会抛 COMException(0x80000019)「Only a single ContentDialog can be open at any time.」，
    /// 且异常会冲出 async void 事件处理器。改为在对话框内联显示，不再叠一层弹窗。</summary>
    private void ShowDuplicateNotice(string message)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        DupNoticeText.Text = $"任务已在下载中，未重复添加：\n{message}";
        DupNoticeText.Visibility = Visibility.Visible;
    }

    private static string FormatTaskLine(DownloadTaskInfo t)
    {
        var name = !string.IsNullOrEmpty(t.Name) ? t.Name : (t.Urls.FirstOrDefault() ?? t.Gid);
        return $"• {Truncate(name, 60)}（{(t.State == TaskState.Paused ? "已暂停" : t.State == TaskState.Seeding ? "做种中" : "下载中")}）";
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private void ShowError(string msg)
    {
        ErrorText.Text = msg;
        ErrorText.Visibility = Visibility.Visible;
    }
}
