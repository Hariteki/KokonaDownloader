using System.Text.Json;
using System.Text.Json.Serialization;

namespace KokonaDownloader.Core.Engine;

/// <summary>任务状态（对上层屏蔽 aria2 原始状态字符串）。</summary>
public enum TaskState
{
    Active,     // 下载中
    Waiting,    // 排队等待
    Paused,     // 已暂停
    Completed,  // 已完成
    Failed,     // 失败
    Removed,    // 已删除
    Seeding     // 做种中（BT 专属：下载已完成、正在上传分享）
}

/// <summary>下载任务的运行时快照，供 UI / API 使用。</summary>
public sealed class DownloadTaskInfo
{
    public string Gid { get; set; } = string.Empty;
    /// <summary>时间戳唯一编号（yyyyMMddHHmmssfff，时钟回拨时单调递增）。
    /// 每个新建任务分配一个新编号：即使 URL 与历史已完成任务完全相同也是不同任务，
    /// 重复检测只针对未结束任务，已完成任务不再阻塞相同链接的重新下载。</summary>
    public long TaskNumber { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Dir { get; set; }
    public string? FilePath { get; set; }
    public List<string> Urls { get; set; } = new();
    public string? Referer { get; set; }
    public TaskState State { get; set; }
    public long TotalLength { get; set; }
    public long CompletedLength { get; set; }
    public long DownloadSpeed { get; set; }
    /// <summary>上传速度（BT 专属，字节/秒）。</summary>
    public long UploadSpeed { get; set; }
    /// <summary>HTTP 服务器连接数；BT 任务时为已连接 peer 数。</summary>
    public int Connections { get; set; }
    /// <summary>BT 任务：种子内可用的做种者数量。</summary>
    public int NumSeeders { get; set; }
    public int ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public long SpeedLimit { get; set; }
    public int Split { get; set; }
    public DateTime AddedAt { get; set; } = DateTime.Now;
    public DateTime? FinishedAt { get; set; }

    // ---- BitTorrent 专属 ----
    /// <summary>是否为 BT/磁力任务。</summary>
    public bool IsBt { get; set; }
    /// <summary>种子 infohash（小写 hex），用于重复任务预检。</summary>
    public string? InfoHash { get; set; }
    /// <summary>分片位图（hex 字符串），渲染方块矩阵的核心数据。</summary>
    public string? BitField { get; set; }
    /// <summary>分片总数。</summary>
    public int NumPieces { get; set; }

    public double Progress => TotalLength > 0 ? (double)CompletedLength / TotalLength : 0;

    public TimeSpan? Eta =>
        DownloadSpeed > 0 && TotalLength > CompletedLength
            ? TimeSpan.FromSeconds((TotalLength - CompletedLength) / (double)DownloadSpeed)
            : null;
}

/// <summary>全局统计（速度、任务数）。</summary>
public sealed class GlobalStat
{
    public long DownloadSpeed { get; set; }
    public long UploadSpeed { get; set; }
    public int NumActive { get; set; }
    public int NumWaiting { get; set; }
    public int NumStopped { get; set; }
}

/// <summary>新建下载任务的请求参数。</summary>
public sealed class NewTaskRequest
{
    public required List<string> Urls { get; init; }
    public string? Directory { get; init; }
    public string? FileName { get; init; }
    /// <summary>单任务线程数（0 = 使用默认值）。</summary>
    public int Connections { get; init; }
    /// <summary>单任务限速，字节/秒（0 = 不限速）。</summary>
    public long SpeedLimit { get; init; }
    public string? Referer { get; init; }
    public List<string>? Headers { get; init; }
    /// <summary>附加 aria2 选项（BT 做种参数等，键值对透传给 RPC）。</summary>
    public Dictionary<string, string>? ExtraOptions { get; init; }
    /// <summary>
    /// 目标文件已存在时是否允许直接覆盖。默认 **false**（第八轮审计 P1-2）：
    /// HTTP/FTP 新建下载一律带上 aria2 的 allow-overwrite=false，让 aria2 自己改名
    /// （file.bin → file.1.bin），绝不在"重复下载同一链接"时静默覆盖用户已有的文件。
    /// BT/磁力必须传 true：BT 需要复用目录里的同名文件做分片校验，改了会下不动。
    /// </summary>
    public bool AllowOverwriteExisting { get; init; }

