# 第 10 轮问题的修复记录

- 日期：2026-12-16
- 代码：`20d2ef4`
- 对应报告：`docs/ux/round-10-deploy-interrupt.md`（bot 只记录、未修）
- 机器：Mac mini（Mac18,5 / Apple M6 / 16GB），macOS 27.2.1

## 1. 修了什么

| 报告条目 | 处理 | 文件 |
|---|---|---|
| 发现 2：部署后登录态丢失 | 已修 | `services/Baihua.Web/Program.cs`、`services/Baihua.Web/Services/AuthService.cs` |
| 发现 1：重连弹窗英文、两句矛盾 | 已修 | `Components/Layout/ReconnectModal.razor`、`.razor.css` |
| 发现 3/4：OCR 进度与半填表单丢失 | 未修（见第 4 节） | — |

## 2. 登录丢失：两条根因，都修了

**根因一（上一轮 `af49fcf` 引入的回归）**：Data Protection key 存在 `AppContext.BaseDirectory/data/dp-keys`，
即 `$BIN_DIR/webui/data/`。`bh deploy` 改成「暂存 → `mv live → .old` → `rm -rf .old`」后，
这个目录随旧产物一起被删，每次部署都生成一个全新 key ring，旧 cookie 解不开。
改之前的 `dotnet publish -o` 只覆盖不删，`data/` 是留着的。

**根因二（长期 bug）**：`AuthService` 的令牌文件路径是 `BaseDirectory` 上跳五级找 `data/auth-tokens.json`。
那只在开发态（`bin/Debug/netX.Y`）成立；发布形态的 `BaseDirectory` 是 `$BIN_DIR/webui`，五级之上是
文件系统根目录，`Directory.CreateDirectory("/data")` 必然失败，而 `SaveTokens()` 的异常被 catch 吞掉。
结果：进程一重启内存里的 token 全空 —— **`bh restart` 同样会掉登录，与部署无关**。
Windows（`out\native\webui`）与 Linux（`$BAIHUA_HOME/bin/webui`）算出来同样不是仓库下的 `data/`，三端都中招。

**改法**：两处状态统一挪到发布目录之外 —— `BaseDirectory/../data`（部署态即 `$BIN_DIR/data`），
发布只替换 `$BIN_DIR/<svc>`，再也碰不到它。

```csharp
// Program.cs
var stateRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "data"));
var dataProtectionKeyPath = Path.Combine(stateRoot, "dp-keys");

// AuthService.cs
private static readonly string TokensFilePath = Path.GetFullPath(
    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "data", "auth-tokens.json"));
```

**迁移成本**：key ring 换位置，现存 cookie 会失效一次，部署后需重新授权，之后不再掉。

## 3. 重连弹窗

- 五段文案全部中文化，`Rejoin failed... trying again in N seconds` 改为「百花暂时没有响应，N 秒后重试…」，
  并补一句「服务可能正在更新；页面重新加载后，未保存的填写内容会丢失」。
- CSS 追加互斥兜底：`components-reconnect-retrying` / `-failed` 状态下显式 `display: none` 掉
  first-attempt 那句。原来两句同时显示是因为 first-attempt 的 `display: block` 绑在
  `components-reconnect-show` 上，Blazor 切状态时不保证清掉这个类；兜底规则特异性相同、排在其后，靠顺序压住。

## 4. 未修：OCR 进度与半填表单丢失

Blazor Server 的 circuit 状态本来就不持久，服务重启后无法恢复。要彻底解决得做本地草稿
（发票表单字段 + 待保存原件存到 localStorage/服务端草稿表，重新进入时提示恢复），
这是一套新交互，成本明显高于前两项。本轮不动，留在报告里作为待办。

另外「部署前检测到活跃编辑则延后切换」的做法不考虑：`bh deploy` 是运维动作，不该被用户态阻塞。

## 5. 实测（mac）

```
授权后访问 /company-accounting:      200
bh deploy（webui 进程重启）
部署后访问 /company-accounting:      200     ← 改前必为 302 → /login
部署后访问 /:                        200

$ ls ~/.baihua/bin/data
dp-keys  auth-tokens.json                     ← 状态已在发布目录外
$ ls ~/.baihua/bin/webui/data
No such file or directory                     ← 旧的已被 swap 清掉，不再重建

$ curl -s http://127.0.0.1:5177/ | grep 正在重新连接
正在重新连接百花…                              ← 中文已进产物
$ grep -l "retrying .components-reconnect-first-attempt-visible" ~/.baihua/bin/webui/wwwroot
bh-webui.styles.css                           ← 互斥规则已进产物
```

Windows / Linux 未实测（两端 `publish` 都是覆盖式，不存在 `data/` 被删的问题，但 token 路径同样是错的，
本次改动会一并纠正；首次部署同样需要重新授权一次）。
