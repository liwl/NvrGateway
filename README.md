# NvrGateway

多品牌 NVR 长连接服务，目标框架为 .NET 6，支持 Windows x64 和 Linux x64。

当前已实现：

- HTTP JSON 动态创建临时连接
- 内存会话，不使用数据库或静态设备清单
- 异步登录、健康检查和自动重连
- 手动及定时通道刷新，定时刷新默认关闭
- 内存事件环形缓冲
- 异步 Webhook 和 HMAC-SHA256 签名
- API Key 可选保护
- 海康、大华、宇视统一外部模型
- 海康 HCNetSDK、大华 NetSDK、宇视 NetDEVSDK 的真实登录、注销、回调和通道查询适配器
- Windows DLL / Linux SO 的跨平台动态加载

当前默认启用 Simulator，它不会加载厂商 SDK，也不会连接真实 NVR。连接真实设备前请将
`NvrGateway:SimulatorEnabled` 改为 `false`。

## 构建

~~~powershell
dotnet build NvrGateway.sln -c Debug
~~~

项目通过 global.json 固定使用已安装的 .NET 6 SDK。

Linux 发布：

~~~bash
dotnet publish src/NvrGateway.Api/NvrGateway.Api.csproj -c Release -r linux-x64 --self-contained false
~~~

## 原生 SDK 目录

Windows x64 SDK 已位于以下目录，构建时会自动复制到输出目录：

~~~text
sdk/Hikvision/Windows/x64
sdk/Dahua/Windows/x64
sdk/Uniview/Windows/x64
~~~

仓库当前包含海康 Linux x64 SDK：

~~~text
sdk/Hikvision/Linux/x64
~~~

大华、宇视 Linux SDK 需要从厂商取得对应版本，并分别放入：

~~~text
sdk/Dahua/Linux/x64
sdk/Uniview/Linux/x64
~~~

Linux 上厂商主库的依赖通常也必须处于动态链接器搜索路径。进入发布目录后可这样启动：

~~~bash
export LD_LIBRARY_PATH="$PWD:$PWD/HCNetSDKCom:${LD_LIBRARY_PATH:-}"
dotnet NvrGateway.Api.dll --urls http://127.0.0.1:5080
~~~

程序会按当前系统解析 `HCNetSDK.dll/libhcnetsdk.so`、
`dhnetsdk.dll/libdhnetsdk.so` 和 `NetDEVSDK.dll/libNetDEVSDK.so`。缺少某一家 SDK 时，
该品牌登录会返回 `VENDOR_SDK_UNAVAILABLE`，不会影响 HTTP 服务或其他品牌。

## 运行

~~~powershell
dotnet src\NvrGateway.Api\bin\x64\Debug\net6.0\NvrGateway.Api.dll --urls http://127.0.0.1:5080
~~~

健康检查：

~~~text
GET http://127.0.0.1:5080/health/live
GET http://127.0.0.1:5080/health/ready
~~~

## 创建临时连接

~~~http
POST http://127.0.0.1:5080/api/v1/connections
Content-Type: application/json

{
  "deviceId": "building-a-nvr-001",
  "brand": "Hikvision",
  "host": "192.168.10.21",
  "port": 8000,
  "username": "admin",
  "password": "request-only-secret",
  "channelPolling": {
    "enabled": false,
    "intervalSeconds": 60,
    "staleAfterSeconds": 120
  }
}
~~~

POST 返回 202 Accepted，只表示连接任务已进入队列。随后查询：

~~~text
GET /api/v1/connections/building-a-nvr-001
~~~

## 常用接口

| 方法 | 路径 | 用途 |
|---|---|---|
| GET | /api/v1/runtime | 当前实例和容量 |
| POST | /api/v1/connections | 创建临时连接 |
| GET | /api/v1/connections | 查询全部活动连接 |
| GET | /api/v1/connections/{deviceId} | 查询连接状态 |
| DELETE | /api/v1/connections/{deviceId} | 注销并删除 |
| POST | /api/v1/connections/{deviceId}/reconnect | 立即重连 |
| GET | /api/v1/connections/{deviceId}/channels | 查询缓存通道 |
| POST | /api/v1/connections/{deviceId}/channels/refresh | 刷新通道 |
| PUT | /api/v1/connections/{deviceId}/channel-polling | 修改轮询 |
| GET | /api/v1/events | 查询内存事件 |

## Simulator 行为

模拟器用于在没有厂商 SDK 和真实设备时验证上层流程：

- 密码为 invalid 或 bad：模拟认证失败。
- host 包含 offline 或 unreachable：模拟设备不可达。
- host 包含 partial：第二个通道返回 NoVideo。
- 其他输入：模拟登录成功并返回 4 个在线通道。

## 无持久化语义

- 服务启动时连接数量为 0。
- 所有设备参数只来自 HTTP 请求。
- 连接参数、通道缓存、事件和 Webhook 重试只存在于本次进程内。
- 每次启动生成新的 instanceId。
- 服务重启后，调用方必须重新提交全部目标设备。

## 安全说明

- 密码不会写入文件、数据库或响应。
- 运行期重连密码使用随机进程密钥和 AES-GCM 保存在内存。
- API 日志不得开启请求正文记录。
- 配置 NvrGateway:ApiKey 后，所有 /api 请求必须携带 X-Api-Key。
- 默认只应监听回环地址；开放到网络前需配置 HTTPS、API Key 和网络访问控制。

## 后续验证

1. 使用三家真实 NVR 验证不同固件的登录、回调和通道状态语义。
2. 增加自动化契约测试、OpenAPI 和 1000 会话压力测试。
3. 如需隔离原生 SDK 崩溃，再增加独立 Worker、IPC 和进程监督。

详细需求、设计和任务分别见 requirements.md、design.md 和 tasks.md。
