# PeakRoomStatus · 开发/运维笔记（原 README）

> 这是原先的内部详细笔记，留给开发/运维自查用；对外介绍见 `README.md`。

不依赖本机 Steam 客户端的房间码检测：用 SteamKit2 协议登录拿 Steam Auth Session Ticket → 用 PEAK 的 Photon AppId 试加入 8 位房间码。
附带内置 Web 登录页（账号密码 + Steam Guard 验证码 + **二维码登录**）和房间码查询页；也提供 Windows 桌面版（WebView2 应用窗口）与 Docker 镜像（amd64 / arm64）。

## 自动构建（GitHub Actions）

`.github/workflows/build.yml` 在 push / PR / tag 时自动构建：

| 产物 | 触发 | 说明 |
|---|---|---|
| Windows 安装包 `PeakRoomStatus-Setup-<version>.exe` | 每次 push / 手动 | 自包含单文件 Windows 桌面版（WinForms + WebView2 窗口 + 内置 Web 面板）+ Inno Setup 安装包；Actions 的 Artifacts 可下载，打 `v*` tag 时自动附加到 GitHub Release |
| Docker 镜像 `ghcr.io/<owner>/PeakRoomStatus:latest` | push 到 main / tag | 多架构 `linux/amd64` + `linux/arm64`（buildx + QEMU），推送到 GHCR |

- **Windows 版**：`win/PeakRoomStatus.Windows.csproj`（WinExe，`dotnet publish -r win-x64 --self-contained` 单文件），入口 `win/WindowsEntry.cs`：后台启动同一个 `WebServer`（默认 `http://localhost:18080/`，数据目录 `%APPDATA%\PeakRoomStatus\`），前台 WebView2 窗口显示同一面板；WebView2 运行时缺失时会退回默认浏览器打开面板。精简版 Windows 需自行安装 WebView2 Runtime。
- **本地打包 Windows 安装包**：
  ```powershell
  dotnet publish win/PeakRoomStatus.Windows.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o win/publish
  ISCC.exe win/PeakRoomStatus.iss /DAppVersion=1.0.0   # 需要 Inno Setup 6
  ```
- **Docker**：`docker build -t peakroomstatus-sk:latest .`（构建阶段用 `dpkg --print-architecture` 自动选 `linux-x64` / `linux-arm64`）；CI 直接产 `ghcr.io/<owner>/PeakRoomStatus` 多架构镜像。
- `libs/` 里的 4 个 DLL（`PhotonRealtime.dll`、`Photon3Unity3D.dll`、`UnityEngine.CoreModule.dll`、`UnityEngine.dll`）来自 PEAK 游戏安装目录，仅用于构建与兼容（版权归原厂商）；不想放仓库的话可从 PEAK 安装目录复制到 `libs/` 再构建。

## 文件

| 文件 | 作用 |
|---|---|
| `Program.cs` | 入口：CLI（`<房间码>` / `--create`）与 `--web`；SteamKit2 登录 + Photon 检测 |
| `WebServer.cs` | 内置 Web：`/` 页面、`/api/status`、`/api/login`、`/api/code`、`/api/qr`、`/check` |
| `PeakRoomStatus.csproj` | net10.0；依赖 SteamKit2 3.5.0 + QRCoder 1.10.0；引用游戏的 4 个 Managed DLL |
| `Dockerfile` | 多阶段构建（sdk:10.0 → runtime:10.0），EXPOSE 8080，容器默认进 Web 模式 |
| `docker-build.sh` | 在 WSL 里准备构建上下文并 build 镜像 |
| `steam_appid.txt` | `3527290`（PEAK） |

## 构建

> 官方 DLL 不随仓库/Release/Docker 镜像分发（csproj 里 `Private="false"` 仅作编译引用；`libs/` 已 gitignore）。运行期 `GameLibs.cs` 启动时检查数据目录 `libs/`（`ROOMCHECK_LIBS_DIR` 可覆盖），缺失或 PICS 查到的官方 depot（AppID 3527290，Windows depot 3527291）manifest 比本地 `libs/game_libs.json` 新时，自动下载 DepotDownloader 3.4.0 并用 `-filelist` 只下载 4 个 DLL（`PEAK_Data/Managed/{PhotonRealtime.dll,Photon3Unity3D.dll,UnityEngine.dll,UnityEngine.CoreModule.dll}`），完成后通过 `AssemblyLoadContext.Resolving` 加载，再启动预热与 OneBot；全流程日志前缀 `[libs]`。
> 构建前本地/CI 仍需这 4 个 DLL 作为引用：用 `tools/fetch-libs.ps1` / `tools/fetch-libs.sh`（支持 `STEAM_REFRESH_TOKEN`（免密码，写入 DepotDownloader IsolatedStorage `account.config`）、`STEAM_PASSWORD` 或 `-Qr`/`PEAK_QR=1` 扫码）；GitHub Actions 用 Secrets `PEAK_STEAM_ACCOUNT`、`PEAK_REFRESH_TOKEN` 在编译前自动拉取（仅构建用，不打包）。

本地（Windows）：

```powershell
dotnet publish PeakRoomStatus.csproj -c Release -o bin\release
```

Docker（WSL，Docker Engine）：

```bash
PEAK_DIR=/mnt/e/SteamLibrary/steamapps/common/PEAK ./docker-build.sh
# 或手动准备 context：把源码 + 4 个 DLL 放到 libs/ 后 docker build --network host -t peakroomstatus-sk:latest .
```

> NuGet 还原需要网络；WSL 里 Docker bridge DNS 解析 `api.nuget.org` 可能失败，所以用 `--network host` 构建。

## 运行（Docker）

```bash
docker run -d --name rc-web --restart unless-stopped --network host \
  -e ROOMCHECK_PORT=18080 \
  -e STEAM_SESSION_FILE=/data/steam.session.json \
  -v /path/to/peakroomstatus-data:/data \
  peakroomstatus-sk:latest
