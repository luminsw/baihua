# 百花 → 花阁 知识库上行：传输可操作性与冲突处理计划

## 背景

2026-12-18 已完成本机百花到生产花阁（www.shzhengji.com）的实测：配对、增量传输、幂等重传、云端冲突保护均正常。
实测暴露的短板是「传起来之后用户能做什么」：传一半不能取消、失败只能手工整库重来、冲突只能看不能处理、本地被跳过的文件被算成「冲突」。

本计划覆盖三件事情，其他增强（定时同步、附件、历史界面等）不在本次范围内。

## 目标

1. **任务可取消、可重试**
2. **冲突可查看差异、可覆盖重传单篇、可忽略**
3. **本地跳过（空文件 / 超上限 / 读取失败）与云端冲突分开计数与展示**

## 非目标

- 不改动配对、签名、限流、审计等花阁既有安全机制。
- 不做定时同步、不做附件/图片传输、不做整库 diff 工具。
- 不改变既有冲突判定口径（`cloud-native` / `other-source` / `cloud-edited`）。

## 一、取消与重试

### 取消

- `VaultUplinkService` 为每个运行中任务持有 `CancellationTokenSource`，注册表随任务结束释放。
- `UplinkClient` 的会话/批次/提交/中止方法增加可选 `CancellationToken`；批次循环每轮检查取消。
- 取消时：任务状态置为 `cancelled`、阶段显示「用户取消」，并照常向花阁 `abort` 会话（幂等，失败仅记日志）。
- 新端点：`POST /api/vault-uplink/transfers/{jobId}/cancel`（管理员；任务不存在 404，已结束返回 400）。
- 花阁无需改动：取消就是调用已有 abort。

### 重试

- `UplinkTransfers` 已持久化 `VaultId / Mode / Overwrite`，直接复用，不加列。
- 新端点：`POST /api/vault-uplink/transfers/{jobId}/retry`：读取原任务参数，走 `StartTransferAsync` 建新任务，返回新 jobId；仅允许 `failed / cancelled / succeeded` 任务重试。
- **续传语义靠幂等实现**：花阁按内容哈希分类，已一致的笔记会判 `unchanged` 跳过，因此重试天然只补传缺失部分，不需要花阁新增「恢复会话」接口。
- WebUI 在失败/取消/完成任务上提供「重试」按钮，并跳到新任务进度。

## 二、冲突处理

### 冲突详情（本地 / 云端对比）

- 花阁新增签名只读端点（挂在现有 `UplinkController`，走同一套验签）：
  `GET /api/uplink/notes/{industry}/{vaultName}/{*path}` → `{ path, title, content, sha256, updatedAt }`；库或笔记不存在返回 404。
  实现走 `UplinkSessionService` 新增只读方法：**只查库不建库**（不复用会建库的 `ResolveVault`）。
- `UplinkClient` 增加签名 GET（无 body 时 bodyHash 取空串哈希，与花阁 `ReadBodyAsync` 口径一致）。
- 百花新端点：`GET /api/vault-uplink/transfers/{jobId}/conflicts/{*path}`
  → `{ path, reason, localContent, remoteContent, localSha256, remoteSha256 }`。
  本地内容按任务的 VaultId 定位 `notes/` 下文件；本地已删除时 `localContent = null`。云端 404 时 `remoteContent = null`（例如镜像删除后回看）。
- WebUI 冲突列表每条提供「对比」，弹窗左右两栏展示本地/云端正文与哈希。

### 覆盖重传与忽略

- `UplinkTransferRequestDto` 增加 `OnlyPaths`（可选路径列表）：生成清单后按列表过滤，只传这些笔记；用于「覆盖重传此篇」（`overwrite=true` + `OnlyPaths=[path]`）。来源未授权覆盖时仍按原逻辑 403。
- 忽略清单持久化到百花库：新实体 `UplinkIgnoredNote(Id, VaultId, NotePath, CreatedAt)`，由 `DatabaseInitializer` 自动补建表，无需迁移。
  - `GET /api/vault-uplink/vaults/{vaultId}/ignored`
  - `POST /api/vault-uplink/vaults/{vaultId}/ignored`（body：`{ path }`）
  - `DELETE /api/vault-uplink/vaults/{vaultId}/ignored?path=...`
- 传输时被忽略的笔记不进清单，也不计入冲突；在任务结果里以 `Ignored` 计数体现。
- 解除绑定或知识库删除不影响忽略清单（按 VaultId 关联，重新传输仍生效）。

## 三、本地跳过与冲突分列

- `UplinkConflictDto` 增加 `Kind`（`conflict` / `localSkip`）；`UplinkTransfers.ConflictsJson` 继续存同一个数组，**不改表结构**。
- `UplinkTransferJobDto`：`Conflicts` / `ConflictList` 只保留花阁返回的云端冲突；新增 `LocalSkipped` / `LocalSkipList` 与 `Ignored`。
- 历史任务读取时按 `Kind` 拆分，旧记录没有 `Kind` 字段一律视为 `conflict`（旧记录里混着的本地跳过保持原样，不做数据修补）。
- WebUI 把「冲突 N」与「本地跳过 M / 忽略 K」分开显示，本地跳过列表只读展示原因。

## 四、WebUI 改动（/vault-uplink）

- 当前任务卡片：传输中显示「取消」；结束后显示「重试」；新增「本地跳过」「已忽略」计数与明细。
- 冲突明细从纯文本列表改为可操作列表：对比 / 覆盖重传此篇 / 忽略此篇（未授权覆盖时禁用并提示去花阁开权限）。
- 对比弹窗：左右正文 + 哈希 + 路径；内容过长时各自滚动。
- 每个知识库提供「忽略清单」入口，可查看与取消忽略。

## 五、测试与验证

1. 单元测试：取消状态落库、重试复用参数、`OnlyPaths` 过滤、忽略清单过滤、`Kind` 拆分与旧记录兼容、花阁只读端点不建库。
2. 本地端到端（临时花阁实例，数据目录独立）：
   - 传大一点的库并取消 → 状态 `cancelled`，花阁会话已 abort；
   - 制造网络/服务端失败后重试 → 只补传缺失部分；
   - 制造云端冲突 → 对比接口返回两端正文；覆盖重传成功；忽略后重传不再出现冲突；
   - 空文件 / 超上限文件 → 计入本地跳过而非冲突。
3. 回归：`dotnet test`（百花全量 + 花阁 Uplink 过滤）与两端 `Release` 构建。
4. 生产验证：部署花阁新端点后，用生产绑定跑一次「耳鸣」库的重试与冲突对比。

## 六、上线步骤

1. 百花：`bh build-restart server`（后端）与 `bh build webui` 后重启 WebUI，验证 `/vault-uplink` 与端口健康。
2. 花阁：构建并部署到生产（native `hg-server`），重启后确认 `/health` 正常。
3. 生产实测通过后更新本文档状态。
