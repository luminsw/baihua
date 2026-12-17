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