```

打开 `http://<主机>:18080/`：

1. **二维码登录**：点「生成登录二维码」→ 用 Steam 手机 App 扫一扫并确认（推荐，不用输密码/验证码）
2. **账号密码登录**：填账号密码 → 按页面提示填 Steam Guard 验证码（邮箱/手机令牌）或 App 确认
3. 登录成功 → 会话写入 `steam.session.json`（refresh token + GuardData，Linux 下权限 0600）→ 页面出现「查房间码」

也可以继续用 CLI（带参数即 CLI 模式，仍读同一个 `STEAM_SESSION_FILE`）：

```bash
docker exec rc-web dotnet PeakRoomStatus.dll PD7DCFFL          # 0=存活 1=不存在 2=参数错 3=其它 4=Steam 失败
docker exec rc-web dotnet PeakRoomStatus.dll --create P9TEST99 20
```

## 环境变量

| 变量 | 说明 |
|---|---|
| `STEAM_USERNAME` | Steam 账号名（首次密码登录必填；有会话缓存时免填） |
| `STEAM_PASSWORD` | 密码（首次登录用；会触发 Steam Guard） |
| `STEAM_REFRESH_TOKEN` | refresh token（别名 `STEAM_ACCESS_TOKEN`），有它就不用密码 |
| `STEAM_AUTH_CODE` | 邮箱验证码（网页登录时也可直接在页面输入） |
| `STEAM_TWO_FACTOR_CODE` | 手机令牌验证码 |
| `STEAM_GUARD_DATA` | GuardData（也可放会话缓存文件里） |
| `STEAM_SESSION_FILE` | 会话缓存路径，默认当前目录 `steam.session.json` |
| `STEAM_CM` | 逗号分隔的 CM 列表（如 `cmp2-hkg1.steamserver.net:27024`），默认内置香港/东京/新加坡几个 |
| `STEAM_PROXY` | HTTP 代理（如 `http://127.0.0.1:7890`）；SteamKit2 WebSocket 走它 |
| `STEAM_SPOOF_DEVICE` | 默认开启：每次登录随机 machine GUID/MAC/磁盘 ID + 随机设备名（`0` 关闭） |
| `PEAK_APP_VERSION` | Photon AppVersion，默认 **`3.2_2.49`**（见下） |
| `ROOMCHECK_PORT` | Web 端口，默认 8080 |
| `ROOMCHECK_MAX_PLAYERS` | 满房（`GameFull` 不回传人数）时显示的人数，默认 4（PEAK 默认上限；8 人房设 8） |
| `ROOMCHECK_CREATE_MAX_PLAYERS` | 仅 `--create` 测试建房用，默认 4 |
| `ROOMCHECK_QUEUE_WAIT_SECONDS` | 队列等待超时，默认 30（Web 可改） |
| `ROOMCHECK_ACCOUNT_COOLDOWN_SECONDS` | 同账号冷却，默认 30（Web 可改，0 = 不限） |
| `ROOMCHECK_GROUP_MULTI_COOLDOWN_SECONDS` | 群聊多码查询冷却，默认 0（不限，Web 可改） |
| `ROOMCHECK_DEAD_TTL_SECONDS` | 失效房间码负缓存 TTL，默认 86400（Web 可改） |
| `ROOMCHECK_CODE_TTL_SECONDS` | 聊天房间码缓存 TTL，默认 86400（Web 可改） |
| `ROOMCHECK_ADMIN_SESSION_DAYS` | 管理员会话天数，默认 7（Web 可改） |
| `ROOMCHECK_SETTINGS_FILE` | 时间限制配置文件，默认会话缓存同目录 `settings.json` |
| `ROOMCHECK_REPLY_FILE` | OneBot 回复模板文件，默认 `replies.json` |
| `ROOMCHECK_BYPASS_FILE` | 免排队 QQ 名单文件，默认 `bypass_qq.json` |
| `ROOMCHECK_APIKEY_FILE` | API 密钥文件，默认 `apikey.txt`（MCP/脚本访问用） |
| `ROOMCHECK_ACCOUNTS_FILE` | 多账号/负载模式配置文件，默认 `accounts.json` |
| `ROOMCHECK_CONCURRENCY` | 查房并发槽数量，默认 3（Web 可改） |
| `ROOMCHECK_PREWARM` | 启动时预热的 Region 数量，默认 1（`0` 关闭） |
| `ROOMCHECK_RPC_WAIT_MS` | 等房间 RPC 参数的最长时间（ms），默认 2000，上限 5000；参数到手立即退房 |
| `ROOMCHECK_CODE_CACHE_FILE` | OneBot 房间码缓存文件，默认同目录 `code_cache.json` |
| `ROOMCHECK_WEBCRYPTO_KEY_FILE` | RSA 私钥文件，默认同目录 `webcrypto_key.pem` |
| `ROOMCHECK_LIBS_DIR` | 官方游戏 DLL 的运行期目录，默认数据目录 `libs/` |
| `DEPOTDOWNLOADER` | 已有 DepotDownloader 可执行文件路径（不设则自动下载到数据目录 `tools/DepotDownloader-3.4.0/`） |
| `AI_WS_URL` / `AI_ACCESS_TOKEN` | 下游 AI 正向 WebSocket 地址 / Access Token 初始值（面板配置写 `ai.config.json`） |
| `AI_REVERSE_ENABLED` / `AI_REVERSE_PORT` | 下游 AI 反向 WebSocket 开关 / 端口初始值（默认 18082） |
| `AI_REVERSE_TOKEN` | 下游 AI 反向 Token 初始值（已有值沿用，为空才自动生成） |
| `AI_CONFIG_FILE` | 下游 AI 配置文件路径，默认数据目录 `ai.config.json` |
| `ONEBOT_REVERSE_ENABLED` / `ONEBOT_REVERSE_PORT` | 反向 WebSocket 开关/端口默认值（也可面板配置，默认端口 18081） |
| `ONEBOT_REVERSE_TOKEN` | 反向 Token 初始值（配置里已有 Token 时以配置为准；首次无值才自动生成） |