    /// <summary>
    /// 返回只替换了 <see cref="FileName"/> 的副本（预解析注入真实文件名时用）。
    /// 本类是 init-only 类而非 record，用不了 with；新增字段时记得在这里一并复制。
    /// </summary>
    public NewTaskRequest WithFileName(string fileName) => new()
    {
        Urls = Urls,
        Directory = Directory,
        FileName = fileName,
        Connections = Connections,
        SpeedLimit = SpeedLimit,
        Referer = Referer,
        Headers = Headers,
        ExtraOptions = ExtraOptions,
        AllowOverwriteExisting = AllowOverwriteExisting
    };
}

/// <summary>引擎启动配置。</summary>
public sealed class EngineConfig
{
    public required string Aria2Path { get; init; }
    /// <summary>工作目录：存放会话文件与日志。</summary>
    public required string WorkDir { get; init; }
    public required string DefaultDownloadDir { get; init; }
    // 默认值必须与 AppSettings.RpcPort 一致（16801）。曾经写成 16800——那正是客户端自己
    // HTTP API 的端口：任何忘记显式赋值的构造都会让 RPC 打到 API 上，表现为"HTTP 404"，
    // 排查时完全看不出是端口配错。
    public int RpcPort { get; init; } = 16801;
    public string RpcSecret { get; init; } = GenerateSecret();
    public int MaxConcurrentDownloads { get; init; } = 3;
    public int DefaultConnections { get; init; } = 8;
    /// <summary>全局限速，字节/秒（0 = 不限速）。</summary>
    public long GlobalSpeedLimit { get; init; }
    /// <summary>轮询间隔（毫秒）。</summary>
    public int PollIntervalMs { get; init; } = 800;
    /// <summary>
    /// HTTP/HTTPS/FTP 是否使用分段下载引擎（默认关闭，保持既有 aria2 行为；
    /// 应用层 AppHost 显式置 true 启用）。BT/磁力始终走 aria2，不受此开关影响。
    /// </summary>
    public bool UseSegmentedProtocol { get; init; }

    /// <summary>
    /// 分段下载引擎的断点目录（.kdpart 与状态文件）。为空时用 %APPDATA%\KokonaDownloader\parts。
    /// 测试用临时目录覆盖，避免污染真实用户数据。
    /// </summary>
    public string? SegmentedPartsDir { get; init; }

    /// <summary>
    /// HTTPS 上是否尝试 HTTP/2（默认关）。h2 是**单 TCP 连接多路复用**，而本引擎的
    /// 核心手段恰恰是"多连接并行"：遇到丢包时 h1 只损失 1/N 带宽，h2 会让全部流一起停。
    /// 回环实测两者吞吐持平（13.1 vs 12.2 MB/s），收益只在"高延迟/TLS 握手次数/站点限制连接数"这些场景，
    /// 代价却是在弱网上更脆。所以做成显式开关，而不是默认替换。
    /// </summary>
    public bool Http2Enabled { get; init; }

    // ---- BitTorrent ----
    /// <summary>是否启用 BT/磁力支持（禁用时 aria2 不加载 DHT 等模块）。</summary>
    public bool BtEnabled { get; init; } = true;
    /// <summary>BT 监听端口（TCP/UDP 共用）。</summary>
    public int BtListenPort { get; init; } = 51413;
    /// <summary>是否做种。</summary>
    public bool BtSeedEnabled { get; init; } = true;
    /// <summary>做种分享率（0 = 不限）。</summary>
    public double SeedRatio { get; init; } = 1.0;
    /// <summary>做种时长（分钟，0 = 不限时）。</summary>
    public double SeedTimeMinutes { get; init; }
    /// <summary>BT 最大 peer 数。</summary>
    public int BtMaxPeers { get; init; } = 80;
    /// <summary>额外 tracker 列表（逗号分隔），提升磁力连通性。</summary>
    public string? BtTrackers { get; init; }

