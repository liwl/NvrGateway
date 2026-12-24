#!/usr/bin/env bash
# 一键刷新 deploy/app：dotnet publish -c Release -r linux-x64（框架依赖模式）。
# 用法：bash deploy/refresh-app.sh
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
OUT_DIR="${SCRIPT_DIR}/app"
PROJECT="${REPO_ROOT}/src/NvrGateway.Api/NvrGateway.Api.csproj"
SDK_DIR_HIK="sdk/Hikvision/Linux/x64"
SDK_DIR_DAHUA="sdk/Dahua/Linux/x64"
SDK_DIR_UNIVIEW="sdk/Uniview/Linux/x64"

rm -rf "${OUT_DIR}"
dotnet publish "${PROJECT}" -c Release -r linux-x64 --self-contained false -o "${OUT_DIR}" --nologo

# 镜像内不保留默认管理员口令：发布后清空 AdminPassword，运行时只由 NvrGateway__AdminPassword 注入。
sed -i -E 's/("AdminPassword"[[:space:]]*:[[:space:]]*)"[^"]*"/\1""/' "${OUT_DIR}/appsettings.json"
if ! grep -q '"AdminPassword"[[:space:]]*:[[:space:]]*""' "${OUT_DIR}/appsettings.json"; then
  echo "未能清空 ${OUT_DIR}/appsettings.json 中的 AdminPassword。" >&2
  exit 1
fi

# 原生 SDK 按仓库目录 sdk/{Brand}/{OS}/{Arch} 原样发布，HCNetSDKCom 保持厂商子目录名。
required=(
  "NvrGateway.Api.dll"
  "wwwroot/ui/index.html"
  "wwwroot/ui/app.js"
  "wwwroot/ui/style.css"
  "${SDK_DIR_HIK}/libhcnetsdk.so"
  "${SDK_DIR_HIK}/libHCCore.so"
  "${SDK_DIR_HIK}/libssl.so.3"
  "${SDK_DIR_HIK}/libcrypto.so.3"
  "${SDK_DIR_HIK}/HCNetSDKCom/libHCCoreDevCfg.so"
  "${SDK_DIR_HIK}/HCNetSDKCom/libHCGeneralCfgMgr.so"
  "${SDK_DIR_HIK}/HCNetSDKCom/libSystemTransform.so"
  "${SDK_DIR_DAHUA}/libdhnetsdk.so"
  "${SDK_DIR_DAHUA}/libdhconfigsdk.so"
  "${SDK_DIR_DAHUA}/libavnetsdk.so"
  "${SDK_DIR_DAHUA}/libStreamConvertor.so"
  "${SDK_DIR_DAHUA}/libcrypto.so"
  "${SDK_DIR_DAHUA}/libssl.so"
  "${SDK_DIR_UNIVIEW}/libNetDEVSDK.so"
  "${SDK_DIR_UNIVIEW}/libmxml.so"
  "${SDK_DIR_UNIVIEW}/libssl.so"
  "${SDK_DIR_UNIVIEW}/libcrypto.so"
  "${SDK_DIR_UNIVIEW}/libcurl.so"
  "${SDK_DIR_UNIVIEW}/libNetDiscovery.so"
  "${SDK_DIR_UNIVIEW}/libtunnel.so"
  "${SDK_DIR_UNIVIEW}/libpolarssl.so"
  "${SDK_DIR_UNIVIEW}/libevent.so"
  "${SDK_DIR_UNIVIEW}/libCloudSDK.so"
  "${SDK_DIR_UNIVIEW}/libNDPlayer.so"
  "${SDK_DIR_UNIVIEW}/libNDRM.so"
  "${SDK_DIR_UNIVIEW}/libNDVideomjpeg.so"
  "${SDK_DIR_UNIVIEW}/libG711.so"
  "${SDK_DIR_UNIVIEW}/libHW_H265dec_Linux64.so"
  "${SDK_DIR_UNIVIEW}/libSDL2.so"
  "${SDK_DIR_UNIVIEW}/libNDMP4.so"
  "${SDK_DIR_UNIVIEW}/libMP2.so"
  "${SDK_DIR_UNIVIEW}/libNDCodec.so"
  "${SDK_DIR_UNIVIEW}/libcyassl.so"
  "${SDK_DIR_UNIVIEW}/libNDRSA.so"
  "${SDK_DIR_UNIVIEW}/libFAAC.so"
  "${SDK_DIR_UNIVIEW}/libNDFace.so"
)
for file in "${required[@]}"; do
  if [[ ! -f "${OUT_DIR}/${file}" ]]; then
    echo "publish 产物缺少必需文件：${file}" >&2
    exit 1
  fi
done

# Linux 产物中不得出现任何 Windows 原生库或其它操作系统的 SDK 目录。
if find "${OUT_DIR}/sdk" -type f \( -iname "*.dll" -o -iname "*.exe" -o -iname "*.lib" \) | grep -q .; then
  echo "publish 产物 sdk/ 下意外包含 Windows 原生库：" >&2
  find "${OUT_DIR}/sdk" -type f \( -iname "*.dll" -o -iname "*.exe" -o -iname "*.lib" \) >&2
  exit 1
fi
if find "${OUT_DIR}/sdk" -type d -name "Windows" | grep -q .; then
  echo "publish 产物意外包含 sdk/*/Windows 目录。" >&2
  exit 1
fi
if find "${OUT_DIR}" -mindepth 1 -iname "*.exe" | grep -q .; then
  echo "publish 产物意外包含 Windows 可执行文件。" >&2
  exit 1
fi

echo "deploy/app 已刷新：$(du -sh "${OUT_DIR}" | cut -f1)（Linux x64 框架依赖产物）"
