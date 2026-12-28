# PeakRoomStatus

PEAK 房间码存活检测工具。

通过 SteamKit2 协议登录获取 Steam Auth Session Ticket，再使用 PEAK 的 Photon AppId 试加入 8 位房间码，判断房间是否存活并显示人数。

提供 Web 管理面板、Windows 桌面版、Docker 镜像（amd64 / arm64）、MCP 服务与 OneBot 11 桥接。

## 功能

- **房间码查询**：显示存活状态与人数；失效房间码负缓存，避免重复查询
- **多 Steam 账号**：支持添加多个账号，负载模式可选
  - 主备模式：主账号优先，异常自动切换备账号
  - 负载均衡模式：按权重分配查询
  - 优先级模式：数字越小优先级越高，同优先级按权重负载均衡
- **查询队列与限流**：查询队列（查房并发数可配，默认 1 = 串行）；Web 查询优先；账号冷却、群聊多码冷却、免排队 QQ 名单（插队、无冷却、不受群限制）；时间限制均可在面板配置
- **安全**：首次启动设置管理员密码；面板提交字段使用 RSA-OAEP(SHA-256) 前端加密；API 密钥用于 MCP 与脚本调用
- **OneBot 11**：群聊被 @ 时查询房间码；回复语句模板可在面板配置
- **MCP 服务**：`POST /mcp`，JSON-RPC 2.0，工具 `check_room_code`（默认开启，需 API 密钥）
- **Web 面板**：账号、OneBot、MCP、时间限制、免排队名单、回复模板等均可在页面管理

## 使用

### Windows 桌面版

从 [Releases](https://github.com/Nov-MaoL/PeakRoomStatus/releases) 下载 `PeakRoomStatus-Setup-*.exe` 并安装。

启动后自动打开应用窗口（与 Web 面板相同的界面），同时保留本地 Web 面板：`http://localhost:18080/`。
数据保存在 `%APPDATA%\PeakRoomStatus\`。

需要 Microsoft Edge WebView2 Runtime（Windows 11 通常已自带）；缺失时会使用默认浏览器打开面板。

### Docker

```bash
docker run -d --name rc-web --restart unless-stopped --network host \
  -e ROOMCHECK_PORT=18080 \
  -e STEAM_SESSION_FILE=/data/steam.session.json \
  -v /path/to/data:/data \
  ghcr.io/nov-maol/peakroomstatus:latest
```

镜像支持 `linux/amd64` 与 `linux/arm64`。

### 首次使用

1. 打开 `http://<主机>:18080/`
2. 首次启动设置管理员密码并登录
3. 在「Steam 登录」中使用账号密码或二维码登录 Steam
4. 在「查房间码」中查询 8 位房间码

数据目录 `/data` 包含 `steam.session.json`、`accounts.json`、`admin.json`、`apikey.txt`、`settings.json` 等文件，建议持久化挂载。

## 环境变量

| 变量 | 说明 |
|---|---|
| `ROOMCHECK_PORT` | Web 端口，默认 8080 |
| `STEAM_SESSION_FILE` | Steam 会话缓存路径，默认 `steam.session.json` |
| `STEAM_PROXY` | Steam 连接使用的 HTTP 代理（可选） |
| `STEAM_SPOOF_DEVICE` | 随机设备指纹（默认开启，`0` 关闭） |
| `ROOMCHECK_MAX_PLAYERS` | 满房时显示的人数（默认 4） |
| `ONEBOT_WS_URL` / `ONEBOT_ACCESS_TOKEN` | OneBot 11 WebSocket 配置（也可在面板配置） |

完整环境变量与开发说明见 [README.dev.md](README.dev.md)。

## MCP / 脚本调用

MCP 地址：`POST /mcp`（JSON-RPC 2.0）。

需要在管理员面板获取 API 密钥，并通过请求头携带：

```
X-API-Key: <key>
```

或

```
Authorization: Bearer <key>
```

示例：

```bash
curl -s http://127.0.0.1:18080/mcp \
  -H "X-API-Key: <key>" \
  -H "Content-Type: application/json" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"check_room_code","arguments":{"code":"PA7DCFFL"}}}'
```

`arguments.code` 可传明文房间码，也可传 `enc:<base64>` 密文（RSA-OAEP-SHA256，公钥见 `GET /api/crypto` 或管理员面板「加密公钥」）。

## 自动构建

`.github/workflows/build.yml` 在 push、PR、tag 时自动构建：

- Windows 安装包：`PeakRoomStatus-Setup-<version>.exe`
  - Actions Artifacts 可下载
  - 推送 `v*` tag 时自动附加到 Release
- Docker 镜像：`ghcr.io/nov-maol/peakroomstatus:latest`
  - 多架构：`linux/amd64`、`linux/arm64`

## 从源码构建

需要 .NET SDK 10.0。

```bash
# 服务端 / CLI
dotnet publish PeakRoomStatus.csproj -c Release -o out

# Windows 桌面版（单文件自包含）
dotnet publish win/PeakRoomStatus.Windows.csproj -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o win/publish

# Docker（自动识别 amd64 / arm64）
docker build -t peakroomstatus-sk:latest .
```

Windows 安装包使用 Inno Setup 6 编译 `win/PeakRoomStatus.iss`。

`libs/` 中的 4 个托管 DLL 来自 PEAK 游戏安装目录，仅用于构建与兼容。

## 许可

MIT License。PEAK、Photon、Unity 及相关 DLL 的版权归各自权利人所有。
