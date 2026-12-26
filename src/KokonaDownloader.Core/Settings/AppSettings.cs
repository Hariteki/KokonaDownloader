using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using KokonaDownloader.Core.Storage;

namespace KokonaDownloader.Core.Settings;

public enum ThemeMode { System, Light, Dark }

/// <summary>应用设置（持久化到 %APPDATA%/KokonaDownloader/settings.json）。</summary>
public sealed class AppSettings
{
    public string DefaultDownloadDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    public int MaxConcurrentDownloads { get; set; } = 3;
    public int DefaultConnections { get; set; } = 8;
    public int ApiPort { get; set; } = 16800;
    /// <summary>aria2 RPC 内部端口（与 ApiPort 分离，避免冲突）。</summary>
    public int RpcPort { get; set; } = 16801;
    public string ApiSecret { get; set; } = Engine.EngineConfig.GenerateSecret();
    public bool NotificationsEnabled { get; set; } = true;
    public ThemeMode Theme { get; set; } = ThemeMode.Dark;
    /// <summary>主题配色 id（见 ThemeCatalog，"system" 表示跟随系统强调色）。</summary>
    public string ThemeColorId { get; set; } = KokonaDownloader.Core.Themes.ThemeCatalog.SystemId;
    public long GlobalSpeedLimit { get; set; }
    public bool LaunchAtStartup { get; set; }
    public bool MinimizeToTrayOnClose { get; set; } = true;
    /// <summary>扩展捕获下载后是否自动拦截浏览器原生下载。</summary>
    public bool InterceptBrowserDownloads { get; set; } = true;
    /// <summary>是否注册本机消息宿主，让浏览器扩展免粘贴密钥自动配对（默认开）。</summary>
    public bool AutoPairBrowserExtension { get; set; } = true;
    /// <summary>
    /// HTTPS 上是否尝试 HTTP/2（默认关，需重启引擎生效）。
    /// h2 走单连接多路复用，与"多连接并行"的取舍见 EngineConfig.Http2Enabled 注释。
    /// </summary>
    public bool Http2Enabled { get; set; }

    // ---- BitTorrent / 磁力 ----
    /// <summary>是否启用 BT/磁力下载支持（需重启引擎生效）。</summary>
    public bool BtEnabled { get; set; } = true;
    /// <summary>BT 监听端口（TCP/UDP 共用，需重启引擎生效）。</summary>
    public int BtPort { get; set; } = 51413;
    /// <summary>下载完成后是否继续做种。</summary>
    public bool BtSeedEnabled { get; set; } = true;
    /// <summary>做种分享率（0 = 不限，达到后自动停止）。</summary>
    public double SeedRatio { get; set; } = 1.0;
    /// <summary>做种时长（分钟，0 = 不限时；与分享率任一满足即停止）。</summary>
    public double SeedTimeMinutes { get; set; } = 0;
    /// <summary>是否启用自动 tracker 列表（每 24h 从社区列表刷新，提升磁力连通性）。</summary>
    public bool BtTrackersEnabled { get; set; } = true;
    /// <summary>上次 tracker 刷新时间（用于 24h TTL 判断）。</summary>
    public DateTime BtTrackersUpdatedAt { get; set; }
}

/// <summary>宽容的 ThemeMode 转换器：未知枚举值只回退该字段，不再让整份设置反序列化失败。</summary>
internal sealed class TolerantThemeModeConverter : JsonConverter<ThemeMode>
{
    public override ThemeMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            var s = reader.GetString();
            if (!string.IsNullOrWhiteSpace(s)
                && Enum.TryParse<ThemeMode>(s, ignoreCase: true, out var mode)
                && Enum.IsDefined(typeof(ThemeMode), mode))
                return mode;
            return ThemeMode.Dark;
        }
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var n)
            && Enum.IsDefined(typeof(ThemeMode), n))
            return (ThemeMode)n;
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
        return ThemeMode.Dark;
    }

    public override void Write(Utf8JsonWriter writer, ThemeMode value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToString());
}

/// <summary>设置存储：加载/保存/变更通知。</summary>
public sealed class SettingsStore
{
    private readonly string _filePath;
    /// <summary>Update/Save 专用串行锁（DATA-M6）：避免并发写共用临时文件互相覆盖/丢失。</summary>
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions Opts = new()
    {
        WriteIndented = true,
        Converters = { new TolerantThemeModeConverter(), new JsonStringEnumConverter() }
    };

    public AppSettings Current { get; private set; }
    public event EventHandler? Changed;

    /// <summary>加载时主文件损坏/无法解析（已备份原文件，并从 .bak 恢复或回退默认值）。</summary>
    internal bool RecoveredFromFallback { get; private set; }
    /// <summary>加载时读文件本身抛异常（被占用/无权限）：内容未知，启动保存必须跳避免覆盖原文件。</summary>
    internal bool LoadFailed { get; private set; }
    /// <summary>最近一次加载/保存失败的原因（供日志与诊断）。</summary>
    internal string? LastError { get; private set; }
    /// <summary>最近一次 Update 是否尝试写盘但失败（UI 据此提示保存失败；无变化不算失败）。</summary>
    internal bool LastUpdateFailed { get; private set; }
    /// <summary>保存失败日志回调（AppHost 构造时注入；未注入则只记录 LastError）。</summary>
    internal Action<string>? Log { get; set; }

    public SettingsStore(string filePath)
    {
        _filePath = filePath;
        Current = Load();
    }

