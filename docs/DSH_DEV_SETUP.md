# DSH 开发环境配置（新机器 / 新开发者建议清单)

> **定位**：本文回答"换一台机器（或新同事）要把 DSH + 百花插件生态跑起来，需要装哪些插件、配哪些东西"。
> 插件生态的功能与架构总览见 [DSH_INTEGRATION.md](DSH_INTEGRATION.md)；本文只讲**安装、平台限制与配置**。
> 清单实测于 2026-12-13：Windows 11 主力机同日升到 `0.3.0-rc.1`，**desktop profile 7 个插件全部 `active`**（§3.3）；
> macOS 桌面版复核（DSH `0.3.0-rc.1`，**desktop profile** 装 `baihua-dsh-plugin` + `hysteria-dsh-plugin`
> + `@luminsw/icon-standard` + `baihua-local-ai-dsh-plugin`（MLX），见 §3.2）。0.3 的版本门、路由鉴权与
> 「bundle 行加载哪份包」差异见 §2.1、§2.3、§5 第 3/9/10 条。路径按你的用户目录替换。

## 1. 当前装了哪些插件

DSH 装在 `~/.dsh/`，插件挂在哪个 profile **取决于你用哪个入口**，别改错层：

| 入口 | profile 目录 |
|---|---|
| DSH 桌面版（Windows / macOS） | `~/.dsh/profiles/desktop/` |
| `npx @deepseek-ai/dsh web` | `~/.dsh/profiles/web/` |
| headless / SDK | `~/.dsh/profiles/headless/`（保持干净） |

2026-12-13 实测（Windows 主力机，DSH `0.3.0-rc.1`）：desktop 与 web 两个 profile 都是
**7 个插件各选一个 bundle**（不是聚合包，原因见 §2.3 与 §5 第 10 条），另加 3 个 agent preset、
5 个 MCP 服务；desktop 的 7 行在 `plugin_manager list_plugins` 里全部 `enabled: true, fiberPhase: active`。

