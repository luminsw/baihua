# 百花 · 第 1 轮易用性改进复核遗留问题（第 2 轮）

- 版本：f2b5f6c
- 复核区间：d671163..f2b5f6c（871b477 / 932eca7 / 2189614 / f2b5f6c）
- 时间：2026-12-15
- 环境：Ubuntu 22.04.5 LTS（云端 Linux，无运行中的 systemd 用户会话、无图形桌面；Chromium headless 1440×900）
- 复核范围：对照 `docs/ux/round-1-issues.md`，逐项复核首页入口、身份与授权提示、家庭记账、公司记账表单、发票 OCR、CSV 导入、季度筛选与 `bh` 安装/启动流程。
- 复核结论：第 1 轮 8 组问题的核心项经代码核对与浏览器实测均已修复；下面记录本次复核剩余的 2 个问题与 2 项未能端到端验证的边界。

## 一、问题清单

### [P1] 新建第二个账套后，账套选择器渲染为禁用 chip，页面无法点击切换

- 发现场景：公司记账 → 新建账套（`二轮验证-空账本`）后，尝试切回原账套「我的公司」。
- 复现步骤：
  1. 启动服务并登录 WebUI，进入「公司记账」。
  2. 点击「新建账套」，输入名称（如 `二轮验证-空账本`）并点击创建；页面提示“已创建并切换到账套「二轮验证-空账本」”。
  3. 查看页面上方「账套」选择器：选项变为两个 chip 按钮「二轮验证-空账本」「我的公司」，两者均呈禁用状态且无法点击。
- 实际结果：
  - 隐藏的原生 `select#ca-book-select` 为 `display: none`、`disabled === false`，选中值为新账套；
  - 可见的 `.enhanced-select-chip` 两个按钮均为 `disabled`，外层容器带 `.enhanced-select-chips.disabled`；
  - 直接点击任一 chip 无任何反应；刷新页面后仍然为禁用状态，界面上无法切回「我的公司」；
  - 只能通过脚本修改隐藏 select 的 `value` 并派发 `change` 事件（或直接调用后端接口）才能切换；实测脚本派发后页面提示“已切换到账套「我的公司」”，刷新后保持生效。
- 期望结果：账套列表异步加载完成后，chip 按钮应恢复可用；点击即可切换当前账套。
- 影响：新建第二个账套后，用户无法从页面界面切回已有账套，已有账套虽然数据仍在但界面不可达；对拥有多个公司账套的用户是阻断性问题。
- 原因线索（供修复参考）：
  - `services/Baihua.Web/Components/CompanyAccounting/CompanyAccountingPage.razor:17-18`：初始渲染时 `_books.Count == 0`，`select` 带 `disabled` 属性；账套加载完成后 Blazor 才移除该属性；
  - `services/Baihua.Web/wwwroot/js/enhanced-select.js:59-107`：`enhanceSelect` 在初始化时捕获 `const isDisabled = originalSelect.disabled`，`renderChips` 用该初始值设置 chip 的 `disabled`；后续 `MutationObserver` 只监听 `value` 属性和 `childList`/`subtree`，未监听 `disabled` 属性变化，因此 Blazor 异步移除 `disabled` 后 chip 仍保持禁用。
- 备注：该测试账套是本次为验证「导入页无账户提示」而新建的测试数据，验证后已通过脚本切回原账套「我的公司」。

### [P2] `bh start` 仍要求先执行 `bh build`

- 复现步骤：在仓库根目录（此前未执行过 `bh build`）直接执行 `bh start`（或 `bash tools/bh/bh.sh start`）。
- 实际结果：命令输出
  ```
  [bh] 缺少 /root/.baihua/bin/server/bh-server；请先执行 bh build server
  ```
  服务不会启动。
- 期望结果：缺少发布产物时，`bh start`（以及桌面启动器）应自动构建后启动，或至少在失败提示中直接给出 `bh build` 指引；当前 `scripts/install-baihua.sh` 的安装步骤会按 `bh build + bh start` 顺序执行，但单独执行 `bh install` 后再 `bh start` 仍会失败。
- 影响：如果用户只运行了 `bh install`（未执行 `bh build`），或清理/升级后 `~/.baihua/bin` 中产物缺失，`bh start` 会直接失败；桌面启动器经 `bh start` 启动时只会等待并记录失败日志，提示查看 `bh doctor`，没有直接告诉用户缺构建产物。
- 涉及位置：`tools/bh/linux/native/bh.sh` 的 `start` 分支与产物检查逻辑；`tools/bh/mac/native/bh.sh` 对应逻辑。
- 备注：本轮云端验证通过 `.NET` 命令行直接构建并手动运行 server/webui 完成后续 UI 测试，因此未验证 systemd 下的 `bh start`。

