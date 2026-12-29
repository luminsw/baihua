# 百花 × DeepSeek Harness 集成（DSH 交互面）

> 架构定位：**百花 = 能力提供方**（算力池/本机模型/知识库/家庭数据），**DSH = 编排与交互面**。
> 百花 Web 内 AI 消费型功能（AI 对话 / 编程 Agent / 图片识别 / AI 绘图）已下线菜单入口，
> 统一走 DSH 智能体（`/dsh` 页 = DSH 控制台）。百花核心业务（知识库/家庭/任务/移动端）保留。

## 部署拓扑

```
┌─────────────── 宿主机（如 192.168.3.13，Linux/k3s） ───────────────┐
│  DSH web（手动启动，127.0.0.1:3080）                                │
│   ├─ baihua-dsh-plugin      桥接（agent 会话/事件流 + bh 运维 + 绘图）│
│   ├─ baihua-local-ai-dsh-plugin  LLM provider（本机 OVMS + 算力池网关）   │
│   └─ lanListen 0.0.0.0:3081  仅 /dsh-bridge/* 的局域网桥（token 鉴权）    │
│                                                                      │
│  k3s：server/webui/openvino/postgres（ClusterIP 直连免签名）                │
└───────────────────────────────────────────────────────────────────┘
        ▲ LAN :3081（token）                    ▲ 百花 Web(k8s) 经 DshApi__BaseUrl
```

## 1. 启动 DSH（手动，不常驻）

DSH 迭代期不稳定，**保持手动启动**：

```bash
# Node ≥ 22.19；首次会下载/使用 npx 缓存
npx @deepseek-ai/dsh web            # 监听 127.0.0.1:3080
# 关终端即停；需要后台时再自行选择 nohup/systemd（不推荐常驻）
```

> 不要用 `--host 0.0.0.0`——DSH 故意禁止（会把远程代码执行暴露到网络）。
> 局域网访问走插件的 `lanListen`（只暴露桥接口）。

## 2. 安装插件（每台跑 DSH 的机器一次）

两个插件仓库在 `/home/lumin/src/mdyj/`（org `luminsw`，public）：

```bash
dsh plugin --profile web add /home/lumin/src/mdyj/baihua-dsh-plugin
dsh plugin --profile web add /home/lumin/src/mdyj/baihua-local-ai-dsh-plugin
# 或从 GitHub：dsh plugin --profile web add github:luminsw/baihua-dsh-plugin
```

> **本机（Windows）现状**：已全部改用本地 link 方式安装，无需 add 命令——
> 修改 `~/.dsh/profiles/web/package.json` 依赖为 `link:../../../src/<repo>` 后
> 在该目录跑 `pnpm install`；依赖解析经各仓库 `node_modules` junction 复用
> `~/.dsh/profiles/node_modules`。改源码后重启 DSH 即生效。

### 2.1 升级 DSH 后必做的两件事（否则插件被跳过）

DSH 启动时用**运行时自身版本**校验每个插件的 `peerDependencies` 中所有
`@deepseek-ai/dsh*` 项（`cordis` 等非 dsh 包不校验），不匹配就整包跳过
（`skipping profile bundle`，插件行不加载）；profile 里的插件行同理
（`disabling profile plugin row`）。升级 `@deepseek-ai/dsh` 后：

1. **5 个自研插件仓库**（baihua-dsh-plugin / baihua-local-ai-dsh-plugin /
   hysteria-dsh-plugin / dsh-dev-workbench / openvino-dsh-plugin）的
   `package.json` → `peerDependencies` 中 `@deepseek-ai/dsh-*` 范围改成新版本
   （当前 `^0.2.0-rc.2`；`^0.1.0-rc.x` 不匹配 `0.2.x`，因为 caret 在 0.x 下不跨 minor）。
   注意 `workspace:^` 只在 workspace 成员内可用，link 安装的插件不能用。
2. **`~/.dsh/profiles/web/package.json`** 里 `@deepseek-ai/dsh-mcp-client` 改成同一
   版本（它承载 5 个 MCP 插件行：baihua / harmonyos / microsoft-learn /
   android-docs / gitnexus），再在该目录
   `pnpm install --no-frozen-lockfile`（版本变了必须放宽 frozen-lockfile）。

验证：`dsh --profile web --port 3099 --no-open`（换个端口，别打断在跑的实例），
输出里不应出现 `skipping profile bundle` / `disabling profile plugin row` /
`warning: N entries did not activate`；再用
`curl 127.0.0.1:3099/dsh-bridge/bh/status-ui`、`/dsh-openvino/status`、
`/dsh-dev-workbench/status`、`/dsh-bridge/proxy/status-ui` 应均为 200。

> **依赖解析机制**：link 安装的插件（真实路径在 `~/src/<repo>`）里 `import
> '@deepseek-ai/dsh-*'` 由 DSH 自己的 loader 拦截并指向**运行时安装副本**
> （`dsh-app-boot` 的 linked-root interception，按插件 `package.json` 的
> `peerDependencies` 名字匹配）。因此 `~/.dsh/profiles/node_modules` 这层手工
> junction 镜像只对**非 peer** 依赖（`ws`、`schemastery`）有意义；它随 dsh 安装
> 布局变化会大面积失效（0.2.0-rc.2 起包装在 `_npx/<hash>/node_modules` 平铺，
> 旧的 `.../dsh/node_modules/@deepseek-ai/*` 嵌套路径消失），但 peer 导入不受影响。