## 管理员访问控制与前端加密（`AdminAuth.cs` / `WebCrypto.cs` / `WebPage.cs`）

不再限制必须 HTTPS / 同网段 / 127.0.0.1，改为应用层自管：

- **状态显示**：没有登录流程在进行时，`/api/status` 按实际会话返回——有会话缓存 → `state=LoggedIn`、`message=已登录：账号（会话已缓存，查房时自动连接）`；无缓存但进程内有已连接会话 → `已登录 Steam（会话已连接）`；都没有 → `Idle · 尚未登录 Steam`
- **Steam 已登录时页面隐藏「Steam 登录」和「二维码登录」**，状态栏右侧只显示「退出 Steam 登录」按钮；点击后 `POST /api/steam/logout`（管理员会话）会中断进行中的登录流程、删除会话缓存文件（`steam.session.json`）并断开/重置 Steam 会话与 Photon 连接池，页面回到未登录状态（此时 OneBot 查房会因无会话失败，需要重新登录）
- **首次启动**：页面提示「首次启动 · 设置管理员密码」（至少 6 位，PBKDF2-HMAC-SHA256 存 `admin.json`，位于会话缓存同目录 `/data/admin.json`，0600，可用 `ROOMCHECK_ADMIN_FILE` 覆盖）
- **管理员登录**：`POST /api/admin/login`，成功后下发 `HttpOnly` Cookie `rc_admin`（内存会话，7 天）；`/api/admin/logout` 退出
- **所有敏感接口需要管理员登录**（未登录返回 `{"error":"需要管理员登录","needAdmin":true}`）：`/api/status`、`/api/login`、`/api/qr`、`/api/code`、`/api/onebot`、`/check`；公共端点只有 `GET /`、`GET /api/crypto`、`/api/admin/*`、`/mcp`
- **前端加密**：首次启动时生成 RSA-2048 密钥对并持久化到会话缓存同目录 `webcrypto_key.pem`（0600，`ROOMCHECK_WEBCRYPTO_KEY_FILE` 可覆盖；重启沿用旧密钥，只有手动重置才重新生成），`GET /api/crypto` 下发 `{ n, e, pem }`；页面用**纯 JS 实现的 RSA-OAEP(SHA-256)**（BigInt + SHA-256，不依赖 WebCrypto/安全上下文）加密**所有提交字段**（含房间码 `/check` 的 code、免排队 `op`/`qq`、MCP 开关 `enabled`、OneBot `clear_token` 等），提交字段值带 `enc:` 前缀（base64 密文），服务端 `WebCrypto.TryDecrypt` 解密；只有 GET 响应/页面本身是明文。不带 `enc:` 的字段仍按明文兼容（脚本/curl）
- **脚本手动加密**：管理员登录后页面「加密公钥（脚本用）」卡片显示 PEM 公钥，可**复制** / **重置密钥**（`POST /api/crypto/reset`，旧密文立即失效、其他已打开页面需刷新）。脚本加密示例（Python）：
  ```python
  from cryptography.hazmat.primitives import hashes, serialization
  from cryptography.hazmat.primitives.asymmetric import padding
  import base64
  key = serialization.load_pem_public_key(open('pub.pem','rb').read())
  ct = key.encrypt(b'PA7DCFFL', padding.OAEP(mgf=padding.MGF1(hashes.SHA256()), algorithm=hashes.SHA256(), label=None))
  print('enc:' + base64.b64encode(ct).decode())   # 作为表单字段值提交
  ```
  Node：`crypto.publicEncrypt({ key: crypto.createPublicKey(pem), padding: crypto.constants.RSA_PKCS1_OAEP_PADDING, oaepHash: 'sha256' }, buf)`，输出 `'enc:' + base64` 即可
