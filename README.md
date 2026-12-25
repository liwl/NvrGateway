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
- 基于已有连接会话的设备配置接口：设置通道名称、设备校时、配置通道录像计划
- Serilog 控制台与按天滚动日志文件（默认 `logs/nvrgateway-.log`）
- 同源托管的中文 Web 管理界面（入口 `/ui`）、内存会话登录与连接详情内设备配置面板

`appsettings.json` 中 `NvrGateway:SimulatorEnabled` 当前为 `false`；需要无真实设备联调时改为
`true` 或通过环境变量覆盖。启用 Simulator 时它不会加载厂商 SDK，也不会连接真实 NVR。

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

原生 SDK 统一按以下层级存放在仓库中，构建和发布时按原目录结构复制，不做打平或重命名：

~~~text
sdk/{Brand}/{OperatingSystem}/{Architecture}
~~~

Windows x64 SDK 已位于以下目录：

~~~text
sdk/Hikvision/Windows/x64
sdk/Dahua/Windows/x64
sdk/Uniview/Windows/x64
~~~

仓库当前包含海康、大华与宇视 Linux x64 SDK：

~~~text
sdk/Hikvision/Linux/x64
sdk/Dahua/Linux/x64
sdk/Uniview/Linux/x64
~~~

打包由资源项目 `src/NvrGateway.NativeSdk/NvrGateway.NativeSdk.csproj` 统一负责，
`NvrGateway.Api` 通过 `ProjectReference` 引用它（并传入 `NativeSdkOs`）。该项目把
`sdk/**` 中所有平台的库都以 `Content` 项列入（在解决方案资源管理器中 Windows 与 Linux
目录都可见，说明文档以 `None` 展示），`Link=TargetPath=sdk/...` 保留原目录层级；
复制由 `NativeSdkOs` 决定：`dotnet build` 按构建主机系统选择，`dotnet publish -r win-x64|linux-x64`
按目标 RID 选择，只有目标操作系统的目录设置 `CopyToOutputDirectory/CopyToPublishDirectory=PreserveNewest`。
例如发布后的目录结构为：

