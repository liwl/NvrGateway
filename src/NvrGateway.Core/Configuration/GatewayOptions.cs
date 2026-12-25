namespace NvrGateway.Core;

/// <summary>服务级容量、并发、超时和安全选项；不包含任何设备配置。</summary>
public sealed class GatewayOptions
{
    public const string SectionName = "NvrGateway";

    /// <summary>是否用模拟器替代真实厂商 SDK。</summary>
    public bool SimulatorEnabled { get; set; } = true;

    /// <summary>单进程最多保存的临时设备会话数。</summary>
    public int MaxSessions { get; set; } = 1200;

    /// <summary>并行执行登录和重连命令的工作线程数。</summary>
    public int ConnectionWorkers { get; set; } = 20;

    public int CommandQueueCapacity { get; set; } = 2000;

    /// <summary>健康探测间隔；探测连续失败达到阈值后触发断线状态。</summary>
    public int HealthCheckIntervalSeconds { get; set; } = 30;

    public int HealthFailureThreshold { get; set; } = 3;

    public int OperationTimeoutSeconds { get; set; } = 10;

    /// <summary>允许调用方配置的最小通道轮询间隔。</summary>
    public int MinimumPollingIntervalSeconds { get; set; } = 10;

    public int ChannelRefreshConcurrency { get; set; } = 50;

    /// <summary>内存事件环形缓冲的最大事件数。</summary>
    public int EventCapacity { get; set; } = 10000;

    public int WebhookQueueCapacity { get; set; } = 10000;

    public int WebhookConcurrency { get; set; } = 10;

    public int WebhookTimeoutSeconds { get; set; } = 5;

    public int WebhookMaxAttempts { get; set; } = 5;

    /// <summary>为空时关闭 API Key 校验；生产环境应配置非空值。</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>Web 管理界面登录用户名；与 AdminPassword 同时非空时启用会话登录。</summary>
    public string AdminUsername { get; set; } = "admin";

    /// <summary>Web 管理界面登录密码；建议通过环境变量注入，不写入配置文件。</summary>
    public string AdminPassword { get; set; } = string.Empty;

    /// <summary>登录令牌的有效期（分钟），重启后所有令牌自然失效。</summary>
    public int SessionTokenLifetimeMinutes { get; set; } = 480;

    /// <summary>是否允许兼容接口的写设备配置命令；默认关闭，关闭时拒绝且不访问设备。</summary>
    public bool EnableDeviceWrites { get; set; }

    /// <summary>兼容接口写命令同时执行的上限；超出后立即拒绝，不无限排队。</summary>
    public int WriteOperationConcurrency { get; set; } = 8;

    /// <summary>内存审计环形缓冲的最大记录数。</summary>
    public int AuditCapacity { get; set; } = 10000;
}
