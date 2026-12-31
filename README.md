# PeakRoomStatus

PEAK 房间码存活检测工具。

通过 SteamKit2 协议登录获取 Steam Auth Session Ticket，再使用 PEAK 的 Photon AppId 试加入 8 位房间码，判断房间是否存活，并读取人数、人数上限、难度层级、自定义难度、当前地图、场景、轮替群系、房主与玩家列表。

提供 Web 管理面板、Windows 桌面版、Docker 镜像（amd64 / arm64）、MCP 服务与 OneBot 11 桥接（正向 / 反向 WebSocket）。

## 功能

- **房间码查询**：显示存活状态、人数/人数上限（满房统一显示「满人」）、难度层级（-1 菜鸟萌新 / 0 顶峰 / 1~8 天阶N）、自定义难度、当前地图（按轮替群系）、场景、轮替群系与变体、房主（昵称/SteamID）与玩家列表；失效房间码负缓存持久化（`dead_codes.json`），命中死码时先回原「不存在」语句并在后台静默复检，复活后补发在线语句并清缓存
- **多 Steam 账号**：支持添加多个账号，负载模式可选
  - 主备模式：主账号优先，异常自动切换备账号
  - 负载均衡模式：按权重分配查询
  - 优先级模式：数字越小优先级越高，同优先级按权重负载均衡
- **查询队列与限流**：查询队列（查房并发数可配，默认 3）；Web 查询优先；账号冷却、群聊多码冷却、免排队 QQ 名单（插队、无冷却、不受群限制）；时间限制均可在面板配置
- **安全**：首次启动设置管理员密码；面板提交字段使用 RSA-OAEP(SHA-256) 前端加密，密钥对持久化（`webcrypto_key.pem`，可手动重置）；API 密钥用于 MCP 与脚本调用（`apikey.txt`，可手动重置）；管理员登录按 IP 限流（1 分钟 5 次失败）
- **OneBot 11**：正向 / 反向 WebSocket 可同时开启（跨连接消息去重）；群聊 @ 与私聊查码；24h 房间码缓存持久化（`code_cache.json`，重启不丢）；反向 Token 仅首次启动生成、重启保持不变、可手动重置；回复语句模板与占位符可在面板配置
- **下游 AI WebSocket（双向）**：群聊被 @ 但没有合规房间码（包括 @ 后无内容或只有空格）时，把完整 OneBot 事件 JSON 原样转发给下游 AI；AI 可通过同一连接发送 OneBot 动作 JSON（如 `send_group_msg`），程序通过当前 OneBot 连接执行并返回响应
- **MCP 服务**：`POST /mcp`，JSON-RPC 2.0，工具 `check_room_code`（需开启并使用 API 密钥）；返回人数、人数上限、难度、地图、场景、房主、玩家列表等
- **Web 面板**：账号、OneBot、MCP、时间限制、免排队名单、翻译表、回复模板等均可在页面管理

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

数据目录 `/data` 包含 `steam.session.json`、`accounts.json`、`admin.json`、`apikey.txt`、`settings.json`、`replies.json`、`onebot.config.json`、`ai.config.json`、`dead_codes.json`、`code_cache.json`、`webcrypto_key.pem`、`bypass_qq.json`、`translations.json`（如有）、`libs/`（自动下载的官方 DLL 与 `game_libs.json`）、`tools/`（DepotDownloader）等，建议持久化挂载。

## 环境变量