~~~text
sdk/Hikvision/Windows/x64/HCNetSDK.dll
sdk/Hikvision/Windows/x64/HCNetSDKCom/*.dll
sdk/Hikvision/Linux/x64/libhcnetsdk.so
sdk/Hikvision/Linux/x64/HCNetSDKCom/*.so
sdk/Dahua/Windows/x64/dhnetsdk.dll
sdk/Dahua/Linux/x64/libdhnetsdk.so
~~~

海康设备网络 SDK 自身要求组件目录名为 `HCNetSDKCom` 且与主库同级，仓库中即使用该名称，
因此无需再做目录改名。程序运行时的解析顺序（`NativeSdkLibraryResolver`）：

1. `sdk/{Brand}/{OperatingSystem}/{Architecture}`（标准发布位置）
2. 程序根目录（兼容手动扁平拷贝）
3. `runtimes/{rid}/native`（兼容 NuGet 原生资源约定）
4. 系统库搜索路径 / `LD_LIBRARY_PATH`

加载主库前会先预加载同一 SDK 目录内的其他原生库，让隐式依赖（`HCCore`、`OpenSSL` 等）
绑定到随仓库发布的版本。Linux 上动态链接器还需要能找到这些库，进入发布目录后可这样启动：

~~~bash
export LD_LIBRARY_PATH="$PWD/sdk/Hikvision/Linux/x64:$PWD/sdk/Hikvision/Linux/x64/HCNetSDKCom:$PWD/sdk/Dahua/Linux/x64:$PWD/sdk/Uniview/Linux/x64:${LD_LIBRARY_PATH:-}"
dotnet NvrGateway.Api.dll --urls http://127.0.0.1:5080
~~~

程序会按当前系统解析 `HCNetSDK.dll/libhcnetsdk.so`、
`dhnetsdk.dll/libdhnetsdk.so` 和 `NetDEVSDK.dll/libNetDEVSDK.so`。缺少某一家 SDK 时，
该品牌登录会返回 `VENDOR_SDK_UNAVAILABLE`，不会影响 HTTP 服务或其他品牌。

## 运行

~~~powershell
dotnet src\NvrGateway.Api\bin\Debug\net6.0\NvrGateway.Api.dll --urls http://127.0.0.1:5080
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
| PUT | /api/v1/connections/{deviceId}/channels/{channelNo}/name | 设置通道名称 |
| POST | /api/v1/connections/{deviceId}/time/adjust | 设备校时 |
| PUT | /api/v1/connections/{deviceId}/channels/{channelNo}/record-schedule | 配置通道录像计划 |
| GET | /api/v1/events | 查询内存事件 |
| GET | /api/v1/auth/captcha | 获取服务端图形验证码 |
| POST | /api/v1/auth/login | 携带验证码登录并换取短期内存会话令牌 |
| POST | /api/v1/auth/logout | 使当前会话令牌失效 |
| GET | /api/v1/auth/session | 查询当前令牌信息 |

## 设备配置接口

设备配置写操作直接复用已有连接会话，要求连接处于 `Online` 状态，并沿用 `/api/v1/*` 鉴权。三类接口均使用项目统一 `ApiError` 错误结构：

~~~http
PUT /api/v1/connections/{deviceId}/channels/{channelNo}/name
Content-Type: application/json

{ "name": "正门通道" }
~~~

~~~http
POST /api/v1/connections/{deviceId}/time/adjust
~~~

~~~http
PUT /api/v1/connections/{deviceId}/channels/{channelNo}/record-schedule
Content-Type: application/json

{
  "recordEnabled": true,
  "days": [
    { "allDay": true, "segments": [] },
    { "allDay": false, "segments": [ { "start": "08:00", "end": "12:00" }, { "start": "13:00", "end": "18:00" } ] },
    { "allDay": false, "segments": [] },
    { "allDay": false, "segments": [] },
    { "allDay": false, "segments": [] },
    { "allDay": false, "segments": [] },
    { "allDay": true, "segments": [] }
  ]
}
~~~

- `days` 固定 7 项，下标 0 为周日、1 至 6 为周一至周六；`allDay=true` 时忽略该日分段；`recordEnabled=false` 关闭录像并忽略 `days`。
- 时间格式 `HH:MM`，结束允许 `24:00`；同一天最多 8 段且不得重叠。
- 配置写入成功/失败通过日志库写入控制台与文件；默认日志文件为 `logs/nvrgateway-.log`（按天滚动、保留 14 天），可在 `appsettings.json` 的 `Serilog` 节点调整。

## Web 管理界面

界面由 API 进程同源托管，入口为 `http://127.0.0.1:5080/ui`，随 `dotnet publish` 一起输出，无需独立前端服务或构建步骤。`GET /` 仍返回原有 JSON 服务信息。

启用会话登录（推荐通过环境变量注入密码，不要写入 `appsettings.json`）：

~~~powershell
$env:NvrGateway__AdminUsername = "admin"
$env:NvrGateway__AdminPassword = "change-me"
dotnet src\NvrGateway.Api\bin\Debug\net6.0\NvrGateway.Api.dll --urls http://127.0.0.1:5080
~~~

- 登录需先通过服务端图形验证码：`GET /api/v1/auth/captcha` 返回 SVG 图片与 `X-Nvr-Captcha-Id` 挑战标识，登录时把 `captchaId` 与 `captchaCode` 连同账号密码一起提交；验证码 2 分钟过期、无论成功失败均一次性消费，界面可点击图片或「换一张」刷新。
- 浏览器用管理员账号登录，换取仅存于页面内存的短期令牌（`Authorization: Bearer`），不接触 `X-Api-Key`；刷新页面或进程重启后需重新登录。
- 同时配置 `NvrGateway:ApiKey` 时，`/api/v1/*` 接受有效 `X-Api-Key` 或有效会话令牌；验证码与登录端点仍可访问以便换取令牌。
- 未配置 `NvrGateway:AdminPassword` 时登录端点返回 `503 AUTH_LOGIN_DISABLED`，界面会提示未启用登录。
- 界面不保存设备清单、密码或令牌到 localStorage/sessionStorage/Cookie；重启后必须重新提交设备。
- 选中一台 `Online` 连接后，可在连接详情页「设备配置」面板中设置通道名称、执行校时和配置录像计划；非在线连接禁用写入按钮。

## 容器部署（Docker）

`deploy/` 提供 Linux x64（`linux/amd64`）容器部署包：

~~~text
deploy/
  app/                 dotnet publish -c Release -r linux-x64 的真实产物（脚本生成）
  Dockerfile           glibc 运行镜像，仅 linux/amd64
  docker-compose.yml   单服务编排
  .env.example         环境变量模板
  .dockerignore
  .gitignore          忽略 .env 与 app/
  refresh-app.sh      一键重建 deploy/app
~~~

镜像基于 `mcr.microsoft.com/dotnet/aspnet:6.0-bookworm-slim`（glibc，禁止 Alpine/musl），
框架依赖模式运行；`deploy/app` 约 225 MB，包含 `wwwroot/ui` 和按仓库目录发布的
`sdk/Hikvision/Linux/x64/`、`sdk/Dahua/Linux/x64/`、`sdk/Uniview/Linux/x64/`，不包含任何
Windows 原生 DLL。容器内设置：

- `ASPNETCORE_URLS=http://0.0.0.0:5080`
- `LD_LIBRARY_PATH=/app/sdk/Hikvision/Linux/x64:/app/sdk/Hikvision/Linux/x64/HCNetSDKCom:/app/sdk/Dahua/Linux/x64:/app/sdk/Uniview/Linux/x64`
- 使用非 root 账号运行（uid/gid `10001`）
- 健康检查使用程序内置的 `--healthcheck <url>` 模式（只复用 .NET 运行时，不额外安装 curl/wget）
- 不配置数据卷：服务无持久化，重启后会话、连接、事件全部清空，需重新提交设备；
  日志文件默认写入容器内 `/app/logs/nvrgateway-.log`，如需保留可挂载 `/app/logs` 目录。

### 准备与启动

~~~bash
# 1. 生成/刷新发布产物（代码或原生库变化后重新执行）
bash deploy/refresh-app.sh

# 2. 准备环境变量（.env 不进入镜像，也不要提交）
cd deploy
cp .env.example .env
chmod 600 .env
# 编辑 .env，至少设置强密码：NvrGateway__AdminPassword=...

# 3. 构建并启动
docker compose build
docker compose up -d
docker compose ps
docker compose logs -f nvr-gateway
~~~

- `deploy/refresh-app.sh` 在发布后会把 `deploy/app/appsettings.json` 的 `AdminPassword` 置空，
  镜像内不含默认口令；compose 通过 `${NvrGateway__AdminPassword:?...}` 强制要求从 `.env`
  注入。未配置管理员密码时登录端点返回 `503 AUTH_LOGIN_DISABLED`。
- 默认端口映射为 `127.0.0.1:5080:5080`，仅对本机开放；如需局域网访问，先配置 TLS
  反向代理和 `NvrGateway__ApiKey`，再调整端口绑定。
- 配置项：`NvrGateway__AdminUsername`（默认 `admin`）、`NvrGateway__AdminPassword`（必填）、
  `NvrGateway__ApiKey`（可选，设置后 `/api/v1/*` 需要 `X-Api-Key` 或会话令牌）；
  `NvrGateway__SimulatorEnabled` 在 compose 中固定为 `false`，其他 `NvrGateway__*` 配置可
  按需加入 `environment` 或 `.env`。
- 健康检查使用 `/health/live`（Dockerfile）与 `/health/ready`（compose）。

### 在 Docker 主机上验收（容器外 curl）

~~~bash
curl -fsS http://127.0.0.1:5080/health/live
# 期望：{"status":"Healthy","instanceId":"..."}
curl -fsS http://127.0.0.1:5080/health/ready
# 期望：{"status":"Ready","instanceId":"...","simulator":false}
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1:5080/ui
# 期望：200
curl -s -o /dev/null -w '%{http_code}\n' http://127.0.0.1:5080/api/v1/auth/captcha
# 期望：200
docker compose exec nvr-gateway dotnet /app/NvrGateway.Api.dll --healthcheck http://127.0.0.1:5080/health/live; echo "exit=$?"
# 期望：exit=0
docker compose exec nvr-gateway id
# 期望：uid=10001(nvrgateway) gid=10001(nvrgateway)
docker compose ps
# 期望：STATUS 为 Up ... (healthy)
~~~

模拟器 API 冒烟（不依赖真实 NVR；需先停掉 compose 服务释放 5080，且未设置 `ApiKey`）：

~~~bash
cd deploy
docker compose down
docker run --rm -d --name nvr-gateway-smoke --env-file .env \
  -e NvrGateway__SimulatorEnabled=true -p 127.0.0.1:5080:5080 nvr-gateway:6.0-linux-amd64
sleep 3
curl -fsS -X POST http://127.0.0.1:5080/api/v1/connections \
  -H 'Content-Type: application/json' \
  -d '{"deviceId":"smoke-1","brand":"Hikvision","host":"simulated","port":8000,"username":"admin","password":"x"}'
# 期望：202 Accepted，status 为 Accepted
sleep 2
curl -fsS http://127.0.0.1:5080/api/v1/connections/smoke-1
# 期望：status 为 Online，lastError 为 null
docker stop nvr-gateway-smoke
docker compose up -d
~~~

真实设备验收：浏览器打开 `http://127.0.0.1:5080/ui`，用 `.env` 中的管理员账号和验证码登录，
提交设备后确认状态为 Online；海康设备可刷新通道并看到通道名称。

### 宇视 SDK 版本与运行库

`sdk/Uniview/Windows/x64` 与 `sdk/Uniview/Linux/x64` 都来自宇视网络设备 SDK
**V2.7.0.1**（Windows64 版与 Linux64 版同批次）。

Linux 目录保留 `libNetDEVSDK.so` 及其加载必需的 22 个运行时库（`libmxml.so`、`libssl.so`、
`libcrypto.so`、`libcurl.so`、`libNetDiscovery.so`、`libtunnel.so`、`libpolarssl.so`、
`libevent.so`、`libCloudSDK.so`、`libNDPlayer.so`、`libNDRM.so` 及 `libNDPlayer` 依赖的
11 个编解码/SDL 库），未纳入 `libcrypto.a`、`libssl.a`、`isf_face_detect.model` 等非必需文件。
包内 `libmxml.so`、`libcurl.so`、`libevent.so` 的文件名与 SONAME（`libmxml.so.1`、
`libcurl.so.4`、`libevent-2.0.so.5`）不一致且没有符号链接，因此必须把该目录加入
`LD_LIBRARY_PATH`，由 `NativeSdkLibraryResolver` 在主库前预加载同目录库。

Windows 目录保留 `NetDEVSDK.dll` 及其导入依赖闭包共 25 个 DLL（`NDRM_Module.dll`、
`NDPlayer.dll`、`NDRtmp.dll`、`mxml1.dll`、`libcurl.dll`、`libssl-3-x64.dll`、
`libcrypto-3-x64.dll`、`libtunnel.dll`、`pthreadVC2.dll`、`NetDEVDiscovery.dll`、
`NetCloudSDK.dll`、`RSA.dll`、`NDRSA.dll`、`NDAO.dll`、`NDFace.dll`、`dsp_audio_aac.dll`、
`avutil_audio_aac.dll`、`dsp_audio_aac_enc.dll`、`dsp_audio_g711.dll`、
`dsp_video_h264_1.dll`、`fisheye_rectify.dll`、`libwinpthread-1.dll`、`msvcp90.dll`、
`msvcr90.dll`，另附 `Microsoft.VC90.CRT.manifest`），未纳入 `NetDemo.exe`、MFC 运行库、
硬件解码 DLL、`intel_gpu_dec.dll` 等播放相关文件。`libcrypto-3-x64.dll` / `libssl-3-x64.dll`
依赖系统已安装的 VC++ 2015-2022 运行库（`VCRUNTIME140.dll` 与 UCRT），.NET 6 运行环境通常已具备。
真实设备加载验证：Windows 下新库能完成 `NETDEV_Init` 并进入登录流程（对不可达地址返回
`UNIVIEW_114` 而不是 `VENDOR_SDK_UNAVAILABLE`）。设备若使用 `LiteAPI`/`ONVIF` 等其他接入方式
不在本网关范围。

### 大华 SDK 版本与通道状态语义

`sdk/Dahua/Windows/x64` 与 `sdk/Dahua/Linux/x64` 使用大华设备网络 SDK
V3.061.0000002.0.R.261102（Windows C# 版 / Linux64 C# 版同批次）。Windows 目录中只保留
`dhnetsdk.dll` 一个文件即可自包含运行（实测移除 `avnetsdk.dll`、`dhconfigsdk.dll`、
`Infra.dll`、`Json.dll`、`NetFramework.dll` 等旧库后登录与通道查询仍正常）；Linux 目录按
厂商说明保留 `libs/` 全部 6 个 `.so`（`libdhnetsdk.so`、`libdhconfigsdk.so`、`libavnetsdk.so`、
`libStreamConvertor.so`、`libcrypto.so`、`libssl.so`），因为主库内部通过 `dlopen` 动态加载。
容器与非容器启动时 `LD_LIBRARY_PATH` 需包含 `sdk/Dahua/Linux/x64`。

大华通道刷新分两步：

1. `CLIENT_QueryChannelName` 按通道读取名称（每通道 32 字节，UTF-8 失败回退 GBK）。
2. `CLIENT_QueryDevInfo(0x0E / NET_QUERY_GET_CAMERA_STATE)` 读取每通道连接状态：
   `2 CONNECTED → online=true / Normal / DAHUA_CONNECTED`、`1 CONNECTING → DAHUA_CONNECTING`、
   `3 UNCONNECT → Offline / DAHUA_UNCONNECT`、`4 EMPTY → DAHUA_EMPTY`、
   `5 DISABLE → Disabled / DAHUA_DISABLE`、其它为 `online=null / Unknown / DAHUA_CHANNEL_STATE_UNKNOWN`。

部分固件（例如单通道 IPC，`devType=20`）不支持按通道状态查询：`QueryDevInfo(0x0E)` 返回
`0x8000004F NET_UNSUPPORTED`，`CLIENT_QueryDevState(0x3A)` 返回 `0x80000007 NET_ILLEGAL_PARAM`。
此时网关对 `channelCount == 1` 的设备降级为 `CLIENT_QueryDevState(0x35 NET_DEVSTATE_ONLINE)`
判断设备在线：在线映射 `online=true / Normal / DAHUA_DEVICE_ONLINE`，离线映射
`online=false / Offline / DAHUA_DEVICE_OFFLINE`。多通道设备若不支持 `0x0E` 仍返回 Unknown，
不按设备在线状态猜测单个通道。

### 非 root 与只读根文件系统

镜像默认以非 root 用户运行，`/app` 归该用户所有，`/tmp` 可写。`read_only: true` 默认
未开启，因为原生 SDK 在只读根文件系统下是否需要可写临时目录尚未在容器内验证；如需启用，
先在 Docker 主机验证：

~~~bash
cd deploy
docker run --rm --read-only --tmpfs /tmp --env-file .env \
  -e NvrGateway__SimulatorEnabled=true -p 127.0.0.1:5080:5080 nvr-gateway:6.0-linux-amd64
~~~

确认容器健康且模拟器冒烟通过后，再在 `docker-compose.yml` 中增加 `read_only: true` 与
`tmpfs: [/tmp]`。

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
- 配置 NvrGateway:ApiKey 后，所有 /api 请求必须携带 X-Api-Key 或有效的 Bearer 会话令牌。
- 管理员密码与设备密码适用同等脱敏规则，不得写入日志、响应或浏览器存储。
- 默认只应监听回环地址；开放到网络前需配置 HTTPS、API Key 和网络访问控制。

## 后续验证

1. 使用三家真实 NVR 验证不同固件的登录、回调和通道状态语义。
2. 增加自动化契约测试、OpenAPI 和 1000 会话压力测试。
3. 如需隔离原生 SDK 崩溃，再增加独立 Worker、IPC 和进程监督。

详细需求、设计和任务分别见 requirements.md、design.md 和 tasks.md。