### 2.2 插件卡片/配置表单的客户端 API（0.2.x 迁移）

DSH 0.2.x 重做了「插件」页与设置表单，0.1.x 的客户端 API **整体删除**，5 个自研插件的
卡片在升级后一度全部不可见（注册到了已不存在的槽位）：

| 0.1.x（已删除） | 0.2.x 替代 |
|---|---|
| 槽位 `settings.plugin.item` | `plugins.bundle.config`（key = **包名**，渲染在「插件」页该 bundle 自己的页面上） |
| 同上（某个 Loader 条目/行的配置页） | `plugins.row.config`（key = **`<包名>#<条目 id>`**，该行出现「配置」控件，打开后渲染此槽位） |
| 客户端服务 `settingsScope.bind({namespace})` | 宿主经槽位 ownerProps 下发 `form = { state, mutate }`：`state` 是 `{status,value,base,user,revision,writable,mode}` 快照，写回用 `mutate([{op:'set',path:[field],value}])` / `{op:'unset',path:[field]}`（成功即写 profile patch，Loader 重放条目 → 插件里的 `config` 即最新值） |
| 宿主 `settings.installSection(ctx, ns, Schema, config, {setSource})` | 已删除；settings 服务改为**按 Loader 条目 id 自动投影** Config schema（`ctx.settings.configure({auto:true})` 只声明页面策略，默认 auto） |

各插件当前注册的 key：

| 插件 | bundle key | 行配置 key |
|---|---|---|
| baihua-dsh-plugin | `baihua-dsh-plugin` | `baihua-dsh-plugin#dsh-baihua-bridge` |
| baihua-local-ai-dsh-plugin | `baihua-local-ai-dsh-plugin` | `baihua-local-ai-dsh-plugin#dsh-baihua-local-ai` |
| hysteria-dsh-plugin | `hysteria-dsh-plugin` | `hysteria-dsh-plugin#dsh-hysteria-proxy` |
| dsh-dev-workbench | `dsh-dev-workbench` | —（卡片无表单） |
| openvino-dsh-plugin | `openvino-dsh-plugin` | —（卡片无表单） |

> 改客户端 `client.js` 后必须**重启 DSH**（客户端 bundle 的 rev 在启动时登记，浏览器刷新
> 才会拿到新 bundle）；服务端插件代码同样必须重启（见 §7 的 HMR 实测结论）。

### 2.3 Agent 预设（preset）：0.2.x 与 0.1.x 完全不同

**0.1.x**：用户 preset 是**目录式**的，放在 `~/.dsh/.agent-presets/<id>/`，目录里
`preset.yml`（name/description）+ `agent.cordis.yml`（组合条目列表），由运行时扫描该目录。

**0.2.x**：**目录扫描机制已删除**（0.2.0-rc.2 全树搜不到 `.agent-presets`），preset 改为
**声明式 Loader 行**：

```yaml
- insert:
    - id: preset-<id>                       # 任意 id
      name: '@deepseek-ai/dsh-agent-preset'
      config:
        id: <id>                            # 必填；preset 身份（会话里选中的就是它）
        name: 百花中医                        # 可选的显示名
        description: ...
        order: 50
        plugins: [ ... ]                    # 必填：内联的 Cordis 条目列表（原 agent.cordis.yml）
```

官方自带的 `standard` / `ptc` / `minimal` / `cordis` 就是这个形状，定义在
`@deepseek-ai/dsh-web-app/presets/*.patch.yml`。注意：

- **`@deepseek-ai/dsh-persona` 的配置键变了**：0.1.x 用 `config.text`，0.2.x 只有
  `{ prefix(必填), suffix?, complete?, includeRuntimeContext? }` —— 直接搬旧组合会因未知键
  而挂掉，`text` 要改写为 `prefix`；`suffix` 省略会「遮蔽」deployment 后缀（即不再出现
  “You are a coding agent...” 那类框架文案）。
- **叠加顺序**：`bundle → profile → home → CLI`（见 `--dump-config-schema` 头注释），且
  「A patch config replaces the whole config」。preset 的**默认定义放 bundle**（随插件分发），
  **按 id 的覆盖放 profile patch**：Web 端「Agent 预设」编辑器对某行的改动就是按 id 写进
  profile patch 的（profile 层更晚 → 你的改动生效）；定义放 home patch
  （`~/.dsh/cordis.patch.yml`）则会因层序更靠后把 UI 的改动压掉。
  同一个 id **不能 insert 两次**（否则 `duplicate loader entry id`）。
- 「百花中医」preset 已从旧目录格式移植，并**随 `baihua-dsh-plugin` 的 bundle 分发**：
  文件 `baihua-dsh-plugin/presets/baihua-tcm.patch.yml`（已加入该包 `dsh.bundle.patch` 数组），
  行 id `preset-baihua-tcm`、`config.id: baihua-tcm`；组合 = persona（红旗筛查 → 最小数据集 → 四诊 →
  八纲/六经 → 经方 → 复诊闭环）+ **`baihua-dsh-plugin/tcm-guard`** + `tool-web(fetch:true)` +
  `tool-ask-user` + compaction 组（含 tool-result-pruner）。
  **装了该插件就有这个预设**，profile patch 里不要再 insert 同名 id（只写覆盖）。
  旧目录 `~/.dsh/.agent-presets/baihua-tcm/` 保留为历史副本，**不再被读取**。