| 变量 | 说明 |
|---|---|
| `ROOMCHECK_PORT` | Web 端口，默认 8080 |
| `STEAM_SESSION_FILE` | Steam 会话缓存路径，默认 `steam.session.json` |
| `STEAM_PROXY` | Steam 连接使用的 HTTP 代理（可选） |
| `STEAM_SPOOF_DEVICE` | 随机设备指纹（默认开启，`0` 关闭） |
| `ROOMCHECK_MAX_PLAYERS` | 满房（GameFull 不回传人数）时的内部兜底值，默认 4（占位符统一显示「满人」） |
| `ROOMCHECK_RPC_WAIT_MS` | 等待房间 RPC 参数的最长时间（默认 2000 ms，参数到手立即退出） |
| `ONEBOT_WS_URL` / `ONEBOT_ACCESS_TOKEN` | OneBot 11 正向 WebSocket 配置（也可在面板配置） |
| `ONEBOT_REVERSE_ENABLED` / `ONEBOT_REVERSE_PORT` | OneBot 11 反向 WebSocket 开关与端口（默认 18081；也可在面板配置） |
| `ROOMCHECK_LIBS_DIR` | 官方 DLL 存放目录，默认数据目录下 `libs/` |
| `DEPOTDOWNLOADER` | 已有 DepotDownloader 可执行文件路径（默认自动下载到数据目录 `tools/`） |
| `AI_WS_URL` / `AI_ACCESS_TOKEN` | 下游 AI 正向 WebSocket 地址与 Access Token 初始值（面板配置写 `ai.config.json`） |
| `AI_REVERSE_ENABLED` / `AI_REVERSE_PORT` | 下游 AI 反向 WebSocket 开关与端口（默认 18082；也可面板配置） |
| `AI_REVERSE_TOKEN` | 下游 AI 反向 Token 初始值（配置里已有值则沿用；首次为空时自动生成） |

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

## OneBot 11 接入

- **正向 WebSocket**：在面板填写 OneBot 的 WebSocket 地址（如 `ws://127.0.0.1:3001/ws`）与 Access Token
- **反向 WebSocket**：勾选「启用反向 WebSocket」并设置端口（默认 18081），OneBot 端连接 `ws://<主机>:<端口>/`，请求头加 `Authorization: Bearer <反向 Token>`（或 URL 加 `?access_token=<token>`）
- 正向与反向可同时开启；反向 Token 仅首次启动自动生成并保存，重启保持不变，可在面板手动重置
- 支持群聊 @ 与私聊查码；24h 房间码缓存持久化到 `code_cache.json`
- 常用回复模板占位符：`{code}` `{PlayerNumber}`（当前/上限，如 `4/20`；未知为「未知」；满房为「满人」） `{players}` `{playersText}` `{maxPlayers}` `{maxPlayersText}` `{full}` `{difficulty}` `{ascent}` `{customRun}` `{runSettings}` `{map}` `{mapRaw}` `{scene}` `{sceneRaw}` `{biomes}` `{variants}` `{host}` `{hostName}` `{hostId}` `{playerNames}` `{senderName}` `{querierName}` `{reply}` `{at}` 等，完整说明见 Web 面板

## 下游 AI（WebSocket 双向）

在面板「下游 AI（WebSocket 双向）」配置（`ai.config.json`；`AI_WS_URL` / `AI_ACCESS_TOKEN` / `AI_REVERSE_*` 为初始值）：

- **正向 WebSocket**：本程序连接 AI 的 `ws://` / `wss://` 地址（+ 可选 Access Token）
- **反向 WebSocket**：勾选启用并设置端口（默认 18082），下游 AI 连接 `ws://<主机>:<端口>/`，请求头 `Authorization: Bearer <反向 Token>` 或 URL `?access_token=<反向 Token>`
- 正向和反向可同时开启；反向 Token 仅首次启动自动生成并保存，重启保持不变，可在面板手动重置（重置后旧 Token 立即失效）
- 事件会转发给所有已连接的下游 AI 连接；AI 的动作经当前活跃 OneBot 连接执行