- **重置管理员密码**：停掉容器删除 `/data/admin.json` 后重启，会重新进入首次设置流程；管理员会话在内存里，重启容器后需要重新登录
- **防爆破/防刷**：管理员登录失败按 IP 限流（同一 IP 1 分钟内最多 5 次失败，超了返回 `登录尝试过于频繁，请稍后再试`；IP 依次取 `X-Real-IP`、`X-Forwarded-For` 第一个、`RemoteEndPoint`）；失败会写日志 `[admin] … 管理员登录失败 ip=…`；表单请求体上限 256KB、`/mcp` 请求体上限 256KB（超出 413/报错）；管理员密码长度限 6~100
- 注意：无 TLS 时的 RSA 前端加密只能防止抓包/日志看到明文输入，不能防止中间人替换公钥；MCP `/mcp` 与 OneBot 侧消息处理不走管理员登录

## 认证链路（要点）

- 不要用经典 `SteamUser.LogOn(password)`：新设备/账号上可能返回 `InvalidPassword`（密码其实是对的）
- 必须走现代流程：`SteamAuthentication.BeginAuthSessionViaCredentialsAsync`（或 `BeginAuthSessionViaQRAsync`）→
  `PollingWaitForResultAsync()` → `AuthPollResult.RefreshToken` 存起来
- 之后用 `SteamUser.LogOn(new LogOnDetails { Username, AccessToken = refreshToken })`
- 票：`SteamAuthTicket.GetAuthSessionTicket(3527290)` → `TicketInfo.Ticket` 的 hex 给 Photon；`Dispose()` 取消票
- Web `/check` 复用进程内同一条 Steam 会话（只重新拿票），避免每次查码都 LogOn 触发 `RateLimitExceeded`
- 假客户端昵称设为空字符串（原为 "Bing Bong"）：主机日志会显示 ` entered the room`，玩家列表里是空白行；不设 CustomProperties，所以游戏内加入/离开提示仍不会触发

## 重要：Photon AppVersion 是 `3.2_2.49`

