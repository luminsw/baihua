# 安全问题清单 · 2026-12-17

> 面向修复跟踪的问题台账。探测方法、响应矩阵与完整结论见 `SECURITY_TEST_2026-12-17.md`。
> 状态：待修复 / 待评估 / 已修复。本文不记录任何口令明文值。

| 编号 | 问题 | 等级 | 状态 |
|------|------|------|------|
| SEC-001 | 签名限流超限返回 503 而非 429 | 低-中 | 已修复 |
| SEC-002 | 局域网整段放行管理 API，且 cli-token 可自助提权 | 中 | 已修复（含 cli-token 代码加固） |
| SEC-003 | 服务环境文件明文存放口令 | 中 | 已修复（权限；口令轮换待用户决策） |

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
  - **代码侧（新发现并一并修复）**：审计中发现 WebUI 的 `/api/auth/cli-token` 端点硬编码放行整个 RFC1918（含 `192.168/16`），不读 `BAIHUA_ADMIN_ALLOWED_NETS`——即使后端收窄，同网段设备仍可通过该端点自助签发 7 天管理员会话。已在 `services/Baihua.Web/Program.cs` 改为 `IsCliTokenSourceAllowed`：仅放行 loopback、`BAIHUA_ADMIN_ALLOWED_NETS` 显式网段、容器/代理专用网段（10/8、172.16/12、169.254/16，非家庭局域网段），**移除 `192.168/16` 宽泛放行**。这样与后端管理 API 同策略，且不破坏 Docker/WSL 部署的 bh dashboard。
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
- **待办（用户决策）**：评估是否轮换 OpenObserve 口令（进 OpenObserve UI 改 root 口令；删卷重来会丢数据，不建议）。
- **状态**：已修复（权限；口令轮换为可选的后续动作，非阻断项）。

---

## 已验证有效的安全控制（无需处理）

登录/401 边界、生产 Swagger 关闭、HMAC 签名与派生设备密钥与防重放、设备授权、CORS 白名单、XFF 伪造未绕过、静态文件遍历与敏感文件不可达、错误响应无堆栈泄露。详见 `SECURITY_TEST_2026-12-17.md`。

## 后续建议

- 依赖库漏洞扫描：`dotnet list package --vulnerable`（本次未做）。
- 确认公网暴露面：路由器端口转发 / 云隧道配置（本次仅测本机与同网段）。
- 若启用 HTTPS：为管理员 Cookie 补 `Secure` 标志（当前纯 HTTP 部署不加，否则 Cookie 无法回传）。
