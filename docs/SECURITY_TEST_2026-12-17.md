# 安全测试报告 · 2026-12-17

## 范围与方式

- 对象：本机运行中的 `Baihua.Server`(8788) 与 `Baihua.Web`(5177)，代码均为本次 pull 后的 `c2bfed0`。
- 方式：代码审计（认证/签名/访问控制/转发头）+ 动态黑盒探测（本机 127.0.0.1 与局域网 192.168.3.19 两个来源）。
- 约束：全程非破坏性——只读探测、虚构 deviceId、未修改任何数据、未爆破真实设备/口令。
- 两点重要说明：
  1. 服务绑定 `0.0.0.0`，局域网可达；这是家庭服务器的设计，但意味着下面"从局域网 IP"的结果对家里任何设备都成立。
  2. `~/.baihua/config/server.env` 显式配置了 `BAIHUA_ADMIN_ALLOWED_NETS=192.168.3.0/24`，即**整个局域网段被视为管理网段**。这是用户主动配置，不是代码缺陷，但它决定了本报告的多个"通过"结论。

## 结果概览

| 检查项 | 结果 | 说明 |
|--------|------|------|
| WebUI 未认证访问页面 | ✅ 符合设计 | 302 跳转 `/login?returnUrl=...` |
| WebUI 未认证访问 `/api/*` | ✅ 符合设计 | 401 JSON |
| 生产环境 Swagger | ✅ 已关闭 | `/swagger/*` 返回 404 |
| 移动端 HMAC 签名校验 | ✅ 生效 | 5 个敏感路径无签名均 401，畸形签名被拒 |
| 设备授权（虚构 deviceId 领密钥） | ✅ 生效 | 401「设备未授权」 |
| 防重放 / 固定时间比较 / 派生密钥 | ✅ 实现到位 | 代码层确认（见下） |
| CORS 白名单 | ✅ 符合设计 | 公网 Origin 不反射；仅本机/私有网段 |
| XFF 伪造绕过访问控制 | ✅ 未绕过 | 伪造公网 XFF 访问管理 API 得 403 |
| 敏感文件 / 目录遍历（WebUI 静态文件） | ✅ 不可达 | 认证后仍 404，未泄露 appsettings/db/.git |
| 错误堆栈泄露 | ✅ 未发现 | 畸形请求无堆栈回显 |
| 签名限流状态码 | ⚠️ 偏差 | 策略 30/min，超限返回 **503** 而非 429，且无 `Retry-After` |
| 局域网访问管理 API | ⚠️ 面扩大 | 因网段放行，局域网可读设备清单/日志（含绝对路径与口令线索） |
| 配置文件明文口令 | ⚠️ 风险 | `server.env`/`webui.env` 明文存 OpenObserve 口令 |
| Cookie 安全属性 | ✅ 基本到位 | `HttpOnly` + `SameSite=Strict`；纯 HTTP 环境无 Secure（见局限） |

## 详细发现

### ✅ 通过项

**认证与授权边界清晰。** WebUI 用 `webui_auth` 随机令牌（32 字节，24h 有效期，7 天 Cookie，重启持久化），未登录访问页面跳登录、API 返回 401。后端三层防护在代码中均正确实现：
- HMAC-SHA256 签名绑定 `timestamp/method/path/body-hash`，5 分钟时间窗，固定时间比较，秒级防重放（GET 幂等豁免避免误伤）。
- 派生设备密钥（`HMAC(root, "baihua-device-v1:"+deviceId)`）——单台泄露不影响其他设备；配对引导路径才接受根密钥。
- 设备管理 API 校验 `X-Device-Token` 常量时间比较，未授权设备返回 401 且拿不到共享密钥。

**访问控制对伪造来源有效。** 后端用 `Connection.RemoteIpAddress` 判定而非可信的 XFF；`KnownProxies` 只含 loopback，所以从 loopback 伪造 `X-Forwarded-For: 8.8.8.8` 访问 `/api/settings` 得 403，未能借伪造头提权。（局域网来源能访问是下述配置所致，与 XFF 无关。）

