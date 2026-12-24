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
}
