# 多品牌 NVR 长连接服务设计文档

## 1. 设计概述

系统采用一个 ASP.NET Core API 主进程和多个厂商 Worker 子进程。API 主进程接收 HTTP JSON、维护当前实例的内存会话注册表、聚合状态、保存有限事件并投递 Webhook；海康、大华和宇视 Worker 分别加载各自原生 SDK，负责登录、保活、重连和通道查询。

系统没有数据库和设备配置文件。服务空启动，所有设备连接参数来自 POST 请求。运行时必须持有会话状态和重连所需凭据，因此这里的无状态指不持久化：主进程重启后，所有子进程一并结束，调用方必须重新提交设备。

目标运行环境为 Windows x64 或 Linux x64、C# 10、.NET 6 和 ASP.NET Core 6。

## 2. 关键设计决策

| 决策 | 选择 | 原因 |
|---|---|---|
| 设备来源 | HTTP JSON | 不使用静态清单或数据库 |
| 运行状态 | 有界内存 | 满足无持久化要求并防止无限增长 |
| API 模型 | 临时连接会话 | 设备 ID 只在当前实例有效 |
| 厂商隔离 | 独立 Worker 进程 | 原生 SDK 崩溃不拖垮全部品牌 |
| 内部通信 | 本机 gRPC 或等价 IPC | 强类型、低开销、便于进程隔离 |
| 通道查询 | 显式刷新加内存快照 | GET 请求不直接访问 NVR |
| 通道抓图 | 按需调用厂商静图接口 | 不启动预览、不接收码流、结果不落盘 |
| 定时刷新 | 单会话配置，默认关闭 | 避免默认产生大量设备请求 |
| 连接检测 | SDK 回调加独立健康检查 | 不依赖通道轮询判断在线 |
| 通知 | 内存事件加异步 Webhook | 不引入持久化组件 |
| 部署 | Windows Service 或 Linux systemd，x64 | 按目标系统部署对应厂商原生 SDK |

## 3. 进程与组件架构

### 3.1 高层架构

~~~text
调用方
  |
  | HTTPS / JSON
  v
+----------------------------------------------------------+
| NvrGateway.Api                                            |
|                                                          |
|  Controllers --> SessionService --> RuntimeSessionStore  |
|                         |                 |              |
|                         |                 +--> EventRing |
|                         |                 +--> Snapshots |
|                         |                                |
|                         +--> WorkerRouter                |
|                         +--> PollingScheduler            |
|                         +--> WebhookDispatcher           |
|                         +--> WorkerSupervisor            |
+-------------------------|--------------------------------+
                          | 本机 gRPC / IPC
          +---------------+---------------+
          |               |               |
          v               v               v
  Hikvision Worker    Dahua Worker    Uniview Worker
     HCNetSDK           NetSDK          NetDEVSDK
          |               |               |
          +---------------+---------------+
                          |
                       NVR 设备
~~~

### 3.2 组件清单

| ID | 组件 | 类型 | 责任 | 明确不负责 |
|---|---|---|---|---|
| COMP-01 | API Host | ASP.NET Core 进程 | HTTP、认证、状态聚合、子进程监督 | 直接调用厂商 SDK |
| COMP-02 | Session Service | 应用服务 | 创建、删除、重连和查询会话 | 持久化设备 |
| COMP-03 | Runtime Session Store | 内存组件 | 当前实例的会话、路由、快照和凭据引用 | 跨重启恢复 |
| COMP-04 | Worker Supervisor | 后台服务 | 启动、监控、重启和关闭 Worker | 处理 NVR 业务 |
| COMP-05 | Worker Router | 应用组件 | 按品牌和负载选择 Worker | 保存长期数据 |
| COMP-06 | Vendor Worker | 子进程 | SDK 生命周期、登录、注销、健康检查、查询通道 | 对外 HTTP |
| COMP-07 | Polling Scheduler | 后台服务 | 调度已启用的通道刷新 | 判断连接保活 |
| COMP-08 | Event Ring Buffer | 内存组件 | 保存最近事件并提供游标查询 | 可靠事件持久化 |
| COMP-09 | Webhook Dispatcher | 后台服务 | 异步投递、签名、有限重试 | 跨重启保证送达 |
| COMP-10 | Metrics and Logging | 横切组件 | 日志、指标、健康检查 | 记录敏感凭据 |

