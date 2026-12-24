#!/usr/bin/env bash
# 一键刷新 deploy/app：dotnet publish -c Release -r linux-x64（框架依赖模式）。
# 用法：bash deploy/refresh-app.sh
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
OUT_DIR="${SCRIPT_DIR}/app"
PROJECT="${REPO_ROOT}/src/NvrGateway.Api/NvrGateway.Api.csproj"

rm -rf "${OUT_DIR}"
dotnet publish "${PROJECT}" -c Release -r linux-x64 --self-contained false -o "${OUT_DIR}" --nologo

required=(
  "NvrGateway.Api.dll"
  "wwwroot/ui/index.html"
  "wwwroot/ui/app.js"
  "wwwroot/ui/style.css"
  "libhcnetsdk.so"
  "libHCCore.so"
  "libssl.so.3"
  "libcrypto.so.3"
  "HCNetSDKCom/libHCCoreDevCfg.so"
  "HCNetSDKCom/libHCGeneralCfgMgr.so"
  "HCNetSDKCom/libSystemTransform.so"
)
for file in "${required[@]}"; do
  if [[ ! -f "${OUT_DIR}/${file}" ]]; then
    echo "publish 产物缺少必需文件：${file}" >&2
    exit 1
  fi
done

# 避免把 Windows 原生库误打进 Linux 运行镜像（托管程序集 NvrGateway.*.dll 不在此列）。
for file in "HCNetSDK.dll" "HCCore.dll" "libssl-3-x64.dll" "libcrypto-3-x64.dll" "dhnetsdk.dll" "NetDEVSDK.dll"; do
  if [[ -e "${OUT_DIR}/${file}" ]]; then
    echo "publish 产物意外包含 Windows 原生库：${file}" >&2
    exit 1
  fi
done
if find "${OUT_DIR}" -mindepth 1 -iname "*.exe" | grep -q .; then
  echo "publish 产物意外包含 Windows 可执行文件。" >&2
  exit 1
fi

echo "deploy/app 已刷新：$(du -sh "${OUT_DIR}" | cut -f1)（Linux x64 框架依赖产物）"
