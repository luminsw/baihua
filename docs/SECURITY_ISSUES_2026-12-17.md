# 安全问题清单 · 2026-12-17

> 面向修复跟踪的问题台账。探测方法、响应矩阵与完整结论见 `SECURITY_TEST_2026-12-17.md`。
> 状态：待修复 / 待评估 / 已修复。本文不记录任何口令明文值。

| 编号 | 问题 | 等级 | 状态 |
|------|------|------|------|
| SEC-001 | 签名限流超限返回 503 而非 429 | 低-中 | 已修复 |
| SEC-002 | 局域网整段放行管理 API，且 cli-token 可自助提权 | 中 | 已修复（含 cli-token 代码加固） |
| SEC-003 | 服务环境文件明文存放口令 | 中 | 已修复（权限 0600 + 口令已轮换） |
| SEC-004 | 经 nginx 反代访问 WebUI cli-token 仍可被局域网自助签发 | 中-高 | 已修复 |
| SEC-005 | WebUI `/api/*` 因静态文件扩展名免认证 | 中 | 已修复 |
| SEC-006 | 后端 `/browse` 路径免 HMAC 条件过宽 | 中 | 已修复 |
| SEC-007 | 移动端 HMAC/访问控制路径清单缺漏 | 低-中 | 已修复 |
| SEC-008 | 服务器互联收件箱 / DSH 配置端点未配置口令时 fail-open、非常量时间比较 | 中 | 已修复 |
| SEC-009 | WebUI `/api/*` 限流策略已定义但未挂载 | 低 | 已修复 |
| SEC-010 | WebUI 登录令牌文件 Unix 权限 0644 | 低 | 已修复 |
| SEC-011 | 服务端限流按客户端可控的 `X-Device-Id` 分区，可轮换绕过 | 低-中 | 已修复 |

---

## SEC-001 · 签名限流超限返回 503 而非 429

- **位置**：`services/Baihua.Server/Program.cs` 的 `AddRateLimiter`（`auth-config` / `pair` 策略）。
- **证据**：`auth-config` 策略 `PermitLimit=30/min`；实测同一 `X-Device-Id` 第 31 次起返回 `HTTP 503 Service Unavailable`，无 `Retry-After` 头。对比 WebUI 的 `Program.cs` 已设 `options.RejectionStatusCode = 429`。
- **影响**：限流被客户端/监控系统误判为"服务不可用"，可能触发无意义告警或错误重试。
- **修复建议**：在后端 `AddRateLimiter` 选项中补 `options.RejectionStatusCode = 429;`（与 WebUI 一致）。若需更友好，再补 `Retry-After`。
- **验证**：修复后重复 31 次请求，第 31 次应返回 429。
- **修复记录**（2026-12-17）：在 `services/Baihua.Server/Program.cs` 的 `AddRateLimiter` 中补 `options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;`，与 `Baihua.Web` 对齐。`dotnet build` 0 警告 0 错误，`bh build-restart server` 后实测：同一虚构 `X-Device-Id` 连发 31 次 `POST /mg/auth/config`，前 30 次 401、第 31 次 **429**（修复前为 503）。
- **状态**：已修复。

## SEC-002 · 局域网整段放行管理 API，且 cli-token 可自助提权

- **位置**：`~/.baihua/config/server.env` → `BAIHUA_ADMIN_ALLOWED_NETS=192.168.3.0/24`（本机部署配置，非代码缺陷）。
- **证据**：从同网段非 loopback 源 IP（实测 `192.168.3.19`）无认证访问：
  - `GET /api/devices` → 返回全部已配对设备的 deviceId、设备名、来源 IP、授权时间；
  - `GET /api/logs` → 返回日志内容 + 服务器绝对路径；
  - `POST /api/auth/cli-token` → 可签发一次性令牌，经 `?cli-token=` 换取 `max-age=604800`（7 天）的管理员会话 Cookie，等同 WebUI 完全控制。
- **影响**：信任边界内的任意终端（含访客 Wi-Fi、IoT 设备）可读取设备清单与主机路径，并自助提权到 WebUI 管理员。这是"家庭局域网可信"这一设计选择被整段网段配置放大的结果。
- **修复建议**（按需要选择）：
  1. 若无需局域网直连后端：移除或注释 `BAIHUA_ADMIN_ALLOWED_NETS`（默认仅 loopback），仅经 WebUI 代理访问；
  2. 若只需少数设备：把 `/24` 收窄为多个单 IP CIDR（如 `192.168.3.16/32,192.168.3.19/32`）；
  3. 确认路由器未把 8788/5177 映射到公网；若要公网访问，前置 TLS 与认证。
