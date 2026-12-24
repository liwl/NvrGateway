# Uniview Linux x64 SDK

来自宇视网络设备 SDK V2.7.0.1（for Linux64）的 `lib/`，只保留 `libNetDEVSDK.so` 及其
加载必需的运行时库（其余播放相关文件、静态库 `.a`、`isf_face_detect.model`、`libcurl.a` 等未纳入）。

`libNetDEVSDK.so` 的 `DT_NEEDED` 直接依赖：

```text
libmxml.so.1     -> libmxml.so
libssl.so
libcrypto.so
libcurl.so.4     -> libcurl.so
libNetDiscovery.so
libtunnel.so
libpolarssl.so
libevent-2.0.so.5 -> libevent.so
libCloudSDK.so
libNDPlayer.so
libNDRM.so
```

其中 `libNDPlayer.so` 进一步依赖 `libNDVideomjpeg.so`、`libG711.so`、
`libHW_H265dec_Linux64.so`、`libSDL2.so`、`libNDMP4.so`、`libMP2.so`、`libNDCodec.so`、
`libcyassl.so`、`libNDRSA.so`、`libFAAC.so`、`libNDFace.so`；`libCloudSDK.so` 依赖
`libpolarssl.so`；`libcurl.so` 依赖 `libssl.so`、`libcrypto.so`。

注意：包内 `libmxml.so`、`libcurl.so`、`libevent.so` 的文件名与 SONAME 不一致
（SONAME 分别为 `libmxml.so.1`、`libcurl.so.4`、`libevent-2.0.so.5`），没有附带符号链接。
运行前必须把本目录加入 `LD_LIBRARY_PATH`，由 `NativeSdkLibraryResolver` 在同目录主库加载前
预加载这些库，动态链接器才能按 SONAME 复用已加载的库。