- **中医 preset 为什么要工具守卫（`src/tcm-guard.js`）**：preset 只是往 profile 的插件树上「加」，
  继承来的注册工具（2026-12 实测 160~163 个：`win_run`、`bh_*`、`baihua_stock_*`、
  `baihua_studio_*`、`openvino_*`、`mcp__playwright__*`、`mcp__gitnexus__*`、`cua_run_code` 等）
  并没有被移除，persona 里写「不要调用」≠ 模型看不到。守卫的做法是：在 `agent/created` 与
  `tools/change` 时扫一遍 `agents.list()`，凡 `agentPresets.composedPreset(agent.ctx) === 'baihua-tcm'`
  就 `agent.ctx.tools.restrict({ allow: DEFAULT_ALLOW })`（11 项：web_search/web_fetch/
  ask_user_question + 5 个 `baihua_medical_*` + 3 个 `baihua_vault_{list,search,read_note}`），
  restrict 抛「unknown inherited tool」时按 50~5000ms 退避重试（preset 行在定义期加载，
  那时 web/ask 行与 MCP 工具可能还没注册）；restrict 覆盖不到的 per-agent 工具（`cua_run_code`）
  再用 `ctx.tools.guard` 在 `tools/pre-execute` 之后单调拒绝。
  **`tools/change` 这一路不能省**：新会话常见顺序是「先建 agent → 再选 preset」，
  只在 `agent/created` 挂会整条错过。
  实测 163 → 12 个可见工具，`cua_run_code` 调用被拒；`baihua_vault_write_note` / `create`
  **故意不给**（写入归拜师 preset，避免污染策展库）。
- **中医知识库落地形态**：`~/.baihua/vaults/local/中医/` 下是多个**独立 vault**（`中医师承` 14、
  `鼻渊通`、`清涕证治`、`中医抗敏`、`中医养生秘籍`、`岐黄养生`），vault id 是 GUID，
  只能经 `baihua_vault_list` 运行时发现。经方题库（`data/tcm-quiz/jingfang-package.json`，
  75 首方 / 135 题）由 `baihua-dsh-plugin/scripts/import-jingfang-notes.mjs` 转成
  `中医师承/notes/方剂/<方名>.md`（只新增不覆盖），写后 `POST /api/search/reindex`
  重建 FTS5，检索用 2~5 字短词（方名/单症/病机）命中，整句长查询会掉到文件扫描且命中率低。
  **实测两个性能点**（2026-12-29）：`baihua_vault_search` 单次约 30 秒（语义重排开销）；
  用空格拼多个词会退到 `SearchByScanningFiles` 并 60 秒超时失败。persona 因此写死
  「一次一个短词」，并限一轮最多 3 次 search / 3 次 read_note。
- **桌面端（desktop profile）另有一份同步副本**：该 profile 归 Electron 应用独占，CLI 不能
  dump/启动它（`profile "desktop" is managed exclusively by the Electron application`），
  而且桌面端没装 `baihua-dsh-plugin`，所以定义直接写在
  `~/.dsh/profiles/desktop/cordis.patch.yml` 里（同一段 `- insert: preset-baihua-tcm`，
  与官方 preset patch 同形）。**引用行不通**：profile 的 bundle 层读的是 patch 列表
  （`dsh.bundle.patch`），而 native `cordis:include` 读的是条目列表（`config.path` + 带 `name`
  的行），两种格式不通用。**改 preset 定义时这两处要同步**（源文件 =
  `baihua-dsh-plugin/presets/baihua-tcm.patch.yml`）。
- 想预验证 desktop profile 的改动（CLI 不让 dump 它）：把该 patch 复制到临时 home 的**别名
  profile**（如 `desktop2`）再 `dsh --profile desktop2 --dump-config`，看是否恰好出现一次、
  无告警。
- 「百花拜师」preset（`preset-baihua-baishi`，order 51）同样随该 bundle 分发：
  persona = 师父（三条线定位 + 教学闭环 + 批改五步 + 落库 frontmatter + 更新进度 + 红线 +
  **开工先读契约** `~/.dsh/baishi/BAISHI_MASTER.md` —— 契约含个人进度，**已移出仓库**
  （仓库里那份的路径已写进 `.gitignore`，历史也已重写清除）；工具 = `tool-fs`（read/write/edit）+
  `tool-fs-search` + `skill-filesystem`(customSkillDirs) + `tool-skill` + `tool-ask-user` +
  `tool-web(fetch:false)` + compaction 组；不含 shell/子代理/工作流。桌面端照旧加本地副本。
- 「百花股票」preset（`preset-baihua-stock`，order 52）随该 bundle 分发：
  persona = 纪律化 A 股投研（三条铁律 + 六步框架 + 仓位/止损 + T+1/涨跌停/费用 + 写入需确认），
  工具 = `tool-pwsh` / `tool-bash`（按平台二选一，跑数据 CLI）+ `tool-fs` + `tool-jobs` +
  `skill-filesystem` + `tool-skill` + `tool-ask-user` + `tool-todo` + `tool-web(fetch:true)` +
  `time-context` + compaction 组。
  数据链路：百花 MCP `baihua_stock_*`（真实持仓/规则/收益/估值）→ `hithink-finance` CLI
  （行情/财报/估值/资讯，npm 包 `@hithink-tech/hithink-finance-cli`，OAuth 登录；技能同步到
  `~/.agents/skills`，DSH 默认扫描）→ web 检索。缺百花 MCP 或 CLI 时 persona 要求明说降级，
  不编造持仓与行情。