- **决策**（2026-12-17，用户确认）：信任边界为「全部可信（仅家人手机/电脑）」，处理方式为「收窄到单 IP」。代码层确认：`/mg/*` 移动端路径在 `services/Baihua.Server/Program.cs` 访问控制中间件的 `publicPaths` 中直接放行、不查网段，故收窄**不会影响手机同步**；受网段限制的仅管理 API（`/api/devices`、`/api/logs`、`/api/auth/cli-token` 等）与 `/hubs/*`。loopback 默认放行，无需列入。
- **mac 部署机操作步骤**（需在 `/Users/yanglumin` 机器上执行，当前 Windows 开发机无法直连）：
  1. 查看已配对设备及其最近来源 IP（辅助判断；手机 IP 无需列入，`/mg/*` 不受网段限制）：
     `sqlite3 ~/.baihua/db/baihua.db "SELECT DeviceId, DeviceName, IpAddress, AuthorizedTime FROM AuthorizedDevices WHERE Status='Authorized';"`
  2. 备份并编辑：`cp ~/.baihua/config/server.env ~/.baihua/config/server.env.bak-$(date +%Y%m%d)`，将 `BAIHUA_ADMIN_ALLOWED_NETS=192.168.3.0/24` 改为需直连管理 API 的设备 `/32` 列表，如 `BAIHUA_ADMIN_ALLOWED_NETS=192.168.3.16/32,192.168.3.19/32`（若仅 loopback 则注释整行）。
  3. 生效：`bh restart server`。
  4. 验证：用不在列表的局域网设备访问 `http://<mac-ip>:8788/api/devices` 应返回 403；列表内设备正常。
- **修复记录**（2026-12-17，mac 部署机 192.168.3.19 实测）：
  - **配置侧**：备份 `server.env` 为 `server.env.bak-20261217-105958` 后，将 `BAIHUA_ADMIN_ALLOWED_NETS=192.168.3.0/24` 注释掉，退化为默认「仅 loopback」。用户决策由「收窄到单 IP」进一步收紧为「仅本机 loopback」——手机同步走 `/mg/*`（在访问控制中间件 publicPaths 中）不查网段，不受影响。
  - **代码侧（新发现并一并修复）**：审计中发现 WebUI 的 `/api/auth/cli-token` 端点硬编码放行整个 RFC1918（含 `192.168/16`），不读 `BAIHUA_ADMIN_ALLOWED_NETS`——即使后端收窄，同网段设备仍可通过该端点自助签发 7 天管理员会话。已在 `services/Baihua.Web/Program.cs` 改为 `IsCliTokenSourceAllowed`：第一轮仅放行 loopback、`BAIHUA_ADMIN_ALLOWED_NETS` 显式网段、容器/代理专用网段（10/8、172.16/12、169.254/16），**移除 `192.168/16` 宽泛放行**。**第二轮已进一步移除上述容器网段放行并接入可信代理转发头，见 SEC-004。**
  - **验证**（重建 webui + 重启两服务后，从 `192.168.3.19` 非 loopback 源实测）：
    - `POST /api/auth/cli-token` → **403**（修复前 200，提权链路已断）；
    - `GET /api/devices`、`/api/logs` → **403**；公开端点 `/api/health/simple` → 200；
    - 手机路径 `/mg/auth/config` → 401、`/mg/discovery` → 404（业务响应，非 403，未误伤）；
    - 本机 loopback：cli-token 200、`/api/devices` 200、`/login` 200；
    - XFF 伪造 `8.8.8.8` 访问 `/api/devices` → 403（未绕过）；SEC-001 回归：第 31 次起仍 429、503=0。
  - **环境 caveat**：当前会话沙箱无法操作 launchd，服务由本会话后台托管（`bash launch.sh` 方式，已走正式 env 注入）拉起，PID server 35422 / webui 35585。会话结束后不会自重启，需在正常终端执行 `bh restart server webui` 恢复 launchd 常驻。
- **状态**：已修复（配置 + 代码 + 实测均完成）。

## SEC-003 · 服务环境文件明文存放口令

