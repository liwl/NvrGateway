# NvrGateway

多品牌 NVR 长连接网关，.NET 6，支持 Windows x64 与 Linux x64。通过 HTTP JSON 动态创建临时连接，将海康、大华、宇视设备映射为统一模型，并提供通道查询、通道抓图、事件与设备配置能力。

## 特性

- 内存会话，无数据库、无静态设备清单；服务重启后需重新提交设备
- 异步登录、健康检查、自动重连与手动重连
- 通道查询与手动/定时刷新（定时刷新默认关闭）
- 基于已有会话的通道抓图：默认返回主码流 JPEG，也可按 JSON 返回 Base64
- 内存事件环形缓冲与异步 Webhook（HMAC-SHA256 签名）
- 基于已有会话的设备配置：设置通道名称、设备校时、配置通道录像计划
- 海康 HCNetSDK / 大华 NetSDK / 宇视 NetDEVSDK 适配器，Windows DLL 与 Linux SO 按系统动态加载
- 同源托管的中文 Web 管理界面（`/ui`）、图形验证码登录、通道抓图预览与设备配置面板
- Serilog 控制台与按天滚动日志文件（默认 `logs/nvrgateway-.log`）

## 构建与运行

~~~powershell
dotnet build NvrGateway.sln -c Debug
dotnet src\NvrGateway.Api\bin\Debug\net6.0\NvrGateway.Api.dll --urls http://127.0.0.1:5080
~~~

`global.json` 固定使用 .NET 6 SDK（要求 6.0.100 及以上，允许 6.0 内更高 feature band）。

Linux 发布：

~~~bash
dotnet publish src/NvrGateway.Api/NvrGateway.Api.csproj -c Release -r linux-x64 --self-contained false
export LD_LIBRARY_PATH="$PWD/sdk/Hikvision/Linux/x64:$PWD/sdk/Hikvision/Linux/x64/HCNetSDKCom:$PWD/sdk/Dahua/Linux/x64:$PWD/sdk/Uniview/Linux/x64:${LD_LIBRARY_PATH:-}"
dotnet NvrGateway.Api.dll --urls http://127.0.0.1:5080
~~~

健康检查：`GET /health/live`、`GET /health/ready`。

## 原生 SDK

原生库按 `sdk/{Brand}/{OperatingSystem}/{Architecture}` 存放，构建与发布时保留目录层级，由 `src/NvrGateway.NativeSdk` 统一打包，`NvrGateway.Api` 通过传入 `NativeSdkOs` 的 `ProjectReference` 引用。

`NativeSdkLibraryResolver` 的解析顺序：标准 `sdk/...` 目录 → 程序根目录 → `runtimes/{rid}/native` → 系统库路径；加载主库前会预加载同目录依赖库。缺少某品牌 SDK 时仅该品牌登录返回 `VENDOR_SDK_UNAVAILABLE`，不影响 HTTP 服务与其他品牌。

## API

`POST /api/v1/connections` 返回 `202 Accepted`，表示连接任务已入队；随后用 `GET /api/v1/connections/{deviceId}` 查询状态：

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
  "channelPolling": { "enabled": false, "intervalSeconds": 60, "staleAfterSeconds": 120 }
}
~~~

| 方法 | 路径 | 用途 |
|---|---|---|
| GET | /api/v1/runtime | 当前实例与容量 |
| POST / GET | /api/v1/connections | 创建连接 / 查询全部活动连接 |
| GET / DELETE | /api/v1/connections/{deviceId} | 查询状态 / 注销删除 |
| POST | /api/v1/connections/{deviceId}/reconnect | 立即重连 |
| GET | /api/v1/connections/{deviceId}/channels | 查询缓存通道 |
| POST | /api/v1/connections/{deviceId}/channels/refresh | 刷新通道 |
| PUT | /api/v1/connections/{deviceId}/channel-polling | 修改轮询 |
| PUT | /api/v1/connections/{deviceId}/channels/{channelNo}/name | 设置通道名称 |
| POST | /api/v1/connections/{deviceId}/time/adjust | 设备校时 |
| PUT | /api/v1/connections/{deviceId}/channels/{channelNo}/record-schedule | 配置录像计划 |
| POST | /api/v1/connections/{deviceId}/channels/{channelNo}/snapshot | 抓取通道 JPEG 静图 |
| GET | /api/v1/events | 查询内存事件 |
| GET / POST | /api/v1/auth/captcha、/api/v1/auth/login | 验证码与会话登录 |
| POST / GET | /api/v1/auth/logout、/api/v1/auth/session | 登出与会话信息 |