**CORS 收敛得当。** 策略只反射本机与 RFC1918 私有网段的 Origin，公网 Origin（`evil.com`、`attacker.example`）不返回 `Access-Control-Allow-Origin`。

**静态文件与错误页干净。** WebUI 认证后逐一请求 `/appsettings.json`、`.git/config`、`/db/baihua.db`、日志、路径遍历变体，均 404；后端全局异常过滤器只返回中文通用错误 + RequestId，不回显异常。

### ⚠️ 需关注项

**1. 签名限流返回 503 而非 429（低-中）。**
`Program.cs` 的 `auth-config` 策略 limit=30/min，实测第 31 次起返回 `503 Service Unavailable`，无 `Retry-After` 头。原因是 ASP.NET Core RateLimiter 默认 `RejectionStatusCode=503`，这里未覆盖（对比 WebUI 的 `options.RejectionStatusCode = 429`）。后果：客户端/监控会把限流误判为服务故障。建议后端也设 `options.RejectionStatusCode = 429`。

**2. 局域网段整段放行管理 API（中，取决于你的信任边界）。**
因 `BAIHUA_ADMIN_ALLOWED_NETS=192.168.3.0/24`，从同网段任意设备（实测 192.168.3.19）无认证即可：
- `GET /api/devices` → 全部已配对设备的 deviceId、设备名、IP、授权时间；
- `GET /api/logs` → 日志内容 + 服务器绝对路径 `/Users/yanglumin/.baihua/...`。
这本身是"家庭局域网可信"的设计选择，不是漏洞；但若家里有访客 Wi-Fi、IoT 设备或不可信终端，等于把设备清单和主机路径暴露出去。建议：把该网段收窄到确实需要的设备（用更细的掩码/多个单 IP CIDR），或仅保留 WebUI 代理访问。另注：`/api/auth/cli-token` 对本机及私有网段开放，可签发 7 天管理员会话 Cookie——任何同网段设备都能自助提权到 WebUI 完全控制，这是上面网段放行的连带放大。

**3. 配置文件明文口令（中）。**
`~/.baihua/config/server.env` 与 `webui.env` 以明文存放 OpenObserve 口令（此报告不记录具体值）。任何能读该目录的本地用户/进程即可获取。建议收紧文件权限（`chmod 600`）并定期轮换；这是本地凭据管理问题，非远端可利用漏洞。

## 局限（结论的可信边界）

- **仅本机测试**：无法模拟真正的外部攻击者、跨网段路由、公网暴露场景；上面"局域网"结果来自本机连接自身局域网 IP，源 IP 确为非 loopback（已用独立 socket 验证），但对端仍是同一台机器。
- **端口对外**：服务监听 `0.0.0.0:8788 / 5177`，是否在路由器做了端口转发、是否公网可达，本次未测——若做过映射，风险等级需整体上调。
- **未覆盖的测试**：无 SQL 注入 / XSS 主动利用（EF Core 参数化查询 + Blazor 默认转义，风险较低但未逐一验证端点）、无会话固定/CSRF 深度测试、无 DoS/慢速攻击、无依赖库 CVE 扫描（`dotnet list package --vulnerable` 可作为下一步）。
- **纯 HTTP**：Cookie 未带 `Secure` 标志。因为当前是全 HTTP 部署，加 Secure 会导致 Cookie 无法随 HTTP 回传；一旦启用 HTTPS 应同步加上。

## 建议优先级

1. 若无需局域网直连后端管理 API，收窄或移除 `BAIHUA_ADMIN_ALLOWED_NETS`。
2. 后端限流补 `options.RejectionStatusCode = 429`。
3. `.env` 凭据文件 `chmod 600` + 轮换口令。
4. 确认 routers 未把 8788/5177 映射到公网；若要公网访问，前置 TLS 与认证。