- **位置**：`~/.baihua/config/server.env`、`~/.baihua/config/webui.env`（含 OpenObserve 口令，值略）。
- **影响**：任何能读取该目录的本地用户/进程可直接取得口令。属本地凭据管理问题，非远端可利用漏洞。
- **修复建议**：`chmod 600` 两个 env 文件；轮换已暴露的口令；如条件允许改用受管理的密钥存储。
- **修复记录**（2026-12-17）：
  - 工具链层：mac/Linux 的 `bh.sh` 生成/注入 `server.env`/`webui.env` 时已 `chmod 0600`（`tools/bh/shared/containers.sh` 的 `oo_inject_env`、`tools/bh/{linux,mac}/native/bh.sh` 的 install 段）；Windows 侧此前漏掉，已在 `tools/bh/win/native/bh.ps1` 的 `Get-OpenObservePassword` 写 `openobserve-password.txt` 后补 `icacls /inheritance:r /grant:r`（仅当前用户 + SYSTEM/Administrators，等价 600），三端一致。改 `.ps1` 后已复查 BOM 保留、语法通过。
  - 本机（Windows）：已对现有的 `%USERPROFILE%\.baihua\openobserve-password.txt` 立即收紧 ACL，验证仅 SYSTEM/Administrators/lumin 可访问，无 Users/Everyone。
  - mac 部署机（`/Users/yanglumin/.baihua`）：历史 `server.env`/`webui.env` 需在该机手动执行 `chmod 600 ~/.baihua/config/server.env ~/.baihua/config/webui.env`（新生成的文件工具链已自动 600）；口令轮换见下「待办」。
- **修复记录补记**（2026-12-17，mac 部署机）：已对 `server.env`、`webui.env` 执行 `chmod 600`，验证两者均为 `-rw-------`。口令轮换未执行——注意 `ZO_ROOT_USER_*` 只对空库首启生效，已初始化的库需进 OpenObserve UI 改 root 口令，或删卷重来会丢数据；此项留给用户决策。
- **口令轮换记录**（2026-12-17 晚，mac 部署机）：用户确认轮换后，通过 OpenObserve 本地 API `PUT /api/default/users/root@localhost.com`（`change_password` + `old_password`/`new_password`）直接修改已初始化库中的 root 口令，未删除数据卷。新口令为 32 位强口令（含大小写/数字/特殊字符，字符集与 `oo_gen_password` 一致，本文不记录值），已写入 `~/.baihua/openobserve-password.txt` 并同步替换 `~/.baihua/config/server.env`、`webui.env` 的 `OpenObserve__Password=` 行，三文件均保持 `0600`。验证：旧口令换取的 Basic Auth 401、新口令 200；容器重启后新口令仍 200；server/webui 重启后向 OpenObserve 推送日志的响应均为 200。（OrbStack 原为停止状态，验证期间临时启动，完成后已停回；服务也已停回。）
- **状态**：已修复（权限 0600 + 口令已轮换）。

## SEC-004 · 经 nginx 反代访问 WebUI cli-token 仍可被局域网自助签发

- **位置**：`services/Baihua.Web/Program.cs`（`UseForwardedHeaders` / `IsCliTokenSourceAllowed`）。
- **证据**（第二轮基线）：局域网 `192.168.3.19` 经本机 nginx `:80` 访问 `POST /api/auth/cli-token` 返回 **200**（第一轮只测了直连 5177 的 403）；经 nginx 伪造 `X-Forwarded-For: 127.0.0.1` 也得 200；本机直连 5177 且带 `X-Forwarded-For: 10.1.2.3` 也得 200（因硬编码放行 10/8）。
- **根因**：WebUI 未启用 `ForwardedHeaders`，经 nginx 转发后看到的是代理回环地址 `127.0.0.1`，命中 loopback 放行；第一轮代码还保留 10/8、172.16/12、169.254/16 等容器网段硬编码放行。
- **修复**：WebUI 配置并启用 `ForwardedHeaders`（只信任 loopback 与 `BAIHUA_TRUSTED_PROXY_NETS` 显式声明的代理网段，且挂在路由/限流之前）；`IsCliTokenSourceAllowed` 仅放行 loopback 与 `BAIHUA_ADMIN_ALLOWED_NETS`，移除所有硬编码容器网段，并统一处理 IPv4-mapped IPv6 地址；`AdminNetworkPolicy.IsAllowed` 同步补齐 IPv4-mapped IPv6 归一化。
- **验证**：loopback 直连/经 nginx `POST /api/auth/cli-token` → 200；局域网直连/经 nginx → 403；局域网经 nginx 伪造 XFF `127.0.0.1` → 403；loopback 带 XFF `10.1.2.3` → 403；局域网直连带 XFF `127.0.0.1` → 403。
- **部署注意**：若容器/WSL/非回环代理部署确实需要从非 loopback 源调用 cli-token，必须在 WebUI 配置中显式声明 `BAIHUA_ADMIN_ALLOWED_NETS`（以及非 loopback 代理时的 `BAIHUA_TRUSTED_PROXY_NETS`）；当前 `bh` 工具链默认只把 `BAIHUA_ADMIN_ALLOWED_NETS` 写入 `server.env`、未写入 `webui.env`，使用这类部署形态时需手工同步。
- **状态**：已修复。