设备配置写操作复用 `Online` 会话，沿用 `/api/v1/*` 鉴权，统一返回 `ApiError` 错误结构。录像计划 `days` 固定 7 项（下标 0 为周日），时间格式 `HH:MM`（结束允许 `24:00`），每天最多 8 段且不得重叠；`recordEnabled=false` 关闭录像并忽略 `days`。

通道抓图同样复用 `Online` 会话与设备串行闸门，超时由 `SnapshotTimeoutSeconds` 控制（默认 20 秒）。成功时默认返回 `image/jpeg`；请求 `Accept: application/json` 或 `?format=json` 时返回含 `imageBase64` 的 JSON。抓图结果不落盘、不写入会话缓存。

## Web 管理界面

入口 `http://127.0.0.1:5080/ui`，由 API 进程同源托管，随 `dotnet publish` 输出，无需独立前端。登录需先取图形验证码（`GET /api/v1/auth/captcha` 返回 SVG 与 `X-Nvr-Captcha-Id`），再提交 `captchaId`、`captchaCode` 与账号密码换取仅存于页面内存的短期 Bearer 令牌。

推荐通过环境变量注入管理员密码，不要写入 `appsettings.json`：

~~~powershell
$env:NvrGateway__AdminUsername = "admin"
$env:NvrGateway__AdminPassword = "change-me"
dotnet src\NvrGateway.Api\bin\Debug\net6.0\NvrGateway.Api.dll --urls http://127.0.0.1:5080
~~~

未配置 `NvrGateway:AdminPassword` 时登录端点返回 `503 AUTH_LOGIN_DISABLED`。配置 `NvrGateway:ApiKey` 后，`/api/v1/*` 接受 `X-Api-Key` 或有效会话令牌。界面不向浏览器存储保存设备清单、密码或令牌。

## 容器部署

`deploy/` 提供 Linux x64（`linux/amd64`）部署包，基于 `aspnet:6.0-bookworm-slim`（glibc），框架依赖模式，非 root 运行，默认仅监听 `127.0.0.1:5080`：

~~~bash
bash deploy/refresh-app.sh          # 生成 deploy/app 发布产物
cd deploy && cp .env.example .env   # 至少设置 NvrGateway__AdminPassword
chmod 600 .env
docker compose build && docker compose up -d
~~~

服务无持久化，不配置数据卷；日志写入容器内 `/app/logs/nvrgateway-.log`，需要保留时挂载该目录。健康检查使用 `/health/live`（Dockerfile）与 `/health/ready`（compose）。

## Simulator

`appsettings.json` 中 `NvrGateway:SimulatorEnabled` 默认 `false`，可设为 `true` 或用环境变量覆盖。启用后不加载厂商 SDK、不连接真实设备，用于验证上层流程：密码为 `invalid`/`bad` 模拟认证失败，host 含 `offline`/`unreachable` 模拟不可达，含 `partial` 时第二通道返回 NoVideo，含 `snapfail` 时抓图失败，其余返回 4 个在线通道。

## 安全与无持久化

- 密码不写入文件、数据库或响应；重连密码用随机进程密钥 AES-GCM 保存在内存；管理员密码同等脱敏
- 每次启动生成新的 `instanceId`，连接参数、通道缓存、事件与 Webhook 重试仅存于本次进程
- API 日志不得开启请求正文记录；默认只监听回环地址，对外开放前需配置 HTTPS、API Key 与网络访问控制

详细需求、设计和任务见 `requirements.md`、`design.md` 和 `tasks.md`。