### 2.4 DSH skill（与 CodeArts skill 的对应）

**skill = 一个目录 + `SKILL.md`**（YAML frontmatter 至少 `name` + `description`，正文即方法论）：

```
<root>/<skill-name>/SKILL.md          # 目录式；也支持根目录下的扁平 *.md
```

`dsh-skill-filesystem` 扫这些根（`includeDefaultRoots` 默认 **true**）：

| 根 | source | 备注 |
|---|---|---|
| `<项目根>/.dsh/skills` | `project-dsh` | 百花仓库已在用（`baihua-coding`、`baishi-master`，均已入 git） |
| `<项目根>/.agents/skills` | `project-agents` | |
| `$DSH_HOME/skills`（`~/.dsh/skills`） | `user-dsh` | 跨项目可用 |
| `~/.agents/skills` | `user-agents` | |
| `config.customSkillDirs` | `custom` | **不需要 cwd**，最稳；preset 里用绝对路径挂 |
| `config.bundledSkillDir` | `bundled` | 官方 `@deepseek-ai/dsh-agent-preset/skills` |

> 注意两点（实测）：① **项目根只在 lookup 带 `cwd` 时才扫**（`roots(cwd)` 里判断
> `cwd !== undefined`），而 `customSkillDirs` 无条件生效 —— 所以关键 skill 建议用
> `customSkillDirs` 显式挂；② 根级 `skill-filesystem` / `tool-skill` 在 profile 层是
> **`disabled: true`**，只有 preset 内嵌的行才生效（standard/ptc/cordis 有；minimal 没有）——
> 即 **skill 能不能用取决于当前会话用的哪个 preset**。拜师 preset 因此自己显式挂载这两个行，
> 不依赖默认。
>
> 另：桌面 app 当前会话里 skill 发现没生效（`skill` 工具在、但 `baihua-coding` 与两个探针都报
> unknown），组合与任何内置 preset 都不一致，原因待查；拜师模式因显式挂载不受影响。

- 找不到 preset 时先看合成结果：`dsh --profile web --dump-config | Select-String preset-`
  （行上方会标注来自哪一层，如 `# == baihua-dsh-plugin`）；界面里的列表走 RPC（不在 HTML 里），
  改完 patch 或 bundle 需重启 DSH。
- **preset 挂载失败 = 界面里直接看不见**（不是显示成坏的）：客户端
  `@deepseek-ai/dsh-client-ui-agent-preset` 里是 `presets.filter((p) => p.broken === void 0)`，
  broken 项只出现在 设置 → Agent 预设 的红字里。典型成因：**行 config 的必填字段漏写**
  （实例：`@deepseek-ai/dsh-tool-fs-search` 的 `sampleOverCapGlobResults` 必填无默认 →
  整条「百花拜师」broken、picker 里消失）。自检：在 `baihua-dsh-plugin` 里跑
  `node scripts/preset-roster.mjs [profile]` —— 进程内 boot（随机端口，不打断在跑的实例）后
  直接读注册表，打印每个 preset 的 broken 原因，有 broken 时非 0 退出（可进 CI）。

## 3. 插件配置（~/.dsh/profiles/web/cordis.patch.yml）

```yaml
- id: dsh-baihua-bridge
  name: baihua-dsh-plugin
  config:
    token: '<共享密钥>'                                    # 必须（对外暴露时；与百花 DshApi__Token 同值）
    lanListen: '0.0.0.0:3081'                             # 局域网桥（仅 /dsh-bridge/*）
    bhCommand: '/home/lumin/src/mdyj/baihua/tools/bh/bh.sh'  # 运维 CLI 入口（Linux/k3s；Windows 侧为 ~/.local/bin/bh.cmd）
    drawGatewayUrl: 'http://127.0.0.1:8788'               # 绘图网关（/mg/pool/v1/draw/*，可跨机）
    drawToken: '<BAIHUA_AI_EXTERNAL_TOKEN>'               # 网关鉴权（本机已启用时必填）

- id: dsh-baihua-local-ai
  name: baihua-local-ai-dsh-plugin
  config:
    token: '<共享密钥>'
    poolUrl: 'http://127.0.0.1/mg/pool/v1'                # 算力池网关（全网路由+failover；宿主插件访问本机算力池用 127.0.0.1，跨机才填对方局域网 IP）
    # poolToken: '...'                                    # 网关配置了 BAIHUA_AI_EXTERNAL_TOKEN 时填写
```

> `baihua-dsh-plugin` 不再消费 `vaultUrl` / `familyUrl` / `comfyUrl`：知识库/家庭数据
> 由 `Baihua.Server` 内置 `/mcp` 端点提供（工具名 `mcp__baihua__*`），绘图统一经 `drawGatewayUrl` 网关。
> 插件行由各包 `dsh.bundle` 自动插入（`dsh plugin add` 后挂入 profile 组合层），
> 用户级补丁里**不要重复 `insert` 同名行**，只按 id 覆盖 `config` 即可。
> 本机原生部署直接用 `http://127.0.0.1:8788`（离线/本机场景）；跨机填对方的 `http://<ip>:8788` 或 nginx `http://<ip>`。

