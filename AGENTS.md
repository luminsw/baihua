# 开发说明（家庭版 Family）

## 环境信息

### PowerShell 版本

| 命令 | 版本 | 默认编码 |
|------|------|----------|
| `pwsh` | 7.6.4 | UTF-8（无需 BOM） |
| `powershell` | 5.1 | GBK（需要 UTF-8 BOM） |

**推荐使用 `pwsh`（PowerShell 7）**，默认支持 UTF-8，无需处理 BOM 问题。

### BOM 处理方式

- **PowerShell 7 (`pwsh`)**: 默认 UTF-8，脚本文件不需要 BOM。中文显示正常。
- **PowerShell 5 (`powershell`)**: 默认 GBK 编码，脚本文件需要 **UTF-8 with BOM** 才能正确显示中文。
- **脚本头部**: 建议添加 `chcp 65001` 确保控制台使用 UTF-8：
  ```powershell
  chcp 65001 > $null
  [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
  ```
- **改动含中文的 `.ps1` 后必须复查 BOM**：不少编辑器/工具（含本仓库助手所用的文件改写工具）保存时会**丢掉 BOM**，
  文件在 `pwsh` 下正常、在 `powershell` 5.1 下就变 GBK 乱码甚至语法错误。改完自检：
  ```powershell
  $b=[IO.File]::ReadAllBytes('tools\bh\bh.ps1'); $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF
  # 补 BOM：$bom=[byte[]](0xEF,0xBB,0xBF); [IO.File]::WriteAllBytes($p, $bom + [IO.File]::ReadAllBytes($p))
  ```

### 终端中文乱码修复（`dotnet build` 输出）

运行 `dotnet build` 时，.NET 输出的 UTF-8 中文可能被 `pwsh` 误解码为 GBK 导致乱码（如"鐢熸垚澶辫触"）。

**修复方式**（已写入 PowerShell Profile `C:\Users\lumin\Documents\PowerShell\profile.ps1`）：
```powershell
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
$PSDefaultParameterValues['*:Encoding'] = 'utf8'
```
配置后重启终端或重新打开 VS Code 即可生效。

### 构建与静态分析（.NET 11）

目标框架已统一为 `net11.0`（SDK `11.0.101`）。两个例外需要知道：

- **`libs/MobileContract`** 是多目标 `net9.0;net10.0;net11.0`：前两个给移动端（MAUI）用，`net11.0` 给服务端。
  少这一项时，net11 的服务端会退回去引用 net10 版本的契约库，同一份 DTO 在两个 TFM 上各自求值。
- **根目录 `Directory.Build.props` 显式排除 `bin/**` 与 `obj/**`**。原因是 SDK 默认按 `$(BaseOutputPath)`
  拼排除规则，而本仓库习惯用 `-p:BaseOutputPath=bin/Review/` 改写它——一改，`bin/Release/**` 就落到排除范围之外。
  .NET 11 的 Razor SDK 会收集 `**/*.razor.js` 作为组件 JS 模块，于是历史上某次 `dotnet publish -c Release`
  （不带 `-o`）留在 `bin/Release/net11.0/publish/wwwroot` 里的 `ReconnectModal.razor.js` 会被当成源文件，
  报 `BLAZOR106: 找不到关联的 razor 组件`。**不要靠删 bin 解决**，换台机器还会复发。

`Baihua.Web.csproj` 用 `<NoWarn>BL0012;BL0016</NoWarn>` 关掉了两条 .NET 11 新增的 Razor 诊断。
**注意：这两条用 `.editorconfig` 的 `dotnet_diagnostic.*.severity` 配不掉**——实测 `[*]`、`[*.razor]`、
`[*.razor.cs]` 三种 section 写法全部无效（它们是 Razor 编译器在生成阶段报的诊断，不走 Roslyn 的
EditorConfig 严重性通道），只能走 `NoWarn`。所以仓库里**没有** `.editorconfig`，别为了"规范"再造一个。

关掉它们是有依据的取舍，**不要"顺手清掉"**：

| 规则 | 含义 | 为什么关掉 |
|------|------|-----------|
| `BL0012` | `StateHasChanged` 冗余 | 分析器只判断"await 后会自动重渲染"，无法识别"await 之前主动渲染一次以显示 loading"。`FamilyBudget.LoadAsync` 就是后者，删掉会变成"点按钮没反应" |
| `BL0016` | JS interop 未包 try/catch | 真实风险，但每处"失败后用户该看到什么"都不同（跳转/提示/静默降级）。批量套空 catch 会把 JS 初始化失败变成静默故障。剩余 21 处按需逐处处理 |

**顺带纠正一个容易走错的地方**：登出**不走** Blazor。`MainLayout.razor` 的按钮是
`onclick="logoutAndRedirect()"`，实现在 `wwwroot/js/fab-menu.js`：

```js
function logoutAndRedirect() {
    fetch('/api/auth/logout', { method: 'POST' })
        .finally(function() { window.location.href = '/login'; });
}
```

`.finally` 已经保证"接口挂了也跳登录页"。`MainLayout` 里原来那个 `LogoutAsync` 方法**没有任何调用点**
（模板、父组件、反射都没有），是历史遗留，已删除——它唯一的副作用是让人（包括排查警告的人）
误以为登出逻辑在 C# 里。


### 服务日志编码（native cell）

`out\native\logs\{server,webui}.log` 是**控制台输出重定向**来的，
所以文件编码一度跟随启动上下文：从带 UTF-8 控制台的终端启动写 UTF-8，计划任务启动写系统 OEM 代码页（简中 936/GBK），
同一个文件被两种编码追加，用 `Get-Content`（pwsh 7 默认 UTF-8）看就是一半乱码。

现在的约定：**日志一律 UTF-8**，三处一起保证（2026-11-09 起）：

- 服务进程内 `Console.OutputEncoding = UTF8(no BOM)`（`Baihua.Server` / `Baihua.Web` 启动第一行）；
- `start-*.cmd` 生成时先 `chcp 65001 >nul`（子进程/原生输出同样 UTF-8）；
- 新建日志文件带 UTF-8 BOM（记事本 / `powershell` 5.1 也能正确识别）。