    public static string GenerateSecret()
    {
        var bytes = new byte[16];
        System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

#region aria2 JSON-RPC 原始 DTO

public sealed class Aria2TaskStatus
{
    [JsonPropertyName("gid")] public string Gid { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string Status { get; set; } = string.Empty;
    [JsonPropertyName("totalLength")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long TotalLength { get; set; }
    [JsonPropertyName("completedLength")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long CompletedLength { get; set; }
    [JsonPropertyName("downloadSpeed")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long DownloadSpeed { get; set; }
    [JsonPropertyName("uploadSpeed")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long UploadSpeed { get; set; }
    [JsonPropertyName("connections")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int Connections { get; set; }
    [JsonPropertyName("errorCode")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int ErrorCode { get; set; }
    [JsonPropertyName("errorMessage")] public string? ErrorMessage { get; set; }
    /// <summary>aria2 对错误码的人话说明（如 code 8 → "Invalid range header"）。
    /// 部分失败（尤其续传失败）只填 errorReason、errorMessage 为空，故读列表时作为兜底。</summary>
    [JsonPropertyName("errorReason")] public string? ErrorReason { get; set; }
    [JsonPropertyName("dir")] public string? Dir { get; set; }
    [JsonPropertyName("files")] public List<Aria2File>? Files { get; set; }
    [JsonPropertyName("followedBy")] public List<string>? FollowedBy { get; set; }
    [JsonPropertyName("option")] public Dictionary<string, string>? Option { get; set; }

    // ---- BitTorrent 字段 ----
    /// <summary>种子 infohash（小写 hex），tell* 全字段返回时携带。</summary>
    [JsonPropertyName("infoHash")] public string? InfoHash { get; set; }
    /// <summary>分片位图（hex 字符串），渲染方块矩阵的核心数据。</summary>
    [JsonPropertyName("bitfield")] public string? BitField { get; set; }
    [JsonPropertyName("numPieces")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long NumPieces { get; set; }
    [JsonPropertyName("pieceLength")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long PieceLength { get; set; }
    [JsonPropertyName("numSeeders")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int NumSeeders { get; set; }
    /// <summary>本机是否已为做种者（aria2 JSON-RPC 以字符串 "true"/"false" 返回）。</summary>
    [JsonPropertyName("seeder")] public string? Seeder { get; set; }
    [JsonPropertyName("bittorrent")] public Aria2BittorrentInfo? Bittorrent { get; set; }
}

public sealed class Aria2BittorrentInfo
{
    [JsonPropertyName("mode")] public string? Mode { get; set; }
    [JsonPropertyName("announceList")] public List<List<string>>? AnnounceList { get; set; }
    [JsonPropertyName("info")] public Aria2BittorrentInfoData? Info { get; set; }
}

public sealed class Aria2BittorrentInfoData
{
    [JsonPropertyName("name")] public string? Name { get; set; }
}

public sealed class Aria2File
{
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("length")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long Length { get; set; }
    [JsonPropertyName("completedLength")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long CompletedLength { get; set; }
    [JsonPropertyName("uris")] public List<Aria2Uri>? Uris { get; set; }
}

public sealed class Aria2Uri
{
    [JsonPropertyName("uri")] public string Uri { get; set; } = string.Empty;
    [JsonPropertyName("status")] public string? Status { get; set; }
}

public sealed class Aria2GlobalStat
{
    [JsonPropertyName("downloadSpeed")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long DownloadSpeed { get; set; }
    [JsonPropertyName("uploadSpeed")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public long UploadSpeed { get; set; }
    [JsonPropertyName("numActive")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int NumActive { get; set; }
    [JsonPropertyName("numWaiting")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int NumWaiting { get; set; }
    [JsonPropertyName("numStopped")]
    [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int NumStopped { get; set; }
}

public sealed class Aria2Version
{
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("enabledFeatures")] public List<string>? EnabledFeatures { get; set; }
}

#endregion

/// <summary>aria2 JSON-RPC 调用失败时抛出。</summary>
public sealed class Aria2RpcException : Exception
{
    public int Code { get; }
    public Aria2RpcException(int code, string message) : base($"aria2 RPC 错误 [{code}]: {message}") => Code = code;
}

/// <summary>
/// 任务不存在（删除时最常见）。
///
/// 与"操作失败"刻意区分开：删除是幂等动作，界面上"连点两次删除"或"轮询刚把行清掉"
/// 都会走到这里，调用方应当把它当成功处理，而不是弹一个"删除失败"。
/// 字符串匹配太脆，所以给一个独立类型。
/// </summary>
public sealed class TaskNotFoundException : InvalidOperationException
{
    public string Gid { get; }
    public TaskNotFoundException(string gid) : base($"任务 {gid} 不存在") => Gid = gid;
}

/// <summary>添加重复任务（同 infohash 的种子任务已存在）时抛出，Message 为可直接展示的友好文案。</summary>
public sealed class DuplicateTaskException : Exception
{
    public string ExistingGid { get; }
    public DuplicateTaskException(string message, string existingGid = "") : base(message) => ExistingGid = existingGid;
}