## 4. 百花 Web 对接

Linux 原生部署写 `~/.baihua/config/server.env`（后端）与 `~/.baihua/config/webui.env`（WebUI）：

```ini
DshApi__BaseUrl=http://192.168.3.13:3081   # 宿主机 lanListen 地址
DshApi__Token=<与插件相同的 token>
```

改后 `bh restart`（或只重启 webui：`bh restart webui`）。`/dsh` 页显示"DSH 在线"即通。

## 5. 桥接接口一览（/dsh-bridge/*，除 /status 外均需 token）

| 端点 | 说明 |
|---|---|
| `GET /status` | 健康检查（不鉴权） |
| `GET /sessions` · `POST /chat` · `GET /sessions/{id}/history` · `WS /stream` | agent 会话驱动（历史桥接接口；百花 /dsh 页已改为内嵌 DSH 官方 Web UI） |
| `GET /baihua/open-url` | 「打开百花」入口：申请 cli-token 并返回自动登录首页 URL（仅 127.0.0.1、免鉴权，供 DSH 设置页卡片调用） |
| `GET /bh/status` · `POST /bh/action` · `GET /bh/ops[/{id}]` · `GET /bh/logs` | 百花服务运维（启停/编译/更新/日志） |
| `GET /bh/status-ui` | **只读状态**（仅 127.0.0.1、免鉴权，供 DSH 设置页卡片拉取；LAN 不暴露） |
| DSH 工具 | `bh_*`（运维，含 `bh_build_restart` 编译并重启）、`baihua_draw` / `baihua_draw_video`（绘图）；**数据工具不再由本插件注册**，统一走 `mcp__baihua__*`（见 6.5） |

## 6. 运维界面

百花 → DSH 智能体（`/dsh`）→ 右上「🧰 运维」：服务状态表 + 启停/重启/编译并重启/编译/更新/部署/日志（打开后每 10s 自动刷新）。
底层是 `bh status --json` / `bh start|stop|restart <svc>`（Linux 实现见 `tools/bh/linux/native/bh.sh`，
macOS 实现见 `tools/bh/mac/native/bh.sh`；两者 `status --json` 字段一致，插件不需要按平台分支）。
macOS 上 GUI/DSH 进程不读 `~/.zprofile`，`bh` 的定位靠 `bh install` 写入的 `~/.baihua/config/repo`
（定位器优先读它，其次才是候选路径）——详见 `docs/MACOS_NATIVE.md` 的「GUI / DSH 下的定位」。

**DSH 设置页卡片**：DSH Web UI → 设置 → 插件 →「百花服务状态」卡片，只读展示百花各服务状态并自动刷新（`baihua-dsh-plugin` 的浏览器侧客户端模块，数据源 `/dsh-bridge/bh/status-ui`）。

### macOS（DSH 桌面版）的安装要点

Windows 上用 `bh`/`pwsh` 的那一套在 macOS 上要换几个地方，其余（bundle 层、`/dsh-bridge/*` 接口、卡片）一致。
2026-12-04 在 macOS 27.2.1 / arm64 + DSH 0.2.2-rc.5 桌面版实测（`baihua-dsh-plugin` 与 `hysteria-dsh-plugin` 都走过一遍）。

先记住桌面版的四条事实（后面所有坑都源于它们）：

| 事实 | 后果 |
|---|---|
| 没有全局 `dsh`，只有 `/Applications/DeepSeek Harness.app/Contents/Resources/runtime/cli/bin/dsh` | 所有命令写全路径 |
| profile 名是 `desktop`（不是 `web`） | `dsh plugin --profile desktop …` |
| `desktop` profile 由 Electron 独占（`dsh --profile desktop web` 会报 managed exclusively by the Electron application） | 想离线验证插件加载只能另建临时 profile |
| **GUI 进程不读 `~/.zprofile`**，PATH/环境变量都不是登录 shell 那份 | 插件配置必须写绝对路径（`bhCommand`、`hysteriaBin`），或 `launchctl setenv` 把变量投给 GUI 会话（登出失效） |

```bash
# 0) 仓库放在 ~/Developer/<repo>（本机约定；插件定位器也认 ~/src/...）
git clone --depth 1 https://github.com/luminsw/baihua-dsh-plugin.git ~/Developer/baihua-dsh-plugin

# 1) 桌面版没有全局 dsh 命令，用应用自带的 CLI；profile 名是 desktop（不是 web）
DSH="/Applications/DeepSeek Harness.app/Contents/Resources/runtime/cli/bin/dsh"
"$DSH" plugin --profile desktop add link:$HOME/Developer/baihua-dsh-plugin
#    —— 会自动写入 package.json 的 dependencies 与 dsh.profile.bundles

# 2) ⚠️ 最容易漏的一步：link: 安装不会装插件自己的 dependencies，必须在插件仓库里装一次
#    （宿主包 @deepseek-ai/dsh-* 由 DSH 提供，不用装；auto-install-peers=false 同理）
#    漏了的表现：插件加载失败、路由 404、DSH 日志出现
#    "failed to import: Cannot find package 'ws'" / "'@deepseek-ai/schemastery'"
cd ~/Developer/baihua-dsh-plugin
NODE="/Applications/DeepSeek Harness.app/Contents/Resources/runtime/bin/node"
PNPM="/Applications/DeepSeek Harness.app/Contents/Resources/runtime/primary-runtime/dependencies/pnpm/bin/pnpm.mjs"
export DSH_DESKTOP_NODE_EXECUTABLE="/Applications/DeepSeek Harness.app/Contents/MacOS/DeepSeek Harness"
"$NODE" "$PNPM" install --config.auto-install-peers=false   # 装 ws / @deepseek-ai/schemastery
```

