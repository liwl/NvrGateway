# Dahua Linux x64 SDK

来自大华设备网络 SDK V3.061.0000002.0.R.261102（C# Linux64 版）的 `libs/`，按厂商说明保留全部
运行时库：

```text
libdhnetsdk.so      NetSDK 主库
libdhconfigsdk.so   配置 SDK
libavnetsdk.so      音视频库
libStreamConvertor.so
libcrypto.so        OpenSSL 依赖
libssl.so           OpenSSL 依赖
```

`libdhnetsdk.so` 内部通过 `dlopen` 加载 `libdhconfigsdk.so`、`libavnetsdk.so`、
`libStreamConvertor.so`、`libssl.so`、`libcrypto.so`，因此不做删减。