### 3.3 Worker 分片

- 每个品牌至少启动一个 Worker。
- 每个品牌可配置多个同构 Worker，配置仅是服务级容量参数，不包含设备清单。
- 创建会话时，Worker Router 在对应品牌的健康 Worker 中选择当前负载最低者。
- 设备到 Worker 的映射保存在 API Host 内存中。
- Worker 崩溃后，Supervisor 启动替代进程；API Host 使用本次运行内存中保留的连接参数重新下发受影响设备。
- API Host 使用 Windows Job Object 或等效父子进程约束，确保主进程退出时所有 Worker 一同结束。

## 4. 运行时状态模型

### 4.1 实例生命周期

1. API Host 启动并生成 instanceId。
2. 启动各品牌 Worker，设备数为 0。
3. 调用方 POST 完整设备 JSON。
4. API Host 创建内存会话并异步安排登录。
5. 会话持续到 DELETE、主进程退出或不可恢复故障。
6. 主进程重启后生成新 instanceId，旧 deviceId 和事件游标全部失效。

instanceId 应使用 UUID。所有响应通过 X-Nvr-Instance-Id 响应头返回该值。

### 4.2 会话状态机

~~~text
              POST
                |
                v
            Accepted
                |
                v
           Connecting ----------------------+
           /    |    \                      |
          v     v     v                     |
       Online  AuthenticationFailed       Faulted
          |            |                    |
     disconnect        +------ retry -------+
          |
          v
       Offline
          |
          v
     Reconnecting --------------------------+
          |
          v
       Online

任意非终态 -- DELETE --> Disconnecting --> Removed
~~~

状态转换必须由单个会话串行执行器完成。SDK 回调只能向有界事件队列写入轻量消息，不允许在原生回调线程里执行 HTTP、日志格式化或重连。

### 4.3 内存数据结构

API Host 主要使用以下结构：

~~~csharp
public sealed record CreateConnectionRequest(
    string DeviceId,
    NvrBrand Brand,
    string Host,
    int Port,
    string Username,
    string Password,
    ChannelPollingOptions? ChannelPolling,
    WebhookOptions? Webhook);

public sealed class RuntimeSession
{
    public string DeviceId { get; init; } = default!;
    public NvrBrand Brand { get; init; }
    public ConnectionState State { get; set; }
    public string WorkerId { get; set; } = default!;
    public DateTimeOffset StateChangedAt { get; set; }
    public DateTimeOffset? LastOnlineAt { get; set; }
    public ProtectedCredential Credential { get; init; } = default!;
    public ChannelSnapshot? Channels { get; set; }
    public ChannelPollingOptions Polling { get; set; } = default!;
    public WebhookOptions? Webhook { get; set; }
    public long Version { get; set; }
}
~~~

建议的数据结构：

- ConcurrentDictionary 以 deviceId 保存会话。
- 每台设备一个 SemaphoreSlim 或 Actor Mailbox，串行化修改型操作。
- EventRingBuffer 使用固定容量数组和单调递增 sequence。
- Webhook 队列和 SDK 命令队列使用 System.Threading.Channels 的有界模式。
- ChannelSnapshot 采用不可变对象，刷新成功后原子替换。

### 4.4 凭据内存处理

- HTTP 模型绑定期间密码会短暂成为托管字符串，不能承诺物理内存立即清零。
- API Host 接受请求后，应尽快将密码转换为受保护字节并清除可控的临时缓冲区。
- Windows 环境可使用 DPAPI 将重连所需密码以加密字节保存在内存中。
- 向 Worker 下发登录或崩溃恢复命令时临时解密。
- Worker 仅保留 SDK 登录和重连所需的最少凭据。
- 日志作用域、JSON 序列化、异常信息、指标标签均不得引用密码字段。
- 删除会话后释放受保护凭据并尽可能清零字节数组。

