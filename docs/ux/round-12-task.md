# 第 12 轮任务书：发票页断线体验、tab 落点、金额精度

- 日期：2026-12-16
- 适用机器：Mac mini `192.168.3.19`，仓库 `/Users/yanglumin/Developer/baihua`
- 前序：`docs/ux/round-10-deploy-interrupt.md`（问题来源）、`round-10-fixes.md`（已修）、`round-11-mac-recheck.md`（复验）
- 性质：**本轮要改代码**，不是只记录

## 0. 开工前置（必做，缺一不可）

1. `git pull --ff-only`，记录 `git rev-parse --short HEAD`。
2. `bh status --json` 的 `imageCommit` 必须等于 HEAD，或 HEAD 是它的后代（`git merge-base --is-ancestor <imageCommit> HEAD`）。不满足就先 `bh deploy` 再开始，**不允许拿旧产物验收**（第 4 轮就是栽在这）。
3. 改完每批都要 `dotnet build services/BaiHua.slnx -c Release` 通过，再 `bh deploy` 上机自测。

## 1. 批次一：断线与草稿（问题 1 + 2，一起做）

### 问题 1：OCR 进行中服务中断，OCR 区域没有任何提示

- **位置**：`services/Baihua.Web/Components/CompanyAccounting/CompanyInvoicesTab.razor`，忙碌块 `#ca-inv-ocr-busy`（`@if (_ocrBusy)` 那一段，约 146–155 行）。
- **现状**：停服后进程直接没了，`_ocrTimer` 一起死掉，页面冻在「正在调用本机视觉模型识别文字（通常 10–30 秒）…」「已等待 7 秒」，看起来还在跑。服务端日志此时已是 `识别发票失败` / `POST ... - 499`。
- **关键前提（别走错路）**：服务重启时 Blazor Server circuit 已经销毁，**任何 C# 代码都不会再执行**，所以提示不能靠后端状态变量。只能走前端 JS。
- **建议修法**：在 `Components/Layout/ReconnectModal.razor.js` 的 `handleReconnectStateChanged` 里，`show` 分支中检查 `document.getElementById("ca-inv-ocr-busy")` 是否存在：存在就在它后面插入一条 `div.ca-error`（例如「连接已断开，本次识别已中止，请重新选择文件再识别」），并移除 `#ca-inv-ocr-busy` / `#ca-inv-ocr-elapsed` 两个节点；`hide` 分支里清理插入的节点。
  - 同理，若 `#ca-inv-form-error` 之外还有"正在保存"态，也一并压掉（本轮只要求 OCR）。
- **验收**：上传真发票、OCR 跑到「已等待 4 秒」时执行 `bh deploy`；停服后 1 秒内 OCR 区出现上述红字提示，「已等待 N 秒」消失；截图存证。

### 问题 2：表单草稿在刷新/断线后全丢

- **位置**：同文件，发票表单字段区（`#ca-inv-number` / `-code` / `-date` / `-counterparty` / `-taxno` / `-item` / `-taxrate` / `-excl` / `-tax` / `-total` / `-note`）。
- **现状**：字段只存在于 circuit 状态；刷新后回到空表单，无任何提示。
- **建议修法**：localStorage 草稿。
  - key 用 `bh:ca-inv-draft:{bookId}`，值为这 11 个字段的 JSON + `savedAt`。
  - 写入时机：字段 `@bind` 改为 `@bind:after`，200–300ms 防抖后写（`CompanyInvoicesTab` 已注入 `IJSRuntime`）。
  - 恢复时机：`OnAfterRenderAsync(firstRender)` 读草稿，若有内容且非空则在表单顶部显示一条提示条「检测到未保存的草稿（保存于 X），[恢复] [丢弃]」，**不要自动回填**。
  - 清除时机：保存成功、点「移除/取消」、切换账本时清除。
  - 空表单（所有字段都为空）不写草稿，避免下次误提示。
- **验收**：填 5 个字段 → `bh deploy` → 刷新后出现恢复提示 → 点「恢复」字段回来；点「丢弃」后提示消失且不再出现；保存一张发票后草稿被清掉。

## 2. 批次二：刷新后回到原 tab（问题 3，最便宜，建议先做）