---

# 第二轮独立复测（2026-12-17 晚）

## 范围与方式

- 对象：第一轮修复后的 `HEAD 08378e3`，本机 `Baihua.Server`(8788) 与 `Baihua.Web`(5177)，前置 nginx `:80`（`/api/auth/` → 5177，其余 `/api/`、`/mg/`、`/hubs/` → 8788，并把 `X-Forwarded-For` 设为 `$proxy_add_x_forwarded_for`）。
- 方式：换一套检查思路重新做代码审计 + 动态验证：重点看**代理/回环视角**、**静态资源豁免**、**免签名路径**、**未配置 token 的 fail-open**、**配置/权限/限流是否真正生效**、**依赖 CVE**。全程只记录状态码，不打印/落盘 token、Cookie、口令；虚构 vaultId / deviceId，未修改业务数据/配置。
- 服务在测试前处于停止状态，验证用 `bh build` + `bh start server` / `bh start webui` 拉起，完成后停回。

## 基线与修复后对照矩阵（来源：本机 loopback 与局域网 IP 192.168.3.19）

| # | 探测项 | 修复前 | 修复后 | 结论 |
|---|--------|--------|--------|------|
| 1 | loopback 直连 5177 `POST /api/auth/cli-token` | 200 | 200 | 本机 `bh dashboard` 保留 |
| 2 | LAN 直连 5177 `POST /api/auth/cli-token` | 403 | 403 | 保持拒绝 |
| 3 | LAN 经 nginx `:80` `POST /api/auth/cli-token` | **200** | **403** | SEC-004 修复 |
| 4 | loopback 经 nginx `POST /api/auth/cli-token` | 200 | 200 | 本机经代理仍可用 |
| 5 | LAN 经 nginx + XFF `127.0.0.1` cli-token | **200** | **403** | SEC-004 修复 |
| 6 | loopback 直连 5177 + XFF `10.1.2.3` cli-token | **200** | **403** | 移除硬编码 10/8 生效 |
| 7 | LAN 直连 5177 + XFF `127.0.0.1` cli-token | 403 | 403 | 未信任直连代理 |
| 8 | LAN 直连 5177 `GET /api/studio/uploads/nonexistent-probe.png` | **404** | **401** | SEC-005 修复 |
| 9 | LAN 直连 5177 `GET /api/metrics/summary`（无 Cookie） | 401 | 401 | 认证边界正常 |
| 10 | LAN 经 nginx `GET /api/vaults/nonexistent-probe-vault/browse` | **404** | **401** | SEC-006 修复 |
| 11 | LAN 直连 8788 同一 `/browse` | **404** | **401** | SEC-006 修复 |
| 12 | loopback 8788 同一 `/browse` | 404 | 404 | WebUI 回环浏览保留 |
| 13 | LAN 经 nginx `GET /api/vaults/nonexistent-probe-vault/notes-batch` | 401 | 401 | HMAC 生效 |
| 14 | LAN 经 nginx `GET /api/devices` | 403 | 403 | 管理 API 收敛保持 |
| 15 | LAN 经 nginx `POST /mg/server-msg/inbox`（`{"content":"probe","fromServerId":""}`） | **400（通过口令门）** | **401 口令校验失败** | SEC-008 修复 |
| 16 | loopback 8788 同一 inbox 探测 | — | **401 口令校验失败** | fail-closed |
| 17 | LAN 经 nginx `GET /mg/pool/v1/models` | 200 | 200 | 残留：算力池 token 未配置的设计行为 |
| 18 | LAN 经 nginx `GET /mg/capabilities` | 200 | 200 | 残留：同上 |
| 19 | LAN 经 nginx `GET /api/health` | 404 | 404 | 无此路由 |
| 20 | LAN 直连 5177 `GET /login` | 200 | 200 | 登录页正常 |
| 21 | LAN 经 nginx `GET /`（未登录） | — | 302 | 跳登录页 |
| 22 | LAN 经 nginx 无签名 `GET /mg/note-count` | — | **401** | SEC-007 修复 |
| 23 | LAN 经 nginx 无签名 `POST /mg/verify-token` | — | **401** | SEC-007 修复 |
| 24 | LAN 经 nginx 无签名 `POST /mg/file_chunk` | — | **401** | SEC-007 修复 |
| 25 | LAN 经 nginx 无签名 `GET /mg/manifest?...` | 401 | 401 | 回归正常 |
| 26 | loopback 8788 `GET /api/dsh/config` | — | 200 | 本机 DSH 自举不受影响 |
| 27 | LAN 直连 8788 `GET /api/dsh/config` | — | 403 | 非本机被访问控制拒绝 |