## 5. 厂商适配层

### 5.1 统一接口

~~~csharp
public interface INvrAdapter : IAsyncDisposable
{
    NvrBrand Brand { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<VendorLoginResult> LoginAsync(
        VendorConnectionRequest request,
        CancellationToken cancellationToken);

    Task LogoutAsync(
        VendorSessionHandle handle,
        CancellationToken cancellationToken);

    Task<HealthProbeResult> ProbeAsync(
        VendorSessionHandle handle,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<NvrChannelStatus>> GetChannelsAsync(
        VendorSessionHandle handle,
        CancellationToken cancellationToken);

    event EventHandler<VendorConnectionEvent> ConnectionChanged;
}
~~~

### 5.2 Worker 内部约束

- SDK 在 Worker 启动时初始化一次，在进程退出时清理一次。
- 原生回调委托必须由长生命周期字段持有，防止被 GC 回收。
- SDK 登录句柄与 deviceId 使用线程安全映射。
- 同一设备的原生调用串行执行。
- 不假设所有 SDK 方法线程安全。
- 原生结构体必须显式指定 StructLayout、CharSet、Pack 和固定缓冲区长度。
- DLL 搜索路径固定到 Worker 自己的厂商目录，避免三个 SDK 的依赖冲突。
- 对无法真正取消的原生调用使用有界执行槽和超时观察；超时不能通过无限 Task.Run 创建遗留线程。

### 5.3 厂商实现

| 品牌 | 建议 SDK | 登录和回调关注点 | 通道关注点 |
|---|---|---|---|
| 海康 | HCNetSDK | 全局初始化、异常回调、用户句柄映射 | 模拟与数字通道起始号、扩展 IP 通道 |
| 大华 | NetSDK | 断线与自动重连回调、登录安全接口 | 通道数量和在线状态查询接口版本差异 |
| 宇视 | NetDEVSDK | 初始化、登录和异常回调 | 不同固件对通道状态字段支持差异 |

具体函数名和结构体必须以项目实际拿到的 SDK 头文件、C# 示例和目标设备固件为准，不在架构阶段锁死。

## 6. 数据流

### 6.1 创建连接

~~~text
1. Client -> API: POST /api/v1/connections，完整设备 JSON
2. API -> Validator: 校验品牌、地址、端口和 deviceId
3. API -> Runtime Store: 原子创建 Accepted 会话
4. API -> Worker Router: 选择相应品牌 Worker
5. API -> Client: 202 Accepted，返回 instanceId 和 deviceId
6. Session Service -> Worker: 发送 Login 命令
7. Worker -> Vendor SDK: 登录 NVR
8. Worker -> API: 返回成功或统一错误
9. API -> Runtime Store: 更新状态
10. API -> Event Buffer / Webhook Queue: 发布状态事件
~~~

HTTP 请求不等待慢速设备完成登录。调用方通过 GET 状态接口观察最终结果。

### 6.2 断线与重连

~~~text
1. Vendor SDK callback -> Worker Callback Queue
2. Worker -> API Host: DeviceDisconnected
3. Session State Machine: Online -> Offline -> Reconnecting
4. Event Buffer: 追加断线事件
5. Webhook Queue: 异步排队
6. Reconnect Scheduler: 按退避和抖动等待
7. Worker -> Vendor SDK: 重新登录或确认 SDK 自动重连结果
8. 成功后: Reconnecting -> Online
9. Event Buffer / Webhook Queue: 发布恢复事件
~~~

若 SDK 没有触发回调，健康检查连续失败达到阈值后执行相同状态转换。

### 6.3 手动刷新通道

~~~text
1. Client -> API: POST /connections/{deviceId}/channels/refresh
2. API: 确认会话为 Online，并获得设备串行锁
3. API -> Worker: QueryChannels
4. Worker -> Vendor SDK: 枚举并查询所有通道
5. Worker: 厂商结构转换为统一通道模型
6. API: 原子替换 ChannelSnapshot
7. API -> Client: 返回新快照
~~~

### 6.4 定时刷新

Polling Scheduler 只维护启用了轮询的 deviceId 和下一次执行时间。执行前重新检查会话是否 Online；全局 SemaphoreSlim 控制并发；每次调度加入随机抖动。若同一设备已有刷新进行中，则跳过本周期，不堆积补偿任务。

### 6.5 Webhook

~~~text
1. 状态机生成不可变事件
2. 事件写入内存环形缓冲
3. 若会话配置 Webhook，则写入有界投递队列
4. Dispatcher 使用独立 HttpClient 发送
5. 2xx 表示成功；超时、网络错误和可重试状态码执行有限退避
6. 达到最大次数后记录丢弃指标和错误日志
~~~

## 7. HTTP API 设计

### 7.1 接口清单

| 方法 | 路径 | 用途 | 主要返回 |
|---|---|---|---|
| GET | /api/v1/runtime | 查询实例 ID、启动时间和容量 | 200 |
| POST | /api/v1/connections | 提交完整 JSON 并创建临时会话 | 202、400、409 |
| GET | /api/v1/connections | 查询本实例活动会话 | 200 |
| GET | /api/v1/connections/{deviceId} | 查询连接状态 | 200、404 |
| DELETE | /api/v1/connections/{deviceId} | 删除会话并注销 | 202、404 |
| POST | /api/v1/connections/{deviceId}/reconnect | 立即重连 | 202、404、409 |
| GET | /api/v1/connections/{deviceId}/channels | 获取缓存快照 | 200、404 |
| POST | /api/v1/connections/{deviceId}/channels/refresh | 请求 NVR 并返回快照 | 200、404、409、504 |
| PUT | /api/v1/connections/{deviceId}/channel-polling | 修改轮询配置 | 200、400、404 |
| GET | /api/v1/events | 查询当前实例近期事件 | 200 |
| GET | /health/live | 进程存活检查 | 200 |
| GET | /health/ready | API 和必要 Worker 就绪检查 | 200、503 |

### 7.2 创建连接请求

~~~json
{
  "deviceId": "building-a-nvr-001",
  "brand": "Hikvision",
  "host": "192.168.10.21",
  "port": 8000,
  "username": "admin",
  "password": "request-only-secret",
  "channelPolling": {
    "enabled": false,
    "intervalSeconds": 60
  },
  "webhook": {
    "url": "https://consumer.example.com/nvr-events",
    "secret": "webhook-signing-secret",
    "eventTypes": [
      "DeviceDisconnected",
      "DeviceRecovered",
      "AuthenticationFailed"
    ]
  }
}
~~~

### 7.3 创建连接响应

~~~json
{
  "instanceId": "7b813606-0c89-4c32-b352-e08632167745",
  "deviceId": "building-a-nvr-001",
  "brand": "Hikvision",
  "status": "Accepted",
  "acceptedAt": "2026-09-22T03:00:00Z"
}
~~~

返回 202 只表示服务已接受连接任务，不表示 NVR 登录成功。

### 7.4 连接状态响应

~~~json
{
  "instanceId": "7b813606-0c89-4c32-b352-e08632167745",
  "deviceId": "building-a-nvr-001",
  "brand": "Hikvision",
  "endpoint": {
    "host": "192.168.10.21",
    "port": 8000
  },
  "status": "Online",
  "stateChangedAt": "2026-09-22T03:00:02Z",
  "lastOnlineAt": "2026-09-22T03:00:02Z",
  "retryCount": 0,
  "lastError": null
}
~~~

响应不得返回用户名、密码、Webhook 密钥或其他敏感字段。

### 7.5 通道快照

~~~json
{
  "instanceId": "7b813606-0c89-4c32-b352-e08632167745",
  "deviceId": "building-a-nvr-001",
  "refreshStatus": "Success",
  "lastRefreshedAt": "2026-09-22T03:02:00Z",
  "isStale": false,
  "channelCount": 2,
  "channels": [
    {
      "channelNo": 1,
      "name": "East Gate",
      "online": true,
      "signalStatus": "Normal",
      "vendorStatus": "0"
    },
    {
      "channelNo": 2,
      "name": "Parking",
      "online": false,
      "signalStatus": "NoVideo",
      "vendorStatus": "33"
    }
  ]
}
~~~

### 7.6 事件查询

示例：

    GET /api/v1/events?deviceId=building-a-nvr-001&afterSequence=120&limit=100

响应：

~~~json
{
  "instanceId": "7b813606-0c89-4c32-b352-e08632167745",
  "oldestAvailableSequence": 100,
  "latestSequence": 125,
  "events": [
    {
      "eventId": "01K5R4M4F2JY3QG8HR75VA05F9",
      "sequence": 121,
      "deviceId": "building-a-nvr-001",
      "type": "DeviceDisconnected",
      "occurredAt": "2026-09-22T03:10:00Z",
      "reason": "NetworkTimeout",
      "vendorCode": "7"
    }
  ]
}
~~~

如果 afterSequence 早于环形缓冲中最旧事件，响应仍返回可用事件，并通过 oldestAvailableSequence 告知调用方已经发生数据缺口。

### 7.7 统一错误

~~~json
{
  "code": "CONNECTION_DEVICE_ID_CONFLICT",
  "message": "The deviceId is already used by another runtime connection.",
  "traceId": "00-e26a...",
  "details": {
    "deviceId": "building-a-nvr-001"
  }
}
~~~

建议错误分类：

- VALIDATION_ERROR
- CONNECTION_NOT_FOUND
- CONNECTION_DEVICE_ID_CONFLICT
- CONNECTION_NOT_ONLINE
- CONNECTION_AUTHENTICATION_FAILED
- VENDOR_SDK_UNAVAILABLE
- VENDOR_OPERATION_TIMEOUT
- VENDOR_OPERATION_FAILED
- CAPACITY_LIMIT_REACHED
- WEBHOOK_CONFIGURATION_INVALID

## 8. 连接保活与重连算法

### 8.1 在线判定

在线状态综合三类信号：

1. SDK 登录成功及重连成功回调。
2. SDK 明确断线或异常回调。
3. 独立的轻量健康检查结果。

SDK 明确断线时立即进入 Offline。健康检查失败时增加连续失败计数；达到阈值才进入 Offline，成功一次即清零。通道查询失败不能单独等同于设备断线，但可触发一次额外健康检查。

### 8.2 重连退避

建议序列为 1、2、5、10、20、30、60 秒，并对每次等待加入正负 20% 随机抖动。每台设备独立计算，不使用全局同步定时器。

认证失败默认进入 AuthenticationFailed，并按较慢间隔重试，例如 5 分钟；调用方可通过手动重连接口立即重试。该默认值在实机阶段确认。

### 8.3 惊群保护

- 登录队列全局有界。
- 每个 Worker 设置最大并发登录数。
- Worker 重启恢复连接时分批下发。
- 1000 台同时断线时只安排计时任务，不同时占用 1000 个线程。
- 所有退避均加入抖动。

## 9. 通道刷新设计

### 9.1 配置模型

~~~csharp
public sealed record ChannelPollingOptions(
    bool Enabled = false,
    int IntervalSeconds = 60,
    int StaleAfterSeconds = 120);
~~~

服务级配置定义最小间隔、全局刷新并发和 SDK 调用超时；会话请求只能在允许范围内选择间隔。

### 9.2 状态统一

~~~csharp
public enum SignalStatus
{
    Unknown,
    Normal,
    Offline,
    NoVideo,
    VideoLoss,
    Disabled
}

public sealed record NvrChannelStatus(
    int ChannelNo,
    string? Name,
    bool? Online,
    SignalStatus SignalStatus,
    string? VendorStatus,
    DateTimeOffset ObservedAt);
~~~

不同厂商无法提供的字段使用 null 或 Unknown，不伪造状态。vendorStatus 用于诊断厂商差异。

### 9.3 新鲜度

isStale 根据当前时间、lastRefreshedAt 和 staleAfterSeconds 动态计算。关闭轮询不会清除快照；手动刷新成功后重新变为新鲜。

## 10. 事件与 Webhook

### 10.1 事件去重

只有状态真正变化才产生状态事件。相同设备、相同事件类型和相同状态版本不得重复投递。频繁 Online/Offline 抖动仍分别保留，但可增加可配置的短暂确认窗口。

### 10.2 Webhook 签名

建议请求头：

- X-Nvr-Event-Id
- X-Nvr-Instance-Id
- X-Nvr-Timestamp
- X-Nvr-Signature: sha256=十六进制摘要

签名内容为时间戳、点号和原始 JSON 字节，使用会话提交的 secret 计算 HMAC-SHA256。接收方应验证时间窗口和签名。

### 10.3 重试

默认最多尝试 5 次，建议延迟 1、5、15、30、60 秒。2xx 为成功；408、429、5xx 和网络错误可重试；其他 4xx 直接失败。所有队列和重试状态仅在内存中。

## 11. 并发与容量控制

建议初始服务级限制，最终以压测修订：

| 项目 | 初始值 |
|---|---:|
| 总会话上限 | 1200 |
| 每 Worker 会话目标 | 200 至 500 |
| 全局并发登录 | 50 |
| 每 Worker 并发 SDK 命令 | 20 |
| 全局并发通道刷新 | 50 |
| Webhook 并发 | 20 |
| SDK 命令队列 | 每 Worker 2000 |
| Webhook 队列 | 10000 |
| 事件环形缓冲 | 10000 |

达到容量上限时必须快速返回 429 或 503，不得无限排队。所有数值都必须通过服务级配置覆盖。

## 12. 进程故障处理

### 12.1 Worker 崩溃

1. Supervisor 发现子进程退出。
2. 将该 Worker 上的会话标记为 Reconnecting 或 Faulted。
3. 生成 WorkerUnavailable 诊断事件。
4. 按退避启动新 Worker。
5. 使用 API Host 内存中的受保护连接参数分批恢复会话。
6. 恢复成功后产生 DeviceRecovered。

若同一 Worker 在短时间持续崩溃，Supervisor 必须启用熔断，避免无限快速拉起。

### 12.2 API Host 崩溃或重启

- Windows Job Object 终止所有 Worker。
- 内存会话、事件、通道快照和 Webhook 队列全部丢失。
- 新进程生成新的 instanceId，并以 0 台设备启动。
- 调用方发现 instanceId 变化后重新 POST 所有目标设备。

## 13. 安全设计

- 外部 API 默认绑定 127.0.0.1；开放到网络时必须配置认证和 HTTPS。
- 支持 X-Api-Key 或标准 Authorization 认证，密钥只来自服务级环境变量或安全配置。
- 对请求正文日志禁用或实现敏感字段脱敏。
- OpenAPI 示例不得使用真实凭据。
- 对 host 和 Webhook URL 进行校验；若部署环境存在 SSRF 风险，应配置允许的设备网段和 Webhook 目标范围。
- 内部 gRPC 仅绑定本机，并使用每次启动生成的随机内部令牌认证。
- API 返回的 endpoint 可按部署需要掩码；永远不返回用户名和密码。
- 限制请求体大小、并发创建请求和单客户端速率。

## 14. 可观测性

### 14.1 日志

结构化日志字段：

- timestamp
- level
- traceId
- instanceId
- deviceId
- brand
- workerId
- operation
- unifiedErrorCode
- vendorErrorCode
- elapsedMs

禁止字段：password、webhook secret、API Key、完整 Authorization、包含凭据的请求正文。

### 14.2 指标

- nvr_sessions_total，按品牌和状态
- nvr_login_attempts_total
- nvr_reconnect_attempts_total
- nvr_sdk_operation_duration
- nvr_channel_refresh_total
- nvr_channel_refresh_duration
- nvr_worker_restarts_total
- nvr_command_queue_length
- nvr_webhook_delivery_total
- nvr_webhook_queue_length
- process_private_memory_bytes
- process_handle_count
- dotnet_threadpool_thread_count

不得将 deviceId 用作高基数指标标签；单设备诊断使用日志。

### 14.3 健康检查

- live：API 进程事件循环可响应。
- ready：API 已启动，三个品牌至少各有一个健康 Worker；可配置为只要求已启用品牌。
- Worker 自身定期向 Supervisor 发送心跳。

## 15. 部署设计

建议目录：

~~~text
publish/
  NvrGateway.Api.exe
  NvrGateway.Contracts.dll
  workers/
    hikvision/
      NvrGateway.Worker.Hikvision.exe
      vendor-native-dlls...
    dahua/
      NvrGateway.Worker.Dahua.exe
      vendor-native-dlls...
    uniview/
      NvrGateway.Worker.Uniview.exe
      vendor-native-dlls...
~~~

部署约束：

- 所有项目 TargetFramework 为 net6.0，PlatformTarget 为 x64。
- 安装对应 Microsoft Visual C++ 运行库。
- 以 Windows Service 运行 API Host。
- 服务账号必须具有启动子进程、访问网络和读取 SDK 文件的权限。
- 不将设备连接参数写入 appsettings、命令行或环境变量。
- appsettings 只保存服务级容量、监听地址、日志和 Worker 数量等配置。
- 发布包必须遵守三个厂商 SDK 的授权和再发布要求。

## 16. 测试策略

### 16.1 单元测试

- 会话状态机的全部合法和非法转换
- 重连退避和随机抖动边界
- 设备 ID 幂等与冲突
- 通道快照替换和过期计算
- 环形缓冲覆盖与游标缺口
- Webhook 签名、重试分类和去重
- 敏感字段日志脱敏

### 16.2 适配器契约测试

建立 Fake Adapter，对三个真实适配器执行同一套契约：

- 初始化和清理可重复且安全
- 登录成功和失败映射一致
- 注销幂等
- 断线回调不阻塞
- 通道状态统一映射
- 原始错误码被保留

### 16.3 实机集成测试

每个品牌至少选择一个目标型号，执行：

- 正确和错误密码
- 地址不可达和端口错误
- 拔网线、交换机中断、NVR 重启
- 网络恢复后自动重连
- 多次手动重连和删除
- 混合模拟与数字通道
- 通道掉线和恢复
- Worker 强制退出后的恢复

### 16.4 性能与稳定性

- 使用 Fake Adapter 创建 1000 至 1200 个会话。
- 模拟 1000 台同时断线，观察队列、线程和重连分布。
- 开启不同轮询比例，验证全局并发限制。
- 72 小时稳定性测试，采集内存、线程、句柄和 SDK 资源。
- 使用真实设备或厂商模拟环境分批验证每个 Worker 的安全容量。

## 17. 风险

| 风险 | 影响 | 缓解 |
|---|---|---|
| .NET 6 已结束官方支持 | 安全和运行时缺陷不再常规修复 | 固定运行时版本、隔离部署、保留升级路径 |
| 厂商 SDK 非托管崩溃 | Worker 进程退出 | 品牌隔离、分片、Supervisor 重启 |
| SDK 最大登录数未知 | 无法单 Worker 达到容量 | 先压测，再调整 Worker 数量 |
| 原生调用无法取消 | 执行槽被慢设备占用 | 超时观察、有界队列、必要时重启 Worker |
| 无持久化 | 重启后全部连接和事件丢失 | instanceId 检测，由调用方重新提交 |
| Webhook 无持久队列 | 重启时通知丢失 | 明确交付语义为尽力而为 |
| 设备凭据驻留内存 | 进程内存泄露风险 | 最少复制、DPAPI 保护、日志脱敏、最小权限 |
| 不同固件通道语义不同 | 状态不一致 | 保留 vendorStatus，建立型号兼容矩阵 |

## 18. 可演进方向

当前版本不实现，但接口设计应允许未来增加：

- 升级到受支持的 .NET LTS
- 新品牌适配器
- 持久化事件或可靠消息队列
- 多实例协调和连接迁移
- SSE 或 WebSocket 实时事件流
- ONVIF 通用适配器