- **群 @ / 私聊触发规则**（@ 信息默认排除；私聊无 @ 段）：
  - 仅 @ + 空格 / 无内容 → 本项目扫群 24h 缓存多码查询（不转发）
  - 仅一个合规房间码和空格 → 本项目单码查询（不转发）
  - 仅多个合规房间码和空格 → 本项目每个码按单码依次回复（不转发）
  - 有文字/非文本内容（图片、视频、语音、表情、文件、合并转发等）但没有合规房间码，或带房间码但还有其他文字/内容 → 不调用本项目功能，把**完整 OneBot 事件 JSON 原样**通过 WebSocket 文本帧发给下游 AI（未配置/未连接则无回复）
- **数据透传**：转发的是触发事件的完整 OneBot JSON 原文（所有 message 段及 data、raw_message、sender、time、self_id 等全部保留，不裁剪、不下载转存媒体）；不会自动附带历史聊天记录，仅推当前触发事件。AI 若要取历史消息/图片/语音/合并转发，可通过 OneBot 动作（如 `get_msg`、`get_group_msg_history`、`get_image`、`get_record`、`get_forward_msg`，取决于所用 OneBot 实现）经本程序转发并拿到原样响应
- **AI 回发**：AI 在同一条 WebSocket 上发送 OneBot 11 动作 JSON，例如：
  ```json
  {"action":"send_group_msg","params":{"group_id":123,"message":[{"type":"text","data":{"text":"回复"}}]},"echo":"ai-1"}
  ```
  程序通过当前活跃的 OneBot 连接（正向或反向）执行，并把 OneBot 的响应 JSON（`echo` 换成 AI 的 `echo`）发回 AI。
- 下游 AI 未配置或未连接时，保持原查码/群缓存逻辑不变。

## 自动构建

`.github/workflows/build.yml` 在 push、PR、tag 时自动构建：

- Windows 安装包：`PeakRoomStatus-Setup-<version>.exe`
  - Actions Artifacts 可下载
  - 推送 `v*` tag 时自动附加到 Release
- Docker 镜像：`ghcr.io/nov-maol/peakroomstatus:latest`
  - 多架构：`linux/amd64`、`linux/arm64`

## 官方 DLL（运行时自动获取）

程序运行需要的 4 个 PEAK 官方 DLL（`PhotonRealtime.dll`、`Photon3Unity3D.dll`、`UnityEngine.dll`、`UnityEngine.CoreModule.dll`）**不随仓库、安装包或 Docker 镜像分发**：

- 启动时检查数据目录 `libs/`（可用 `ROOMCHECK_LIBS_DIR` 覆盖）；缺失时自动用当前 Steam 账号的 refresh token 下载（DepotDownloader `-filelist` 只取这 4 个文件，不下载整个游戏）
- 每次启动用 SteamKit2 PICS 查询官方 depot 最新 manifest，与 `libs/game_libs.json` 比较，**检测到版本落后会自动下载新版**；下载完成后才启动预热与 OneBot
- 需要 `拥有 PEAK（AppID 3527290）的 Steam 账号`；下载 Windows 64 位 depot `3527291`
- 全新安装且未登录 Steam 时，Web 页面登录 Steam 后会自动触发下载

构建时（编译期）仍需要这 4 个 DLL 作为引用（它们不会进入最终产物）。可手动获取：

Linux：
```bash
STEAM_USERNAME=账号 STEAM_REFRESH_TOKEN=token bash tools/fetch-libs.sh
# 或密码 / 扫码：
STEAM_USERNAME=账号 STEAM_PASSWORD=密码 bash tools/fetch-libs.sh
PEAK_QR=1 bash tools/fetch-libs.sh
```
Windows PowerShell：
```powershell
$env:STEAM_USERNAME='账号'; $env:STEAM_REFRESH_TOKEN='token'; .\tools\fetch-libs.ps1
# 或 .\tools\fetch-libs.ps1 -Qr
```

GitHub Actions 构建使用仓库 Secrets `PEAK_STEAM_ACCOUNT` 与 `PEAK_REFRESH_TOKEN` 在构建前自动下载（仅编译用，不进入 Release/Docker 产物）。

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