> **聚合 bundle**：`@luminsw/dsh-plugins`（本机 checkout 在 `~/src/dsh-plugins`，仓库 [luminsw/dsh-plugins](https://github.com/luminsw/dsh-plugins)）。
> 它自身没有插件代码，只有一条 patch + 依赖声明，把下面 7 个插件一次插进 profile；行 id 与单插件安装时一致，
> 所以**同一个 id 不能插两次**（见 §5 第 1 条）。

| 包名 | 版本 | 支持平台 | 作用（注册的 DSH 工具 / 端点） | 外部依赖 | 配置行 id |
|---|---|---|---|---|---|
| `baihua-dsh-plugin` | 0.1.0 | Windows / Linux / macOS | 百花桥 `/dsh-bridge/*`（agent 会话 HTTP+WS）、`bh_*` 运维、`baihua_draw*` 绘图、`baihua_medical_*` 病历、设置页「百花服务状态」卡片 | 百花服务（8788/5177）；`bh` CLI；`git` | `dsh-baihua-bridge` |
| `baihua-local-ai-dsh-plugin` | 0.2.0 | Windows / Linux / macOS | `baihua-local` LLM provider 路由 + `local_ai_small_task` 小任务工具 + `/dsh-local-ai/status` | **macOS：MLX `:8010/v1`**（自动探测）；Windows/Linux：OVMS `:8000` 或百花 AI shim | `dsh-baihua-local-ai` |
| `hysteria-dsh-plugin` | 0.1.0 | Windows / Linux / macOS | `proxy_status/start/stop/restart/check/diag/retry/fix_aliyun` + 卡片（`/dsh-bridge/proxy/status-ui`） | `hysteria` 二进制、`curl`、`config.yaml`（或配 `server`/`serverAuth`） | `dsh-hysteria-proxy` |
| `openvino-dsh-plugin` | 0.2.0 | Windows / Linux（Intel GPU/CPU；macOS 仅诊断） | `openvino_env_diag` / `openvino_models_scan` / `openvino_status` / `openvino_bench` / `openvino_convert` | OpenVINO python 或 OVMS（状态类工具不依赖 python） | `dsh-openvino` |
| `dsh-dev-workbench` | 0.1.0 | **仅 Windows** | `dev_build` / `dev_build_status` / `dev_test` / `dev_install` / `dev_verify` / `dev_devices` / `dev_connect_adb` / `dev_logcat` + 卡片 | .NET SDK、Android Studio（JDK21）、DevEco Studio、`adb`、`hdc` | `dsh-dev-workbench` |
| `win-shell-dsh-plugin` | 0.1.0 | **仅 Windows** | `win_probe` / `win_run` / `win_elevate` | PowerShell 5.1 或 `pwsh` 7；UAC（提权时） | `dsh-win-shell` |
| `@luminsw/icon-standard` | 1.0.0 | Windows / Linux / macOS | `icon_blueprint` / `icon_render` / `icon_audit`（三端图标标准与逐像素审校） | Chrome 或 Edge（非 Windows 用 `CHROME` 环境变量指定可执行文件） | `icon-standard` |

仓库对应（org `luminsw`）：`dsh-plugins`（聚合，main）、`baihua-dsh-plugin`（master）、
`baihua-local-ai-dsh-plugin`（master）、`hysteria-dsh-plugin`（master）、`openvino-dsh-plugin`（main）、
`dsh-dev-workbench`（main）、`win-shell-dsh-plugin`（main）、`qihuang-icon-standard`（main）。

### 1.1 平台限定：非 Windows 机器不要装

| 插件 | 为什么限定 | 在 macOS / Linux 上装了会怎样 |
|---|---|---|
| `win-shell-dsh-plugin` | 三个工具全部建立在 Windows 上：`win_probe` 探 `pwsh`/`powershell`/`cmd`/`wsl` 与代码页；`win_run` 用 `-EncodedCommand`（base64 of UTF-16LE）；`win_elevate` 走 `Start-Process -Verb RunAs` 弹 UAC + Transcript | 插件能加载、工具也会出现在工具列表里（**不会报安装错误**），但一调用就失败：找不到 `pwsh`/`cmd`，或编码检测逻辑对 POSIX shell 无意义。最容易被误判成"DSH 坏了" |
| `dsh-dev-workbench` | 命令与默认路径写死 Windows 形态：`gradlew.bat`、`hvigorw.bat`、`C:\Program Files\Android\Android Studio\jbr`、`C:\Program Files\Huawei\DevEco Studio`、`hdc.exe`、`scripts\verify-local.ps1`；`.cmd/.bat` 还要经 `cmd.exe /d /c` 包一层 | `kotlin` / `arkts` 两路必失败（`.bat` 不存在），只剩 `dotnet build/test` 那一路勉强可用。想真用需要改源码补 POSIX 分支 |

**结论**：非 Windows 机器装聚合包时，这两个插件会被一起带进来。要么别装聚合包、按 §2.4 逐个挑；
要么装完把这两行关掉（`set_plugin` / `set_bundle`，或插件页里关）。

其余 5 个插件的代码本身跨平台（`baihua-dsh-plugin` 的 `bh` 调用在 win32 走 `.ps1`、其它走 `.sh`；
`hysteria-dsh-plugin` 为 POSIX 准备了 `pgrep/ss/ps/kill`，Windows 用 pid 文件 + `tasklist`/`netstat`/`taskkill`），
限制来自**外部能力**而不是插件本身，见下一节。

### 1.2 需要外部能力：插件装好 ≠ 能力可用

| 插件 | 缺能力时的表现 | 处理 |
|---|---|---|
| `baihua-dsh-plugin` | `/dsh-bridge/status` 仍返回 200（DSH 侧是活的），但 `baihua_draw*` / `baihua_medical_*` 连不上百花；`bh_*` 报 `bh` 不存在或执行失败 | 装百花服务并确认 `bh status` 正常；纯 DSH 机器可只留桥、把 `drawGatewayUrl`/`drawToken` 留空 |
| `baihua-local-ai-dsh-plugin` | `local_ai_small_task` 明确报错（不是静默降级），主 agent 回退远程模型；`/dsh-local-ai/status` 模型列表为空 | macOS：`bh mlx start`（默认 `:8010/v1`，插件自动探测）；Windows/Linux：起 OVMS `:8000`；没有本机模型的机器可以不装 |
| `hysteria-dsh-plugin` | 默认 `autoStart` 会在 DSH 启动时尝试拉起代理，缺 `hysteria` 二进制时 spawn `ENOENT` 刷日志；**路径写错**也是这个症状（`auth-proxy ✅` 但 `hysteria ❌`、7890/1080 没监听） | 没装代理的机器：整段删掉该插件的 config（§2.6），或 `autoStart: false`，或干脆不装；装了先 `which hysteria`，把 `hysteriaBin` 写成它的绝对路径（macOS Homebrew 是 `/opt/homebrew/bin/hysteria`） |
| `openvino-dsh-plugin` | `openvino_env_diag` 报"未安装 bindings / OVMS 未运行"；`openvino_status` 仍能扫模型目录并报"已下载未注册"；`openvino_bench`/`openvino_convert --dryRun=false` 需要 python + optimum | 状态类工具零配置可用；要推理/转换再装 OpenVINO 运行时（建议独立 venv，用 `config.pythonCmd` 指过去，别污染 OVMS 自带解释器） |
| `@luminsw/icon-standard` | `icon_render` 报"没有找到 Chrome/Edge" | 装一个支持 `--headless=new --screenshot` 的浏览器，或设 `CHROME=<可执行文件绝对路径>`；**macOS 不会自动探测** `/Applications/Google Chrome.app`，要显式传 `icon_render.browser` 或设 `CHROME`；`icon_blueprint`/`icon_audit` 不依赖浏览器 |

### 1.3 随包分发的 agent preset（不是插件代码）

`baihua-dsh-plugin` 的 `presets/` 下发三个 `@deepseek-ai/dsh-agent-preset` 行，聚合包按 package 相对路径读了逐字副本：

| preset id | 显示名 | 依赖 |
|---|---|---|
| `baihua-tcm` | 百花中医（逐步四诊问诊） | 无（`baihua_medical_*` 工具更顺，但缺了也能问诊） |
| `baihua-baishi` | 百花拜师（师父带长期练习） | 无 |
| `baihua-stock` | 百花股票（纪律化 A 股投研） | `hithink-finance` CLI（`npm i -g @hithink-tech/hithink-finance-cli`）+ 百花 MCP 的 `baihua_stock_*` 工具；缺任一者 persona 会降级（明说没有真实持仓 / 改用 web 检索），不报错 |

### 1.4 MCP 服务（`@deepseek-ai/dsh-mcp-client` 行，非自研插件，但同属这套环境）

| 行 id | serverName | 接入方式 | 依赖 |
|---|---|---|---|
| `mcp-baihua` | `baihua` | streamable-http `http://127.0.0.1/mcp`（百花统一入口 `:80`） | 在跑 `Baihua.Server` |
| `mcp-harmonyos-knowledge` | `harmonyos_developer_knowledge` | streamable-http（华为云） | 外网 |
| `mcp-microsoft-learn` | `microsoft_learn` | streamable-http（learn.microsoft.com） | 外网 |
| `mcp-android-docs` | `android_docs` | stdio `node <npm 全局前缀>/node_modules/android-docs-mcp/dist/index.js` | `npm i -g android-docs-mcp` |
| `mcp-gitnexus` | `gitnexus` | stdio `node <npm 全局前缀>/node_modules/gitnexus/dist/cli/index.js mcp` | `npm i -g gitnexus` |

## 2. 安装步骤

### 2.1 前置

- **Node.js ≥ 22.19**（或 ≥ 24）
- **pnpm ≥ 10**（`dsh plugin` 用它装包；从 git 装包时首次需要授权 build 脚本，见 §2.2）
- **DSH 0.2.2-rc.5 ~ 0.3.x**：插件现在声明 `engines.dsh: ">=0.2.2-rc.5 <0.3.0 || ^0.3.0-rc.1"`
  （存在 `engines.dsh` 时**只有它**参与版本裁决，`peerDependencies` 不再拦；以前写的是 `^0.2.0-rc.2`，
  0.3 一升就被拒）。DSH 换大版本只改这一处；0.2 → 0.3 还有路由鉴权差异，见 §5 第 9 条。
- `git`（clone 插件仓库 / `bh_*` 的提交推送）
- Windows 另建议：`pwsh` 7（插件与脚本都按 UTF-8 设计的；`powershell` 5.1 需要 BOM）

### 2.2 路径 A：一条命令装齐（不需要 clone，适合"只是要用"的机器）

在 DSH 会话里：

```
plugin_manager { action: "install_bundle", target: "github:luminsw/dsh-plugins" }
```

它会把聚合包和 7 个插件一起装进 profile，把 `@luminsw/dsh-plugins` 写进 `dsh.profile.bundles`，
patch 随之插入 7 行插件 + 3 个 preset。

- pnpm ≥ 10 首次会提示把包键加入该 profile 的 `pnpm-workspace.yaml` `allowBuilds`，授权后重新执行一次 `add`。
- **非 Windows 机器**：这条路会把 `win-shell-dsh-plugin` / `dsh-dev-workbench` 也装上（能加载、不能用），
  想干净就改走 §2.4 挑着装。

### 2.3 路径 B：本机开发（clone + link，主力机推荐）

改插件源码后**重启 DSH 即生效**，无需发布/重装。

1）clone 8 个仓库到固定路径（本机惯例 `~/src/<repo>`；图标库在 `~/game/dsh-plugins/icon-standard`，
路径随意，但下一步 `link:` 要对得上）：

```powershell
git clone https://github.com/luminsw/dsh-plugins.git              ~/src/dsh-plugins
git clone https://github.com/luminsw/baihua-dsh-plugin.git        ~/src/baihua-dsh-plugin
git clone https://github.com/luminsw/baihua-local-ai-dsh-plugin.git ~/src/baihua-local-ai-dsh-plugin
git clone https://github.com/luminsw/hysteria-dsh-plugin.git      ~/src/hysteria-dsh-plugin
git clone https://github.com/luminsw/openvino-dsh-plugin.git      ~/src/openvino-dsh-plugin
git clone https://github.com/luminsw/dsh-dev-workbench.git        ~/src/dsh-dev-workbench
git clone https://github.com/luminsw/win-shell-dsh-plugin.git     ~/src/win-shell-dsh-plugin
git clone https://github.com/luminsw/qihuang-icon-standard.git    ~/game/dsh-plugins/icon-standard
```

2）写 `~/.dsh/profiles/web/package.json`（新机器没有就新建；DSH 生成过骨架则替换 `dependencies`/`bundles`）：

```json
{
  "name": "dsh-profile-web",
  "private": true,
  "dsh": {
    "profile": {
      "bundles": [
        "@deepseek-ai/dsh-base",
        "@deepseek-ai/dsh-web-app",
        "baihua-dsh-plugin",
        "baihua-local-ai-dsh-plugin",
        "hysteria-dsh-plugin",
        "openvino-dsh-plugin",
        "dsh-dev-workbench",
        "win-shell-dsh-plugin",
        "@luminsw/icon-standard"
      ]
    }
  },
  "dependencies": {
    "@luminsw/dsh-plugins": "link:C:/Users/<你>/src/dsh-plugins",
    "@luminsw/icon-standard": "link:C:/Users/<你>/game/dsh-plugins/icon-standard",
    "baihua-dsh-plugin": "link:C:/Users/<你>/src/baihua-dsh-plugin",
    "baihua-local-ai-dsh-plugin": "link:C:/Users/<你>/src/baihua-local-ai-dsh-plugin",
    "dsh-dev-workbench": "link:C:/Users/<你>/src/dsh-dev-workbench",
    "hysteria-dsh-plugin": "link:C:/Users/<你>/src/hysteria-dsh-plugin",
    "openvino-dsh-plugin": "link:C:/Users/<你>/src/openvino-dsh-plugin",
    "win-shell-dsh-plugin": "link:C:/Users/<你>/src/win-shell-dsh-plugin"
  }
}
```

> **本机开发要选「7 个单插件 bundle」，不要选聚合包**（DSH ≥ 0.2.3-alpha.2 起的规则）：
> 聚合包把它那 7 个插件写在 `dependencies` 里，于是**聚合包插入的行加载的是聚合包自己
> `node_modules` 里的 GitHub 副本**，不是 profile 顶层 `link:` 的那份——改了 `~/src/<repo>`
> 却不生效，步骤 5 的 `packageDir` 也会指到 `~/src/dsh-plugins/node_modules/…`。
> 选单插件 bundle 时（它就是那个 `link:` 包本身），行才加载你的工作树，热改成立。
>
> 两者**不能同时选**：行 id 相同，同一 id 插两次会报错（§5 第 1 条）。
> 聚合包留给"不需要改代码"的机器（§2.2）；这里不必把它写进 `bundles`，
> 它仍可作为 `link:` 依赖留在 `dependencies` 里，只是不被选中。

3）在该目录执行 `pnpm install`：`link:` 依赖被解析为 junction，各插件仓库的 `node_modules`
复用 DSH 全局依赖层（`~/.dsh/profiles/node_modules`），版本与单例一致。

4）**逐个插件仓库再跑一次 `pnpm install`**（`link:` 不会替插件装它自己的依赖）。
漏了这步的典型症状：DSH 日志 `failed to import: Cannot find package 'ws'`（`baihua-dsh-plugin` 需要 `ws` 与 `@deepseek-ai/schemastery`）。

5）确认加载的是你改的那一份（而不是 `dsh-plugins/node_modules` 里的 GitHub 副本）：

```
cordis_inspect_query { provider: "Config", method: "listConfigs", input: { name: "baihua-dsh-plugin" } }
# packageDir 应指向你的工作树（…\src\baihua-dsh-plugin），而不是 …\src\dsh-plugins\node_modules\…
```

### 2.4 只装一部分（非 Windows 机器 / 按需）

逐个装需要的插件（每个都是标准 bundle，装完自动挂自己的 patch 层）：

```
plugin_manager { action: "install_bundle", target: "github:luminsw/baihua-dsh-plugin" }
plugin_manager { action: "install_bundle", target: "github:luminsw/hysteria-dsh-plugin" }
plugin_manager { action: "install_bundle", target: "github:luminsw/qihuang-icon-standard" }
```

建议的取舍：

| 场景 | 装 | 不装 |
|---|---|---|
| Windows 主力开发机（本机形态） | 全部 7 个 | — |
| Windows 只做百花前端 / 不写移动端 | 聚合包，关掉 `dsh-dev-workbench` | — |
| macOS / Linux | `baihua-dsh-plugin` + `hysteria-dsh-plugin` + `openvino-dsh-plugin` + `@luminsw/icon-standard` + `baihua-local-ai-dsh-plugin`（macOS 走 MLX） | `win-shell-dsh-plugin`、`dsh-dev-workbench` |
| 没有 Intel 显卡 / 不跑本机模型 | 去掉 `openvino-dsh-plugin`；macOS 有 MLX 时保留 `baihua-local-ai-dsh-plugin` | — |
| 没有代理 | 去掉 `hysteria-dsh-plugin` | — |

> 聚合包与单插件二选一：**必须先停用单插件 bundle，再装聚合包**（行 id 相同）。
> 装好之后想临时关某项，用 `plugin_manager { action: "set_plugin", target: "include:dsh-win-shell", enabled: false }`，
> 或在插件页里关；不必卸载。

### 2.5 （可选）MCP 用到的全局 npm 包

```powershell
npm i -g android-docs-mcp gitnexus          # 安卓文档 / GitNexus 两个 MCP
npm i -g @hithink-tech/hithink-finance-cli  # 百花股票 preset 用
```

### 2.6 两层 cordis.patch.yml（配置核心）

DSH 配置分两层，都是 YAML patch，**同一 id 在两层都 insert 会报
`duplicate loader entry id`——insert 只放一层，另一层只做按 id 的 config 覆盖**：

**用户级 `~/.dsh/cordis.patch.yml`**（对所有 profile 生效）——放与 profile 无关的东西：
通用 MCP（鸿蒙文档 / Microsoft Learn / 安卓文档 / GitNexus）、插件 config 覆盖、HMR watch root。

模板（token 一律占位，见 §4"机器特定项"）：

```yaml
- insert:
    - id: mcp-harmonyos-knowledge
      name: '@deepseek-ai/dsh-mcp-client'
      config: { serverName: harmonyos_developer_knowledge, transport: streamable-http,
                url: https://connect-api.cloud.huawei.com/api/developerknowledge/mcp }
    - id: mcp-microsoft-learn
      name: '@deepseek-ai/dsh-mcp-client'
      config: { serverName: microsoft_learn, transport: streamable-http,
                url: https://learn.microsoft.com/api/mcp }
    - id: mcp-android-docs
      name: '@deepseek-ai/dsh-mcp-client'
      config: { serverName: android_docs, transport: stdio, command: node,
                args: ['<全局 npm 前缀>/node_modules/android-docs-mcp/dist/index.js'] }
    - id: mcp-gitnexus
      name: '@deepseek-ai/dsh-mcp-client'
      config: { serverName: gitnexus, transport: stdio, command: node,
                args: ['<全局 npm 前缀>/node_modules/gitnexus/dist/cli/index.js', 'mcp'],
                env: { GITNEXUS_SEMANTIC_EXACT_SCAN_LIMIT: '50000' } }

# 插件 config 覆盖（只按 id 覆盖，不重复 insert）
- id: dsh-baihua-bridge
  config:
    fallbackModel: 'deepseek-flash'
    token: <与百花 DshApi__Token 同值>
    drawGatewayUrl: 'http://127.0.0.1'      # 百花统一入口（nginx/Traefik :80），不要写 :8788
    comfyModelType: 'z-image-turbo'
    comfyCheckpoint: 'v1-5-pruned-emaonly.safetensors'
    drawToken: <与百花 BAIHUA_AI_EXTERNAL_TOKEN 同值>
- id: dsh-baihua-local-ai
  config:
    mlxUrl: ''                 # macOS 留空=自动探测 127.0.0.1:8010/v1；跨机/自定义端口时填全 URL
    ovmsUrl: ''
    baihuaShimUrl: 'http://127.0.0.1/mg/ai/v1'
    visionUrl: ''
- id: dsh-hysteria-proxy          # 机器上没有 Hysteria 代理就整段删掉（默认路径不对会 ENOENT 刷屏）
  config:
    home: '~/myhysteria'
    hysteriaBin: '~/myhysteria/hysteria-windows-amd64.exe'   # 其它平台换成对应二进制名；macOS Homebrew 是 /opt/homebrew/bin/hysteria（先 which hysteria 确认）
    autoStart: false             # 不想随 DSH 自动拉起就关

- id: hmr                         # 覆盖默认 hmr 的 watch root，指向插件源码目录
  config:
    root:
      - C:/Users/<你>/src/baihua-dsh-plugin
      - C:/Users/<你>/src/baihua-local-ai-dsh-plugin
      - C:/Users/<你>/src/hysteria-dsh-plugin
      - C:/Users/<你>/src/dsh-dev-workbench
      - C:/Users/<你>/src/openvino-dsh-plugin
    ignored: ['**/node_modules', '**/.git/**', '**/.*']
    debounce: 100
```

**profile 级 `~/.dsh/profiles/web/cordis.patch.yml`**——放 web profile 专属的东西：
百花 MCP（只在此层 insert，不要挪到用户层）、UI/默认模型/权限、本地 LLM provider：

```yaml
- insert:
    - id: mcp-baihua
      name: '@deepseek-ai/dsh-mcp-client'
      config:
        serverName: baihua
        transport: streamable-http
        url: 'http://127.0.0.1/mcp'        # 百花统一入口 + /mcp；跨机指向目标机器
- id: agent-default-model
  name: "@deepseek-ai/dsh-agent-default-model"
  config: { provider: deepseek-official, model: deepseek-flash, reasoningEffort: high }
- id: permission
  name: "@deepseek-ai/dsh-permission-presets"
  config:
    presets:
      read-only: { sandbox: read-only, approval: ask }
      workspace-write: { sandbox: workspace-write, approval: ask }
      danger-full-access: { sandbox: danger-full-access, approval: never }
    defaultPreset: danger-full-access
```

### 2.7 启动

```powershell
cd ~/.dsh
npx @deepseek-ai/dsh web        # 首次会引导登录（凭据存 ~/.dsh/.credentials.yaml，勿跨机复制）
```

Windows 本机惯例是 `~/.dsh/start-dsh.cmd`（后台跑并把日志写 `~/.dsh/dsh-web.log`）。

## 3. 装完怎么验证

先看清单：`plugin_manager { action: "list_plugins" }`，7 行应该都是 `enabled: true, fiberPhase: active`
（只装一部分的机器按实际数量看；macOS 桌面版是 4 个插件行 + 3 个 preset 行，见 §3.2）：

`include:dsh-baihua-bridge` / `include:dsh-baihua-local-ai` / `include:dsh-hysteria-proxy` /
`include:dsh-openvino` / `include:dsh-dev-workbench` / `include:icon-standard` / `include:dsh-win-shell`；
另有 `include:preset-baihua-{tcm,baishi,stock}` 三行、`include:mcp-*` 五行。

再逐个插件做最小验证（`<端口>` = 当前 DSH web 的实际端口）：

> **0.3 上先看 401**：DSH 0.3 的 `webServer.register()` / `registerUpgrade()` 不传 `auth` 时默认
> `required`（要浏览器会话），插件路由会被宿主直接回 `401 unauthorized`，`/dsh-bridge/status` 也一样，
> 看起来像"插件没加载"。插件源码已给这些路由显式加 `auth: "anonymous"`（仍只绑回环、插件自己的
> `token` 鉴权不变），见 §5 第 9 条。

| 插件 | 验证动作 | 通过标准 |
|---|---|---|
| `baihua-dsh-plugin` | `curl http://127.0.0.1:<端口>/dsh-bridge/status` | 返回 JSON 且 `service: "dsh-baihua-bridge"`、`ok: true`；配了 `token` 时除 `/status` 外要求 Bearer |
| `baihua-local-ai-dsh-plugin` | `curl http://127.0.0.1:<端口>/dsh-local-ai/status` | `models` 非空（macOS 应出现 source `mlx` 的模型；没有 MLX/OVMS 时为空是预期，说明"能力缺失"不是"插件没装"） |
| `hysteria-dsh-plugin` | agent 调 `proxy_status` | 返回代理运行状态；未装 hysteria 时启动类工具会明确报错，不会假装成功 |
| `openvino-dsh-plugin` | agent 调 `openvino_env_diag` | 返回设备/版本/OVMS 注册模型；缺 OpenVINO 时给出修复建议而非崩溃 |
| `dsh-dev-workbench` | `curl http://127.0.0.1:<端口>/dsh-dev-workbench/status` | 返回设备列表与后台操作；卡片在设置页可见 |
| `win-shell-dsh-plugin` | agent 调 `win_probe { commands: ["git","node"] }` | 返回 `pwsh`/`cmd` 路径与解析结果（**仅 Windows 有意义**） |
| `@luminsw/icon-standard` | agent 调 `icon_blueprint { platform: "web" }` | 返回精确几何数值；`icon_render` 需要 Chrome/Edge |

冒烟脚本（不依赖 DSH 上下文）：

```powershell
node C:\Users\<你>\src\openvino-dsh-plugin\scripts\smoke.mjs
node C:\Users\<你>\src\baihua-local-ai-dsh-plugin\scripts\smoke.mjs
node C:\Users\<你>\src\win-shell-dsh-plugin\selftest.mjs   # 仅 Windows，15 条断言
```

### 3.1 判定"没装好"还是"平台不支持"

| 现象 | 多半是 |
|---|---|
| `list_plugins` 里没有那一行 | 没装 / 没进 `dsh.profile.bundles` / 装了两份同 id 被去重 |
| `list_bundles` 里 `error.code: incompatible-version`、行数为 0 | `engines.dsh`（缺省时看 `peerDependencies`）不接受当前 DSH 版本，改范围，见 §2.1 |
| 行在、`fiberPhase: failed` | 模块导入失败（多半是 `link:` 没跑 `pnpm install`，`Cannot find package '…'`） |
| 行 `active`、HTTP 却回 `401 unauthorized` | DSH 0.3 路由默认 `auth: "required"`，见 §5 第 9 条 |
| 行 `active`、工具调用报"找不到命令/可执行文件" | 外部依赖缺失（`bh`/`hysteria`/`Chrome`/`adb`），不是插件问题 |
| 行 `active`、`win_*` / `dev_*` 在 macOS/Linux 上必失败 | **平台不支持**（§1.1），不是配置问题 |
| 改了源码没生效 | 先 `set_bundle` 关→开强制重载（§5 第 3 条）；仍不行再重启 DSH |

### 3.2 macOS 桌面版（DSH 0.3）验证记录（2026-12-13）

这台 Mac 跑的是 **DSH 桌面版 `0.3.0-rc.1`**，插件挂在 **desktop profile**（`~/.dsh/profiles/desktop`），
不是 §2 示例的 web profile。四个插件以 `link:` 装在该 profile，修完版本门与路由鉴权后实测：

| 检查 | 命令 / 动作 | 结果 |
|---|---|---|
| 版本门 | `plugin_manager { action: "list_plugins" }` | `include:dsh-baihua-bridge`、`include:dsh-baihua-local-ai`、`include:dsh-hysteria-proxy`、`include:icon-standard`、`include:preset-baihua-{tcm,baishi,stock}` 均 `active` |
| 桥接健康 | `curl -s http://127.0.0.1:<端口>/dsh-bridge/status` | `200`，`{"service":"dsh-baihua-bridge","ok":true,…}` |
| 百花卡片 | `curl -s http://127.0.0.1:<端口>/dsh-bridge/bh/status-ui` | `200`，返回服务/数据库状态 |
| 代理卡片 | `curl -s http://127.0.0.1:<端口>/dsh-bridge/proxy/status-ui` | `200`，hysteria + auth-proxy 运行中 |
| 运维工具 | agent 调 `bh_status` | 正常（macOS 走 `bh` 的 `.sh`） |
| 代理工具 | agent 调 `proxy_status` | 正常，HTTP :7890 / SOCKS5 :1080 连通 |
| 图标标准 | `icon_blueprint { platform: "web" }` / `icon_render`（显式传 `browser`） | blueprint 返回精确几何；render 出齐 5 张 PNG（32/180/192/512/maskable-512） |
| 本地 AI（MLX） | `curl /dsh-local-ai/status` + `local_ai_small_task` | models 含 `mlx-community/Qwen3-4B-4bit`（source `mlx`、4B/4bit/32K）；小任务实测 0.25–0.9s、输出 4–20 tok |

三个 preset 对应 `baihua-dsh-plugin` 的 `presets/*.patch.yml`；`stock` 依赖的外部能力
（`hithink-finance` CLI、`baihua_stock_*` 工具）缺失时 persona 会降级说明，不报错，`tcm` / `baishi` 无外部依赖。

`@luminsw/icon-standard` 本机 link 自 `~/Developer/qihuang-icon-standard`（§2.3 的 `~/game/dsh-plugins/icon-standard`
只是惯例路径，按实际 checkout 为准）。本机 `install_bundle github:...` 5 秒超时，改用 SSH clone + 绝对路径安装。

未验证：设置页卡片在界面里的实际渲染、`/dsh-bridge/chat` 拉起 agent 会话的端到端流程。

### 3.3 Windows 桌面版（DSH 0.3，7 个插件）验证记录（2026-12-13）

Windows 主力机同日升到 `0.3.0-rc.1`。升级后插件页出现 5 个「异常」：根因是这些包的
`peerDependencies` 还写 `^0.2.0-rc.2`，被 0.3 的版本门拒了（补 `engines.dsh` 即可）；
补完还要注意"聚合包插入的行加载聚合包自己的副本"（§5 第 10 条），所以 profile 改为选 7 个单插件 bundle。
修复后实测：

| 检查 | 动作 | 结果 |
|---|---|---|
| 版本门 | `plugin_manager { action: "list_bundles" }` | 7 个 bundle `enabled/installed = true`，返回全文 0 处 `incompatible-version` |
| 行状态 | `plugin_manager { action: "list_plugins" }` | 7 行（`dsh-baihua-bridge` / `dsh-baihua-local-ai` / `dsh-hysteria-proxy` / `dsh-openvino` / `dsh-dev-workbench` / `dsh-win-shell` / `icon-standard`）全 `active` |
| preset | 同上 | `preset-baihua-{tcm,baishi,stock}` 仍 `active`（来自 `baihua-dsh-plugin` 自己的 bundle patch） |
| 状态路由 | `curl http://127.0.0.1:<端口>/{dsh-bridge,dsh-local-ai,dsh-openvino,dsh-dev-workbench}/status` | 全部 `200`（`auth: "anonymous"` 生效） |
| 代理卡片 | `curl .../dsh-bridge/proxy/status-ui` | `200`，hysteria + auth-proxy running |
| 工具 | `bh_status` / `proxy_status` / `openvino_status` / `dev_devices` / `win_probe` / `icon_blueprint` / `local_ai_small_task` | 各调一次均正常（本地模型 2.6s 返回摘要） |

未验证：设置页卡片在界面里的渲染（只核了数据源 200）、`icon_render` 出图链路。

## 4. 机器特定项（照抄模板后必改）

| 项 | 哪里 | 怎么取值 |
|---|---|---|
| `dsh-baihua-bridge.token` | 用户层 | 与目标百花服务端 `DshApi__Token` 同值 |
| `dsh-baihua-bridge.drawToken` | 用户层 | 与目标百花 `BAIHUA_AI_EXTERNAL_TOKEN` 同值 |
| `drawGatewayUrl` / `baihuaShimUrl` / `mcp-baihua.url` | 两层 | 指向你实际访问的那台百花：本机 `http://127.0.0.1`，跨机 `http://<百花机器 IP>`；统一入口（nginx/Traefik :80，无端口后缀），**不要写 :8788** |
| 全局 npm 前缀路径（android-docs-mcp / gitnexus） | 用户层 | `npm prefix -g` 的结果；嫌路径麻烦可改用 `npx` 写法 |
| `dsh-hysteria-proxy` 覆盖段 | 用户层 | 没装 Hysteria/aliyun CLI 的机器整段删除；装了的按实际路径覆盖 `home`/`hysteriaBin`（不覆盖默认值会 spawn ENOENT 刷屏） |
| `hmr.config.root` | 用户层 | 全部替换成本机插件源码目录 |
| llm-pi-ai 本地 provider（`:8000/v3`） | profile 层 | 只在本机跑 OVMS/兼容网关时保留，否则删掉 |
| DSH 端口 | 验证命令 | `dsh web` 每次可能用不同端口，以实际启动输出/GUI 地址为准，别照抄 3080 |

**敏感信息边界**：token/密码一律放配置文件并保证该文件不入 git；代理服务器地址、
云平台安全组 ID 等只存于本机配置，**不写入任何公开文档**。

## 5. 实战坑位（照抄前必读）

1. **聚合包与单插件不能同时装**——聚合 patch 沿用了各插件原来的行 id，同一个 id 插两次会报错。
   换装顺序：先 `set_bundle` 停用单插件 bundle，再 `install_bundle` 聚合包。
2. **`link:` 安装不装依赖**——profile 的 `pnpm install` 只建 junction，插件自己的 `ws`/`schemastery`
   要在插件仓库里再跑一次 `pnpm install`，否则 `failed to import: Cannot find package 'ws'`。
   `baihua-local-ai-dsh-plugin` 还要 `@deepseek-ai/dsh-llm`/`dsh-tools`（peer，`pnpm install` 会按当前
   DSH 版本装进插件 `node_modules`；删掉 peer 声明会让 reload 报 `ERR_MODULE_NOT_FOUND`）。
3. **服务端插件代码改了，先试免重启**——HMR 的 watch root 只覆盖前端卡片；`apply()`/工具处理器
   通常不热生效，但 `plugin_manager { action: "set_bundle", target: "<包名>", enabled: false }`
   再 `enabled: true` 会让 loader 重新 import 并热应用（2026-12-13 在 desktop profile 实测有效，
   `application: applied`）。不确定时仍以重启 DSH 为准。
4. **`mcp-baihua` 只在 profile 层 insert**——挪到用户层会与 profile 层重复，
   报 `duplicate loader entry id: mcp-baihua`。
5. **百花 MCP 的 URL 指向统一入口**（`:80`/nginx/Traefik + `/mcp`），
   写 `:8788` 的旧口径在容器化部署后连不上（工具列表里没有 `mcp__baihua__*`）。
6. **非 Windows 别装 `win-shell-dsh-plugin` / `dsh-dev-workbench`**——它们会加载成功但工具必失败，
   看起来像 DSH 故障。见 §1.1。
7. **改了 `link:` 指向的目录要重启**——loader 会报 `restart-required`（`package-moved`），
   热加载换不掉已经 import 的模块。
8. `git push` 失败时的代理流程见 `AGENTS.md`「DSH 插件 / 集成」节。
9. **DSH 0.3 的路由鉴权默认值变了**——`webServer.register()` / `registerUpgrade()` 不传 `auth` 时默认
   `required`（要求浏览器会话），插件的 `/dsh-bridge/*` 会被宿主直接回 `401 unauthorized`，连
   `/dsh-bridge/status` 也不例外。0.2 时代默认匿名，所以从 0.2 升上来会表现为"插件 `active`、HTTP 全 401"。
   修法：这些路由显式传 `auth: "anonymous"`（`baihua-dsh-plugin` 9 条含 WS upgrade、
   `hysteria-dsh-plugin` 2 条已改）；插件自己的 token 鉴权照旧，路由仍只注册在回环 webServer 上，
   LAN 监听另走 `lanListen`。
10. **bundle 插入的行加载「bundle 自己的包」，不是 profile 顶层的那份**（DSH ≥ 0.2.3-alpha.2）——
    聚合包装的是它自己目录 `node_modules` 里的副本，而那份副本经常是旧的（升级后实测：
    `openvino-dsh-plugin` 停在 0.1.0、`win-shell-dsh-plugin` 干脆没装）。后果就是"插件仓库里
    `package.json` 已经改好，插件页仍显示异常 / 行被停用"。本机开发按 §2.3 选单插件 bundle；
    继续用聚合包的机器要先在 `~/src/dsh-plugins` 里 `pnpm install` 把副本刷到新 commit。
11. **hysteria 的 `hysteriaBin` 必须写实际绝对路径**——macOS Homebrew 是 `/opt/homebrew/bin/hysteria`
    （Intel 是 `/usr/local/bin/hysteria`），**不是** `~/homebrew/bin/hysteria`。路径不对时插件每 30 秒
    重试一次并写 `spawn ... ENOENT`（`~/.hysteria/client.log` / `diag.log`）；`proxy_status` 的表现是
    `auth-proxy ✅` 但 `hysteria ❌`、7890/1080 未监听。先 `which hysteria` 确认，改
    `~/.dsh/profiles/<profile>/cordis.patch.yml` 的 `hysteriaBin`，再 `set_bundle` 关→开重载即可
    （2026-12-17 macOS 实测：`/Users/<你>/homebrew/bin/hysteria` → `/opt/homebrew/bin/hysteria` 后恢复）。