3) 在 `~/.dsh/profiles/desktop/cordis.patch.yml` 末尾按 id 覆盖配置——**GUI 进程不读
`~/.zprofile`，`bh` 不在它的 PATH 里，必须写绝对路径**（`bh install` 装的是 `~/.local/bin/bh`）：

```yaml
- id: dsh-baihua-bridge
  config:
    bhCommand: /Users/<user>/.local/bin/bh
    gitRepo: /Users/<user>/Developer/baihua
```

4) 验证（桌面版 webServer 端口见 DSH 日志里的 `127.0.0.1:<port>`）：

```bash
curl -s http://127.0.0.1:<port>/dsh-bridge/status          # {"service":"dsh-baihua-bridge","ok":true,...}
curl -s http://127.0.0.1:<port>/dsh-bridge/bh/status-ui    # 卡片数据源：summary.ready 2/2、services[].health
```
agent 侧直接调用 `bh_status` / `bh_logs` 应返回 launchd 形态的 `cell: native` 状态。

注意：

- 桌面版的 `desktop` profile 由 Electron 独占，`dsh --profile desktop web` 会报
  `profile "desktop" is managed exclusively by the Electron application`；要离线验证插件加载，
  另建一个 profile（`dsh plugin --profile baihua-test add link:...`，bundles 里补
  `@deepseek-ai/dsh-web-app`）再 `dsh --profile baihua-test --no-open --port 4399`。
- **加载时机**（别信热加载，按改动类型分）：

  | 改动 | 生效方式 |
  |---|---|
  | 插件客户端代码 `client.js` | 刷新页面 |
  | 插件宿主代码 `src/*.js` | 重启 DSH（或删掉再重装触发重载） |
  | `package.json` 依赖、`dsh.profile.bundles`、`cordis.patch.yml` 的 config | **必须重启 DSH** |

  实测（hysteria 插件）：装好 + 配好之后 `/dsh-bridge/proxy/status-ui` 一直 404，重启应用后才 200；
  期间"改了 bundle 应该会自动重载"的判断是错的。
- **重启 DSH 只能由用户手动做**：⌘Q 再打开。**不要在 agent 会话里重启**：
  - 会话进程是桌面应用的子进程，quit/kill 应用 = 当场杀掉本回合，答案会丢；
  - 也不要图省事用 `launchctl submit -l <label> -- /bin/sh /tmp/restart.sh`：submit 的任务在脚本退出后
    会被 launchd **再拉起**，"退出 → 重开"于是变成死循环（2026-12-04 实际踩到：每 ~48 秒重启一次、
    连跑 7 轮，日志写满 `/tmp/dsh-restart.log`；收场靠 `launchctl remove <label>`）。
  - 确实需要自动化时：用 `at` 或"只跑一次"的锁文件 + 开头检查，并在脚本末尾自删标签。
- 三个随包 preset 里，拜师的 `customSkillDirs` 与「拜师契约」路径、股票模式的 `hithink-finance`
  CLI 预期，都写的是本机（Windows）路径/命令。macOS 上按需改成对应路径
  （`~/Developer/baihua/.dsh/skills`、`~/.dsh/baishi/BAISHI_MASTER.md`、CLI 安装路径），
  或不用这些 preset；其余功能（桥接接口、状态卡片、bh 工具）不受影响。

### hysteria-dsh-plugin（本机 Hysteria 2 代理）

macOS 上这套是给开发任务兜底用的：断网、`git push`/`npm install` 卡住时，先 `proxy_status` 再 `proxy_start`。
安装流程与 baihua 插件相同，另有三个 macOS 细节。

```bash
brew install hysteria                        # 2.14.0 有 arm64 bottle，几分钟装完
hysteria version                             # → ~/homebrew/bin/hysteria

git clone --depth 1 https://github.com/luminsw/hysteria-dsh-plugin.git ~/Developer/hysteria-dsh-plugin
"$DSH" plugin --profile desktop add link:$HOME/Developer/hysteria-dsh-plugin
( cd ~/Developer/hysteria-dsh-plugin && "$NODE" "$PNPM" install --config.auto-install-peers=false )
```

配置（`~/.dsh/profiles/desktop/cordis.patch.yml`，按 id 覆盖）：

```yaml
- id: dsh-hysteria-proxy
  config:
    hysteriaBin: /Users/<user>/homebrew/bin/hysteria   # GUI 的 PATH 里没有 homebrew bin
    # serverEnv: HYSTERIA_SERVER           # 默认值：从 GUI 进程环境读
    # serverAuthEnv: HYSTERIA_SERVER_AUTH  # 默认值
```