## 限流 / 权限 / 回归验证

- **SEC-001 回归**：LAN 请求 `POST /mg/auth/config`（无设备头）第 31 次 → **429**；带 31 个随机 `X-Device-Id` 时，修复前 31 次全 401（可轮换桶），修复后前 30 次 401、第 31 次 **429**（SEC-011）；随后经 nginx 同端点直接 429（共享真实 IP 桶）；loopback 带 31 个随机头仍全 401（保留 portproxy 按设备分桶）。
- **SEC-009 WebUI 限流**：回环直连 `/api/metrics/summary` 连续请求，窗口内前 300 次 401，第 301 次（含窗口内已有 2 次 `/api` 调用）起 **429**。
- **SEC-010 令牌文件权限**：`~/.baihua/bin/data/auth-tokens.json` 由 `-rw-r--r--` 变为 **`-rw-------`**。
- **构建**：`dotnet build services/BaiHua.slnx -c Release` 成功（0 错误，1 条既有 `xUnit2029` 警告）。
- **测试**：`dotnet test tests/Baihua.Family.Tests/Baihua.Family.Tests.csproj -c Debug` → **2337/2337 通过**。`-c Release --no-build` 下 13 个 `WebApplicationFactory` 夹具用例报 `FileNotFoundException: bh-server`：原因是 `Baihua.Server.csproj` 在 Release 固定 `RuntimeIdentifier=linux-x64`，macOS 上测试输出里的 apphost 为 Linux ELF，与本次安全改动无关；`-c Debug` 全量通过。
- **依赖扫描**：`dotnet list services/BaiHua.slnx package --vulnerable --include-transitive` 覆盖全部 12 个项目，**未发现易受攻击的包**。

## 第二轮修复文件（后提交为 `985de1c`）

- `services/Baihua.Web/Program.cs`：可信代理 `ForwardedHeaders`、cli-token 来源校验重构（仅 loopback + `BAIHUA_ADMIN_ALLOWED_NETS`）、`/api/*` 全局限流挂载。
- `services/Baihua.Web/Middleware/AuthenticationMiddleware.cs`：`/api/*` 不走静态扩展名免认证。
- `services/Baihua.Web/Services/AuthService.cs`：令牌文件 Unix 0600。
- `services/Baihua.Server/Program.cs`：`/browse` 仅可信来源免 HMAC；补齐移动端 HMAC/public 路径清单；限流分区键不再信任非回环来源的 `X-Device-Id`。
- `services/Baihua.Core/Security/AdminNetworkPolicy.cs`：IPv4-mapped IPv6 归一化。
- `services/Baihua.Modules.Family/Services/ServerMessaging/ServerMessageService.cs`：收件箱 fail-closed + 固定时间比较。
- `services/Baihua.Modules.Family/Controllers/DshController.cs`：非本机 token fail-closed + 固定时间比较。

## 第二轮局限与残留

