# Native SDK 目录

原生 SDK 统一使用以下层级：

```text
sdk/{Brand}/{OperatingSystem}/{Architecture}
```

当前仅支持 `x64`，操作系统目录固定为 `Windows` 或 `Linux`。三家品牌目录固定为
`Hikvision`、`Dahua` 和 `Uniview`。

这里只保留登录、注销、连接状态回调、保活和通道查询所需的运行库。播放库、解码器、
演示程序、头文件、导入库、PDB、x86 文件和 SDK 日志不纳入网关。

海康源码目录中的 `Components` 只保留配置查询可能动态加载的组件；构建时仍会输出为厂商
要求的 `HCNetSDKCom` 目录。