**2026-11-30 起日志不再由 cmd 用 `>>` 打开**：`start-<svc>.cmd` 改调
`bh-launch-v3.exe --log <exe> <log> <errlog> <dir>`，由启动器以 `FileShare.ReadWrite|Delete` 打开后
交给服务进程当 stdout/stderr。原因见 `docs/BUG_BH_SERVER_LOG_LOCK.md`：cmd 的重定向句柄是可继承的
「只允许别人读」句柄，服务的子孙进程（ComfyUI 的 python 等）会继承拷贝，服务被强杀后日志被永久占住，
下一次追加失败 → 服务起不来且只报 `port not ready in 60s`。同时 `bh start` 会在启动前：
超过 64MB（`BAIHUA_LOG_ROTATE_MB` 可调）先轮换成 `<svc>.<时间戳>.log`（保留 5 份）；
日志被占用时报出占用者（Windows Restart Manager，无需管理员）并改道 `<svc>-<时间戳>.log`，
生效路径记在 `logs\active-<svc>.txt`（`bh logs` / `bh status` / `bh doctor` 都读它），
**后续启动优先复用 active 指向的日志**，不会因为默认 `<svc>.log` 仍被旧句柄占着就每次生成一个新改道文件。
**不要再把 `>>` 写回 `start-*.cmd`**，也不要给 `bh-launch` 换回 cmd 重定向。

排查旧文件时：`bh logs <svc>` 会先按严格 UTF-8 解码、失败再回退 ANSI 代码页，两种都能看清；
需要重新开始可直接把旧文件改名（服务停掉后 `Move-Item server.log server.log.mixed-<时间>.bak`，再让 bh 重建）。

控制台（→ `.log`）只有 **Serilog 一个 provider**（`Program.cs` 里已移除 `AddConsole()`）：
两者都写 stdout 会让每条日志出现两次、日志体积翻倍。级别/类别阈值统一由 `builder.Logging` 管线
（`SetMinimumLevel` + `AddFilter`）决定，Serilog 侧不再写第二份 `ByExcluding`，
否则 `Microsoft.AspNetCore` / EF Core 的 **Warning/Error 会被静默吞掉**（控制台上看不到 500、Kestrel、EF 慢查询告警）。

### 项目目录结构

```
C:\Users\lumin\src\
├── baihua/           # 百花（局域网服务器，本项目）
├── mdyj-cloud/        # 花阁官网（云端版）
├── kotlin/            # 花记 Android 客户端
└── arkts/             # 花记鸿蒙客户端
```

### 命令行工具

| 项目 | Linux/Mac | Windows |
|------|-----------|---------|
| 百花 | `./tools/bh/bh.sh`（Linux 原生 systemd + SQLite；macOS 原生 launchd + SQLite，自动分发） | `bh`（native：dotnet 进程 + SQLite）；cmd 下同名 `.cmd` |
| 花阁 | `./hg` | `.\hg.ps1` |

