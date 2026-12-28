# 路线 A：SteamKit2 协议登录版 PeakRoomStatus
# 支持 linux/amd64 与 linux/arm64（Photon/Unity DLL 是托管 IL，跨架构可用）
# 不需要 Steam 客户端 / Steamworks 原生库；运行时需要 STEAM_* 环境变量。
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN set -e; a="$(dpkg --print-architecture)"; \
    case "$a" in amd64) rid=linux-x64 ;; arm64) rid=linux-arm64 ;; *) echo "unsupported arch: $a"; exit 1 ;; esac; \
    echo "dotnet publish for $rid"; \
    dotnet publish PeakRoomStatus.csproj -c Release -r "$rid" --self-contained false -o /out

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS runtime
WORKDIR /app
COPY --from=build /out/ ./
EXPOSE 8080
ENTRYPOINT ["dotnet", "PeakRoomStatus.dll"]