- 服务器/密码两种给法：写进 `~/.zprofile` **只对终端生效**；要让 GUI 里的 DSH 读到，要么
  `launchctl setenv HYSTERIA_SERVER …` 后重启应用（登出即失效），要么在配置里直接写
  `server` / `serverAuth`（文件 0600）。
- 首次 `proxy_start` 会按 server/auth 生成 `~/.hysteria/config.yaml`（0600），之后以它为准 ——
  所以**config.yaml 放好之后就不再依赖环境变量**，省掉 launchctl 那一套。
- 验证：`curl -s http://127.0.0.1:<DSH端口>/dsh-bridge/proxy/status-ui` 应看到
  `ports {http,socks,auth} 全 true`、`connected:true`，且 `proxyEgressIp` 与直连 `egressIp` 不同；
  `curl -x http://127.0.0.1:7890 https://www.gstatic.com/generate_204` 返回 204。
- **macOS 端口检测补丁（已推上游 `ed2f04a`，2026-12-04）**：插件原实现用 `ss` / `/proc/net/tcp`
  判断端口，macOS 两者都没有 → 状态卡片永远报"端口未监听"，连通性检测还会跳过 7891。已在
  `src/proxy.js` 的 `portListening()` 补 `lsof -nP -iTCP:<port> -sTCP:LISTEN` 分支。
  现在重新 clone 的版本自带；更早拉下的 checkout 需要 `git pull`，否则会回到"进程在跑但状态全 false"。
- 可选：未装 `aliyun` CLI 时 `proxy_fix_aliyun` 不可用（出口 IP 变化被安全组拦的场景），
  需要时 `brew install aliyun-cli` + `aliyun configure`。

## 6.5 百花能力 MCP server（标准对外通道，内置 /mcp 端点）

百花在 `Baihua.Server`（单一后端进程，8788）内置了标准 MCP server（`ModelContextProtocol.AspNetCore` 2.2.0，
streamable-http，`/mcp` 端点），把只读能力暴露给**任意** MCP 客户端（DSH / Claude Desktop /
Cursor 等）。实现见 `services/Baihua.Modules.Family/Services/Mcp/BaihuaMcpTools.cs`，注册见
`services/Baihua.Server/Program.cs` 的 `AddMcpServer().WithHttpTransport(Stateless).WithTools<...>()`
与 `app.MapMcp("/mcp")`。

- 工具（DSH 侧 `mcp__baihua__*` 前缀，与原独立 MCP server 名称一致无缝切换）：
  `baihua_vault_search` / `baihua_vault_list` / `baihua_vault_read_note` / `baihua_budget_summary` / `baihua_tasks_list`
  家庭记账（写入口仅记一笔，删除/修改仍在 WebUI）：
  `baihua_budget_summary`（可按年月）/ `baihua_budget_list_transactions`（年月筛选 + limit）/ `baihua_budget_add_transaction`（记一笔收入/支出）
- 公司记账（一人公司，独立于家庭记账，见 `docs/COMPANY_ACCOUNTING.md` §7.9）：
  `baihua_company_summary` / `baihua_company_list_transactions` / `baihua_company_add_transaction`（记一笔收入/支出） /
  `baihua_company_invoices` / `baihua_company_tax_estimate`；
  电子发票：`baihua_company_invoice_attachment`（读取/保存原件）、`baihua_company_upload_invoice_attachment` /
  `baihua_company_delete_invoice_attachment`（默认 dryRun，`confirm=true` 才写）、`baihua_company_invoice_transaction_suggestions` /
  `baihua_company_convert_invoice_to_transaction`（默认 dryRun，`confirm=true` 才建流水）、`baihua_company_recognize_invoice`（只读识别）
  （实现见 `services/Baihua.Modules.Family/Services/Mcp/BaihuaCompanyTools.cs`）；新增/编辑/作废发票、删除流水/发票、改税务参数仍在 WebUI
- 调用路径：`vault_list` / `budget_*` / `tasks_list` 直接调 `Baihua.Core` 服务层（零 HTTP 跳，强类型契约）；
  `vault_search` / `vault_read_note` 走 `Baihua.Core.Modules.IVaultQueryService`（知识库模块实现）
  ——**合并后是同进程直调，不再有 k8s 跨 pod HTTP**；检索逻辑（语义 / FTS5 / 文件扫描）与
  WebUI、移动端共用同一实现，单一来源。
- 鉴权：复用 `DshController` 模式——回环 + `BAIHUA_ADMIN_ALLOWED_NETS` 免鉴权；
  否则要求 `BAIHUA_AI_EXTERNAL_TOKEN`（Bearer / X-Server-Token / ?token=）
- 会话模式：`Stateless`（工具无状态，无需 session 亲和性，水平扩展友好）

DSH 接入（profile patch，需先 `dsh plugin --profile web add @deepseek-ai/dsh-mcp-client`）：

```yaml
- insert:                      # 新建行必须用 insert 包裹（裸 - id: 只能覆盖已有行）
    - id: mcp-baihua
      name: '@deepseek-ai/dsh-mcp-client'
      config:
        serverName: baihua
        transport: streamable-http
        url: 'http://<server-clusterip>:8788/mcp'
        # headers:                # 远端部署启用 BAIHUA_AI_EXTERNAL_TOKEN 时填写
        #   Authorization: 'Bearer <token>'
```