> 百花 CLI 在 Windows 上只有**一种形态（2026-11-25 起）**：
> - `bh <cmd>` = **native**：dotnet 进程跑在 Windows（开发仓库需 .NET SDK 11；部署包 `apps\` 为自包含产物，无需 .NET）；
>   可选容器组件 ovms-gpu / bh-open-webui 走 WSL 3 自带 `wslc.exe`，缺失仅对应功能降级。
>
> `bh dev <cmd>` / `bh native <cmd>` 是历史别名（等价于 `bh <cmd>`）。
> **Linux 上 `bh` 只有一种形态：原生 systemd 服务 + SQLite**（`tools/bh/linux/native/bh.sh`，见 `docs/LINUX_NATIVE.md`）。
> 首次运行与完整命令见 `tools/bh/README.md`。

> 当前架构为**单一后端进程**：`Baihua.Server`（8788）承载家庭 / AI / 知识库三个模块，
> 业务代码拆在三个类库里；WebUI（5177，Blazor Server）仍是独立进程。
> - **Baihua.Server** (8788) — 唯一后端宿主（配置/日志/遥测、模块装配、端点映射）
> - **Baihua.Modules.Family / .Ai / .Vault** — 业务模块类库（家庭/亲子、AI、知识库）
> - **Baihua.Web** (5177) — WebUI，独立进程
>
> 合并前是三个独立服务 + 三库 + 服务间 HTTP 互调，已在 commit `aa053f1` 合并为单进程（历史见 git 提交记录）。
>
> **单一 SQLite 数据库**：默认 `$BAIHUA_HOME/db/baihua.db`（`BAIHUA_DATABASE_PATH` 可覆盖），
> 三个模块保留自己的 `DbContext`（`Baihua.Data` 的 `FamilyDbContext`/`VaultDbContext`/`AIDbContext`），
> 表结构由 `Baihua.Data.DatabaseInitializer` 按上下文统一建表/补表；连接串见 `Baihua.Data.DbConnections.Baihua`。
> 启动时统一设置 WAL / `busy_timeout` / 外键。PostgreSQL 已退役：从旧库迁移用 `bh db-migrate`
> （`tools/db-migrate`，只读源库、逐表摘要校验、支持 `--rewrite-prefix` 重写路径），详见 `docs/LINUX_NATIVE.md`。
> bh 工具链已不再包含 `PG_*` / postgres 容器逻辑，服务端不读写 PostgreSQL。

## 助手 / 自动化约定

- **执行任务时先检查当前是 Windows 还是 Linux**，再选用对应平台的命令与路径写法（PowerShell vs bash、反斜杠 vs 正斜杠、bh 的 win 与 linux 版本等），以免用错命令。
- **不要从会话内重启 DSH（DeepSeek Harness）**：会话进程是桌面应用/服务端的子进程，quit/kill 会当场结束本回合、
  答案丢失；更不要用 `launchctl submit` 提交"延迟重启"脚本——submit 的任务在脚本退出后会被 launchd 反复拉起，
  "退出→重开"会变成死循环（2026-12-04 实测每 ~48s 重启一次、连跑 7 轮，靠 `launchctl remove <label>` 才收场）。
  需要重启时把「⌘Q 再打开」交给用户。插件与配置的加载规则（哪些改动需要重启、哪些刷新即可）见
  `docs/DSH_INTEGRATION.md` §6「macOS（DSH 桌面版）的安装要点」。
- **服务按需启停；助手改过代码、为验证改动确有必要重启时可以自行重启**（2026-12-16 用户明确授权）：
  - Baihua.Server **8788**（单一后端）、Baihua.Web **5177**（OpenVINO 推理跑在 Windows `ovms` 容器 / Linux 独立 OVMS 容器（REST :8000））
  - 启停统一用 `bh start` / `bh stop`；开发调试可单独 `dotnet watch run`
  - **改了代码且需让新产物生效**（前端静态资源 / 后端 DLL 已重新构建）时，助手可直接 `bh build` / `bh stop` → `bh start` 并自检对应端口健康码，无需先询问
  - 与改代码无关的单纯拉起（服务本就停着、只为浏览或观察）仍先询问用户，不擅自拉起长期后台进程；验证完不保留多余常驻进程，原本停着的服务验证后停回去
- **WebUI 与后端之间的共享数据类型和 API 接口定义必须放在 `Baihua.Contracts`**，两边禁止各自重复定义。新增或修改 API 契约时，先更新 Contracts，再让两边引用同一版本。
- **共享业务服务（如 `VaultSettingsService`、`VaultNoteIndexer`）放在 `Baihua.Core`**，`Baihua.Modules.Family`、`Baihua.Modules.Ai` 和 `Baihua.Modules.Vault` 均通过引用 `Baihua.Core` 使用（同进程直调）。
- **跨模块调用只经 `Baihua.Core.Modules` 下的接口**（`IBaihuaModule`、`IVaultQueryService`、`IComfyArtworkStore`、`IEmbeddingConfigProvider`、`IAiConfigService`）——**进程内直调，不再有模块间 HTTP**。禁止重引入服务间 HTTP 客户端或转发中间件。

## JSON 序列化与反序列化规范（强制）

> 背景：曾因 `QRToolPanel` 用裸 `JsonSerializer.Deserialize`（默认 PascalCase + 大小写敏感）反序列化后端 camelCase 响应，导致主 AI API Key 二维码不显示；又因合并前 `Baihua.Family` 历史遗留 `PropertyNamingPolicy=null`（PascalCase）与 AI/Vault（camelCase）不一致，导致移动端 `/mg/pair` 字段全部丢失、安卓 `AuthorizationWatcher` 授权判定失效。以下规范防止同类问题。

### 后端（Baihua.Server 统一）
- **JSON 序列化统一 camelCase**（ASP.NET Core 默认）。`AddJsonOptions` 中**禁止**设 `PropertyNamingPolicy = null`；并显式加 `PropertyNameCaseInsensitive = true`（容错入参大小写）。合并后只有一个宿主配置 JSON（`services/Baihua.Server/Program.cs`），三个模块的控制器共享同一套选项。
- SignalR `PayloadSerializerOptions`：`Baihua.Server` 当前保留 PascalCase（内部 WebUI 消费，case-insensitive 容错）；新增 hub 应 camelCase 统一，避免新坑。
- 具名 DTO 若需对移动端/外部暴露特定 key，用 `[JsonPropertyName("camelCase")]` 显式标注（参考 `DeviceBackupDtos.cs`）。

### C# 消费端（WebUI / 服务间互调）
- **优先 `GetFromJsonAsync<T>` / `PostAsJsonAsync`**（HttpClient 扩展，自动 web defaults：camelCase + 大小写不敏感）。
- 必须手动读 body（按状态码分支解析错误体）时，用 `JsonSerializerOptions.Web` 或复用项目已有的 `_caseInsensitiveJsonOptions` / `JsonHelper.CaseInsensitive`，**禁止裸 `JsonSerializer.Deserialize<T>(json)`**（默认 PascalCase + 大小写敏感，遇 camelCase 响应字段全 null）。
- 本地缓存/DB JSON 字段：写读必须**同一套** options；建议也统一 case-insensitive 以防万一。

### 移动端（鸿蒙 ArkTS / 安卓 Kotlin）
- DTO 字段统一 **camelCase**，与后端一致。ArkTS `JSON.parse(x) as T` 与 Gson 默认均**大小写敏感**，字段名必须与后端 JSON key 完全一致。
- 判定接口成功**不要依赖后端可能不返回的 `success` 字段**，改用业务字段非空判断（如 `sharedSecret != null`），与 `DeviceRegistrationService`/`VaultSyncService` 对齐。

### DSH 插件（TypeScript）
- `JSON.parse` + camelCase 接口访问，与后端一致。`baihua-dsh-plugin` 的 `DshController` 已是 camelCase 特例；绘图网关响应直接读 camelCase（`data.success`/`data.fileUrl`），**不要**再做 PascalCase→camelCase 转换。
- **`git push` 失败时**，先启动代理再重试：`pwsh -File "C:\Users\lumin\myhysteria\start.ps1"`，等待几秒后设置 `$env:HTTPS_PROXY="socks5://127.0.0.1:1080"` 再 `git push`。若代理服务器的 443/22 端口同时超时，多半是出口 IP 变化被阿里云安全组拦截：用 `C:\Users\lumin\aliyun-cli\aliyun.exe` 放行新 IP（需先 `aliyun configure`），完整流程见 project-manager 仓库 `docs/ALIYUN_SECURITY_GROUP.md`（服务器地址等敏感信息见本机 `~/.hysteria/config.yaml`，勿写入公开文档）。

## DSH 插件 / 集成（3 个独立仓库）

> 架构定位：**百花 = 能力提供方**（算力池 / 本机模型 / 知识库 / 家庭数据），**DSH（DeepSeek Harness）= 编排与交互面**。
> 插件仓库位于 `~/src/`（org `luminsw`）；部署与配置总文档见 `docs/DSH_INTEGRATION.md`。

| 插件 | 方向 | 作用 | 安装位置 |
|---|---|---|---|
| `baihua-dsh-plugin` | 百花 Web → DSH | 桥接：agent 会话驱动（HTTP+WS `/dsh-bridge/*`）、`bh_*` 运维工具、`baihua_draw*` 绘图、DSH 设置页「百花服务状态」卡片 | DSH web profile（127.0.0.1:3080），`lanListen 0.0.0.0:3081` 局域网桥 |
| `baihua-local-ai-dsh-plugin` | DSH → 百花本地 AI | 探测 OVMS/shim/算力池，注册 `baihua-local` LLM provider + `local_ai_small_task` 小任务工具（省线上 token） | DSH web profile |
| _（百花内置）_ | 百花 → 任意 MCP 客户端 | 标准 MCP（streamable-http `/mcp` 端点，挂在 `Baihua.Server`）：知识库 / 家庭能力（检索/列表/读笔记/创建知识库/写笔记 + 记账/任务）/ 公司记账（汇总/流水/记一笔/发票/税费估算/电子发票原件与转记账），DSH 经 `dsh-mcp-client` 接入（工具名带 `mcp__baihua__` 前缀） | `Baihua.Server:8788/mcp` |

**agent 可直接调用的工具**（由上述插件注册）：

- `bh_status` / `bh_logs` / `bh_op_status` — 只读运维，直接用
- `bh_build` / `bh_git_commit_push` / `bh_bootstrap` — 变更类运维/宿主机操作；编译为长操作，用返回的 `opId` 轮询 `bh_op_status`
  - **插件不再提供 `bh_start` / `bh_stop` / `bh_restart` / `bh_build_restart` / `bh_update` / `bh_dsh_restart` 工具**（`20a2b25`、`9f4a7db` 移除：插件经 child_process 起的服务是 DSH 的后代进程，DSH 退出时会被连带杀掉）。启动/重启/更新只能在宿主机 shell 里跑 `bh`；停服只剩桥接端点 `/dsh-bridge/bh/action`（`action=stop`，token 鉴权）。
  - **部署重启不必等确认（2026-12-11 起长期授权）**：代码改完直接在 shell 跑 `bh build-restart <svc>`，只改 server 就传 `server`（别全量重启，会拖上 openvino/open-webui 容器）。
  - 但 `bh_build` / `bh_git_commit_push` / `bh_bootstrap` 这些 **MCP 工具**本身仍挂着审批门（ask 时在 DSH 界面确认，never 时自动拒绝），会话禁用审批时会直接被拒——所以优先用 shell 跑 `bh` 命令；`bh build-restart` 内部是 stop → publish → start，中途服务短暂不可用属正常。
  - 仍然**要先问**的（shell 命令）：`bh stop`（只想停不启）、`bh update`（会 git pull 覆盖工作区）、`bh git-commit-push`（代你提交）、`bh bootstrap`。
- `baihua_draw_status` / `baihua_draw` / `baihua_draw_video` — 经算力池绘图网关查能力 / 出图 / 出视频（txt2img / txt2video，支持跨机）
- `baihua_medical_members` / `_member_get` / `_member_create` / `_record_save` / `_record_search` — 家庭病历（成员与记录），`enableMedical: false` 可关
- `local_ai_small_task` — 小而有界的文本任务（短摘要/分类/取词/起标题/简短改写）交给本机 AI，省线上 token；**长文档 / 多步推理 / 写代码用远程模型**
- `mcp__baihua__*` — 百花数据工具：只读（知识库检索/列表/读笔记、家庭记账汇总 `baihua_budget_summary` / 流水查询 `baihua_budget_list_transactions`、任务列表）+ 写（`baihua_vault_create` 建知识库、`baihua_vault_write_note` 写笔记、`baihua_budget_add_transaction` 家庭记账记一笔），统一经 `Baihua.Server` 内置 `/mcp` 端点暴露（实现见 `services/Baihua.Modules.Family/Services/Mcp/BaihuaMcpTools.cs`；`baihua-dsh-plugin` 不再注册数据工具；家庭记账删除/修改只在 WebUI 操作）
- `mcp__baihua__studio_*` — 六模态生成工作台（文生图/图生图/文生视频/图生视频/图生文/视频生文）：`studio_status`、`studio_generate`（提交返回 task_id）、`studio_task`（轮询结果）、`studio_presets`、`studio_gallery`、`studio_service`（服务启停）。实现见 `services/Baihua.Modules.Family/Services/Mcp/BaihuaStudioTools.cs`。生成是异步两步，图片传服务端本地路径；存储生命周期与按需启停见 `docs/COMFY_MULTIMODAL.md` 第 11-13 节
- `mcp__baihua__baihua_company_*` — 一人公司记账（与家庭记账独立，见 `docs/COMPANY_ACCOUNTING.md` §7.9）：`baihua_company_summary`（月度/季度汇总）、`baihua_company_list_transactions`（流水查询）、`baihua_company_add_transaction`（记一笔收入/支出）、`baihua_company_invoices`（发票列表 + 待开票/缺票摘要）、`baihua_company_tax_estimate`（季度税费估算 + 免责提示）；电子发票：`baihua_company_invoice_attachment`（读取/保存原件）、`baihua_company_upload_invoice_attachment` / `baihua_company_delete_invoice_attachment`（默认 dryRun，`confirm=true` 才写）、`baihua_company_invoice_transaction_suggestions` / `baihua_company_convert_invoice_to_transaction`（默认 dryRun，`confirm=true` 才建流水）、`baihua_company_recognize_invoice`（只读识别，图片/XML/OFD，PDF 拒绝）。实现见 `services/Baihua.Modules.Family/Services/Mcp/BaihuaCompanyTools.cs`；新增/编辑/作废发票、删除流水/发票、改税务参数只在 WebUI 操作

> 插件配置在 `~/.dsh/cordis.patch.yml`（token / drawGatewayUrl / drawToken / comfyModelType 等）；
> 三个自研 DSH 插件已改**本地 link 方式**安装：`~/.dsh/profiles/web/package.json` 依赖为
> `link:../../../src/<repo>`（bundle 自动挂层），各仓库 `node_modules` 为 junction →
> `~/.dsh/profiles/node_modules`（复用 DSH 全局依赖层，版本与单例一致）；
> 改插件源码后**重启 DSH 即生效**（无需 git push/重装，`npx @deepseek-ai/dsh web`）。

## 目录

- `services/Baihua.Server/`：单一后端宿主（8788；唯一进程：配置/日志/遥测、模块装配、控制器/SignalR/MCP/WebSocket 端点映射）
- `services/Baihua.Modules.Family/`：家庭模块（亲子功能、设备配对、算力池绘图网关、内置 MCP 工具）
- `services/Baihua.Modules.Ai/`：AI 模块（模型、聊天、配置、OpenAI 兼容端点）
- `services/Baihua.Modules.Vault/`：知识库模块（Vault、Sync、Search）
- `services/Baihua.Web/`：家庭版 Web 界面（Blazor Server，5177，仍是独立进程）
- `services/Baihua.Contracts/`：共享 DTO 与接口契约
- `services/Baihua.Core/`：共享服务层（含 VaultSettingsService、DeviceService 等；跨模块接口在 `Baihua.Core/Modules/`）
- `services/Baihua.Data/`：共享 EF Core 数据层（单库多 DbContext + `DatabaseInitializer`）
- `services/BaiHua.slnx`：服务端解决方案（包含所有 services/ 项目及 libs/MobileContract）
- `tools/bh/`：百花 CLI（Windows：`bh` = `win/native` dotnet 进程 + SQLite（唯一形态）；Linux：`linux/native/` = systemd + SQLite，`bh` 即入口）
- `libs/MobileContract/`：移动端契约（DTO、接口定义；服务端设备配对/管理适配层在用）
- `docs/`：协议与架构文档
- `scripts/`：开发、发布、部署脚本
- `tests/Baihua.Family.Tests/`：后端配对服务测试

## 访问授权

```bash
# 一键打开管理面板（WebUI 未运行会自动启动，cli-token 自动登录）
bh dashboard

# 生成「百花」桌面/开始菜单快捷方式：双击即开（无控制台窗口，服务没起会自动拉起）
bh shortcut --all
```

WebUI（5177）用 CLI Token Cookie 登录；管理 API（8788）默认仅允许 loopback 访问，容器/反向代理部署用 `BAIHUA_ADMIN_ALLOWED_NETS`（CIDR 列表）显式放行网段，`BAIHUA_TRUSTED_PROXY_NETS` 声明受信任代理网段；移动端走 `/mg/*` 公开端点 + HMAC 签名设备鉴权。

## 常用命令

```bash
# 一键打开管理面板（自动启动/登录 WebUI）
bh dashboard

# 或手动分别启动（合并后只有 1 个后端进程 + 1 个 WebUI）
# 终端 1：后端（家庭 / AI / 知识库 三模块同一进程）
cd services/Baihua.Server && dotnet watch run --non-interactive --no-hot-reload --urls "http://0.0.0.0:8788"
# 终端 2：WebUI
cd services/Baihua.Web && dotnet watch run --non-interactive

# 编译验证（推送前必须执行）
dotnet build services/BaiHua.slnx -c Release
```

**构建陷阱（必读）**：`bh start` 跑的是 `out\native\webui\bh-webui.exe`（`$OutDir` 优先 `apps\`，否则 `out\native`）。
所以**验证 WebUI 改动必须 `bh build webui`**（必要时 `bh stop` → `bh build` → `bh start`），
直接 `dotnet build` 只会构建到 `bin/Debug|Release`，前端资源改完也不会进运行中的二进制里，
表现为「改了 CSS/Razor 但页面毫无变化」。另外带指纹的 CSS 会被浏览器缓存，验证前强制刷新。

**WebUI 颜色约定**：`.razor` 里不许写颜色字面量（`#fff` / `background: white` 等）——它们绕过所有全局覆盖，
暗色模式下会变成白纸黑字或深灰压深灰。要什么色就用 `var(--bh-*)`（`surface` / `surface-2` / `surface-3` /
`ink-300..900` / `border` / `border-strong` / `brand-*` / `cta` / `on-cta` / `danger(-bg)` / `chip-text`）。
提交前跑 `pwsh scripts/check-webui-colors.ps1`（CI 里有同名校验，存量走棘轮基线
`scripts/webui-colors-baseline.txt`，只许减少）：清理掉一批后执行 `-WriteBaseline` 收紧基线。

## 端口

| 服务 | 端口 | 说明 |
|------|------|------|
| Baihua.Server | 8788 | 唯一后端 HTTP API（家庭/亲子、AI、知识库三模块合一；含 MCP `/mcp`） |
| Baihua.Web | 5177 | HTTP Blazor Server（仍是独立进程） |
| OVMS（本地推理） | 8000 | OpenAI 兼容；Windows 为 wslc 容器 `ovms-gpu`，Linux 用 compose `--profile inference` 的 `openvino` 容器或自行部署。**Apple Silicon 用不了 OVMS/OpenVINO**，改用 :8010 的 MLX |
| MLX（Apple Silicon 本地推理） | 8010 | **仅 macOS arm64**：`bh mlx install` 装 mlx-lm + 下载模型，OpenAI 兼容 `/v1`，launchd（失败时回退后台进程）托管；替代 Windows 的 OVMS。见 `docs/MACOS_NATIVE.md` |
| MLX-VLM（Apple Silicon 视觉理解） | 8011 | **仅 macOS arm64**：`bh mlx-vlm install` 装 mlx-vlm + 下载 Qwen3-VL-4B-Instruct-4bit（ModelScope 优先、离线 HF 缓存）+ launchd 托管，OpenAI 兼容 `/v1`；发票 OCR / 视觉理解默认端点（失败回退 OVMS）。见 `docs/MACOS_NATIVE.md` |
| Open WebUI | 8080 | AI 对话页（独立应用，**可选**）：Windows 统一为 wslc 容器 `bh-open-webui`（数据卷 `bh-openwebui-data`，镜像固定 v0.13.5）；Linux 不在默认部署里，Web 的 `/open-webui` 是入口页（打开链接 + 部署步骤），需要时自行 docker run |
| OpenObserve（观测） | 5082 | 指标/日志后端（**可选**，缺失仅观测降级）：Windows 为 wslc 容器 `bh-openobserve`（数据卷 `bh-openobserve-data`，容器内 5080 → 宿主回环 5082），`bh openobserve start/stop/status/logs` 管理 |
| ComfyUI OpenVINO（本机多模态） | 8188 | Windows 文生图；仅按需启动，见 `docs/COMFY_MULTIMODAL.md` |
| ComfyUI main（本机多模态） | 8189 | Windows 图生图 / 文生视频 / 图生视频；仅按需启动，见 `docs/COMFY_MULTIMODAL.md` |
| 局域网入口 | 80 | Windows native 用 `bh lan on` 的 portproxy（:80 → 127.0.0.1:8788）/ Linux 系统 nginx（`bh proxy install`） |

**本机 ComfyUI 六模态约定（Windows）**：使用、参数与排障见 `docs/COMFY_MULTIMODAL.md`；助手代为验收或修改相关配置时还必须遵守：
- **GPU 重任务默认串行；两个 ComfyUI 实例可以同开**：2026-11-30 已验证 OVMS 可分别与 :8188 文生图、:8189 文生视频、:8189 图生视频同时运行，且 :8188 与 :8189 也可同时运行（均未 OOM）。但峰值系统可用内存最低约 1 MB / 1.6 GB / 252 MB，因此**不建议同时提交多个生成/理解任务**：百花侧任务队列保持单 worker 串行，手工用 open-webui 时也请一次只跑一个任务。:8189 必须使用 `--novram --cpu-vae`（XPU 上 --lowvram 不生效，模型 full load 会 OOM），切换 Qwen-Image-Edit / Wan2.1 / Wan2.2 模型族时重启。
- 视频只使用已验证的 **480×320 / 3 秒 / 49 帧 / 16 fps**；图生视频固定 seed=42，除非后续重新完成随机种子画质验收。
- 容器经 `172.30.208.1` 访问 ComfyUI；:8188/:8189 实际绑定该地址，不能只凭 127.0.0.1 连接失败误判服务未启动。
- 不能把 HTTP 200 当作能力验收完成：图片/视频必须检查实际画面（视频抽帧），图生文/视频生文必须核对语义。当前 OVMS 不支持 `video_url`，视频生文使用六帧有序图片兜底。

**路由命名（合并后）**：单进程下 `api/AI/*` 与 `api/ai/*` 在 ASP.NET Core 大小写不敏感路由下冲突，
助手域（ask / chat / chat-stream / providers / prompt-templates / generate-missing-note / functions-call）
已改名 **`api/assistant/*`**；AI 模块的移动端聊天端点仍在 `api/ai/chat/completion`、`api/ai/chat/stream`
（花记在用，**不得改动**）。端点级回归锁见 `NoAmbiguousRoutesTests`。

## 命名约定（TaskRunner → Baihua 已全部统一）

> 项目早期名为 **TaskRunner**，现已按服务域全部统一为 **Baihua.***，**代码/配置/部署中不得再出现 TaskRunner**。
> 各层命名必须与下表一致：

| 层 | Server (8788) | Web (5177) |
|---|---|---|
| 命名空间 / 目录 | `Baihua.Server`（宿主）+ `Baihua.Modules.Family` / `Baihua.Modules.Ai` / `Baihua.Modules.Vault` | `Baihua.Web` |
| Docker compose 服务名 | `server` | `webui` |
| 容器名 | `bh-server` | `bh-webui` |
| 可执行文件 / dll | `bh-server` | `bh-webui` |
| HttpClient / 配置键 | `BaihuaServer:BaseUrl`（WebUI 侧唯一的后端配置键） | — |
| 环境变量前缀 | `BAIHUA_*` | — |
| 日志 / 指标服务名 | `Baihua.Server` | `Baihua.Web` |
| Dockerfile | `Dockerfile.server` | `Dockerfile.webui` |
| 配置目录 | `/opt/baihua/config/server`（合并前为 family/ai/vault 三份） | `/opt/baihua/config/webui` |
| 数据库（SQLite） | `$BAIHUA_HOME/db/baihua.db`（单文件；合并前为 `family`/`ai`/`vault` 三库） | — |

> 合并前的 `bh-family`/`bh-ai`/`bh-vault` 容器名已删除，不得再出现；WebUI 侧不再读取
> `FamilyApi:BaseUrl` / `AiApi:BaseUrl` / `VaultApi:BaseUrl` 三个配置键（源码里 `FamilyApi`/`AiApi`/`VaultApi`
> 仅作为 HttpClient 名字保留兼容别名，实际都指向唯一的 `BaihuaServer:BaseUrl`）。

**开发环境边界（强制约定，2026-11-22；2026-12-04 增加 macOS）**：支持 **纯 Windows**、**纯 Linux** 与 **纯 macOS** 三种开发环境，**不提供"在 WSL 里开发"的路径**。
- **纯 Windows**：只有 native 一种运行形态（2026-11-25 起）——`bh`（dotnet 进程 + SQLite）。
  可选容器组件（ovms-gpu / bh-open-webui）依赖 WSL 3 自带的 `wslc.exe` 作为运行时，但这属于 Windows 侧的运行实现，**不等于 WSL 开发环境**。
- **纯 Linux**：只有原生 systemd + SQLite 一种（`tools/bh/linux/native/bh.sh`，`bh` 即入口）。
- **纯 macOS**：只有原生 launchd + SQLite 一种（`tools/bh/mac/native/bh.sh`，`bh` 即入口，`tools/bh/bh.sh` 按 `uname -s` 分发）。
  用户级 LaunchAgent `com.baihua.server` / `com.baihua.webui` 写在 `~/Library/LaunchAgents`，产物发布到
  `$BAIHUA_HOME/bin/{server,webui}`，日志为 `$BAIHUA_HOME/logs/<svc>.log`。macOS 上 `bh build` 必须显式用
  `-r osx-arm64`（或 `osx-x64`）覆盖项目里为 Linux 部署包写死的 `linux-x64` RID，否则产出的是 Linux 可执行文件。
  机器上并存多套 dotnet（`~/.dotnet` / `/usr/local/share/dotnet` / brew）时，`bh` 按"哪套真有 SDK 11"自动选并写进
  wrapper/plist（构建与运行同一套）；`bh doctor` 会显示选中项与 PATH 上那个是否一致。报 `NETSDK1045` 时先看这里，
  不要去删 `bin`/`obj`。详见 `docs/MACOS_NATIVE.md`。
- **禁止再引入/建议**：把仓库与工具链迁到 WSL 发行版里开发、在 WSL 内跑 k3s、Windows 侧 `bh-k3s` / Docker Desktop 等形态。
- 新增部署方式前先确认能落进这三格，落不进就不做。

**部署形态**（Windows：native；Linux：原生 systemd + SQLite；macOS：原生 launchd + SQLite）：
- **native（Windows 唯一形态，开发与最终用户同一套）**：`bh-server.exe`（8788）+ `bh-webui.exe`（5177）以 dotnet 进程跑在 Windows，
  不依赖容器；数据库为 SQLite（`%USERPROFILE%\.baihua\db\baihua.db`，`BAIHUA_DATA_HOME` 可覆盖），无需安装 PostgreSQL。
  `bh build`（dotnet publish 到 `out\native`）→ `bh start`（启动经计划任务 + GUI 启动器，无控制台窗口）。
  `bh backup [目录]` / `bh restore <zip> [-y]`：数据目录冷备份/恢复（排除 bin/logs/models/open-webui-venv →
  zip + .sha256；restore 把旧目录改名 `.pre-restore-<时间>` 保留，可回滚）；两者都要求先 `bh stop`（SQLite WAL 运行中打包会损坏）。
  局域网入口：`bh lan on` 设置宿主 `:80 -> 127.0.0.1:8788` portproxy（netsh）+ 防火墙。
  `bh start|stop|restart`（win/native）的启停判定见 `tools/bh/README.md`「启停语义」：端口被外来进程占用时
  start 明确报失败、stop 不越权杀它；本服务进程但 pid 未登记时等 5s 后认领而非杀掉。
  改这块逻辑时别退回到「端口开着就算就绪 / 一律 `return $true`」，也别让 `Update-RealPid` 写出空 pid 文件
  （空文件会让 `status` 误判「外部启动」、stop 找不到人还报 done）。
- **最终用户部署包**：`scripts/make-deploy-package.ps1` 生成 `dist/baihua-deploy-<ver>.zip`——
  bh CLI + `apps\{server,webui}\`（self-contained win-x64 publish，最终用户**无需 .NET**）+ README.txt/VERSION.txt，
  镜像仓库结构（包根下 `tools\bh\` + `apps\`，native cell 的 `apps\` 检测自动生效）；脚本内文本统一转 CRLF，Linux CI 也能安全打包。
  Release workflow 打 tag 时自动生成部署包并附到 GitHub Release。
  打包硬规矩（2026-11-23 实机首启验证发现，首版 v0.1.0 附件包即栽在这条）：
  CRLF 归一化时 `.ps1` 必须写回 **UTF-8 with BOM**——`bh.cmd` 走 Windows PowerShell 5.1，无 BOM 按 GBK 读中文注释会吞换行、解析全崩（pwsh 7 下自测不出）；`apps\` 二进制绝不参与归一化。
- **wslc（Windows，已退役 2026-11-25）**：`bh <cmd>` 曾用 WSL 3 `wslc.exe` 跑 server/webui/nginx 容器（`docker/.env.wslc` 配置、
  `bh backup` tar 数据卷 + 恢复演练，验收手册 `docs/WSLC_BACKUP_RESTORE_TEST.md` 已随之删除）。
  `bh wslc` / `bh docker` 现在明确报错退出；遗留的 wslc 数据卷 `bh-data`/`bh-openwebui-data`/镜像仍保留，
  `bh-openwebui-data` 由 open-webui 容器继续使用。历史数据已迁入 native SQLite（`bh db-migrate`）。
- **原生 Linux（Linux 唯一形态，`tools/bh/linux/native/`）**：systemd 用户实例
  `baihua-server@<user>.service`（8788）+ `baihua-webui@<user>.service`（5177），产物 `bh build` 发布到
  `$BAIHUA_HOME/bin/{server,webui}`（默认 `~/.baihua`），数据 `$BAIHUA_HOME/db/baihua.db`（SQLite 单文件）。
  命令：`bh install` / `bh build` / `bh start|stop|restart|status|logs` / `bh doctor` / `bh backup|restore` /
  `bh proxy install`（系统 nginx :80）/ `bh db-migrate`（PostgreSQL → SQLite）/ `bh dashboard`。
  `bh install` 会把单元里的 `%h/.baihua` 渲染成实际 `BAIHUA_HOME`；日志走 journald（`bh logs server`）。
  备份 = `bh backup`（冷备份数据目录），迁移与排障详见 `docs/LINUX_NATIVE.md`。
  **k3s/k8s 形态已退役（2026-11）**：单节点上 PG 崩溃恢复被存活探针反复打断、后端永远等不到数据库；
  改为原生后没有独立数据库进程与编排层。`k8s/` 清单、`bh-k3s` 入口、k3s 备份/恢复已删除；
  旧 PostgreSQL 数据用 `bh db-migrate` 一次性迁入 SQLite（源库只读）。
- **原生 macOS（macOS 唯一形态，`tools/bh/mac/native/`）**：用户级 LaunchAgent
  `com.baihua.server`（8788）+ `com.baihua.webui`（5177），plist 在 `~/Library/LaunchAgents`；
  产物 `bh build` 发布到 `$BAIHUA_HOME/bin/{server,webui}`（默认 `~/.baihua`），数据 `$BAIHUA_HOME/db/baihua.db`，
  日志 `$BAIHUA_HOME/logs/<svc>.log`（`bh start|restart` 时按 `BAIHUA_LOG_ROTATE_MB` 轮换，保留 5 份）。
  命令与 Linux 同名：`bh install` / `build` / `start|stop|restart|status|logs` / `doctor [--json]` /
  `backup|restore` / `proxy install`（Homebrew nginx :80）/ `dashboard` / `update` / `uninstall`。
  macOS 上**没有** `bh lan` / `bh autostart`：二者会明确指出是 Windows 专有并给出替代做法
  （登录自启由 plist `RunAtLoad` 提供，局域网入口用 `bh proxy install` 或路由器端口映射）。
  `bh build` 必须显式 `-r osx-arm64`（Intel 为 `osx-x64`）覆盖项目里为 Linux 部署包写死的 `linux-x64`。
  自检 `scripts/verify-bh-macos.sh`；实现差异、bash 3.2 的 `${var}` 陷阱、备份/恢复演练见 `docs/MACOS_NATIVE.md`。
- **compose 对应关系**（可选形态）：`docker/docker-compose.yml`（服务名 `server` / `webui` / `nginx` /
  `openvino`（profile `inference`）/ `openobserve`（profile `observability`）；数据库为数据卷内的 SQLite 文件，无 postgres 服务）。
  Windows 已不走容器栈（native 唯一形态），compose 仅供 Linux 自行部署参考。
- 已退役：合并前 `family`/`ai`/`vault` 三容器、`docker-ai` profile、`host.docker.internal:8791` 跨进程访问、
  Windows Docker Desktop 形态（`bh docker`）、Windows wslc 容器栈（`bh wslc`，2026-11-25）、
  Linux 的 k3s/k8s 形态与 PostgreSQL 数据库；
  `tools/bh/linux/native` 由"备选 cell"升为 Linux 唯一形态，`tools/bh/win/native` 由"开发形态"升为 Windows 唯一形态。
- **OpenVINO 推理**与后端进程分离：Windows 用 wslc 容器 `ovms-gpu`（REST :8000，`bh ovms start|status|logs` 管理；
  `scripts/install-openvino-ovms-service.ps1` 仅作回滚到 Windows 服务的备选），Linux 用 compose `--profile inference`
  的 `openvino` 容器（:8000）或自行部署；
  后端经 `OpenVinoOms__BaseUrl` 访问（默认 `http://127.0.0.1:8000`，OpenAI 兼容路径 `/v1`）。
- **AI 对话页（open-webui）**：Windows 统一为 wslc 容器 `bh-open-webui`（:8080，`bh open-webui install|start|stop|status|logs`；
  镜像固定 `v0.13.5` 防自动升级破坏 webui.db，数据卷 `bh-openwebui-data` 保留 wslc 时代聊天记录）；
  Linux 不在默认部署里，Web 的 `/open-webui` 是入口页（打开链接 + 部署步骤），需要时自行 docker run。

**OpenObserve 凭据约定**（默认口令 `Complexpass#123` 已废弃，appsettings 中不再有默认值）：
- `openobserve` 为可选观测栈（compose profile `observability`）；
  `OPENOBSERVE_PASSWORD` **必填**（缺失时 compose 直接报错、不启动该服务），由 `docker/.env` 提供。
- 历史：native cell 曾由 `bh.ps1(win/native)` 从 `$BAIHUA_HOME\openobserve-password.txt` 注入 —— 该机制已随 native cell 恢复而重新启用。
- **Windows（2026-12-09 起）**：观测栈由 wslc 容器 `bh-openobserve` 承载，root 口令与 `bh-server` 注入的 `OpenObserve__Password` **共用同一份** `%BAIHUA_HOME%\openobserve-password.txt`。分叉过一次就是「服务用 A 推、容器认 B」→ 全 401 而界面无感。
  口令必须满足 OpenObserve v1.2 的强度要求（≥8 位，含大小写+数字+特殊字符），不满足时容器**线程 panic 后反复重启**（不是报错退出），`bh openobserve install` 会自动重写不合格的旧口令。
  `ZO_ROOT_USER_*` 只对**空库首启**生效：之后改文件不会改已初始化库里的口令，要换得进 UI 改或删卷（数据一起丢）。

**例外（名实相符，保留原名）**：
- `TaskRunner.Cloud` — 官网版（mdyj-cloud 仓库）的真实项目名，与本仓库无关
- 历史文档/测试报告中的旧名 — 记录当时的客观状态

## 移动端兼容

移动端（鸿蒙/安卓）通过 `http://<server>/`（**默认 80 端口，无显式端口号**）发现服务器并调用 API。
Windows native 开发形态用 `bh lan on` 设置宿主 `:80 -> :8788` portproxy（netsh）作为统一入口；
Linux 原生形态用系统 nginx（`bh proxy install`）监听 :80，`/mg/*`、`/pair` 等路径转发到 `Baihua.Server`（8788），
`/api/auth/` 转发到 WebUI（5177）；wslc 形态由 nginx 容器占 :80。
配对二维码的 `baseUrl` 由 `Baihua:PublicBaseUrl` 决定（`bh proxy install` 会按宿主默认路由 IP 写入
`$BAIHUA_HOME/config/server.env`；appsettings 里**留空**，没有注入的形态会按本机 IP + 8788 自动探测；
均可用 `BAIHUA_PUBLIC_BASE_URL` 覆盖）。
合并后**不再有跨服务转发**：原 family→vault / family→ai 两个转发中间件已删除，改为 `Baihua.Server`
内的**一个设备授权中间件**（见 `services/Baihua.Server/Program.cs`）——
先做 HMAC 签名校验，再要求"必须是已配对设备"：携带 `X-Device-Id` 且 `DeviceService` 中该设备已授权
（有 `AccessToken`），否则 401；对知识库同步路径在进程内注入 `Authorization: Bearer <accessToken>`
（等价于原转发行为）。因此 **移动端代码无需任何改动**，移动端契约（路径、字段、签名）保持不变。

授权与认证：
- 局域网发现/配对阶段通过 HMAC 签名（共享 `sharedSecret`）校验设备身份——HMAC 只证明"持有共享密钥"，不代表"已配对"。
- 设备授权中间件随后校验设备已配对；知识库同步/下载路径（`/mg/manifest`、`/mg/file`、`/mg/cards`、
  `/mg/vaults`、`/api/sync/*`、`/vault/*`、`/mobile-vaults/push` 等）与 `/api/ai/chat/*` 均走此校验，
  知识库路径由中间件注入 Bearer Token，供知识库模块的 `ISyncAuthorizationStrategy` 校验（原跨进程转发附加的 `Authorization` 头由此等价替代）。

## 测试

**后端配对服务测试**（测试项目名沿用 `Baihua.Family.Tests`，覆盖 `Baihua.Server` 宿主 + 各模块）：

```bash
dotnet test tests/Baihua.Family.Tests/Baihua.Family.Tests.csproj
```

> 测试项目已加入 `services/BaiHua.slnx`（2026-12-08 起）：`dotnet build services/BaiHua.slnx -c Release` 后
> 可安全用 `dotnet test ... -c Release --no-build` 复用同一份二进制。
> 此前测试项目不在 slnx 里，「build slnx + test --no-build」会沿用过期测试二进制——新加的测试静默不跑，
> 假绿（股票模块 20 个测试曾被这样漏跑过）。若临时把测试项目移出 slnx，必须先单独 build 测试项目再 --no-build。

<!-- gitnexus:start -->
# GitNexus — Code Intelligence

This project is indexed by GitNexus as **baihua** (16786 symbols, 44017 relationships, 531 execution flows).

> Index stale? Run `node .gitnexus/run.cjs analyze --index-only` from the project root — it auto-selects an available runner. No `.gitnexus/run.cjs` yet? Bootstrap with `npx`, `bunx`, or `pnpm dlx` — e.g. `bunx gitnexus@latest analyze` (npm 11 npx crash; #1939).

## Always Do

- **MUST run impact before editing.** Use `impact({target: "symbolName", direction: "upstream"})` or `node .gitnexus/run.cjs impact "symbolName" --direction upstream --repo .`; report callers, processes, and risk. Never substitute grep for graph analysis.
- **MUST analyze graph changes before committing.** Use `detect_changes({scope: "all"})` (MCP) or `node .gitnexus/run.cjs detect-changes --scope all --repo .` (CLI fallback). `partial: true` or `truncated: true` is not a clean check — a zero means unseen, not unaffected; re-run it. For regression review: `detect_changes({scope: "compare", base_ref: "main"})` or `node .gitnexus/run.cjs detect-changes --scope compare --base-ref "main" --repo .`.
- MUST warn on HIGH/CRITICAL `risk` pre-edit; never use `riskSharedAxes` to waive a HIGH/CRITICAL `risk` warning. Compare File/symbol: MCP File omits axes; Graph-RAG expands File.
- **MUST treat `risk: UNKNOWN` as unresolved, not as low.** An empty caller set is not evidence the symbol is unused — it can also mean the callers are not resolvable by the index (plain-object property access, dynamic dispatch, cross-language calls). `impact` pairs `UNKNOWN` with a `riskNote` saying so. Confirm with a text search before treating the symbol as safe to change or delete; do not proceed on the strength of a zero.
- **MUST use `query({search_query: "concept"})` for concepts/flows, `context({name: "symbolName"})` for a named symbol, or `impact` for blast radius, on read-only callers, dependencies, imports, or execution flow.** Graph first; text search only for empty/`UNKNOWN`/literals.
- For security review, `explain({target: "fileOrSymbol"})` lists taint findings (source→sink flows; needs `analyze --pdg`).

## Never Do

- NEVER edit a function, class, or method before MCP/CLI impact analysis.
- NEVER ignore HIGH or CRITICAL risk warnings from impact analysis, and never read `UNKNOWN` as an all-clear — it means the walk could not answer, which is the one verdict that requires confirming by other means.
- NEVER rename symbols with find-and-replace — use `rename` which understands the call graph.
- NEVER commit before MCP/CLI graph change analysis.

## Resources

| Resource | Use for |
| --- | --- |
| `gitnexus://repo/baihua/context` | Codebase overview, check index freshness |
| `gitnexus://repo/baihua/clusters` | All functional areas |
| `gitnexus://repo/baihua/processes` | All execution flows |
| `gitnexus://repo/baihua/process/{name}` | Step-by-step execution trace |

## CLI

| Task | Read this skill file |
| --- | --- |
| Understand architecture / "How does X work?" | `.claude/skills/gitnexus-exploring/SKILL.md` |
| Blast radius / "What breaks if I change X?" | `.claude/skills/gitnexus-impact-analysis/SKILL.md` |
| Trace bugs / "Why is X failing?" | `.claude/skills/gitnexus-debugging/SKILL.md` |
| Rename / extract / split / refactor | `.claude/skills/gitnexus-refactoring/SKILL.md` |
| Tools, resources, schema reference | `.claude/skills/gitnexus-guide/SKILL.md` |
| Index, status, clean, wiki CLI commands | `.claude/skills/gitnexus-cli/SKILL.md` |

<!-- gitnexus:end -->