PUN（PhotonUnityNetworking **2.49**）的 `GameVersion` setter 做的是：
`NetworkingClient.AppVersion = string.Format("{0}_{1}", value, "2.49")`，
游戏设置的 `GameVersion = 3.2` → **实际 AppVersion = `3.2_2.49`**。
游戏日志里 `Photon StartPeerCreated using app version: 3.2` 只打印了 GameVersion。
用 `3.2` 连会对游戏房间报 `32758 GameDoesNotExist`（进了另一个房间命名空间；自建自测两边都用 3.2 所以能通）。

PEAK 更新后核对：`PEAK_Data/Managed/PhotonUnityNetworking.dll` 里的 PUN 版本号（搜 `2.xx` 字符串）。
可用 `PEAK_APP_VERSION` 覆盖。

## 查询性能（Web 端）

- `PhotonPool.cs`：**每个区域保持一条已认证的 Master 连接**（`LoadBalancingClient`，后台 15ms 泵持续 `Service()` 保活），
  查房只发一次 `OpJoinRoom`；成功后 `OpLeaveRoom`，下一次查询开头等它自动重连回 Master。
- `SteamAuthSession.GetTicketHexAsync` 缓存 50 秒（票仅在新建/重连 Photon 连接时用），省掉每次约 0.6s 的取票。
- 实测（同一容器，热起来之后）：死码 `PD7DCFFL` **~250ms**（优化前 ~3–4.7s）；存活房 `GD8QD8CO` **~1.6s**（优化前 ~4.5s）；
  空闲 30 秒后仍保持 ~0.25s，不会被断开。首查（建连）约 4–5s。
- `/check` 输出末尾带一行 `[timing] ticket=…ms photon=…ms total=…ms` 便于观察。

## API 密钥（MCP / 脚本允许型访问）

- 自动生成 48 位随机密钥，持久化到 `/data/apikey.txt`（0600，`ROOMCHECK_APIKEY_FILE` 可覆盖）；管理员登录后页面「API 密钥（MCP / 脚本）」卡片可**查看 / 复制 / 重置**（`GET /api/apikey`、`POST /api/apikey/reset`，都要求管理员 Cookie；重置后旧密钥立即失效）
- 携带方式：请求头 `X-API-Key: <key>` 或 `Authorization: Bearer <key>`
- **MCP `/mcp`**：开启后必须带有效密钥，否则 **401** `需要有效的 API 密钥（请求头 X-API-Key 或 Authorization: Bearer）`
- **其它受保护接口**（`/api/*` 配置类接口）：**只接受管理员 Cookie**；有效 API 密钥只能用于 `/check` 与 `/mcp`（密钥拿去调配置接口会返回 `该接口需要管理员登录`）。密钥不正确返回 `{"error":"API 密钥无效","badKey":true}`，没有凭据返回 `需要管理员登录或有效的 API 密钥`；校验发生在进入查码队列之前（无效请求不消耗队列/Steam/Photon 资源）
- `GET /api/crypto`、`GET /`、`/pico.min.css` 仍公开（脚本需要先取公钥才能加密）

## MCP 服务（POST /mcp）

**默认开启**：管理员登录后的页面里有「MCP 服务」开关（`GET/POST /api/mcp`，`enabled=1|0`），开关状态持久化到 `mcp.json`（会话缓存同目录 `/data/mcp.json`，0600，`ROOMCHECK_MCP_FILE` 可覆盖）；未开启时 `POST /mcp` 返回 **403** `{"error":"MCP 服务未开启（请在管理员页面打开 MCP 开关）"}`。页面上的连接地址按当前访问地址动态生成（`location.origin + '/mcp'`，例如 `http://<你访问的地址>:18080/mcp`）。开启后仍需在 MCP 客户端配置请求头 `X-API-Key`（或 `Authorization: Bearer`）为管理员页面里显示的 API 密钥。

开启后，同端口（默认 80）提供最小 MCP Streamable HTTP 服务端（无状态、JSON-RPC 2.0、`Content-Type: application/json`；`GET /mcp` 返回 405）：

- `initialize`（回显/协商 `protocolVersion`，声明 `tools` 能力，serverInfo `PeakRoomStatus 1.0.0`）
- `ping`
- `tools/list` → 一个工具 `check_room_code`（`inputSchema: { code: string }`）
- `tools/call` → `{ content:[{type:"text", text}], structuredContent:{code,alive,exitCode,region,detail,players,full,maxPlayers}, isError }`；`arguments.code` 可传 8 位明文房间码，也可传 `enc:<base64>`（用 `GET /api/crypto` 的 PEM 公钥做 RSA-OAEP-SHA256 加密，与管理页面「加密公钥」相同；服务端解密失败返回 JSON-RPC `-32602`）
- 通知（无 `id`，如 `notifications/initialized`）→ 202 空响应；未知方法 → JSON-RPC `-32601`