## SEC-005 · WebUI `/api/*` 因静态文件扩展名免认证

- **位置**：`services/Baihua.Web/Middleware/AuthenticationMiddleware.cs`（`IsExemptPath`）。
- **证据**：基线从局域网直连 5177 访问 `GET /api/studio/uploads/nonexistent-probe.png` 返回 404（请求已穿过认证中间件到达端点/静态文件管线，只是文件不存在），而 `/api/metrics/summary` 返回 401。
- **影响**：任何以 `.css/.js/.png/.jpg/.svg/.woff...` 结尾的 `/api/*` 路径都可能绕过 WebUI 的登录检查；若存在接受此类路径的 API 端点（如上传/附件读取），将造成未认证读取。
- **修复**：在静态扩展名判断之前增加规则：所有 `/api/` 路径（除上面已明确豁免的 `/api/health`、`/api/internal`、`/api/auth/cli-token` 外）一律不适用静态扩展名豁免。
- **验证**：局域网直连 `GET /api/studio/uploads/nonexistent-probe.png` → **401**（修复前 404）；`/api/metrics/summary` 仍为 401；静态资源与 `/login` 正常。
- **状态**：已修复。

## SEC-006 · 后端 `/browse` 路径免 HMAC 条件过宽

- **位置**：`services/Baihua.Server/Program.cs`（HMAC 签名中间件 `isWebUiBrowse`）。
- **证据**：基线从局域网经 nginx 或直连 8788 请求 `GET /api/vaults/nonexistent-probe-vault/browse` 返回 404（已进入控制器，未校验 HMAC）；`/api/vaults/.../notes-batch` 则返回 401。对应 WebUI 服务端调用 `_vaultHttpClient` 走回环 `/browse` 且不带 HMAC。
- **修复**：将 `path.Contains("/browse")` 的全来源免签名改为 `isTrustedBrowse`：仅在来源 IP 为 loopback / `BAIHUA_ADMIN_ALLOWED_NETS` 时免签名，其余来源仍要求移动端 HMAC。
- **验证**：局域网经 nginx 与直连 8788 的 `/browse` 均 → **401**（修复前 404）；回环 8788 `/browse` 仍为 404（WebUI 服务端回环浏览功能保留）；局域网 `/notes-batch`、`/mg/manifest` 无签名仍 401。
- **状态**：已修复。

## SEC-007 · 移动端 HMAC/访问控制路径清单缺漏

- **位置**：`services/Baihua.Server/Program.cs`（`mobileApiPaths`、`publicPaths`）。
- **证据**（代码审计）：`/mg/verify-token`、`/mg/note-count`、`/mg/file_chunk` 未进入 HMAC 签名路径清单；访问控制 `publicPaths` 也缺 `/mg/note-count`、`/mg/file_chunk`。未签名 LAN 请求可能直达控制器或收到不同状态码。
- **修复**：把三者补入 `mobileApiPaths`（`/mg/file_chunk`、`/mg/verify-token`、`/mg/note-count`），并在 `publicPaths` 补齐 `/mg/file_chunk`、`/mg/note-count`，使已签名移动端请求仍能通过访问控制、未签名请求被 HMAC 拒绝。
- **验证**：局域网经 nginx 无签名请求 `/mg/note-count`、`POST /mg/verify-token`、`POST /mg/file_chunk` 均 → **401**；`/mg/manifest` 无签名仍 401；既有 `Baihua.Family.Tests` 全量测试（Debug）通过。
- **状态**：已修复。

## SEC-008 · 服务器互联收件箱 / DSH 端点口令 fail-open