- 仍然只在本机与同一局域网（192.168.3.19）测试，未做公网/跨网段验证；未做主动 SQLi/XSS/DoS/CSRF 利用。
- 残留风险与设计取舍（算力池 token 未配置时的局域网信任、`/ws/devices` 无握手鉴权、portproxy 下 `X-Device-Id` 分区、HTTP Cookie 无 Secure；`/api/internal/notify-state-change` 与 `/mcp` 已在第三轮追补中修复、OpenObserve 口令已轮换）详见 `SECURITY_ISSUES_2026-12-17.md` 的「残留风险 / 设计取舍」。
- 服务互联收件箱改为 fail-closed 后，两端都需配置 `BAIHUA_SERVER_MSG_TOKEN`，否则收件箱一律 401（按设计）。

---

# 第三轮追补验证（2026-12-17 晚）

## 范围与改动

在第二轮修复提交 `985de1c` 之后，针对“低成本可修”的残留项与 OpenObserve 口令轮换做补测（当前代码改动未提交）：

- `services/Baihua.Web/Program.cs`：`/api/internal/notify-state-change` 改用 `IsCliTokenSourceAllowed`（loopback + `BAIHUA_ADMIN_ALLOWED_NETS`），移除私有网段硬编码放行。
- `services/Baihua.Server/Program.cs`：`/mcp` 加入访问控制 `publicPaths`，由 MCP token 中间件自行鉴权；Bearer / `X-Server-Token` / query token 改用 `DeviceTokenVerifier.IsAcceptable` 固定时间比较（未配置 token 仍 fail-closed）。
- OpenObserve：通过本地 API `PUT /api/default/users/root@localhost.com`（`change_password` + `old_password`/`new_password`）修改已初始化库的 root 口令（未删卷），同步更新 `~/.baihua/openobserve-password.txt`、`server.env`、`webui.env`（均 `0600`，本文不记录口令值）。

## 动态验证

| 探测项 | 结果 |
|--------|------|
| loopback 直连 5177 `POST /api/internal/notify-state-change` | **200** |
| LAN 192.168.3.19 直连 5177 同一端点 | **403**（修复前 200） |
| LAN 直连 5177 + 伪造 `X-Forwarded-For: 127.0.0.1` | **403** |
| LAN 经 nginx `:80` 同一端点 | **403** |
| loopback 8788 `GET /mcp` | **405**（端点可达，非鉴权拦截） |
| loopback 8788 `POST /mcp`（完整 initialize） | **200** |
| LAN 8788 `GET` / `POST /mcp`（无 token） | **401**（修复前 403） |
| LAN 8788 `POST /mcp`（错误 Bearer token） | **401** |
| OpenObserve 旧口令 Basic Auth | **401** |
| OpenObserve 新口令 Basic Auth（含容器重启后） | **200** |
| server / webui 向 OpenObserve 推送日志 | 均 **200** |
| 口令文件与两份 env 权限/一致性 | 均 `0600`，与 `OpenObserve__Password` 一致 |

- 说明：本机未配置 `BAIHUA_AI_EXTERNAL_TOKEN`，因此局域网 `/mcp` 按 fail-closed 得 401；配置 token 后的远程放行分支由同一固定时间比较逻辑处理，未在本机动态验证。
- 构建：`dotnet build services/BaiHua.slnx -c Release` 成功（0 错误，1 条既有 `xUnit2029` 警告）；`bh build server`、`bh build webui` 成功；`dotnet test tests/Baihua.Family.Tests/Baihua.Family.Tests.csproj -c Debug --no-restore` → **2337/2337 通过**。
- 环境恢复：验证后 `bh stop server` / `bh stop webui` 均停止；OrbStack 为验证临时启动，已 `orbctl stop` 停回（`Stopped`）。

## 第三轮修复文件（未提交）

- `services/Baihua.Web/Program.cs`：notify-state-change 来源收紧。
- `services/Baihua.Server/Program.cs`：`/mcp` publicPaths + 固定时间 token 比较。
- `docs/SECURITY_ISSUES_2026-12-17.md`、`docs/SECURITY_TEST_2026-12-17.md`：记录本轮修复/轮换/验证（不含口令值）。