示例：
```bash
curl -s http://127.0.0.1:18080/mcp -H 'X-API-Key: <key>' -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"curl","version":"1"}}}'
curl -s http://127.0.0.1:18080/mcp -H 'X-API-Key: <key>' -H 'Content-Type: application/json' \
  -d '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"check_room_code","arguments":{"code":"PA7DCFFL"}}}'
```

> `/mcp` 开启后不再要求管理员 Cookie（给其他 AI 直接调用），是否开启由管理员在页面控制；`/check` 仍要求管理员登录。`/api/mcp` 本身需要管理员登录。

## OneBot 11（群聊 @ / 私聊触发）

（以下为原文档余下部分，保留；详见 Web 页面及代码）

- **正向 WebSocket 客户端**：在管理员页面「OneBot 11 配置」填 `ws://host:port/ws` 与 Access Token（正向 token 加密保存、回显脱敏）
- **反向 WebSocket 服务端**：勾选启用后监听 `reversePort`（默认 18081，可面板修改），OneBot 连接 `ws://<主机>:<端口>/`，鉴权 `Authorization: Bearer <reverseToken>` 或 `?access_token=<reverseToken>`；鉴权失败 401；`onebot.config.json` 保存 `url`、`token`、`reverseEnabled`、`reversePort`、`reverseToken`
- **反向 Token**：仅首次（配置里还没有时）自动生成并保存；重启/重连保持不变；面板「重置反向 Token」或 `POST /api/onebot/reset_token` 生成新值并立即重建反向监听
- 正向与反向可同时开启；事件去重 `SeenMessages` 为静态共享，同一条消息经两条连接重复推送只处理一次
- 群聊被 @ 时：消息里直接带 8 位房间码 → 只查这些码；不带码 → 扫描本群 24h 内缓存过的房间码；私聊只查该用户 24h 内发过的码
- **房间码缓存持久化**：`OneBotCodeCache` 存到会话缓存同目录 `code_cache.json`（0600，`ROOMCHECK_CODE_CACHE_FILE` 可覆盖），保存群/私聊 key → 码、过期时间、发送者 ID/昵称、消息 ID；只存码不存聊天文本，每个码独立 TTL（`RoomSettings.CodeCacheTtlSeconds`，默认 24h）；启动/访问时加载并清理过期
- 回复模板可在页面「OneBot 回复语句」自定义，占位符见 Web 页面说明（`{code}` `{PlayerNumber}` `{players}` `{playersText}` `{maxPlayers}` `{maxPlayersText}` `{full}` `{difficulty}` `{ascent}` `{customRun}` `{runSettings}` `{map}` `{mapRaw}` `{scene}` `{sceneRaw}` `{biomes}` `{variants}` `{host}` `{hostName}` `{hostId}` `{playerNames}` `{senderName}` `{querierName}` `{sender}` `{querier}` `{reply}` `{at}` `{count}` `{cooldown}` `{retry}` 等，参数取不到为空，`{PlayerNumber}` 条件不满足为「未知」、满房为「满人」）；默认模板中带 `{reply}{at}` 前缀，可自由编辑/删改；模板 `{reply}`/`{at}`/`{at:QQ}`/`{reply:ID}` 由 `BuildMessageSegments` 解析成消息段（私聊忽略 @ 段）；`{at:querier}`/`{reply:querier}`/`{at:sender}`/`{reply:sender}` 分别对应查询者/发码人
- 群聊多码查询冷却默认 0（不限，可在页面「时间限制」设置）；免排队账号名单见下节
- 同一 QQ 冷却、群聊多码冷却、队列等待超时均可在页面「时间限制」配置

## 查询排队与限流