- **位置**：`services/Baihua.Modules.Family/Services/ServerMessaging/ServerMessageService.cs`（`ReceiveMessageAsync`）、`services/Baihua.Modules.Family/Controllers/DshController.cs`（`Authorize`）。
- **证据**：`BAIHUA_SERVER_MSG_TOKEN` 未配置时 `/mg/server-msg/inbox` 跳过口令校验（基线 LAN 探测带空 `fromServerId` 返回 400 而非 401，证明已通过校验门）；`DshController` 在 `BAIHUA_AI_EXTERNAL_TOKEN` 未配置时对非本机返回 true；token 比较使用普通 `string.Equals`。本机当前均未配置这两个 token。
- **修复**：两处均改为未配置即拒绝（fail-closed）；新增加固定时间比较（双方 SHA-256 后 `CryptographicOperations.FixedTimeEquals`）；`/mg/server-msg/inbox` 仍要求有效共享口令才允许落库。
- **验证**：局域网经 nginx 与回环 8788 的 `POST /mg/server-msg/inbox` 探测（`{"content":"probe","fromServerId":""}`）均 → **401** `{"error":"口令校验失败"}`（修复前 LAN 为 400/通过校验门）；本机 `/api/dsh/config` 回环仍正常（见测试报告）。**运维变化**：服务器互联功能两端都需配置 `BAIHUA_SERVER_MSG_TOKEN`，未配置时收件箱按设计拒绝。
- **状态**：已修复。

## SEC-009 · WebUI `/api/*` 限流策略未挂载

- **位置**：`services/Baihua.Web/Program.cs`（`AddRateLimiter` / 管线）。
- **证据**（代码审计）：`options.AddPolicy("api", ...)` 已定义但无任何端点引用 `"api"` 策略，且管线未调用 `UseRateLimiter()`，实际无 `/api/*` 限流。
- **修复**：改为 `GlobalLimiter`，仅对 `/api/*` 按客户端 IP 分区（300 次/分钟），并在 `UseRouting()` 后挂 `UseRateLimiter()`；不影响 Blazor SignalR 与静态资源。
- **验证**：回环直连 `/api/metrics/summary` 连续请求，窗口内前 300 次返回 401，第 301 次（含此前 2 次窗口内 `/api` 调用）起返回 **429**。
- **状态**：已修复。

## SEC-010 · WebUI 登录令牌文件 Unix 权限 0644

- **位置**：`services/Baihua.Web/Services/AuthService.cs`（`TokensFilePath` 读写）。
- **证据**：mac 部署机 `~/.baihua/bin/data/auth-tokens.json` 为 `-rw-r--r--`，同机其他本地用户可读 7 天管理员会话令牌。
- **修复**：新增 `RestrictToCurrentUser`，加载与保存令牌文件后（非 Windows）收紧为 `0600`。
- **验证**：重启后 `ls -l ~/.baihua/bin/data/auth-tokens.json` → **`-rw-------`**。
- **状态**：已修复。

## SEC-011 · 限流分区键采信客户端可控的 `X-Device-Id`

- **位置**：`services/Baihua.Server/Program.cs`（`ResolvePairPartitionKey`，用于 `pair` / `auth-config` 策略）。
- **证据**：第二轮测试对 `/mg/auth/config` 连续 31 次请求每次更换随机 `X-Device-Id`，全部返回 401、无 429（每次命中新的分区桶），可无限轮换头绕过 30 次/分钟的上限。
- **修复**：仅当来源为 loopback（同机调用 / portproxy / 受信反代）时才采信 `X-Device-Id` 分区；非 loopback 来源一律按真实来源 IP 分区（同时归一化 IPv4-mapped IPv6）。保留 loopback 下的按设备分区语义，避免 Windows portproxy 场景多设备共用一个桶。
- **验证**：局域网直连 `192.168.3.19:8788` 带 31 个随机 `X-Device-Id`：前 30 次 **401**、第 31 次 **429**；随后经 nginx 请求同端点直接 **429**（共享同一真实 IP 桶）；回环直连带 31 个随机 `X-Device-Id` 仍全部 401（按设备分桶语义保留）。
- **状态**：已修复。

## 追补修复 · 低成本残留项（2026-12-17 晚）

### 1. WebUI `/api/internal/notify-state-change` 收紧来源校验