    private AppSettings Load()
    {
        if (!File.Exists(_filePath)) return new AppSettings();
        string raw;
        try { raw = File.ReadAllText(_filePath); }
        catch (Exception ex)
        {
            LastError = $"读取设置文件失败: {ex.Message}";
            LoadFailed = true;
            Log?.Invoke(LastError);
            return new AppSettings();
        }

        if (TryParse(raw, out var loaded)) return loaded;

        // 主文件损坏：先另存损坏文件，再尝试 .bak 恢复（避免启动后 Save 直接覆盖导致无法找回）
        var corruptBackup = AtomicFile.BackupCorrupt(_filePath);
        RecoveredFromFallback = true;
        var bakRaw = AtomicFile.ReadBackup(_filePath);
        if (bakRaw != null && TryParse(bakRaw, out var fromBackup))
        {
            LastError = $"设置文件损坏，已从备份恢复（损坏文件另存为 {corruptBackup ?? "备份失败"}）";
            Log?.Invoke(LastError);
            return fromBackup;
        }

        var fallback = new AppSettings();
        // 字段级兜底：JSON 被截断时 ApiSecret 往往仍可正则捞出，避免已配对的扩展/脚本全部鉴权失败
        var salvaged = TrySalvageApiSecret(raw);
        if (salvaged != null) fallback.ApiSecret = salvaged;
        LastError = salvaged != null
            ? $"设置文件损坏且无可用备份，已回退默认设置并保留原 API 密钥（损坏文件另存为 {corruptBackup ?? "备份失败"}）"
            : $"设置文件损坏且无可用备份，已回退默认设置（损坏文件另存为 {corruptBackup ?? "备份失败"}）";
        Log?.Invoke(LastError);
        return fallback;
    }

    private static bool TryParse(string raw, out AppSettings settings)
    {
        settings = null!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(raw, Opts);
            if (loaded == null) return false;
            // 显式 null / 空串字段兜底（手工编辑或旧版本可能写出 null）
            if (string.IsNullOrWhiteSpace(loaded.DefaultDownloadDir))
                loaded.DefaultDownloadDir = new AppSettings().DefaultDownloadDir;
            if (string.IsNullOrWhiteSpace(loaded.ApiSecret))
                loaded.ApiSecret = Engine.EngineConfig.GenerateSecret();
            if (string.IsNullOrWhiteSpace(loaded.ThemeColorId))
                loaded.ThemeColorId = Themes.ThemeCatalog.SystemId;
            settings = loaded;
            return true;
        }
        catch { return false; }
    }

    private static string? TrySalvageApiSecret(string raw)
    {
        try
        {
            var m = Regex.Match(raw, "\"ApiSecret\"\\s*:\\s*\"([^\"]{8,})\"", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
        }
        catch { /* 正则失败忽略 */ }
        return null;
    }

    /// <summary>应用修改并保存。modifier 返回 false 则不保存；保存失败时回滚内存改动并保留 LastError。</summary>
    public void Update(Func<AppSettings, bool> modifier)
    {
        bool changed = false;
        bool saveFailed = false;
        lock (_lock)
        {
            LastUpdateFailed = false;
            // 修改前快照：保存失败时恢复内存状态，避免界面/引擎以为已生效而磁盘仍是旧值；
            // 同时让相同修改可以原样重试（Current 回到旧值后 modifier 的比较仍会判定有变化）
            string? before = null;
            try { before = JsonSerializer.Serialize(Current, Opts); } catch { }
            if (!modifier(Current)) return;
            SaveLocked();
            if (LastError != null)
            {
                saveFailed = true;
                LastUpdateFailed = true;
                if (before != null)
                {
                    try { Current = JsonSerializer.Deserialize<AppSettings>(before, Opts) ?? Current; } catch { }
                }
            }
            else
            {
                changed = true;
            }
        }
        // 事件在锁外触发：监听方（AppHost/主题服务）可能再访问设置或做 IO，避免持锁回调
        if (changed && !saveFailed) Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Save()
    {
        lock (_lock) SaveLocked();
    }

    private bool _loadFailedSaveLogged;

    private void SaveLocked()
    {
        if (LoadFailed)
        {
            // 启动时读文件失败（被占用/无权限）：内容未知，本次会话拒绝任何写盘（含退出保存/更新/API 修改），
            // 避免用默认值覆盖原文件并换掉 API 密钥
            LastError = "设置文件读取失败，本次会话不写入以免覆盖原文件";
            if (!_loadFailedSaveLogged)
            {
                _loadFailedSaveLogged = true;
                Log?.Invoke(LastError);
            }
            return;
        }
        try
        {
            AtomicFile.WriteAllText(_filePath, JsonSerializer.Serialize(Current, Opts));
            LastError = null;
        }
        catch (Exception ex)
        {
            // 不再静默吞异常：记录原因并通过日志回调暴露，便于排查"改了设置重启后回退"
            LastError = $"保存设置失败: {ex.Message}";
            Log?.Invoke(LastError);
        }
    }
}

/// <summary>应用数据目录统一管理。</summary>
public static class AppPaths
{
    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KokonaDownloader");

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string TasksFile => Path.Combine(DataDir, "tasks.json");
    public static string NotifiedFile => Path.Combine(DataDir, "notified.json");
    public static string EngineWorkDir => Path.Combine(DataDir, "engine");
    /// <summary>
    /// 分段下载引擎的断点存储（.kdpart + 状态文件）。放应用数据目录而不是下载目录，
    /// 用户在下完之前只该看到"还没出现的目标文件"，不该看到一堆中间文件。
    /// </summary>
    public static string PartsDir => Path.Combine(DataDir, "parts");
    public static string LogFile => Path.Combine(DataDir, "app.log");
    /// <summary>BT tracker 列表缓存（自动更新用）。</summary>
    public static string TrackersFile => Path.Combine(DataDir, "trackers.json");
}
