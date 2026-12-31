namespace PeakRoomStatus
{
    /// <summary>内置 Web 页面（管理员设置/登录 + Steam 登录/二维码 + OneBot 配置 + 查码 + 查询限制）。</summary>
    internal static class WebPage
    {
        internal const string IndexHtml = """
<!doctype html>
<html lang="zh-CN" data-theme="dark">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>PeakRoomStatus</title>
<link rel="stylesheet" href="/pico.min.css">
<style>
  [hidden] { display: none !important; }
  body {
    background: radial-gradient(900px 500px at 8% -10%, rgba(99,102,241,.28), transparent 60%),
                radial-gradient(800px 500px at 100% 0%, rgba(34,211,238,.16), transparent 55%),
                #0a0c11;
    min-height: 100vh;
  }
  main.container { max-width: 1120px; padding: 34px 24px 80px; }
  .hero { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; margin-bottom: 2px; }
  .hero h1 { margin: 0; font-size: 2.1rem; line-height: 1.15; background: linear-gradient(90deg, #a5b4fc, #67e8f9); -webkit-background-clip: text; background-clip: text; color: transparent; }
  .hero .tag { font-size: .72rem; letter-spacing: .4px; padding: 2px 10px; border-radius: 999px; border: 1px solid rgba(103,232,249,.35); color: #67e8f9; white-space: nowrap; }
  .sub { color: #8b93a7; margin: 0 0 22px; font-size: .82rem; }
  .card {
    background: rgba(20,23,31,.78);
    border: 1px solid rgba(255,255,255,.07);
    border-radius: 18px;
    padding: 18px 20px;
    margin-bottom: 16px;
    box-shadow: 0 14px 40px rgba(0,0,0,.38);
    backdrop-filter: blur(8px);
  }
  .card h2 { font-size: 1rem; margin: 0 0 14px; color: #e8ecf5; display: flex; align-items: center; gap: 8px; }
  .card h2::before { content: ""; width: 4px; height: 16px; border-radius: 2px; background: linear-gradient(180deg,#6366f1,#22d3ee); }
  .card .muted { color: #7c8598; font-size: .78rem; margin: 10px 0 0; line-height: 1.6; }
  label { color: #a7b0c0; font-size: .8rem; margin-bottom: 10px; }
  label > input, label > select { margin-top: 6px; }
  input:not([type="checkbox"]):not([type="radio"]), textarea, select {
    background: rgba(8,10,15,.65) !important;
    border: 1px solid rgba(255,255,255,.12) !important;
    border-radius: 10px !important;
    color: #e5e9f2 !important;
    box-shadow: none;
  }
  input:not([type="checkbox"]):not([type="radio"]):focus { border-color: #67e8f9 !important; box-shadow: 0 0 0 3px rgba(103,232,249,.16) !important; }
  input::placeholder { color: #5d6678; }
  button {
    width: auto;
    border-radius: 10px;
    font-size: .9rem;
    padding: .55rem 1.05rem;
    margin-bottom: 0;
    cursor: pointer;
  }
  button.primary { background: linear-gradient(135deg, #4f46e5, #0891b2); border: 0; color: #fff; }
  button.primary:hover { filter: brightness(1.12); }
  button.ghost { background: rgba(255,255,255,.05); border: 1px solid rgba(255,255,255,.16); color: #cbd5e1; }
  button.ghost:hover { background: rgba(255,255,255,.1); }
  button.small { padding: .2rem .55rem; font-size: .72rem; border-radius: 8px; }
  form > button[type="submit"] { width: 100%; }
  .inline-form { display: flex; align-items: flex-end; gap: 10px; }
  .inline-form .grow { flex: 1; margin-bottom: 0; }
  .inline-form button { width: auto !important; flex: none; }
  .grid2 { display: grid; grid-template-columns: repeat(auto-fit, minmax(240px, 1fr)); gap: 4px 18px; }
  .grid-cards { display: grid; grid-template-columns: repeat(auto-fit, minmax(420px, 1fr)); gap: 16px; margin-bottom: 16px; }
  .grid-cards .card { margin-bottom: 0; }
  @media (max-width: 900px) {
    main.container { max-width: 100%; padding: 22px 14px 60px; }
    .grid-cards { grid-template-columns: 1fr; }
  }
  label.check { display: flex; align-items: center; gap: 8px; cursor: pointer; }
  label.check input[type="checkbox"] { width: 16px; height: 16px; margin: 0; flex: none; accent-color: #6366f1; }
  .status-row { display: flex; align-items: center; gap: 12px; flex-wrap: wrap; }
  .pill { flex: none; font-size: .75rem; padding: 3px 12px; border-radius: 999px; border: 1px solid; white-space: nowrap; }
  .pill.ok { color: #34d399; border-color: rgba(52,211,153,.4); background: rgba(52,211,153,.1); }
  .pill.warn { color: #fbbf24; border-color: rgba(251,191,36,.4); background: rgba(251,191,36,.1); }
  .pill.bad { color: #f87171; border-color: rgba(248,113,113,.4); background: rgba(248,113,113,.1); }
  .pill.muted { color: #94a3b8; border-color: rgba(148,163,184,.35); background: rgba(148,163,184,.08); }
  .status-text { margin: 0; font-size: .85rem; color: #c3cad8; word-break: break-word; }
  #checkOut, pre {
    white-space: pre-wrap; word-break: break-word; font-size: .75rem;
    background: #07090d; border: 1px solid rgba(255,255,255,.08);
    border-radius: 10px; padding: 12px; margin: 12px 0 0; max-height: 320px; overflow: auto;
    color: #c7d2e0;
  }
  #qrBox { text-align: center; margin-bottom: 12px; }
  #qrBox img { background: #fff; border-radius: 12px; padding: 6px; width: 220px; height: 220px; }
  .chip-list { margin-top: 12px; }
  .chip { display: inline-flex; align-items: center; gap: 6px; margin: 0 6px 6px 0; padding: 3px 6px 3px 10px; border-radius: 999px; background: rgba(99,102,241,.14); border: 1px solid rgba(99,102,241,.32); color: #c7d2fe; font-size: .78rem; }
  .footer-actions { display: flex; justify-content: flex-end; margin-top: 4px; }
  .acct-row { display: flex; flex-wrap: wrap; gap: 8px; align-items: center; padding: 8px 0; border-bottom: 1px solid rgba(255,255,255,.06); }
  .acct-info { flex: 1 1 100%; font-size: .8rem; color: #c7d2e0; }
  .acct-weight, .acct-priority { width: 90px !important; margin: 0 !important; }
  #repliesSec input, #repliesSec textarea { font-size: .76rem !important; }
  #repliesSec textarea { min-height: 3.2em; resize: vertical; }
  #toast { position: fixed; right: 18px; bottom: 18px; z-index: 9999; display: flex; flex-direction: column; gap: 8px; pointer-events: none; }
  .toast-item { pointer-events: auto; background: rgba(20,23,31,.96); border: 1px solid rgba(255,255,255,.12); border-left: 3px solid #6366f1; border-radius: 10px; padding: 10px 14px; font-size: .82rem; color: #e2e8f0; box-shadow: 0 10px 30px rgba(0,0,0,.4); max-width: 360px; }
  .toast-item.err { border-left-color: #f87171; }
  .toast-item.ok { border-left-color: #34d399; }
  .foot { text-align: center; color: #6b7280; font-size: .75rem; margin-top: 8px; padding-bottom: 10px; }
  .foot a { color: #93c5fd; text-decoration: none; }
  code { color: #93c5fd; background: rgba(59,130,246,.1); border-radius: 6px; padding: 1px 6px; font-size: .8rem; word-break: break-all; }
  @media (max-width: 520px) { .inline-form { flex-wrap: wrap; } }
</style>
</head>
<body>
<main class="container">
  <header class="hero">
    <h1>PeakRoomStatus</h1>
    <span class="tag">PEAK · SteamKit2</span>
  </header>
  <p class="sub">PEAK 房间码存活检测 · SteamKit2 协议登录 · 不需要 Steam 客户端</p>

  <section id="adminSetupSec" class="card" hidden>
    <h2>首次启动 · 设置管理员密码</h2>
    <form id="adminSetupForm">
      <div class="grid2">
        <label>管理员密码<input name="password" type="password" minlength="6" required autocomplete="new-password"></label>
        <label>确认密码<input name="confirm" type="password" minlength="6" required autocomplete="new-password"></label>
      </div>
      <button type="submit" class="primary">设置管理员密码</button>
    </form>
    <p class="muted">设置后，访问页面与查询房间码都需要先用这个密码登录。</p>
  </section>

  <section id="adminLoginSec" class="card" hidden>
    <h2>管理员登录</h2>
    <form id="adminLoginForm">
      <label>管理员密码<input name="password" type="password" required autocomplete="current-password"></label>
      <button type="submit" class="primary">登录</button>
    </form>
  </section>

  <div id="appArea" hidden>
    <section class="card">
      <div class="status-row">
        <span id="statePill" class="pill muted">读取中</span>
        <p id="statusText" class="status-text">加载中…</p>
        <button type="button" id="steamLogoutBtn" class="ghost small" style="margin-left:auto;flex:none" hidden>退出 Steam 登录</button>
      </div>
    </section>

    <section id="accountsSec" class="card">
      <h2>Steam 账号与负载模式</h2>
      <p class="muted">多账号：登录新账号后会自动加入列表。主备模式 = 主账号优先、失败切到备账号；负载均衡模式 = 按权重比例轮流分配；优先级模式 = 数字越低优先级越高，同优先级的账号按权重负载均衡，低优先级账号作兜底。Web 查码始终插队到队列最前。</p>
      <form id="accountsModeForm" class="inline-form">
        <label class="grow">负载模式
          <select name="mode" id="accountsMode">
            <option value="failover">主备模式</option>
            <option value="balance">负载均衡模式</option>
            <option value="priority">优先级模式（数字越低优先级越高，同级按权重负载均衡）</option>
          </select>
        </label>
        <button type="submit" class="primary">保存模式</button>
      </form>
      <div id="accountsList" class="muted" style="margin-top:12px"></div>
      <button type="button" id="showLoginFormsBtn" class="ghost" style="margin-top:10px">登录新账号</button>
    </section>

    <div class="grid-cards" id="loginCards">
      <section id="loginSec" class="card">
        <h2>Steam 登录</h2>
        <form id="loginForm">
          <label>Steam 账号名<input name="username" autocomplete="username" required></label>
          <label>密码<input name="password" type="password" autocomplete="current-password" required></label>
          <label>验证码（Steam Guard，可选）<input name="code" maxlength="10" autocomplete="one-time-code" placeholder="邮箱/手机令牌验证码，没有可留空"></label>
          <button type="submit" id="loginBtn" class="primary">登录</button>
        </form>
        <p class="muted">凭据只用于向 Steam 登录，不会写入磁盘；成功后只保存 refresh token / GuardData 到会话文件。</p>
      </section>

      <section id="qrSec" class="card">
        <h2>二维码登录</h2>
        <div id="qrBox" hidden>
          <img id="qrImg" alt="Steam 登录二维码" width="220" height="220">
        </div>
        <button type="button" id="qrBtn" class="primary">生成登录二维码</button>
        <p class="muted">用 Steam 手机 App 扫一扫并确认登录；二维码会自动刷新，过期请重新生成。</p>
      </section>
    </div>

    <section id="codeSec" class="card" hidden>
      <h2>Steam Guard</h2>
      <p id="codeMsg" class="muted"></p>
      <form id="codeForm">
        <label>验证码<input name="code" maxlength="10" required autocomplete="one-time-code"></label>
        <button type="submit" class="primary">提交</button>
      </form>
    </section>

    <section id="checkSec" class="card" hidden>
      <h2>查房间码</h2>
      <form id="checkForm" class="inline-form">
        <label class="grow">8 位房间码<input name="code" maxlength="8" required placeholder="例如 PA7DCFFL"></label>
        <button type="submit" class="primary">查询</button>
      </form>
      <pre id="checkOut" hidden></pre>
    </section>

    <section id="onebotSec" class="card">
      <h2>OneBot 11 配置</h2>
      <form id="onebotForm">
        <div class="grid2">
          <label>正向 WebSocket 地址（可选）<input name="url" placeholder="ws://127.0.0.1:3001" autocomplete="off"></label>
          <label>正向 Access Token（可选）<input name="token" type="password" autocomplete="off" placeholder="未设置"></label>
        </div>
        <label class="check"><input type="checkbox" name="clear_token" value="1"> 清空正向 Access Token</label>
        <div class="grid2" style="margin-top:8px">
          <label class="check" style="margin-bottom:10px"><input type="checkbox" id="reverseEnabled" value="1"> 启用反向 WebSocket（OneBot 主动连接本服务）</label>
          <label>反向 WebSocket 端口<input name="reversePort" type="number" min="1" max="65535" value="18081"></label>
        </div>
        <label>反向 WS Token（首次启动自动生成，重启保持不变；可手动重置）<input id="reverseToken" readonly spellcheck="false" style="font-family:ui-monospace,Consolas,monospace" autocomplete="off"></label>
        <div class="inline-form" style="margin-top:8px">
          <button type="button" id="copyReverseTokenBtn" class="ghost">复制反向 Token</button>
          <button type="button" id="resetReverseTokenBtn" class="ghost">重置反向 Token</button>
        </div>
        <button type="submit" id="onebotBtn" class="primary" style="margin-top:10px">保存并重连</button>
      </form>
      <p id="onebotStatus" class="muted"></p>
      <p class="muted">正向：本程序连到你 OneBot 的 ws 地址；反向：OneBot 连到本程序 <code>ws://&lt;主机&gt;:&lt;反向端口&gt;/</code>，请求头加 <code>Authorization: Bearer &lt;反向Token&gt;</code>（或 URL 带 <code>?access_token=&lt;反向Token&gt;</code>）。反向 Token 仅首次启动自动生成，之后重启保持不变；需要更换可点「重置反向 Token」（旧 Token 立即失效，OneBot 端需同步更新）。正向和反向可同时开启（同一条消息经两条连接重复推送时会自动去重，不会重复回复）。正向地址留空且不启用反向 = 停用 OneBot 桥。</p>
    </section>

    <section id="aiSec" class="card">
      <h2>下游 AI（WebSocket 双向）</h2>
      <form id="aiForm">
        <div class="grid2">
          <label>正向 WebSocket 地址（可选，本程序连接 AI）<input name="url" placeholder="ws://127.0.0.1:8080/ws" autocomplete="off"></label>
          <label>正向 Access Token（可选）<input name="token" type="password" autocomplete="off" placeholder="未设置"></label>
        </div>
        <label class="check"><input type="checkbox" name="clear_token" value="1"> 清空正向 Access Token</label>
        <div class="grid2" style="margin-top:8px">
          <label class="check" style="margin-bottom:10px"><input type="checkbox" id="aiReverseEnabled" value="1"> 启用反向 WebSocket（下游 AI 主动连接本服务）</label>
          <label>反向 WebSocket 端口<input name="reversePort" type="number" min="1" max="65535" value="18082"></label>
        </div>
        <label>反向 WS Token（首次启动自动生成，重启保持不变；可手动重置）<input id="aiReverseToken" readonly spellcheck="false" style="font-family:ui-monospace,Consolas,monospace" autocomplete="off"></label>
        <div class="inline-form" style="margin-top:8px">
          <button type="button" id="copyAiTokenBtn" class="ghost">复制反向 Token</button>
          <button type="button" id="resetAiTokenBtn" class="ghost">重置反向 Token</button>
        </div>
        <button type="submit" id="aiBtn" class="primary" style="margin-top:10px">保存并重连</button>
      </form>
      <p id="aiStatus" class="muted"></p>
      <p class="muted">正向和反向可同时开启；反向：下游 AI 连接 <code>ws://&lt;主机&gt;:&lt;反向端口&gt;/</code>，请求头加 <code>Authorization: Bearer &lt;反向Token&gt;</code>（或 URL 带 <code>?access_token=&lt;反向Token&gt;</code>）。反向 Token 仅首次启动自动生成并保存，重启保持不变，可手动重置。群 @ / 私聊触发规则（@ 信息默认排除）：<b>仅空格/无内容（群 @ 即仅 @ + 空格）</b> → 本项目扫描 24h 缓存多码查询；<b>仅一个合规房间码和空格</b> → 本项目单码查询；<b>仅多个合规房间码和空格</b> → 每个码按单码依次回复；<b>有文字但无合规房间码</b> 或 <b>有房间码但还有其他文字</b> → 不调用本项目功能，把完整 OneBot 事件 JSON 原样转发给下游 AI（未连接则无回复）。AI 可通过同一连接发送 OneBot 动作 JSON（如 <code>{"action":"send_group_msg","params":{...},"echo":"..."}</code>），本程序经当前 OneBot 连接执行并把响应（echo 换成 AI 的 echo）返回给 AI。正向地址留空且不启用反向 = 停用。</p>
    </section>

    <div class="grid-cards">
      <section id="mcpSec" class="card">
        <h2>MCP 服务</h2>
        <label class="check"><input type="checkbox" id="mcpToggle"> 启用 MCP 服务（默认开启）</label>
        <p class="muted">连接地址：<code id="mcpUrl"></code></p>
        <p id="mcpStatus" class="muted"></p>
      </section>

      <section id="policySec" class="card">
        <h2>免排队账号（QQ）</h2>
        <p class="muted">免排队账号：查询优先插队、无账号冷却、不受群聊多码查询限制。</p>
        <form id="policyForm">
          <div class="inline-form">
            <label class="grow">QQ 号<input name="qq" inputmode="numeric" required autocomplete="off" placeholder="例如 123456789"></label>
            <button type="submit" class="primary">添加</button>
            <button type="button" id="policyRemoveBtn" class="ghost">移除</button>
          </div>
        </form>
        <div id="bypassList" class="muted chip-list"></div>
      </section>
    </div>

    <section id="settingsSec" class="card">
      <h2>时间限制（秒 / 天）</h2>
      <form id="settingsForm">
        <div class="grid2">
          <label>队列等待超时（秒）<input name="queueWaitSeconds" type="number" step="any" min="0.1" required></label>
          <label>同账号冷却（秒，0 = 不限）<input name="accountCooldownSeconds" type="number" step="any" min="0" required></label>
          <label>群聊多码查询冷却（秒，0 = 不限）<input name="groupMultiCooldownSeconds" type="number" step="any" min="0" required></label>
          <label>失效房间码负缓存 TTL（秒）<input name="deadCacheTtlSeconds" type="number" step="any" min="1" required></label>
          <label>聊天房间码缓存 TTL（秒）<input name="codeCacheTtlSeconds" type="number" step="any" min="1" required></label>
          <label>管理员登录会话（天）<input name="adminSessionDays" type="number" step="any" min="0.01" required></label>
          <label>查房并发数（1~50，默认 3）<input name="checkConcurrency" type="number" step="1" min="1" max="50" required></label>
          <label class="check" style="margin-bottom:10px"><input type="checkbox" id="prewarmToggle"> 启动时预热所有 Photon 区域</label>
        </div>
        <button type="submit" class="primary">保存时间限制</button>
      </form>
      <p id="settingsStatus" class="muted"></p>
    </section>

    <section id="repliesSec" class="card">
      <h2>OneBot 回复语句</h2>
      <p class="muted">基础占位符：<code>{code}</code> 房间码；<code>{PlayerNumber}</code> 当前人数/人数上限（如 4/20，条件不满足显示 未知）；<code>{players}</code> 人数数字（未知为空）；<code>{playersText}</code> 人数（如 2人）；<code>{maxPlayers}</code> 人数上限（数字）；<code>{maxPlayersText}</code> 人数上限（如 20人）；满房时以上人数相关占位符统一显示 <code>满人</code>；<code>{full}</code> 满房为 是；<code>{count}</code> 活跃房间数；<code>{cooldown}</code> 冷却时长；<code>{retry}</code> 剩余秒数。<br>
     房间信息：<code>{ascent}</code> 难度层级（数字）；<code>{difficulty}</code> 如 Ascent 3；<code>{customRun}</code> 是否自定义难度（是/否）；<code>{runSettings}</code> 标准 / 自定义；<code>{map}</code> 当前地图段（Beach/Tropics/Alpine/Caldera/TheKiln/Peak/Void）；<code>{scene}</code> 当前场景/关卡（如 Airport、Level_12）；<code>{rotationIndex}</code> 轮替编号；<code>{biomes}</code> 该地图的群系组合（如 海岸/森蕈/雪山/火山）；<code>{variants}</code> 变体名；<code>{mapRaw}</code> / <code>{sceneRaw}</code> / <code>{biomesRaw}</code> / <code>{variantsRaw}</code> 英文原值。<br>
     发送者/查询者：<code>{sender}</code> <code>{senderId}</code> <code>{senderName}</code> 房间码发送者；<code>{querier}</code> <code>{querierId}</code> <code>{querierName}</code> 查询者；房主：<code>{host}</code>/<code>{hostName}</code> 房主昵称、<code>{hostId}</code> 房主 SteamID；所有玩家：<code>{playerNames}</code>（用「、」连接，已排除本程序登录的 Steam 账号）。<br>
     换行：直接回车或写 <code>\n</code>，也可用 <code>{newline}</code> / <code>{nl}</code>。消息段：<code>{reply}</code> 引用触发消息、<code>{at}</code> @触发者、<code>{at:QQ号}</code> @指定人；搭配人的标记：<code>{at:querier}</code>/<code>{reply:querier}</code> 指向查询者（等同 {at}/{reply}），<code>{at:sender}</code>/<code>{reply:sender}</code> 指向该房间码的发送者（列表里每个房间各自生效）。模板里一旦出现这些标记，就不再自动加引用和@，可按需摆放（默认模板已内置 <code>{reply}{at}</code> 前缀，可直接编辑/移动/删除；私聊自动忽略 @ 段）。<br>
     列表回复 = 标题 + 换行 + 每个房间一行。</p>
      <form id="repliesForm">
        <div class="grid2">
          <label>单码在线<textarea name="singleAlive" rows="2"></textarea></label>
          <label>单码不存在<textarea name="singleDead" rows="2"></textarea></label>
          <label>活跃列表标题<textarea name="activeHeader" rows="2"></textarea></label>
          <label>活跃房间行<textarea name="activeLine" rows="2"></textarea></label>
          <label>无活跃房间<textarea name="noActive" rows="2"></textarea></label>
          <label>账号冷却<textarea name="accountCooldown" rows="2"></textarea></label>
          <label>群聊多码冷却<textarea name="groupCooldown" rows="2"></textarea></label>
          <label>服务拥堵<textarea name="overload" rows="2"></textarea></label>
          <label>人数未知<textarea name="playersUnknown" rows="2"></textarea></label>
        </div>
        <button type="submit" class="primary">保存回复语句</button>
      </form>
      <p id="repliesStatus" class="muted"></p>
    </section>

    <section id="transSec" class="card">
      <h2>英文参数翻译</h2>
      <p class="muted">每行一条 <code>英文=中文</code>，用于模板里的 <code>{map}</code> / <code>{scene}</code> / <code>{difficulty}</code>（也支持按空格逐词翻译，如 <code>Ascent=升华</code>）。未配置时原样显示；<code>{mapRaw}</code> / <code>{sceneRaw}</code> 永远显示英文原值。<br>
      目前会拿到的英文参数：<code>{scene}</code> = Airport、Level_0…Level_207（房间属性 curScn）；<code>{map}</code> = Beach / Tropics / Alpine / Caldera / TheKiln / Peak / Void；<code>{biomes}</code> = Shore / Tropics / Alpine / Volcano / Mesa / Roots / Swamp；<code>{variants}</code> = Default / RedBeach / DeepWoods / Spiky…；<code>{difficulty}</code> = Ascent N（可只翻译 Ascent 这个词）。<br>
      <b>翻译值留空</b>（例如写 <code>Shore=</code>）= 从 <code>{biomes}</code> 列表里隐藏该项（默认已内置官方简中：海岸/雨林/雪山/火山/熔炉/顶峰/方山/森蕈/天底）。</p>
      <textarea id="transText" rows="6" spellcheck="false" placeholder="Alpine=高山&#10;Beach=海岸&#10;Airport=机场"></textarea>
      <div class="inline-form" style="margin-top:8px">
        <button type="button" id="saveTransBtn" class="primary">保存翻译</button>
      </div>
      <p id="transStatus" class="muted"></p>
    </section>

    <section id="apiKeySec" class="card">
      <h2>API 密钥（MCP / 脚本）</h2>
      <p class="muted">调用 <code>/mcp</code> 及受保护接口时必须携带本站密钥：请求头 <code>X-API-Key: 密钥</code> 或 <code>Authorization: Bearer 密钥</code>；没有或不正确会直接拒绝（不进入查码队列）。密钥首次启动自动生成并持久化（<code>apikey.txt</code>），重启保持不变；重置后旧密钥立即失效。</p>
      <input id="apiKeyBox" readonly spellcheck="false" style="font-family:ui-monospace,Consolas,monospace">
      <div class="inline-form" style="margin-top:10px">
        <button type="button" id="copyApiKeyBtn" class="ghost">复制密钥</button>
        <button type="button" id="resetApiKeyBtn" class="ghost">重置密钥</button>
      </div>
      <p id="apiKeyStatus" class="muted"></p>
    </section>

    <section id="cryptoKeySec" class="card">
      <h2>加密公钥（脚本用）</h2>
      <p class="muted">脚本调用 Web 接口时，可手动用公钥加密字段：字段值 = <code>enc:</code> + base64(RSA-OAEP-SHA256(原文))；密钥对首次启动自动生成并持久化到数据目录 <code>webcrypto_key.pem</code>，重启保持不变，只有点「重置密钥」才重新生成（重置后旧密文全部失效，其他已打开的页面需要刷新）。</p>
      <textarea id="pubKeyPem" rows="6" readonly spellcheck="false" style="font-size:.72rem;font-family:ui-monospace,Consolas,monospace"></textarea>
      <div class="inline-form" style="margin-top:10px">
        <button type="button" id="copyPubKeyBtn" class="ghost">复制公钥</button>
        <button type="button" id="resetKeyBtn" class="ghost">重置密钥</button>
      </div>
      <p id="cryptoKeyStatus" class="muted"></p>
    </section>

    <div class="footer-actions">
      <button type="button" id="logoutBtn" class="ghost">退出管理员</button>
    </div>
  </div>
</main>
<footer class="foot">PeakRoomStatus · <a href="https://github.com/Nov-MaoL/PeakRoomStatus" target="_blank" rel="noopener">GitHub</a></footer>
<div id="toast"></div>
<script>
const $ = id => document.getElementById(id);
function notify(msg, kind) {
  const box = document.getElementById('toast');
  if (!box) return;
  const el = document.createElement('div');
  el.className = 'toast-item' + (kind ? ' ' + kind : '');
  el.textContent = String(msg);
  box.appendChild(el);
  setTimeout(() => { el.style.transition = 'opacity .3s'; el.style.opacity = '0'; setTimeout(() => el.remove(), 320); }, 3200);
}
function autoGrow(el) { try { el.style.height = 'auto'; el.style.height = Math.max(el.scrollHeight, 40) + 'px'; } catch (e) {} }
document.querySelectorAll('#repliesSec textarea').forEach(t => { t.addEventListener('input', () => autoGrow(t)); autoGrow(t); });
let timer = null;
let onebotLoaded = false;
let aiLoaded = false;
let mcpLoaded = false;
let settingsLoaded = false;
let policyLoaded = false;
let repliesLoaded = false;
let transLoaded = false;
let cryptoKeyLoaded = false;
let apiKeyLoaded = false;
let accountsLoaded = false;
let forceLoginForms = false;
let lastStatus = null;
let adminLoggedIn = false;

// ---------- 前端加密：RSA-OAEP(SHA-256)，纯 JS（BigInt + SHA-256），不依赖安全上下文 ----------
let rsaPub = null;
async function loadRsa() {
  const r = await fetch('/api/crypto', { cache: 'no-store' });
  if (!r.ok) throw new Error('获取公钥失败');
  rsaPub = await r.json();
}
function b64ToBytes(s) { const bin = atob(s); const out = new Uint8Array(bin.length); for (let i = 0; i < bin.length; i++) out[i] = bin.charCodeAt(i); return out; }
function bytesToB64(b) { let s = ''; for (let i = 0; i < b.length; i++) s += String.fromCharCode(b[i]); return btoa(s); }
function bytesToBigInt(b) { let x = 0n; for (let i = 0; i < b.length; i++) x = (x << 8n) | BigInt(b[i]); return x; }
function bigIntToBytes(x, len) { const out = new Uint8Array(len); for (let i = len - 1; i >= 0; i--) { out[i] = Number(x & 255n); x >>= 8n; } return out; }
function modPow(b, e, m) { let r = 1n; b %= m; while (e > 0n) { if (e & 1n) r = (r * b) % m; b = (b * b) % m; e >>= 1n; } return r; }
const SHA_K = new Uint32Array([
  0x428a2f98,0x71374491,0xb5c0fbcf,0xe9b5dba5,0x3956c25b,0x59f111f1,0x923f82a4,0xab1c5ed5,
  0xd807aa98,0x12835b01,0x243185be,0x550c7dc3,0x72be5d74,0x80deb1fe,0x9bdc06a7,0xc19bf174,
  0xe49b69c1,0xefbe4786,0x0fc19dc6,0x240ca1cc,0x2de92c6f,0x4a7484aa,0x5cb0a9dc,0x76f988da,
  0x983e5152,0xa831c66d,0xb00327c8,0xbf597fc7,0xc6e00bf3,0xd5a79147,0x06ca6351,0x14292967,
  0x27b70a85,0x2e1b2138,0x4d2c6dfc,0x53380d13,0x650a7354,0x766a0abb,0x81c2c92e,0x92722c85,
  0xa2bfe8a1,0xa81a664b,0xc24b8b70,0xc76c51a3,0xd192e819,0xd6990624,0xf40e3585,0x106aa070,
  0x19a4c116,0x1e376c08,0x2748774c,0x34b0bcb5,0x391c0cb3,0x4ed8aa4a,0x5b9cca4f,0x682e6ff3,
  0x748f82ee,0x78a5636f,0x84c87814,0x8cc70208,0x90befffa,0xa4506ceb,0xbef9a3f7,0xc67178f2
]);
function sha256(msg) {
  const H = new Uint32Array([0x6a09e667,0xbb67ae85,0x3c6ef372,0xa54ff53a,0x510e527f,0x9b05688c,0x1f83d9ab,0x5be0cd19]);
  const ml = msg.length * 8;
  const padded = new Uint8Array(((msg.length + 9 + 63) >> 6) << 6);
  padded.set(msg); padded[msg.length] = 0x80;
  const dv = new DataView(padded.buffer);
  dv.setUint32(padded.length - 8, Math.floor(ml / 4294967296) >>> 0);
  dv.setUint32(padded.length - 4, ml >>> 0);
  const W = new Uint32Array(64);
  for (let off = 0; off < padded.length; off += 64) {
    for (let t = 0; t < 16; t++) W[t] = dv.getUint32(off + t * 4);
    for (let t = 16; t < 64; t++) {
      const a = W[t - 15], b = W[t - 2];
      const s0 = ((a >>> 7) | (a << 25)) ^ ((a >>> 18) | (a << 14)) ^ (a >>> 3);
      const s1 = ((b >>> 17) | (b << 15)) ^ ((b >>> 19) | (b << 13)) ^ (b >>> 10);
      W[t] = (W[t - 16] + s0 + W[t - 7] + s1) >>> 0;
    }
    let a = H[0], b = H[1], c = H[2], d = H[3], e = H[4], f = H[5], g = H[6], h = H[7];
    for (let t = 0; t < 64; t++) {
      const S1 = ((e >>> 6) | (e << 26)) ^ ((e >>> 11) | (e << 21)) ^ ((e >>> 25) | (e << 7));
      const ch = (e & f) ^ (~e & g);
      const t1 = (h + S1 + ch + SHA_K[t] + W[t]) >>> 0;
      const S0 = ((a >>> 2) | (a << 30)) ^ ((a >>> 13) | (a << 19)) ^ ((a >>> 22) | (a << 10));
      const maj = (a & b) ^ (a & c) ^ (b & c);
      const t2 = (S0 + maj) >>> 0;
      h = g; g = f; f = e; e = (d + t1) >>> 0; d = c; c = b; b = a; a = (t1 + t2) >>> 0;
    }
    H[0] = (H[0] + a) >>> 0; H[1] = (H[1] + b) >>> 0; H[2] = (H[2] + c) >>> 0; H[3] = (H[3] + d) >>> 0;
    H[4] = (H[4] + e) >>> 0; H[5] = (H[5] + f) >>> 0; H[6] = (H[6] + g) >>> 0; H[7] = (H[7] + h) >>> 0;
  }
  const out = new Uint8Array(32);
  for (let i = 0; i < 8; i++) { out[i * 4] = H[i] >>> 24; out[i * 4 + 1] = (H[i] >>> 16) & 255; out[i * 4 + 2] = (H[i] >>> 8) & 255; out[i * 4 + 3] = H[i] & 255; }
  return out;
}
function mgf1(seed, len) {
  const out = new Uint8Array(len);
  let counter = 0, pos = 0;
  while (pos < len) {
    const buf = new Uint8Array(seed.length + 4);
    buf.set(seed);
    buf[seed.length] = (counter >>> 24) & 255; buf[seed.length + 1] = (counter >>> 16) & 255;
    buf[seed.length + 2] = (counter >>> 8) & 255; buf[seed.length + 3] = counter & 255;
    const h = sha256(buf);
    const take = Math.min(h.length, len - pos);
    out.set(h.subarray(0, take), pos);
    pos += take; counter++;
  }
  return out;
}
async function rsaEncrypt(text) {
  if (!rsaPub) await loadRsa();
  const n = bytesToBigInt(b64ToBytes(rsaPub.n));
  const e = bytesToBigInt(b64ToBytes(rsaPub.e));
  const k = b64ToBytes(rsaPub.n).length;
  const msg = new TextEncoder().encode(text);
  const hLen = 32;
  if (msg.length > k - 2 * hLen - 2) throw new Error('输入内容过长');
  const lHash = sha256(new Uint8Array(0));
  const psLen = k - msg.length - 2 * hLen - 2;
  const DB = new Uint8Array(k - hLen - 1);
  DB.set(lHash, 0);
  DB[hLen + psLen] = 1;
  DB.set(msg, hLen + psLen + 1);
  const seed = new Uint8Array(hLen);
  crypto.getRandomValues(seed);
  const dbMask = mgf1(seed, k - hLen - 1);
  const maskedDB = new Uint8Array(DB.length);
  for (let i = 0; i < DB.length; i++) maskedDB[i] = DB[i] ^ dbMask[i];
  const seedMask = mgf1(maskedDB, hLen);
  const maskedSeed = new Uint8Array(hLen);
  for (let i = 0; i < hLen; i++) maskedSeed[i] = seed[i] ^ seedMask[i];
  const EM = new Uint8Array(k);
  EM[0] = 0;
  EM.set(maskedSeed, 1);
  EM.set(maskedDB, 1 + hLen);
  return bytesToB64(bigIntToBytes(modPow(bytesToBigInt(EM), e, n), k));
}
async function encField(v) {
  if (v === null || v === undefined) return '';
  v = String(v);
  if (v === '') return '';
  try { return 'enc:' + await rsaEncrypt(v); }
  catch (e) { if (String(e && e.message || '').indexOf('过长') >= 0) return v; throw e; }
}
async function postEnc(url, fields, plainKeys) {
  const out = {};
  for (const k of Object.keys(fields)) {
    if (plainKeys && plainKeys.indexOf(k) >= 0) out[k] = fields[k] == null ? '' : String(fields[k]);
    else out[k] = await encField(fields[k]);
  }
  return post(url, out);
}

// ---------- 基础请求 ----------
async function getStatus() {
  const r = await fetch('/api/status', { cache: 'no-store' });
  return r.json();
}
async function post(url, data) {
  const r = await fetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams(data)
  });
  return r.json();
}

// ---------- 管理员 ----------
async function refreshAdmin() {
  try {
    const s = await (await fetch('/api/admin/status', { cache: 'no-store' })).json();
    if (!s.initialized) {
      $('adminSetupSec').hidden = false; $('adminLoginSec').hidden = true; $('appArea').hidden = true;
      adminLoggedIn = false; return;
    }
    if (!s.loggedIn) {
      $('adminSetupSec').hidden = true; $('adminLoginSec').hidden = false; $('appArea').hidden = true;
      adminLoggedIn = false; return;
    }
    $('adminSetupSec').hidden = true; $('adminLoginSec').hidden = true; $('appArea').hidden = false;
    if (!adminLoggedIn) {
      adminLoggedIn = true;
      try { await loadRsa(); } catch (e) {}
      poll();
    }
  } catch (e) { }
}
$('adminSetupForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  if ((f.get('password') || '') !== (f.get('confirm') || '')) { notify('两次输入的密码不一致'); return; }
  try {
    const r = await postEnc('/api/admin/setup', { password: f.get('password') });
    if (r.error) { notify(r.error); return; }
    ev.target.reset();
    await refreshAdmin();
  } catch (e) { notify('提交失败: ' + e.message); }
});
$('adminLoginForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  try {
    const r = await postEnc('/api/admin/login', { password: f.get('password') });
    if (r.error) { notify(r.error); return; }
    ev.target.reset();
    await refreshAdmin();
  } catch (e) { notify('提交失败: ' + e.message); }
});
$('logoutBtn').addEventListener('click', async () => {
  try { await post('/api/admin/logout', {}); } catch (e) { }
  location.reload();
});
$('steamLogoutBtn').addEventListener('click', async () => {
  if (!confirm('确定退出 Steam 登录吗？（会删除会话缓存）')) return;
  try {
    const s = await post('/api/steam/logout', {});
    if (s.error) { $('statusText').textContent = s.error; return; }
    render(s);
  } catch (e) { $('statusText').textContent = '退出失败: ' + e; }
});

// ---------- 主界面 ----------
function render(s) {
  const waitingCode = s.state === 'WaitingEmailCode' || s.state === 'WaitingDeviceCode';
  const inProgress = ['Starting', 'WaitingQrScan', 'WaitingEmailCode', 'WaitingDeviceCode', 'WaitingConfirmation'].includes(s.state);
  const loggedIn = s.state === 'LoggedIn' || s.state === 'Success';
  const pill = $('statePill');
  if (pill) {
    pill.textContent = loggedIn ? '已登录' : (s.state === 'Error' ? '出错' : (inProgress ? '进行中' : (s.state === 'Idle' ? '未登录' : (s.state || '…'))));
    pill.className = 'pill ' + (loggedIn ? 'ok' : (s.state === 'Error' ? 'bad' : (inProgress ? 'warn' : 'muted')));
  }
  $('statusText').textContent = s.message || '';
  $('codeSec').hidden = !waitingCode;
  if (waitingCode) $('codeMsg').textContent = s.message;
  $('checkSec').hidden = !s.hasSession;
  // 已登录时隐藏 Steam 登录 / 二维码登录（点「登录新账号」可临时展开），只显示「退出 Steam 登录」
  const wasLoggedIn = lastStatus && (lastStatus.state === 'LoggedIn' || lastStatus.state === 'Success');
  lastStatus = s;
  if (!wasLoggedIn && loggedIn) { forceLoginForms = false; loadAccounts(true); }
  if (wasLoggedIn && !loggedIn) { forceLoginForms = false; loadAccounts(true); }
  $('loginCards').hidden = loggedIn && !forceLoginForms;
  $('steamLogoutBtn').hidden = !loggedIn;
  if (!accountsLoaded) loadAccounts();
  $('loginForm').hidden = inProgress;
  $('loginBtn').disabled = inProgress;
  const showQr = s.state === 'WaitingQrScan' && s.qr;
  $('qrBox').hidden = !showQr;
  if (showQr) $('qrImg').src = s.qr;
  $('qrBtn').disabled = inProgress;
  if (!onebotLoaded) loadOneBot();
  if (!aiLoaded) loadAi();
  if (!mcpLoaded) loadMcp();
  if (!settingsLoaded) loadSettings();
  if (!policyLoaded) loadPolicy();
  if (!repliesLoaded) loadReplies();
  if (!transLoaded) loadTranslations();
  if (!cryptoKeyLoaded) loadCryptoKey();
  if (!apiKeyLoaded) loadApiKey();
}
async function loadApiKey() {
  apiKeyLoaded = true;
  try {
    const r = await fetch('/api/apikey', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('apiKeyStatus').textContent = j.error; return; }
    $('apiKeyBox').value = j.key || '';
  } catch (e) { $('apiKeyStatus').textContent = '获取 API 密钥失败: ' + e; }
}
$('copyApiKeyBtn').addEventListener('click', async () => {
  const input = $('apiKeyBox');
  try {
    await navigator.clipboard.writeText(input.value);
    $('apiKeyStatus').textContent = '已复制密钥';
  } catch (e) {
    input.select();
    try { document.execCommand('copy'); $('apiKeyStatus').textContent = '已复制密钥'; }
    catch (e2) { $('apiKeyStatus').textContent = '复制失败，请手动全选复制'; }
  }
});
$('resetApiKeyBtn').addEventListener('click', async () => {
  if (!confirm('确定重置 API 密钥？重置后旧密钥立即失效。')) return;
  try {
    const j = await post('/api/apikey/reset', {});
    if (j.error) { $('apiKeyStatus').textContent = j.error; return; }
    $('apiKeyBox').value = j.key || '';
    $('apiKeyStatus').textContent = '已重置，旧密钥已失效';
  } catch (e) { $('apiKeyStatus').textContent = '重置失败: ' + e.message; }
});
async function loadCryptoKey() {
  cryptoKeyLoaded = true;
  try {
    const r = await fetch('/api/crypto', { cache: 'no-store' });
    const j = await r.json();
    if (j.pem) $('pubKeyPem').value = j.pem;
    else if (j.n && j.e) $('pubKeyPem').value = 'n=' + j.n + '\ne=' + j.e;
  } catch (e) { $('cryptoKeyStatus').textContent = '获取公钥失败: ' + e; }
}
$('copyPubKeyBtn').addEventListener('click', async () => {
  const ta = $('pubKeyPem');
  try {
    await navigator.clipboard.writeText(ta.value);
    $('cryptoKeyStatus').textContent = '已复制公钥';
  } catch (e) {
    ta.select();
    try { document.execCommand('copy'); $('cryptoKeyStatus').textContent = '已复制公钥'; }
    catch (e2) { $('cryptoKeyStatus').textContent = '复制失败，请手动全选复制'; }
  }
});
$('resetKeyBtn').addEventListener('click', async () => {
  if (!confirm('确定重置密钥？重置后旧的加密密文全部失效，其他已打开的页面需要刷新。')) return;
  try {
    const j = await post('/api/crypto/reset', {});
    if (j.error) { $('cryptoKeyStatus').textContent = j.error; return; }
    if (j.pem) $('pubKeyPem').value = j.pem;
    rsaPub = j;
    $('cryptoKeyStatus').textContent = '已重置，新公钥已生效';
  } catch (e) { $('cryptoKeyStatus').textContent = '重置失败: ' + e.message; }
});
async function loadReplies() {
  repliesLoaded = true;
  try {
    const r = await fetch('/api/replies', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('repliesStatus').textContent = j.error; return; }
    const f = $('repliesForm');
    for (const k of ['singleAlive', 'singleDead', 'activeHeader', 'activeLine', 'noActive', 'accountCooldown', 'groupCooldown', 'overload', 'playersUnknown']) f[k].value = j[k] == null ? '' : j[k];
    document.querySelectorAll('#repliesSec textarea').forEach(autoGrow);
    $('repliesStatus').textContent = '';
  } catch (e) { $('repliesStatus').textContent = '获取回复语句失败: ' + e; }
}
$('repliesForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  const keys = ['singleAlive', 'singleDead', 'activeHeader', 'activeLine', 'noActive', 'accountCooldown', 'groupCooldown', 'overload', 'playersUnknown'];
  const body = {};
  for (const k of keys) body[k] = f.get(k) == null ? '' : f.get(k);
  try {
    const r = await postEnc('/api/replies', body);
    if (r.error) { $('repliesStatus').textContent = r.error; return; }
    $('repliesStatus').textContent = '已保存并立即生效';
  } catch (e) { $('repliesStatus').textContent = '保存失败: ' + e.message; }
});
async function loadTranslations() {
  transLoaded = true;
  try {
    const r = await fetch('/api/translations', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('transStatus').textContent = j.error; return; }
    $('transText').value = j.text || '';
    $('transStatus').textContent = '';
  } catch (e) { $('transStatus').textContent = '获取翻译表失败: ' + e; }
}
$('saveTransBtn').addEventListener('click', async () => {
  try {
    const r = await post('/api/translations', { text: $('transText').value });
    if (r.error) { $('transStatus').textContent = r.error; return; }
    $('transText').value = r.text || '';
    $('transStatus').textContent = '已保存并立即生效';
  } catch (e) { $('transStatus').textContent = '保存失败: ' + e.message; }
});
async function loadSettings() {
  settingsLoaded = true;
  try {
    const r = await fetch('/api/settings', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('settingsStatus').textContent = j.error; return; }
    const f = $('settingsForm');
    for (const k of ['queueWaitSeconds', 'accountCooldownSeconds', 'groupMultiCooldownSeconds', 'deadCacheTtlSeconds', 'codeCacheTtlSeconds', 'adminSessionDays', 'checkConcurrency']) f[k].value = j[k];
    prewarmToggle.checked = !!j.prewarmRegions;
    $('settingsStatus').textContent = '';
  } catch (e) { $('settingsStatus').textContent = '获取设置失败: ' + e; }
}
$('settingsForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  try {
    const r = await postEnc('/api/settings', {
      queueWaitSeconds: f.get('queueWaitSeconds'), accountCooldownSeconds: f.get('accountCooldownSeconds'),
      groupMultiCooldownSeconds: f.get('groupMultiCooldownSeconds'), deadCacheTtlSeconds: f.get('deadCacheTtlSeconds'),
      codeCacheTtlSeconds: f.get('codeCacheTtlSeconds'), adminSessionDays: f.get('adminSessionDays'), checkConcurrency: f.get('checkConcurrency'), prewarmRegions: prewarmToggle.checked ? '1' : '0'
    });
    if (r.error) { $('settingsStatus').textContent = r.error; return; }
    $('settingsStatus').textContent = '已保存并立即生效';
  } catch (e) { $('settingsStatus').textContent = '保存失败: ' + e.message; }
});
async function loadPolicy() {
  policyLoaded = true;
  try {
    const r = await fetch('/api/policy', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('bypassList').textContent = j.error; return; }
    renderBypass(j);
  } catch (e) { $('bypassList').textContent = '获取免排队名单失败: ' + e; }
}
function renderBypass(j) {
  const box = $('bypassList');
  box.textContent = '';
  const list = j.bypass || [];
  if (list.length === 0) { box.textContent = '当前免排队名单为空'; return; }
  for (const qq of list) {
    const chip = document.createElement('span');
    chip.className = 'chip';
    chip.appendChild(document.createTextNode(qq + ' '));
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'ghost small';
    btn.textContent = '移除';
    btn.addEventListener('click', () => policyAction('remove', qq));
    chip.appendChild(btn);
    box.appendChild(chip);
  }
}
async function policyAction(op, qq) {
  try {
    const r = await postEnc('/api/policy', { op: op, qq: qq });
    if (r.error) { $('bypassList').textContent = r.error; return; }
    renderBypass(r);
  } catch (e) { $('bypassList').textContent = '操作失败: ' + e.message; }
}
$('policyForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  const qq = String(f.get('qq') || '').trim();
  if (!qq) return;
  await policyAction('add', qq);
  ev.target.reset();
});
$('policyRemoveBtn').addEventListener('click', async () => {
  const qq = String($('policyForm').qq.value || '').trim();
  if (!qq) { notify('先在输入框填入要移除的 QQ 号'); return; }
  await policyAction('remove', qq);
  $('policyForm').reset();
});
async function loadAccounts(force) {
  if (accountsLoaded && !force) return;
  accountsLoaded = true;
  try {
    const r = await fetch('/api/accounts', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('accountsList').textContent = j.error; return; }
    renderAccounts(j);
  } catch (e) { $('accountsList').textContent = '获取账号列表失败: ' + e; }
}
function renderAccounts(j) {
  $('accountsMode').value = j.mode || 'failover';
  const box = $('accountsList');
  box.textContent = '';
  const list = j.accounts || [];
  if (list.length === 0) { box.textContent = '还没有账号：点「登录新账号」登录后会自动加入。'; return; }
  for (const a of list) {
    const row = document.createElement('div');
    row.className = 'acct-row';
    const info = document.createElement('span');
    info.className = 'acct-info';
    info.textContent = (a.primary ? '★ ' : '') + a.name + (a.loggedIn ? '（已登录）' : '（未登录）')
      + (a.enabled ? '' : ' [已停用]') + ' · 权重 ' + a.weight + ' · 优先级 ' + (a.priority == null ? 10 : a.priority)
      + (a.steamId ? ' · ' + a.steamId : '');
    row.appendChild(info);
    const w = document.createElement('input');
    w.type = 'number'; w.step = 'any'; w.min = '0.01'; w.value = a.weight; w.className = 'acct-weight';
    row.appendChild(w);
    const mkBtn = (text, fn, disabled) => {
      const b = document.createElement('button');
      b.type = 'button'; b.className = 'ghost small'; b.textContent = text; b.disabled = !!disabled;
      b.addEventListener('click', fn);
      return b;
    };
    row.appendChild(mkBtn('设权重', () => accountsAction({ op: 'weight', id: a.id, weight: w.value })));
    if (j.mode === 'priority') {
      const p = document.createElement('input');
      p.type = 'number'; p.step = '1'; p.value = (a.priority == null ? 10 : a.priority); p.className = 'acct-priority';
      row.appendChild(p);
      row.appendChild(mkBtn('设优先级', () => accountsAction({ op: 'priority', id: a.id, priority: p.value })));
    }
    if (j.mode === 'failover') {
      row.appendChild(mkBtn(a.primary ? '主账号' : '设为主账号', () => accountsAction({ op: 'primary', id: a.id }), a.primary));
    }
    row.appendChild(mkBtn(a.enabled ? '停用' : '启用', () => accountsAction({ op: 'enable', id: a.id, enabled: a.enabled ? '0' : '1' })));
    row.appendChild(mkBtn('移除', () => { if (confirm('确定移除账号 ' + a.name + ' 吗？')) accountsAction({ op: 'remove', id: a.id }); }));
    box.appendChild(row);
  }
}
async function accountsAction(fields) {
  try {
    const r = await postEnc('/api/accounts', fields);
    if (r.error) { $('accountsList').textContent = r.error; return; }
    renderAccounts(r);
  } catch (e) { $('accountsList').textContent = '操作失败: ' + e.message; }
}
$('accountsModeForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  await accountsAction({ op: 'mode', mode: $('accountsMode').value });
});
$('showLoginFormsBtn').addEventListener('click', () => {
  forceLoginForms = !forceLoginForms;
  $('loginCards').hidden = !forceLoginForms && !!(lastStatus && (lastStatus.state === 'LoggedIn' || lastStatus.state === 'Success'));
  if (forceLoginForms) $('loginCards').scrollIntoView({ behavior: 'smooth', block: 'start' });
});
async function loadMcp() {
  mcpLoaded = true;
  try {
    const r = await fetch('/api/mcp', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('mcpStatus').textContent = j.error; return; }
    $('mcpToggle').checked = !!j.enabled;
    $('mcpStatus').textContent = j.enabled ? '已开启' : '已关闭（默认）';
  } catch (e) { $('mcpStatus').textContent = '获取状态失败: ' + e; }
}
$('mcpToggle').addEventListener('change', async () => {
  try {
    const r = await postEnc('/api/mcp', { enabled: $('mcpToggle').checked ? '1' : '0' });
    if (r.error) { $('mcpStatus').textContent = r.error; return; }
    $('mcpToggle').checked = !!r.enabled;
    $('mcpStatus').textContent = r.enabled ? '已开启' : '已关闭（默认）';
  } catch (e) { $('mcpStatus').textContent = '设置失败: ' + e; }
});
function onebotStatusText(j, saved) {
  const parts = [];
  if (j.url) parts.push(j.forwardConnected ? '正向已连接' : (saved ? '正向已保存，连接中…' : '正向已配置，未连接'));
  if (j.reverseEnabled) parts.push('反向' + (j.reverseConnected ? '已连接' : '监听中，端口 ' + j.reversePort));
  if (!parts.length) parts.push('未启用 OneBot（正向/反向都未配置）');
  return parts.join(' · ') + ' · 正向Token：' + (j.hasToken ? '已设置' : '未设置');
}
function applyOnebotState(j, saved) {
  $('onebotForm').url.value = j.url || '';
  $('onebotForm').token.value = '';
  $('onebotForm').token.placeholder = j.hasToken ? '已设置（留空保持不变）' : '未设置';
  $('onebotForm').reversePort.value = j.reversePort || 18081;
  $('reverseEnabled').checked = !!j.reverseEnabled;
  $('reverseToken').value = j.reverseToken || '';
  $('onebotStatus').textContent = onebotStatusText(j, saved);
}
async function loadOneBot() {
  onebotLoaded = true;
  try {
    const r = await fetch('/api/onebot', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('onebotStatus').textContent = j.error; return; }
    applyOnebotState(j, false);
  } catch (e) { $('onebotStatus').textContent = '获取配置失败: ' + e; }
}
function pollSoon() {
  clearTimeout(timer);
  timer = setTimeout(poll, 400);
  setTimeout(poll, 1500);
  setTimeout(poll, 4000);
}
async function poll() {
  if (!adminLoggedIn) return;
  try { render(await getStatus()); } catch (e) { $('statusText').textContent = '状态获取失败: ' + e; }
  timer = setTimeout(poll, 2000);
}
$('loginForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  try {
    const s = await postEnc('/api/login', { username: f.get('username'), password: f.get('password'), code: f.get('code') || '' });
    if (s.error) { $('statusText').textContent = s.error; return; }
    ev.target.reset();
    render(s);
    pollSoon();
  } catch (e) { notify('提交失败: ' + e.message); }
});
$('onebotForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  try {
    const r = await postEnc('/api/onebot', {
      url: f.get('url') || '', token: f.get('token') || '', clear_token: f.get('clear_token') || '',
      reverseEnabled: $('reverseEnabled').checked ? '1' : '0', reversePort: f.get('reversePort') || '18081'
    });
    if (r.error) { $('onebotStatus').textContent = r.error; return; }
    onebotLoaded = true;
    applyOnebotState(r, true);
    $('onebotForm').clear_token.checked = false;
  } catch (e) { $('onebotStatus').textContent = '保存失败: ' + e.message; }
});
$('copyReverseTokenBtn').addEventListener('click', async () => {
  const t = $('reverseToken').value || '';
  if (!t) return;
  try { await navigator.clipboard.writeText(t); $('onebotStatus').textContent = '反向 Token 已复制'; }
  catch (e) { $('reverseToken').select(); try { document.execCommand('copy'); $('onebotStatus').textContent = '反向 Token 已复制'; } catch (e2) { $('onebotStatus').textContent = '复制失败，请手动复制'; } }
});
async function loadAi() {
  aiLoaded = true;
  try {
    const r = await fetch('/api/ai', { cache: 'no-store' });
    const j = await r.json();
    if (j.error) { $('aiStatus').textContent = j.error; return; }
    applyAiState(j, false);
  } catch (e) { $('aiStatus').textContent = '获取配置失败: ' + e; }
}
function applyAiState(j, saved) {
  $('aiForm').url.value = j.url || '';
  $('aiForm').token.value = '';
  $('aiForm').token.placeholder = j.hasToken ? '已设置（留空保持不变）' : '未设置';
  $('aiForm').reversePort.value = j.reversePort || 18082;
  $('aiReverseEnabled').checked = !!j.reverseEnabled;
  $('aiReverseToken').value = j.reverseToken || '';
  const parts = [];
  if (j.url) parts.push(j.forwardConnected ? '正向已连接' : (saved ? '正向已保存，连接中…' : '正向已配置，未连接'));
  if (j.reverseEnabled) parts.push('反向' + (j.reverseConnected ? '已连接' : '监听中，端口 ' + j.reversePort));
  if (!parts.length) parts.push('未配置（已停用）');
  $('aiStatus').textContent = parts.join(' · ') + ' · 正向Token：' + (j.hasToken ? '已设置' : '未设置') + (j.error ? ' · ' + j.error : '');
}
$('aiForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  try {
    const r = await postEnc('/api/ai', {
      url: f.get('url') || '', token: f.get('token') || '', clear_token: f.get('clear_token') || '',
      reverseEnabled: $('aiReverseEnabled').checked ? '1' : '0', reversePort: f.get('reversePort') || '18082'
    });
    if (r.error) { $('aiStatus').textContent = r.error; return; }
    aiLoaded = true;
    applyAiState(r, true);
    $('aiForm').clear_token.checked = false;
  } catch (e) { $('aiStatus').textContent = '保存失败: ' + e.message; }
});
$('copyAiTokenBtn').addEventListener('click', async () => {
  const t = $('aiReverseToken').value || '';
  if (!t) return;
  try { await navigator.clipboard.writeText(t); $('aiStatus').textContent = '反向 Token 已复制'; }
  catch (e) { $('aiReverseToken').select(); try { document.execCommand('copy'); $('aiStatus').textContent = '反向 Token 已复制'; } catch (e2) { $('aiStatus').textContent = '复制失败，请手动复制'; } }
});
$('resetAiTokenBtn').addEventListener('click', async () => {
  if (!confirm('确定重置下游 AI 反向 Token？重置后旧 Token 立即失效，AI 端需要更新。')) return;
  try {
    const r = await post('/api/ai/reset_token', {});
    if (r.error) { $('aiStatus').textContent = r.error; return; }
    applyAiState(r, false);
    $('aiStatus').textContent = '反向 Token 已重置 · ' + (r.reverseEnabled ? '反向监听中' : '反向未启用（启用并保存后生效）');
  } catch (e) { $('aiStatus').textContent = '重置失败: ' + e.message; }
});
$('resetReverseTokenBtn').addEventListener('click', async () => {
  if (!confirm('确定重置反向 Token？重置后旧 Token 立即失效，OneBot 端需要更新。')) return;
  try {
    const r = await post('/api/onebot/reset_token', {});
    if (r.error) { $('onebotStatus').textContent = r.error; return; }
    applyOnebotState(r, false);
    $('onebotStatus').textContent = '反向 Token 已重置 · ' + (r.reverseEnabled ? '反向监听中' : '反向未启用（启用并保存后生效）');
  } catch (e) { $('onebotStatus').textContent = '重置失败: ' + e.message; }
});
$('qrBtn').addEventListener('click', async () => {
  const s = await post('/api/qr', {});
  if (s.error) { $('statusText').textContent = s.error; return; }
  render(s);
  pollSoon();
});
$('codeForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  try {
    const s = await postEnc('/api/code', { code: f.get('code') });
    if (s.error) { $('statusText').textContent = s.error; return; }
    ev.target.reset();
    render(s);
    pollSoon();
  } catch (e) { notify('提交失败: ' + e.message); }
});
$('checkForm').addEventListener('submit', async ev => {
  ev.preventDefault();
  const f = new FormData(ev.target);
  $('checkOut').hidden = false;
  $('checkOut').textContent = '查询中…';
  try {
    const r = await postEnc('/check', { code: f.get('code') });
    if (r.error) { $('checkOut').textContent = r.error; return; }
    $('checkOut').textContent = (r.output || '') + '\nexit=' + r.exitCode;
  } catch (e) { $('checkOut').textContent = '查询失败: ' + e.message; }
});

$('mcpUrl').textContent = location.origin + '/mcp';
loadRsa().catch(() => {});
refreshAdmin();
</script>
</body>
</html>
""";
    }
}