- **位置**：`services/Baihua.Web/Program.cs`。
- **修复**：移除硬编码放行 RFC1918 / link-local 的判断，复用 `IsCliTokenSourceAllowed`：仅允许 loopback 与 `BAIHUA_ADMIN_ALLOWED_NETS` 显式配置的管理网段；`UseForwardedHeaders` 已先于端点执行，经可信代理时按真实客户端 IP 判定。
- **验证**：loopback 直连 5177 `POST /api/internal/notify-state-change` → **200**；局域网 `192.168.3.19` 直连 5177 → **403**（修复前 200）；局域网直连 + 伪造 `X-Forwarded-For: 127.0.0.1` → **403**；局域网经 nginx `:80` → **403**。
- **部署注意**：容器/非回环部署下，后端经容器网络回调 WebUI 时需在 WebUI 侧配置 `BAIHUA_ADMIN_ALLOWED_NETS`（或经可信代理转发），否则会被 403 拒绝。
- **状态**：已修复。

### 2. 后端 `/mcp` 授权链修正与常量时间比较

- **位置**：`services/Baihua.Server/Program.cs`。
- **修复**：将 `/mcp` 加入访问控制中间件的 `publicPaths`，让非本机请求到达自身的 MCP token 校验中间件（不再被前置 403 拦截）；token 校验（Bearer / `X-Server-Token` / query）改用 `DeviceTokenVerifier.IsAcceptable` 固定时间比较；未配置 `BAIHUA_AI_EXTERNAL_TOKEN` 时保持 fail-closed。
- **验证**：局域网 `192.168.3.19:8788` `GET`/`POST /mcp` 无 token、错误 token 均 → **401**（修复前 403）；loopback `GET /mcp` → 405、带完整 `initialize` 参数的 `POST /mcp` → **200**（MCP 端点可达）；当前主机未配置 `BAIHUA_AI_EXTERNAL_TOKEN`，远程来源按 fail-closed 拒绝。
- **状态**：已修复。

---

## 已验证有效的安全控制（无需处理）

登录/401 边界、生产 Swagger 关闭、HMAC 签名与派生设备密钥与防重放、设备授权、CORS 白名单、XFF 伪造未绕过、静态文件遍历与敏感文件不可达、错误响应无堆栈泄露。详见 `SECURITY_TEST_2026-12-17.md`。

## 残留风险 / 设计取舍（未改动，待用户决策）

- **算力池 / AI shim 在未配置 `BAIHUA_AI_EXTERNAL_TOKEN` 时按局域网信任（fail-open，文档既定设计）**：本机当前未配置该 token，第二轮仍观测到局域网经 nginx 访问 `GET /mg/pool/v1/models`、`GET /mg/capabilities` 返回 200。`docs/DSH_INTEGRATION.md` 与 `docs/LAN_COMPUTE_POOL.md` 明确记录该行为；若家里存在不可信终端，建议在 `server.env` 配置 `BAIHUA_AI_EXTERNAL_TOKEN` 并重启（会影响跨机调用，需同步 DSH 侧 `drawToken`/`poolToken`）。`/api/dsh/*` 与 `/mg/server-msg/inbox` 已改为未配置即拒绝。
- **`/ws/devices` 移动端 WebSocket 无握手鉴权**：`services/Baihua.Modules.Family/FamilyModule.cs` 直接接受连接，读取 query 的 `deviceId`/`deviceName`，并下发 `server_info`；`DeviceWebSocketHub.BroadcastAsync` 在目标 `deviceId` 无匹配连接时会降级为全量广播。局域网任意客户端可连接并获取服务器身份、部分广播事件（设备名/知识库名等）。修复需移动端协议配合（带签名/设备令牌），本次未改。
- **限流按设备分区在 loopback/portproxy 场景仍信任 `X-Device-Id`**：为兼容 Windows `netsh portproxy`（所有客户端在服务端看来都是 loopback），该场景下仍可轮换设备头分桶；非 loopback 直连与 nginx 反代已改为按真实 IP 分区。
- **HTTP 明文部署**：`webui_auth` Cookie 无 `Secure` 标志；启用 HTTPS 后应补上。

## 后续建议

- 依赖库漏洞扫描（第二轮已执行）：`dotnet list services/BaiHua.slnx package --vulnerable --include-transitive` 覆盖 12 个项目，未发现易受攻击的包。
- 确认公网暴露面：路由器端口转发 / 云隧道配置（本次仅测本机与同网段）。
- 评估是否为 `/mg/pool/*`、`/mg/ai/*`、`/mg/capabilities` 启用 token（当前默认局域网信任）。
- 若启用 HTTPS：为管理员 Cookie 补 `Secure` 标志（当前纯 HTTP 部署不加，否则 Cookie 无法回传）。
