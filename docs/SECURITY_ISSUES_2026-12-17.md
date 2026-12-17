# 安全问题清单 · 2026-12-17

> 面向修复跟踪的问题台账。探测方法、响应矩阵与完整结论见 `SECURITY_TEST_2026-12-17.md`。
> 状态：待修复 / 待评估 / 已修复。本文不记录任何口令明文值。

| 编号 | 问题 | 等级 | 状态 |
|------|------|------|------|
| SEC-001 | 签名限流超限返回 503 而非 429 | 低-中 | 待修复 |
| SEC-002 | 局域网整段放行管理 API，且 cli-token 可自助提权 | 中 | 待评估 |
| SEC-003 | 服务环境文件明文存放口令 | 中 | 待修复 |

---

## SEC-001 · 签名限流超限返回 503 而非 429

- **位置**：`services/Baihua.Server/Program.cs` 的 `AddRateLimiter`（`auth-config` / `pair` 策略）。
- **证据**：`auth-config` 策略 `PermitLimit=30/min`；实测同一 `X-Device-Id` 第 31 次起返回 `HTTP 503 Service Unavailable`，无 `Retry-After` 头。对比 WebUI 的 `Program.cs` 已设 `options.RejectionStatusCode = 429`。
- **影响**：限流被客户端/监控系统误判为"服务不可用"，可能触发无意义告警或错误重试。
- **修复建议**：在后端 `AddRateLimiter` 选项中补 `options.RejectionStatusCode = 429;`（与 WebUI 一致）。若需更友好，再补 `Retry-After`。
- **验证**：修复后重复 31 次请求，第 31 次应返回 429。
- **状态**：待修复。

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
- **状态**：待评估（属用户主动配置，需确认实际信任边界后决定）。

## SEC-003 · 服务环境文件明文存放口令

- **位置**：`~/.baihua/config/server.env`、`~/.baihua/config/webui.env`（含 OpenObserve 口令，值略）。
- **影响**：任何能读取该目录的本地用户/进程可直接取得口令。属本地凭据管理问题，非远端可利用漏洞。
- **修复建议**：`chmod 600` 两个 env 文件；轮换已暴露的口令；如条件允许改用受管理的密钥存储。
- **状态**：待修复。

---

## 已验证有效的安全控制（无需处理）

登录/401 边界、生产 Swagger 关闭、HMAC 签名与派生设备密钥与防重放、设备授权、CORS 白名单、XFF 伪造未绕过、静态文件遍历与敏感文件不可达、错误响应无堆栈泄露。详见 `SECURITY_TEST_2026-12-17.md`。

## 后续建议

- 依赖库漏洞扫描：`dotnet list package --vulnerable`（本次未做）。
- 确认公网暴露面：路由器端口转发 / 云隧道配置（本次仅测本机与同网段）。
- 若启用 HTTPS：为管理员 Cookie 补 `Secure` 标志（当前纯 HTTP 部署不加，否则 Cookie 无法回传）。