### [环境限制，未端到端验证] systemd 单元运行、真实桌面双击与 `bh install` 全流程

- 环境：Ubuntu 22.04.5 LTS 云端容器，无运行中的 systemd 用户会话，无图形桌面（没有应用菜单与桌面环境可双击）。
- 已验证（隔离 HOME 的函数级/静态验证）：
  - `bash -n tools/bh/linux/native/bh.sh tools/bh/mac/native/bh.sh scripts/install-baihua.sh` 通过；
  - 在隔离 HOME 中调用 `install_cli` 成功生成 `~/.local/bin/bh`、`/usr/local/bin/bh`，并在 `~/.bashrc` / `~/.profile` 追加 PATH；通过 `BAIHUA_HOME/config/repo` 或 `BAIHUA_REPO` 可从任意目录运行 `bh help`；
  - 在隔离 HOME 中调用 `install_desktop_entry` 成功生成可执行的 `~/.local/bin/baihua-dashboard`、`~/.local/share/applications/baihua.desktop` 与 `~/Desktop/百花.desktop`；`Name=百花`、`Exec`、`Icon`、`Categories=Office;Finance;` 及启动器内 `LOG=.../logs/launcher.log` 正确（验证了 `f2b5f6c` 对 `LOGS_DIR` 的修复）。
- 未能验证：
  - `bh install` 完整流程（容器内会因 `require_systemd` 退出，未实际安装 systemd 单元）；
  - systemd 单元 `baihua-server@<user>.service` / `baihua-webui@<user>.service` 的 enable/start/stop、日志与开机自启；
  - 真实桌面/应用菜单双击「百花」→ 启动器 → `bh start` → `bh dashboard` → 打开浏览器的完整链路。
- 当前状态：`bh status` 仍输出
  ```
  [bh] server: 单元未安装（bh install）
  [bh] webui: 单元未安装（bh install）
  ```
  但手动启动的进程健康检查为 `server OK (8788)`、`webui OK (5177)`。这是云端未执行 systemd 安装导致的环境状态，不能据此判定真实桌面安装失败，但上述端到端链路需要在带 systemd 的 Linux 桌面环境补测。

### [未实机验证] OCR 非发票判定路径仅由单元测试覆盖

- 验证情况：
  - 实机浏览器上传非发票截图 `docs/ux/shots/j1-01-login.png` 到「公司记账 → 发票 → 电子发票上传/识别」：由于本地视觉模型服务未启动，实际走的是服务不可用分支，页面提示为“发票识别失败（原件已保留，可手工填写后保存）：发票自动识别服务暂时不可用，请稍后重试（可在终端运行 bh doctor 检查），或手工填写下方表单后保存。”，不再暴露 OVMS / 127.0.0.1 / qwen3-vl / 视觉模型等技术信息。
  - “模型返回非发票（`kind=other`）或未识别出任何发票字段”的分支仅在 `CompanyInvoiceOcrService` 与单元测试中覆盖：本次 `CompanyAccountingInvoiceOcrTests` + `CompanyAccountingBankImportTests` 共 79 项通过，包括 `RecognizeAsync_NonInvoiceOutput_ReportsNotAnInvoice` 等断言文案为“这张图片看起来不是可识别的发票…手工填写”。
- 未验证：
  - 启动本地视觉模型服务后，真实上传非发票图片是否稳定进入“不是可识别的发票”提示；
  - OCR 成功识别发票并预填表单的实机路径。
- 影响：非发票场景的用户提示目前只有单元测试保证，建议在带视觉模型的机器上做一次手工验收，避免真实模型输出差异导致提示分支未命中。

## 二、复核已通过项（摘要）

- 首页首屏说明与「常用入口」直达家庭记账/公司记账/税费估算；新手引导、配置警告、花记设备默认折叠。
- 身份/数据路径/局域网访问说明条；过期授权链接提示。
- 家庭记账保存后 `已保存` 提示条；累计口径标注“全部记录累计（不限本月） / 全部累计收入 / 全部累计支出”。
- 公司记账“需要发票”说明与待办口径、保存按钮单行显示。
- OCR 服务不可用时的友好提示（技术细节已隐藏）。
- 导入流水页模板下载、字段说明、示例；无账户提示旁「去账户页签创建账户」按钮；含摘要+备注+分类 CSV 的备注合并与分类默认值。
- 发票与税务估算的季度筛选器横向排布。
