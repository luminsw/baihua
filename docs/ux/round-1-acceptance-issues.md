# 百花 · 第 1 轮易用性改进验收问题记录

> 基线：`932eca7`（包含 `871b477`「实现第 1 轮易用性评审的 14 项改进」与 `932eca7`「修复基准未来日期用例对周末日期的依赖」）
> 日期：2026-12-15
> 环境：Ubuntu 22.04.5 LTS，.NET SDK 11.0.101，Chromium + Playwright
> 结论：构建通过；全量测试 2319 项全部通过；14 项易用性改进中 **12 项通过，2 项存在问题**（第 1 项桌面入口失败；第 12 项模板与预览主流程通过，但字段说明与实际解析不一致）。

## 验证背景

- 构建命令：`dotnet build services/BaiHua.slnx -c Release`
  - 结果：`Build succeeded.`，1 Warning（`tests/Baihua.Family.Tests/Services/StockRuleThresholdTests.cs(188,9): warning xUnit2029`），0 Error。
- 全量测试：`dotnet test tests/Baihua.Family.Tests/Baihua.Family.Tests.csproj -c Release --no-build`
  - 结果：通过 2319 / 失败 0 / 跳过 0，合计 2319，耗时 1 分 38 秒。
- 定向测试：
  - `FullyQualifiedName~CompanyAccountingInvoiceOcrTests`：58 通过 / 0 失败。
  - `FullyQualifiedName~CompanyAccounting|FullyQualifiedName~StockBenchmarkServiceTests|FullyQualifiedName~BankStatement`：193 通过 / 0 失败。
- 脚本语法：`bash -n tools/bh/linux/native/bh.sh tools/bh/mac/native/bh.sh scripts/install-baihua.sh` 均通过。
- 14 项改进中，除下面两个问题外，其余 12 项通过浏览器自动化/界面与源码核对：欢迎页与首页定位、首页折叠与快捷入口、身份/数据路径信息条、过期授权链接提示、家庭记账保存提示、累计口径说明、需要发票说明与默认值、保存按钮布局、OCR 友好错误提示、待办清单口径、导入页去账户按钮、季度筛选器横排。

---

## 问题 1（P1，阻断）：Linux 下 `bh install` 创建桌面入口时因 `LOGS_DIR` 未定义而退出

### 问题描述

`tools/bh/linux/native/bh.sh` 的 `install_desktop_entry` 在函数开头读取环境变量 `LOGS_DIR`，但脚本顶部只定义了 `DATA_HOME`、`DB_PATH`、`BIN_DIR`、`CONFIG_DIR`，全文没有任何 `LOGS_DIR` 赋值。脚本启用了 `set -uo pipefail`，引用未定义变量会直接报 `unbound variable` 并终止 shell。

### 影响

- 在正常 systemd 主机执行 `bh install` 时，流程会在创建桌面启动器前退出，导致 `~/.local/bin/baihua-dashboard`、`~/.local/share/applications/baihua.desktop` 与桌面图标都不会生成。
- 第 1 项改进要求“安装后有可双击入口，且 `bh` 在任何终端可直接运行”；CLI 定位器安装先于服务安装执行，但桌面入口缺失，验收不通过。

### 涉及文件与位置

- `tools/bh/linux/native/bh.sh:27-30`：顶部变量定义，缺少 `LOGS_DIR`。
- `tools/bh/linux/native/bh.sh:345`：`local log_file="${LOGS_DIR}/launcher.log"`，唯一引用位置。
- `tools/bh/linux/native/bh.sh:343-418`：`install_desktop_entry`，负责生成启动器、应用菜单 `.desktop` 和桌面图标。
- `tools/bh/linux/native/bh.sh:468`：`install_services` 调用 `install_desktop_entry`。
- `tools/bh/linux/native/bh.sh:1024`：`install` 分支执行 `install_cli; install_services "${2:-}"`。
- 对照：`tools/bh/mac/native/bh.sh:581` 的 macOS 启动器直接使用 `${BAIHUA_HOME:-${HOME}/.baihua}/logs/launcher.log`，无此未定义变量问题。

### 复现步骤与实测结果

静态确认：

```bash
grep -n LOGS_DIR tools/bh/linux/native/bh.sh
# 仅有：345:    local log_file="${LOGS_DIR}/launcher.log"
```

函数级复现（使用隔离 `HOME`，不写入 `/usr/local/bin` 或 systemd 目录）：

```bash
cd <仓库根目录>
work="$(mktemp -d)"
mkdir -p "$work/home/Desktop"
env HOME="$work/home" BAIHUA_HOME="$work/baihua-home" bash --noprofile --norc -c '
  unset LOGS_DIR
  source tools/bh/linux/native/bh.sh help >/dev/null 2>&1
  install_desktop_entry
'
```

实测结果：