DSH 里工具名带 `mcp__baihua__` 前缀（如 `mcp__baihua__baihua_vault_search`）。
其他 MCP 客户端（Claude Desktop / Cursor 等）以 streamable-http 方式指向
`http://<baihua-host>/mcp` 即可。

## 7. 已下线页面

AI 对话（/messages）、编程 Agent（/code-agent）、图片识别（/image-recognition）、AI 绘图（/ai-drawing）
——菜单隐藏后，其 Web 页面、API 客户端方法、后端控制器/服务与相关 DTO 已作为死代码整体删除
（AI 对话的 `/api/ai/chat/*` 后端保留：移动端花记客户端仍经 `Baihua.Server` 的移动端签名 +
设备授权中间件使用。另：单进程后助手域路由已由 `api/AI/*` 改名为 `api/assistant/*`，
`api/ai/chat/*` 属 AI 模块、路径不变）。
AI 实验室场景首页改指 `/dsh`。

## 8. 插件更新后的重启

三个自研插件经 `dsh plugin --profile web add github:luminsw/<repo>` 安装（bundle 挂层，
`dsh plugin --profile web list` 可管理）。**改插件源码 → push 到 GitHub → 重装**，
或对本地 `file:`/`link:` 安装直接重启 DSH 即生效：

```bash
pkill -f "dsh web"; npx @deepseek-ai/dsh web
# Windows 也可用 DSH 工具 bh_dsh_restart（计划任务方式重启，约 10-30 秒恢复）
```

> 注意：当前 DSH 由本机手动启动（不常驻）。重启会重新加载插件源码与 profile patch
> （含 mcp-baihua 等 insert 行）。

## 9. 安全基线

- **桥接共享密钥**：`baihua-dsh-plugin` 的 `token` 必须与百花 `DshApi__Token` 同值；
  启用后除 `/status` 外所有 `/dsh-bridge/*` 接口要求 Bearer/`?token=`，WebSocket 升级要求 `?token=`。
- **高危运维工具审批门**：`bh_start/stop/restart`、`bh_build*`、`bh_update`、
  `bh_git_commit_push`、`bh_dsh_restart`、`bh_bootstrap` 挂 `tools/pre-execute` 审批门；
  默认权限预设为 `workspace-write`（沙箱限定工作区 + 审批 ask），需要全量权限时按会话
  临时切换 `danger-full-access`。

### 密钥管理（token 不落 git）

真实 token（桥接共享密钥、绘图网关 `drawToken`/`BAIHUA_AI_EXTERNAL_TOKEN`）存放位置：

| 位置 | 说明 |
|---|---|
| `~/.dsh/cordis.patch.yml` | DSH 侧插件 config（桥接 token / drawToken），用户目录、非 git 仓库 |
| `services/Baihua.Web/appsettings.json`（本地工作区） | `DshApi__Token` 本地值；该文件带 **skip-worktree** 标记，本地改动不进入 git（git 内版本恒为 `""`） |
| `~/.baihua/config/webui.env` | Linux 原生部署的 WebUI 环境变量（systemd EnvironmentFile） |
| `~/.baihua/config/server.env` → `BAIHUA_AI_EXTERNAL_TOKEN` | **跨机**算力池/绘图/AI shim 鉴权；设置后跨机需 token，本机/管理网段（loopback + `BAIHUA_ADMIN_ALLOWED_NETS`）免鉴权；算力池/shim 留空=局域网信任，`/api/dsh/*` 留空则非本机 fail-closed。由 systemd `EnvironmentFile` 注入 |

> 本机 DSH 零配置：三个插件 apply/启动时调用 `/api/dsh/config` 自举拓扑（本机免鉴权），`/api/dsh/pool`
> 返回 peer 能力目录，`baihua_draw(target=节点名)` 即可跨机按名调用。若要启用「跨机需 token」，在
> `~/.baihua/config/server.env` 填 `BAIHUA_AI_EXTERNAL_TOKEN` 并 `bh restart`；DSH 侧会自动从 `/api/dsh/config`
> 拿到该 token（`drawToken`/`poolToken`）使用，本机仍免鉴权。

防泄密机制：

1. **skip-worktree**：`git ls-files -v services/Baihua.Web/appsettings.json` 显示小写标记即生效；
   改本地 token 后 `git status` 不会出现该文件。
2. **pre-commit 钩子**（`scripts/git-hooks/pre-commit`，本地已安装到 `.git/hooks/`）：
   扫描已暂存内容，命中 `scripts/git-hooks/secrets-local`（gitignored 本地清单）中的已知 token，
   或 64+ 位连续十六进制（长密钥形态）时阻止提交。新机器接入后执行
   `cp scripts/git-hooks/pre-commit .git/hooks/pre-commit` 安装。
3. **CI 语法/冒烟**：DSH 插件与 MCP 仓库的 GitHub Actions 在 PR 上跑 `node --check` 与
   `node --test`（见各仓库 `.github/workflows/ci.yml`）。

轮换：改 `BAIHUA_AI_EXTERNAL_TOKEN`（后端）→ 同步 `~/.dsh/cordis.patch.yml` 的
`drawToken` → 同步 `DshApi__Token`/桥接 `token` → 重启 server 与 DSH。

百花侧改动（Web 页面/后端）走 `bh build <svc> && bh restart <svc>`（或 /dsh 页「🧰 运维」）。