- **所有查询（Web / MCP / OneBot）进入同一个查询队列**（`CheckService.AcquireQueueAsync`）：默认并发数 3（FIFO，Web 可调 1~50）；Web「时间限制」可调**查房并发数**（1~50，默认 3；`ROOMCHECK_CONCURRENCY` / `settings.json` 的 `checkConcurrency`），每个并发槽一条独立 Photon 连接（`accountId|slot|region`），新建 Photon 连接串行化（Photon 客户端创建非线程安全）；**Web `/check` 优先级最高（插队到最前）**。本地实测：并发数 10 冷启动首轮 10 个码 ~4.8s（建连接），热了以后 10 个并发 ~0.3s 全部完成、无限流错误
- 排队等待超过 **30 秒**（Web 可配置）→ 直接返回 `当前服务拥堵,请稍后重试`（`RoomCheckResult.Overloaded=true`，exitCode 3；OneBot 就回复这句）
- **同账号冷却 30 秒**（Web 可配置，0 = 不限）：OneBot 按触发者 QQ（`user_id`）计，群聊/私聊共用同一账号计时；冷却中回复模板里的账号冷却文案。Web/MCP 没有账号概念，只受串行队列约束
- **同一群聊的多码查询冷却默认 0（不限）**，可在 Web 配置（例如设 600 = 每 10 分钟一次；Web 可配，0 = 不限）：群 @ 不带码扫缓存、或一条 @ 里带多个码，都算多码查询；群里的单码直接查询不受限
- **免排队账号名单**（Web「免排队账号（QQ）」添加/移除，`bypass_qq.json`）：名单内 QQ 的查询**插队到队首**、**无账号冷却**、**不受群聊多码查询时间限制**；名单内账号查多码也不会占用群的多码冷却
- **所有时间限制都在 Web 管理页面「时间限制」可配置并立即生效**：队列等待超时、同账号冷却、群聊多码冷却、失效房间码负缓存 TTL、聊天房间码缓存 TTL、管理员登录会话天数；保存到 `settings.json`（会话缓存同目录，0600，`ROOMCHECK_SETTINGS_FILE` 可覆盖），之后以文件为准，环境变量只作初始默认值
- **Web「OneBot 回复语句」**可配置 9 条回复模板（单码在线、单码不存在、活跃列表标题、活跃房间行、无活跃、账号冷却、群聊多码冷却、服务拥堵、人数未知），占位符：`{code}` 房间码、`{players}` 人数数字（未知为 `?`）、`{playersText}` 人数文本（如 `2人`/`人数未知`）、`{count}` 活跃房间数、`{cooldown}` 冷却时长、`{retry}` 剩余秒数；列表回复 = 标题 + 换行 + 每个房间一行（`{code} {playersText}`），持久化到 `replies.json`
- 页面样式用自托管的 **Pico CSS v2.0.6（MIT 许可）**（`wwwroot/pico.min.css`，页面 `/pico.min.css` 免登录可访问），无外部 CDN 依赖
- OneBot 的多个码查询共用一个账号冷却名额（一次触发只判断一次），逐个查码时若队满超时直接以拥堵文案回复

## 失效房间码负缓存

- `RoomCheckResult.ExitCode == 1`（房间不存在 / 已关闭）→ 记入负缓存 `dead_codes.json`（位于会话缓存同目录 `/data/dead_codes.json`，0600）；TTL 默认 24 小时（`ROOMCHECK_DEAD_TTL_SECONDS` 可改）
- 下次查询（Web / MCP / OneBot 统一走 `CheckService`）直接返回 `房间不存在（已失效，跳过重复查询）`，不再发起 Photon 查询（实测 ~20ms vs ~4s）
- 代码再次存活（exit 0）或 `--create` 建房成功时会自动从负缓存移除
- 负缓存文件每次查询按 mtime 重读，多个进程（如 `docker exec` 的 CLI --create）共享一致
- **OneBot 死码复检**：单码查询命中死码缓存 → 立即按 `SingleDead` 模板回复原文，同时后台 `CheckService.CheckAsync(code, ignoreDeadCache: true)` 静默复检；复活则自动清死码缓存并另发 `SingleAlive` 在线语句；多码查询同样在回复后后台复检其中所有死码，复活逐个补发在线语句；并发复检用 `RecheckingCodes` 去重
- **首次 exit=1 复检**：`CheckService.CheckAsync` 对首次「房间不存在/已关闭」（exit 1）等 200ms 自动复检一次，两次都失败才记死码/返回不存在，避免主机刚建房/重建时的瞬时误判
- **查询日志**：每次查询打印 `[check] HH:mm:ss code= region= acct= exit= overload= players= max= total= detail=…`；连接失败/异常/复检也有对应日志

## 下游 AI WebSocket 双向桥（`AiBridge.cs`）

