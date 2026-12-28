#!/usr/bin/env bash
# 构建 PeakRoomStatus SteamKit2 版镜像（在 WSL 里运行）
# 用法: PEAK_DIR=/mnt/e/SteamLibrary/steamapps/common/PEAK ./docker-build.sh
set -euo pipefail
SRC="$(cd "$(dirname "$0")" && pwd)"
PEAK_DIR="${PEAK_DIR:-/mnt/e/SteamLibrary/steamapps/common/PEAK}"
TAG="${TAG:-peakroomstatus-sk:latest}"
CTX="$(mktemp -d)"
trap 'rm -rf "$CTX"' EXIT

cp "$SRC/Program.cs" "$SRC/WebServer.cs" "$SRC/PhotonPool.cs" "$SRC/CheckService.cs" "$SRC/McpServer.cs" "$SRC/McpSettings.cs" "$SRC/OneBotBridge.cs" "$SRC/OneBotPolicy.cs" "$SRC/RoomSettings.cs" "$SRC/ReplySettings.cs" "$SRC/AccountStore.cs" "$SRC/ApiKeyStore.cs" "$SRC/AdminAuth.cs" "$SRC/WebCrypto.cs" "$SRC/WebPage.cs" "$SRC/PeakRoomStatus.csproj" "$SRC/Dockerfile" "$SRC/steam_appid.txt" "$CTX/"
mkdir -p "$CTX/libs" "$CTX/wwwroot"
cp "$SRC/wwwroot/pico.min.css" "$CTX/wwwroot/"
for f in PhotonRealtime.dll Photon3Unity3D.dll UnityEngine.CoreModule.dll UnityEngine.dll; do
  cp "$PEAK_DIR/PEAK_Data/Managed/$f" "$CTX/libs/"
done

cd "$CTX"
docker build --network host -t "$TAG" .
