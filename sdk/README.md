# Native SDK 目录

原生 SDK 统一使用以下层级：

```text
sdk/{Brand}/{OperatingSystem}/{Architecture}
```

当前仅支持 `x64`，操作系统目录固定为 `Windows` 或 `Linux`。三家品牌目录固定为
`Hikvision`、`Dahua` 和 `Uniview`。

这里只保留登录、注销、连接状态回调、保活、通道查询和通道抓图所需的运行库。
海康抓图接口 `NET_DVR_CaptureJPEGPicture_NEW` 会加载预览组件，因此纳入
`HCPreview.dll` / `libHCPreview.so`。播放解码库、演示程序、头文件、导入库、PDB、
x86 文件和 SDK 日志不纳入网关。

## 与构建/发布的关系

- `src/NvrGateway.NativeSdk/NvrGateway.NativeSdk.csproj` 是本目录的资源项目，只包含
  `Content` 项；`NvrGateway.Api` 通过 `ProjectReference` 引用它。
- 输出与发布目录中按原路径复制为 `sdk/{Brand}/{OperatingSystem}/{Architecture}`，
  只包含目标操作系统的库（由 `NativeSdkOs` 决定：`dotnet build` 取构建主机系统，
  `dotnet publish -r win-x64|linux-x64` 取目标 RID）。
- 运行时的解析顺序见 `NativeSdkLibraryResolver`：优先 `sdk/{Brand}/{OS}/{Arch}`，
  其次程序根目录、`runtimes/{rid}/native`、系统搜索路径。

## 海康运行库

Windows 与 Linux 均来自设备网络 SDK V6.1.11.5（Win64 / linux64，build 20251204）。
主库、`HCCore`、OpenSSL 与 `HCNetSDKCom` 组件必须保持同一版本；抓图组件
`HCPreview` 不能与其他版本的 `HCCore` 混用。

海康设备网络 SDK 要求组件目录名为 `HCNetSDKCom`，且必须与 `HCNetSDK.dll` /
`libhcnetsdk.so` 位于同一目录。仓库中直接使用厂商原名 `HCNetSDKCom`（不再叫 `Components`），
发布时原样保留，不做重命名：

```text
sdk/Hikvision/Windows/x64/HCNetSDKCom/
sdk/Hikvision/Linux/x64/HCNetSDKCom/
```

Windows 组件：`HCCoreDevCfg.dll`、`HCGeneralCfgMgr.dll`、`SystemTransform.dll`、
`HCPreview.dll`。Linux 组件：`libHCCoreDevCfg.so`、`libHCGeneralCfgMgr.so`、
`libSystemTransform.so`、`libHCPreview.so`。`HCPreview` 仅供抓图加载，网关仍不启动预览、
不接收视频码流。

## 大华运行库

Windows（`sdk/Dahua/Windows/x64`）使用大华设备网络 SDK C# Win64 版
V3.061.0000002.0.R.261102，只保留 `dhnetsdk.dll`。该版本实测单文件即可完成登录、
通道名称与设备状态查询，`avnetsdk.dll`、`dhconfigsdk.dll`、`Infra.dll`、`Json.dll`、
`NetFramework.dll`、`dhlog.dll` 等旧版伴随库已移除，不再需要随网关发布。

Linux（`sdk/Dahua/Linux/x64`）来自同批次 C# Linux64 版的 `libs/`，按厂商说明保留全部
6 个 `.so`：`libdhnetsdk.so`、`libdhconfigsdk.so`、`libavnetsdk.so`、`libStreamConvertor.so`、
`libcrypto.so`、`libssl.so`（主库内部通过 `dlopen` 加载其余库）。

## 宇视运行库

Linux（`sdk/Uniview/Linux/x64`）来自宇视网络设备 SDK V2.7.0.1（for Linux64）的 `lib/`，
只保留 `libNetDEVSDK.so` 及其加载必需的 22 个运行时库（含 `libNDPlayer.so` 的 11 个编解码/SDL
依赖），未纳入静态库 `.a`、`isf_face_detect.model` 等非必需文件。包内 `libmxml.so`、`libcurl.so`、
`libevent.so` 的文件名与 SONAME 不一致且无符号链接，运行时需把该目录加入 `LD_LIBRARY_PATH`，
由 `NativeSdkLibraryResolver` 在主库前预加载同目录库。详细清单见
`sdk/Uniview/Linux/x64/README.md`。

Windows（`sdk/Uniview/Windows/x64`）来自同批次 NETDEVSDK_Win64_V2.7.0.1，按 `NetDEVSDK.dll`
的导入依赖闭包保留 25 个 DLL（含 VC90 运行时 `msvcp90.dll`/`msvcr90.dll` 及 `libssl-3-x64.dll`/
`libcrypto-3-x64.dll`/`libcurl.dll`），未纳入 `NetDemo.exe`、MFC 运行库与硬件解码 DLL。
`libssl-3-x64.dll`/`libcrypto-3-x64.dll` 需要系统已安装 VC++ 2015-2022 运行库。