- 进程以非零状态退出（上述隔离命令实测返回码 `127`），stderr 输出：`tools/bh/linux/native/bh.sh: line 345: LOGS_DIR: unbound variable`。
- `$work/home/.local/bin/baihua-dashboard`、`$work/home/.local/share/applications/baihua.desktop`、`$work/home/Desktop/百花.desktop` 均不存在。
- 在同一隔离环境中显式提供 `LOGS_DIR="$work/baihua-home/logs"` 后重新调用 `install_desktop_entry`，返回码 `0`，上述启动器、应用菜单项和桌面图标均正常生成，启动器中的 `LOG=` 指向该日志路径，`.desktop` 中 `Name`、`Exec`、`Icon`、`Categories` 正确。

### 预期行为

- 在创建启动器前正确定义/使用日志目录（例如 `LOGS_DIR="$DATA_HOME/logs"` 或直接拼接 `${DATA_HOME}/logs`）。
- `bh install` 应正常退出并可重复执行，生成可执行的 `~/.local/bin/baihua-dashboard`、`~/.local/share/applications/baihua.desktop` 以及桌面图标，与 macOS 安装体验保持一致。

---

## 问题 2（P2/数据一致性）：导入流水字段说明声称支持「摘要、备注、分类」，同时提供摘要与备注列时备注被静默丢弃，分类列被忽略

### 问题描述

公司记账「导入流水」页的字段说明写着：

> 最少需要 3 列：日期、金额、方向（填“收入”或“支出”）。可选加 对方户名、摘要、备注、分类。

模板下载和按模板上传预览正常。但解析器实际只映射一个备注列，`NoteKeywords` 中 `摘要` 排在 `备注` 之前；当 CSV 同时提供 `摘要` 与 `备注` 列时，只取 `摘要`，`备注` 被静默丢弃。此外，解析器的列映射中没有 `分类` 列，导入预览的分类下拉始终使用自动建议分类，不会采用 CSV 中的分类值。

### 影响

- 用户按字段说明准备 CSV 时，若同时提供 `摘要` 和 `备注`，备注信息会无提示丢失；如果只提供 `备注` 列则会正常识别。
- 用户按说明提供 `分类` 列时，自定义分类未生效，预览行分类退化为自动推断值，可能造成记账分类不一致。
- 第 12 项改进的模板下载、字段示例与模板上传预览通过，但字段说明与解析行为不一致，属于部分通过。

### 涉及文件与位置

- `services/Baihua.Web/Localization/SharedResources.resx:8747-8748`：`CompanyAccounting_ImportGuideFields` 字段说明，声明可选 `摘要、备注、分类`。
- `services/Baihua.Web/Components/CompanyAccounting/CompanyImportTab.razor:24-32`：渲染字段说明与示例；`:176-184` 预览行分类下拉；`:420-426` 预览行分类初始化为 `SuggestedCategory`。
- `services/Baihua.Modules.Family/Services/CompanyAccounting/BankStatementCsvParser.cs:42-43`：`NoteKeywords` 顺序，`摘要` 位于 `备注` 之前。
- `services/Baihua.Modules.Family/Services/CompanyAccounting/BankStatementCsvParser.cs:48-56`：`ColumnMap` 只有单个 `NoteColumn`，没有分类列。
- `services/Baihua.Modules.Family/Services/CompanyAccounting/BankStatementCsvParser.cs:306-354`：`TryMapHeader` 通过 `FindFirst` 只映射一个 `NoteColumn`，未处理 `分类` 表头。
- `services/Baihua.Modules.Family/Services/CompanyAccounting/BankStatementCsvParser.cs:520-524`：`ParseRow` 仅写入单个 `Note`。

### 复现步骤与实测结果

1. 启动服务并登录 WebUI，进入「公司记账」→「导入流水」，确保已有一个资金账户。
2. 准备包含 `摘要`、`备注`、`分类` 三列的 CSV：

```csv
日期,对方户名,摘要,备注,分类,金额,方向
2026-10-21,客户B,服务费摘要,服务费备注,自定义分类X,123.45,收入
2026-10-22,供应商C,采购摘要,采购备注,自定义分类Y,67.89,支出
```

3. 上传该 CSV，查看预览摘要、备注列与分类下拉。

实测结果：

- 摘要显示 `识别流水 2 笔`，收入合计 `123.45`、支出合计 `67.89`，两行日期/方向/金额/对方识别正确。
- 预览行备注只显示 `服务费摘要`、`采购摘要`；`服务费备注`、`采购备注` 完全未出现。
- 分类下拉自动选中 `主营业务收入`、`其他支出`，CSV 中的 `自定义分类X`、`自定义分类Y` 未出现在预览中。
- 下载的 CSV 模板仅含 `日期,对方户名,摘要,金额,方向` 五列，按模板上传的 3 笔预览（识别 3 笔、疑似重复 0 笔、收入 5,000.00、支出 3,458.00）正常。

### 预期行为

- 字段说明应与解析器实际支持范围一致，不应把不生效或会被丢弃的列标为“可选加”。
- 若保留对 `备注` 与 `分类` 的支持声明：同时提供 `摘要` 与 `备注` 时应保留两列信息（按明确规则合并或分别保留），提供 `分类` 列时应正确映射到行分类或明确提示不支持；无论如何都不应静默丢弃用户数据。
- 若暂不支持这些列：字段说明应删除或明确标注不支持的列名，避免用户按说明填写后得到与预期不符的导入结果。