- **位置**：`Components/CompanyAccounting/CompanyAccountingPage.razor` 的 `SelectTab`（约 331 行）；路由页 `Pages/CompanyAccounting.razor` 已经用 `[SupplyParameterFromQuery(Name = "tab")]` 支持 `?tab=`，只是 `SelectTab` 没把值写回 URL。
- **现状**：在「发票」tab 上刷新，URL 仍是 `/company-accounting`，回到默认「流水」tab。
- **建议修法**：`SelectTab` 里同步 URL。优先试 `NavigationManager.NavigateTo($"/company-accounting?tab={tab}", replace: true)`；如果实测发现整页重新加载或 `/api/company-*` 重复请求，改用 JS `history.replaceState`（新增一个全局小函数即可，别用 `eval`）。
  - `GoToAccounts`、`HandleAccountCreated`、`ViewLedgerMonth` 这些直接改 `_tab` 的地方也要走同一个入口。
- **验收**：点「发票」→ 地址栏变 `?tab=invoices`（且不刷新页面、不重复请求 books）→ 手动刷新 → 仍停在发票 tab。

## 3. 批次三：金额小数被模型截断（问题 4）

- **位置**：`services/Baihua.Modules.Family/Services/CompanyAccounting/CompanyInvoiceOcrService.cs` 的 `InvoicePrompt`（`"amountExclTax"` / `"taxAmount"` / `"totalAmount"` 三个字段描述）。
- **现状**：prompt 只写「数字，不带货币符号」。实测真发票 `5345.54` 被读成 `5345`，前端 `TryGetAmountMismatch`（容差 `0.01`）因此每次都判「金额不自洽」，警告红字常驻。
- **建议修法**：只改 prompt，**不要放宽校验容差**（读错就该提醒用户核对）。三个字段描述改为要求逐字抄录、保留两位小数、不要四舍五入或省略小数，并明确「发票上印的是几位小数就写几位」。
- **验收**：用 `~/Downloads/baihua-invoices/笔记本.png` 跑一次 OCR，`amountExclTax` 应返回 `5345.54`（或发票上的原值），表单不再报「金额不自洽」；再跑一张真发票复核不误伤。
- **附带**：若改完仍偶发截断，在 `round-12-fixes.md` 里记录实际返回值，不要为了消警告去调容差。

## 4. 批次四：运维杂活（问题 9 + 10，只记录不擅自删数据）

- **nginx 不受 launchd 托管**：`brew services list` 里 nginx 显示 `error`，当前 master 是手动起的；机器重启后可能不自启。排查 `bh proxy install` 里 nginx 的启动路径（`tools/bh/mac/native/bh.sh` 的 `configure_proxy`），要么让 launchd 正常托管，要么在 `bh doctor` 里明确提示。修完重启 nginx 验证站点仍可用。
- **家庭账本测试残留**：查 `~/.baihua/db/baihua.db` 里本月是否有金额 `0.01`、备注含 `UX评审-第5轮-mac` 的家庭账记录。**只报告条数与金额，不要删除**，删除由用户在 WebUI 里操作。

## 5. 本轮不做（别顺手改）

- `PublishReadyToRun`（已决定暂不上）
- 「OCR 结果先给对照确认、用户点确认才填表」的流程改造
- 抬头守门（`NoInvoiceHeadMessage`）的真机验证
- Windows `bh.ps1` / Linux `bh.sh` 的暂存发布同构改造
- `swap_in` 回滚路径的失败注入测试

## 6. 提交与交付

- 每批次单独一个 commit，标题前缀 `fix(invoice):` / `fix(webui):` / `fix(ocr):` / `chore(mac):`，正文写清对应的问题编号与本轮验收方式。
- 提交前必须跑 `pwsh scripts/check-webui-colors.ps1`（在 mac 上用 `pwsh` 或 `dotnet` 环境等价方式），`.razor` 里不许出现颜色字面量，用 `var(--bh-*)`。
- 新增/修改的用户可见文案进 `services/Baihua.Web/Localization/SharedResources.resx`（仓库只有这一份中文 resx）。
- 每批完成后追加记录到 `docs/ux/round-12-fixes.md`：问题编号、改动文件、实测步骤、实测结果（带数字）、截图路径 `docs/ux/shots/mac12/`。
- 自测通过即可提交推送；不需要另写验收报告——验收另起一轮。