- 配置：数据目录 `ai.config.json`：`url`/`token`（正向，url 为空=不连）、`reverseEnabled`/`reversePort`（反向，默认 18082）、`reverseToken`（反向 Token，首次启动为空时自动生成 48 位 hex 并保存；重启沿用；`POST /api/ai/reset_token` 或面板按钮重置，逻辑同 OneBot 反向 Token/API Key/RSA 密钥）；环境变量 `AI_WS_URL` / `AI_ACCESS_TOKEN` / `AI_REVERSE_ENABLED` / `AI_REVERSE_PORT` / `AI_REVERSE_TOKEN` 仅作初始值；面板「下游 AI（WebSocket 双向）」可改（`GET/POST /api/ai`，管理员）
- 正向：本程序作为 **ClientWebSocket 客户端**连接 AI，自动重连（3 秒）；反向：本程序用 `TcpListener + WebSocket.CreateFromStream(IsServer=true)` 监听，握手校验 `Authorization: Bearer <reverseToken>` 或 `?access_token=<reverseToken>`（失败 401）
- 事件广播给所有已连接的下游 AI（正向 + 反向）；AI 入站动作响应也广播；无任何连接时 `TryForwardEventAsync` 返回 false
- **群 @ / 私聊触发规则**（`messageText` 为 `ExtractText` 结果，@ 段已排除；私聊同规则无 @ 段）：
  - A 仅 @ + 空格/无内容 → 本项目 `SnapshotCodes(group)` 扫群 24h 缓存多码查询
  - B @ + 文字但没有合规房间码 → 不调用本项目功能，`AiBridge.TryForwardEventAsync(rawEventJson)` 转发完整事件；未配置/未连接直接返回（无回复）
  - C @ + 恰好一个合规房间码且只有码和空格（`HasOnlyRoomCodesAndSpaces`）→ 本项目单码查询
  - D @ + 多个合规房间码且只有码和空格 → 本项目每个码按单码依次查询并回复（`BuildReply(... direct=true, singleCode=cr.Code)`）
  - E 带合规房间码但还有其他文字 → 不接管，转发完整事件给 AI
  - 发送给 AI 的是**收到的完整 OneBot 事件 JSON 原文**（`root.GetRawText()`，单条 WebSocket 文本帧，所有 message 段/字段原样保留）
  - `HasNonTextContent(root)`：message 数组里除 `at`/`text`/`reply` 之外的段（image/video/record/face/file/forward 等）或 CQ 字符串里非 at/reply 的 CQ 码都算“有内容”，会走 B/E 转发；消息纯 @+空格 才算 A
  - 不会自动附带历史聊天记录；AI 可通过 OneBot 动作（get_msg / get_group_msg_history / get_image / get_record / get_forward_msg 等，需 OneBot 实现支持）经 `InvokeActionAsync` 转发，响应原样返回
- **入站动作**：AI 发来 `{"action":"...","params":{...},"echo":...}` → `OneBotConnection.FindActive()` 取当前活跃连接（正向/反向均可）→ `InvokeActionAsync` 经 OneBot 发送并等待 echo 响应 → 响应 JSON 的 `echo` 替换为 AI 的 `echo` 后发回 AI；无活跃 OneBot 连接时返回 `{"status":"failed","retcode":503,...}`
- 日志前缀 `[ai]`

## 风控 / 限流备忘

- 每次 `BeginAuthSessionViaCredentialsAsync` 成功都会**再发一封**验证码邮件；旧码不要重复提交，成功一次就保存 refresh token
- `RateLimitExceeded` 既可能在 Begin 阶段出现，也可能在提交验证码（`SendSteamGuardCodeAsync`）阶段出现 → 停手等冷却（30 分钟~数小时）
- `AsyncJobFailedException` = 会话失效/超时/被取消 → 重新发起登录
- 连续 LogOn 约 5 次/分钟量级会被限（实测）→ 用会话缓存 + 复用连接
- 换出口 IP（`STEAM_PROXY`）+ 随机设备指纹可越过部分 IP/设备侧限制，进入 Steam App 确认；账号级限流仍可能生效

## 环境注意

- **WSL UFW** 默认 deny incoming 会拦 `127.0.0.1:18080` → `sudo ufw allow 18080/tcp`
- **WSL2 空闲自动停机**会让 Docker 容器停 → 保活 `wsl.exe -d Ubuntu --exec sleep infinity` + `--restart unless-stopped`
- **WSL mirrored 网络模式**下 Docker 端口映射不可用 → `--network host`
- **Photon** 走 UDP，不受 HTTP 代理影响；DNS 要能解析（host 网络下用 WSL DNS 即可）

## 已知边界（历史）

- 只识大写 8 位房间码（`[A-P][A-Z][A-Z2-9]{6}`）；小写不匹配
- 引用回复 / 合并转发里的正文不在 `message` 文本里，不扫
- 图片、语音、文件等非 text 段不解析
- 缓存只在内存，重启清空
