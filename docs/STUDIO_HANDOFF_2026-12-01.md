# 生成工作室（Studio）交接文档 — 2026-12-01

> 给接手的 AI/开发者：这份文档记录当前进度、根因、已验证/未验证的部分、环境现状与下一步。
> 仓库分支 `main`；接手修复尚未提交（见 §10）。

---

## 1. 一句话现状

用户报的两个问题都已定位并修复（`c10a364`）：
**① 图生图中文提示词被模型忽略（输出=原图）→ 提交前自动英译**；
**② 任务卡片"已等待 N 秒"重复且不实时 + 页面卡顿 → 页面本地 1 秒平滑计时**。

**双参考图端到端出图验证已完成（2026-12-01 12:24）**：结果 `b27042f5075a4a1c8567a0fb8e4162a2.png`，
三人婚纱照 / 海边日出 / 开怀大笑，与原图明显不同。过程中定位并修复了三个新 bug（OOM ×2 + 英译截断），见 §10。

---

## 2. 用户报的问题与根因（都有实机证据）

### 2.1 传两张图、提示词中文，生成结果只有一张且与原图完全一样

根因：**FLUX.1 Kontext 只认英文指令**。它的文本编码器（T5-XXL）对中文基本无响应，
中文提示词等于"无指令"，模型于是把参考图原样重建。

证据（ComfyUI `/history` + 输出文件对比）：

| 提交 | node 7 文本 | 结果 |
|---|---|---|
| `3abcd491`（2 图，中文） | `合影，服装用婚纱照，背景海边日出，表情大笑` | `flux-kontext_00008_.png` ≈ 输入图（视觉一致） |
| `0ed2e7f8`（1 图，英文 watercolor） | `Turn the photo into a watercolor painting, keep the composition` | **可见水彩风格**（说明英文提示词是真的生效） |

> 注：多参考图的节点串联本身是对的（`history` 里能看到 `4=xxx.png` 和 `110=yyy.png` 两个 LoadImage，
> 工作流也真的跑了 20 步出图），问题只在提示词语言。

### 2.2 "已等待 N 秒… N 秒" 重复、几秒才跳一次、页面卡

- 重复：服务端消息 `生成中… 已等待 {n} 秒` 与卡片右侧 `_task.Elapsed 秒` 同时显示。
- 不实时：页面只在每 2 秒轮询到新 `elapsed` 时才重绘，且**排队阶段服务端 elapsed 一直是 0**，
  本地计数被反复打回 0（表现为"卡住不动"）。
- 卡顿：`OnInitializedAsync` 里**同步 await 服务状态探测**（3 个后端，ComfyUI 满载时单次 2–3 秒），
  首屏被拖住；生成期间轮询里还每 14 秒顺手再探测一次。

---

## 3. 已完成的改动（`c10a364`，以及同批次的 `b65cf7b`/`e7db32a`/`c93b0f6`/`ebda3b7`）

### 3.1 提示词英译（新增）
- `services/Baihua.Core/Services/ComfyStudioPromptTranslator.cs`（新增）
  - 策略：① 已配置的**线上 AI 主 provider**（`IAiConfigService`，本机 DeepSeek `deepseek-flash`，
    `https://api.deepseek.com/chat/completions`，不占显存，约 1–2 秒）
    → ② 本机 OVMS 文本模型（`PromptTranslateModel`，默认 `qwen3-4b`；**必须**在 user 消息末尾加 `/no_think`，
    否则 qwen3 把 token 全花在思考上、`content` 为空 —— 实测 16.7s 且空返回，加 `/no_think` 后 0.7s 正常）
    → ③ 都失败返回 null，调用方用原文提交并告警。
- `ComfyStudioService.RunComfyAsync`：`kind == "edit"` 且提示词含 CJK 时先翻译，
  译文写入 `task.TranslatedPrompt` 并用于工作流 node 7；日志 `ComfyStudio 提示词已英译（…）`。
- `ComfyStudioService.TranslatePromptAsync` + `POST /api/studio/translate`
  （`StudioController.Translate`，空提示词 400，翻译不可用 502）。
- WebUI：图生图「画面描述」旁新增 **「英译」** 按钮（`data-testid="translate-prompt"`），
  翻译成功后直接替换输入框内容并显示"已替换为英文"（`data-testid="translate-note"`）。
- `StudioTaskDto.TranslatedPrompt`（camelCase `translatedPrompt`）；MCP `studio_task` 返回 `translated_prompt`。
- 任务卡片在 `translatedPrompt != null` 时显示"已自动英译提示词…"（`data-testid="translated-prompt"`）。
- 配置：`ComfyStudio:PromptTranslateEnabled`（默认 true）、`PromptTranslateModel`（qwen3-4b）、
  `PromptTranslateTimeoutSeconds`（默认 20）。文生图（Qwen）与视频（umt5）本身懂中文，**不翻译**。

### 3.2 计时与页面流畅度
- `ComfyStudioService`：
  - 等待消息改为 `"生成中…"`（不再带秒数），自动启动消息改为
    `"正在自动启动 {label} 服务（冷加载 1–4 分钟，最多等 N 秒）…"`。
- `services/Baihua.Web/Pages/Studio.razor`：
  - 新增本地计时：`ElapsedText` / `CurrentElapsedSeconds` / `SyncElapsed(serverSeconds)`
    （**单调**：只有服务端 elapsed 更超前时才重置基准，排队阶段不会被打回 0）；
    `TickElapsedAsync` 每 1 秒 `StateHasChanged` 重绘，卡片显示 `已等待 @ElapsedText`。
  - `OnInitialized()` 同步返回（只设"正在读取服务状态…"），慢请求挪到
    `OnAfterRenderAsync(firstRender)`，服务状态用 `_ = RefreshStatusAsync(force: true)` 后台加载；
    `RefreshStatusAsync` 结尾补 `await InvokeAsync(StateHasChanged)`。
  - 生成期间**不再**周期性刷新服务状态（避免探测阻塞），任务结束后统一强制刷新一次。

### 3.3 同批次已完成的其它改动（都在 `main`）
- `b65cf7b`：最近生成「打开文件夹」（`GET /api/studio/folder`、`POST /api/studio/folder/open`，
  只接受根目录或 `yyyy-MM-dd`），预览弹窗内「打开所在文件夹」。
- `e7db32a`：点缩略图即查看（去掉独立「查看」按钮），悬停只留「删除」。
- `c93b0f6`：图生图**逐张添加**参考图（累加而非替换，可单张移除/清空，上限 3 张，`@key` 重置 InputFile）。
- `ebda3b7`：移除缩略图即时删服务器上传文件（`DELETE /api/studio/uploads/{id}`，被任务引用的不删）；
  ComfyUI `input/` 副本按 `ComfyInputDirectory`+`ComfyArtifactRetentionDays`（默认 3 天，只删 32 位 hex 命名）清理。
- 多参考图：`MaxImages`、`BuildEdit` 里 `ReferenceLatent` 串联（节点 110/111/112/113、120…）、
  `DELETE /api/studio/gallery/{id}`、`bad_image` 错误分类。

---

## 4. 验证结果

### 已确认（可复现）
- 线上英译端点：`POST /api/studio/translate {"prompt":"合影，服装用婚纱照，背景海边日出，表情大笑"}`
  → `{"text":"Group photo, wedding attire, seaside sunrise background, everyone laughing."}`（约 1–2s）。
- 自动英译进入工作流：ComfyUI `/history` 里我们最后一次任务的 node 7 是**英文**（`5a7e6f2b`、`5cdc1e5b…`）。
- 英文提示词确实能改图（watercolor 实测，见 §2.1 表）。
- UI：Playwright 探针实测
  - 首屏可交互 **157ms**（此前生成中会 >30s 超时）；
  - 「英译」按钮把 `改成水彩画` 换成 `Change it to a watercolor painting.`，备注"已替换为英文"；
  - 任务卡文案 `图生文 · 排队中 已等待 2/3/4…9 秒`，**逐秒递增、无重复秒数**。
- 测试：C# **1352 通过**；Playwright 常驻 **12 通过 / 6 跳过**（跳过的是 `STUDIO_E2E_GENERATE=1` 才跑的真实生成）。

### 未完成 / 待验证
- **一次干净的双参考图 + 中文提示词的端到端出图**（当前 GPU 上一次约 15 分钟）。
  见 §5：任务 `5cdc1e5b0cc4` 正在跑（截图判据见下）。

---

## 5. 双参考图端到端验证（已完成 2026-12-01 12:24）

最终成功任务：`34cdd8a403f8`（430 秒），`status=done`，
`translatedPrompt="Group photo, wearing wedding attire, seaside sunrise background, laughing heartily."`。
- 结果：`C:\Users\lumin\.baihua\comfy-studio\results\2026-12-01\b27042f5075a4a1c8567a0fb8e4162a2.png`（576×768）
- 判据**通过**：三人婚纱照 / 海边日出 / 开怀大笑，与原图（红衣超级英雄 + 汉服女子、白背景）明显不同。
- 参考图：`19b96cb9...png`（1330×1773）与 `b5ced23a...png`（1024×1024），经 `/api/studio/upload` 重新上传。
- 失败历史：`5cdc1e5b0cc4`、`2b3815a453a1`、`62b2415bbbda` 均 OOM；`42d2da5d0a8c` 出图但译文半截导致原图直出。根因与修复见 §10。
- OVMS 已于 12:24 恢复（`bh ovms start`，四模型就绪）。

---

## 6. 环境现状（2026-12-01 12:24）

| 项 | 状态 |
|---|---|
| Baihua.Server | :8788 LISTEN |
| Baihua.Web | :5177 LISTEN |
| ComfyUI main | :8189 LISTEN（图生图/视频共用，**`--novram --cpu-vae`**，见 §10） |
| ComfyUI ov | :8188 未启动（按需） |
| OVMS | :8000 **已恢复**（验证完成后 `bh ovms start`） |

注意事项（都踩过）：
- **重启服务会丢掉内存里的任务**（`bh build` / `bh start` 会先停服务），正在生成的任务结果会丢，
  但 ComfyUI 那边的作业仍会继续跑完（白烧 GPU）。所以：先确认没有在跑的任务再部署。
- **生成期间不要提交图生文任务**：它会自动拉起 OVMS，把显存抢光，导致正在跑的图生图 OOM。
- 多参考图 1024 输出实测 ~45 秒/步 × 20 步 ≈ **15 分钟/张**；单图约 3–10 分钟。
- 日志：`out/native/logs/server-20261130-183026.log`（当前活动，`out/native/logs/active-server.txt` 指向它）；
  ComfyUI：`C:\Users\lumin\.baihua\comfyui-integration\logs\comfy-main-8189.err.log`。

---

## 7. 下一步建议（按优先级）

1. **跑完 §5 的验证**（若已失败，按 OOM 处理重跑一次）。
2. 把「英译」按钮加进 E2E：mock 不了线上 AI，建议用 `data-testid="translate-note"` 的空/非空两态断言，
   或在 `STUDIO_E2E_GENERATE=1` 下允许一条依赖线上 provider 的用例。
3. 多参考图性能：现在 2 张参考图 ~15 分钟。可考虑
   - 输出侧降到 768（`FluxKontextImageScale` 之后加缩放节点）；
   - 或提供 `Steps` 预设（10 步预览 + 20 步定稿）；
   - 或改用 Kontext 的 `FluxKontextMultiReferenceLatentMethod`（ComfyUI 自带，可指定 index/offset 策略）。
4. 图生视频**多图**仍未支持：Wan2.2 TI2V 只有 `start_image`，首尾帧需 FLF2V 模型（本机未装）。如要做，
   需先下载 `wan2.1_flf2v` 并在 `ComfyStudioWorkflows` 增加 `i2v-flf2v` 能力 + 工作流。
5. 翻译质量：DeepSeek 直译偶有偏差（如"表情大笑"→"big laughing expressions"），可考虑给 system prompt
   加"面向图像编辑指令、保留人物数量与服装细节"的要求，或加一句用户可编辑的提示。
6. 文档：`docs/COMFY_MULTIMODAL.md` 第 12 节已补"图生图必须英文 + 自动英译"与存储清理（第 14 节）。

---

## 8. 关键命令速查

```powershell
# 构建 + 部署（会先停服务；确认没有在跑的任务）
bh build; bh start

# 仅全量测试
dotnet test tests/Baihua.Family.Tests/Baihua.Family.Tests.csproj

# 常驻 E2E（12 例）
cd tests/e2e; npx playwright test --project=studio

# 真实生成 E2E（很慢，需要 GPU）
$env:STUDIO_E2E_GENERATE='1'; npx playwright test --project=studio --grep "多参考图"

# 手动验证翻译
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:8788/api/studio/translate `
  -ContentType 'application/json' -Body (@{prompt='改成水彩画'}|ConvertTo-Json)

# 提交图生图（先上传拿 id）
$body = @{ name='a.png'; data="data:image/png;base64,$b64" } | ConvertTo-Json -Compress
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:8788/api/studio/upload -ContentType 'application/json' -Body $body
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:8788/api/studio/generate -ContentType 'application/json' `
  -Body (@{kind='edit';prompt='改成水彩画';images=@('<id>')}|ConvertTo-Json)

# OVMS 显存冲突时
bh ovms stop   # 生成前
bh ovms start  # 生成后恢复
```

---

## 9. 相关测试文件

- `tests/Baihua.Family.Tests/Services/Studio/ComfyStudioServiceTests.cs`
  （多参考图、1..3 张校验、双图上传、删除上传/任务引用保护、ComfyInput 副本清理、翻译三条路径、CJK 判定）
- `tests/Baihua.Family.Tests/Services/Studio/ComfyStudioWorkflowsTests.cs`（`BuildEdit` 多参考图节点串联）
- `tests/Baihua.Family.Tests/Services/Studio/StudioControllerTests.cs`（gallery 删除、folder、translate 400/502、uploads 删除）
- `tests/Baihua.Family.Tests/Services/Studio/StudioTestDoubles.cs`（`StudioHost` / `FakeComfyServer` / `FakeOvmsServer`；
  `StudioHost.CreateService()` 里 translator 用 `aiConfig: null`，所以测试只走 OVMS 分支）
- `tests/e2e/tests/studio/studio.spec.ts`（12 常驻 + 6 门控）
- `ComfyStudioWorkflowsTests`（本次新增：缩放节点 `ImageScaleToMaxDimension` / 尺寸夹取与 16 对齐）
- `ComfyStudioPromptTranslatorTests`（本次新增：半截译文判定，3 个不完整样本 + 2 个完整样本）

---

## 10. 接手修复记录（2026-12-01 12:00–12:24）

接手时 §5 的任务 `2b3815a453a1` 正在跑，274 秒后 **再次 OOM**。OVMS 与 :8188 均确认停止，排除外部抢显存。
连续定位并修复了三个 bug：

### 10.1 OOM 根因一：`--lowvram` 在 XPU 上不生效
- 日志：`Set vram state to: LOW_VRAM` 但模型 `loaded completely; 11353 MB loaded, full load: True`；
  ComfyUI 帮助原文 `--lowvram: Doesn't do anything if dynamic vram is enabled` —— XPU 启用了动态显存，lowvram 被忽略。
- 12GB FP8 模型整块进 16GB XPU，采样时 fp8 反量化申请几十 MB 就 OOM（"1.12 GiB free，申请 34 MiB 失败"）。
- 修复：`start-comfy-main.ps1` 增加 `-NoVram` 开关，`ComfyStudioService` 启动 :8189 时由 `-LowVram` 改为 `-NoVram`；
  日志确认 `Set vram state to: NO_VRAM`，模型分块加载。代价：生成变慢（~7 分钟 vs 原预期 15 分钟/张反而更快，因为不再 OOM 重跑）。

### 10.2 OOM 根因二：`FluxKontextImageScale` 强制放大到 ~1MP
- 模板节点 5 / 动态节点 111 把任意输入放大到 `PREFERRED_KONTEXT_RESOLUTIONS`（最长边可达 1568），
  双参考图 conditioning latent 翻倍。
- 修复：换成 `ImageScaleToMaxDimension`（`upscale_method=area`），按最长边等比缩小，输入与输出一起降；
  尺寸走新配置 `ComfyStudio:EditImageMaxSide`（默认 768，范围 384–1280，对齐到 16 的倍数）。appsettings.json 已加该项。

### 10.3 中文提示词英译偶发半截 → 原图直出
- 任务 `42d2da5d0a8c` 出图成功但仍是原图：`translatedPrompt="Group photo,"`。
  线上免费模型 `deepseek-flash` 偶发截断（历史日志还有 `"…, wearing wedding attire"` / `"…, big"`）。
- 修复：`ComfyStudioPromptTranslator.TranslateAsync` 线上 provider 最多重试 3 次，用 `IsCompleteTranslation`
  判定完整性（多分句原句要求译文 ≥30 字符且以 `. ! ?` 结尾），取最完整的一版；`max_tokens` 128→256。
  实测连续两次 translate API 均返回完整句号结尾译文。

### ⚠ 交付注意：`start-comfy-main.ps1` 不在仓库里
该脚本位于 `C:\Users\lumin\.baihua\comfyui-integration\start-comfy-main.ps1`（本机运行时文件，未纳入版本控制）。
本次给它加了 `-NoVram` 开关（脚本内 `-NoVram` → `--novram`）。**换机器 / 重装 / 从仓库重新部署时，
必须手动确保该脚本带此开关**，否则 :8189 又回到 `--lowvram`，FLUX Kontext 双图会再次 OOM。
代码侧 `ComfyStudioService` 已改为传 `-NoVram`，但脚本不认这个参数就等同于没传。

### 10.4 已知小问题（本次未修）
- Studio 的 `stop` 接口只杀 `main.py`，不杀 `loopback-relay.py`，导致 8189 端口仍被 relay 占用；
  本次手工 `Stop-Process` 清掉 relay 才重新启动。下次可考虑在 `StopServiceAsync("edit")` 里一并停 relay。

### 10.5 实时生成进度百分比（2026-12-01 16:55）
- HTTP `/api/jobs/{job_id}` 只有 status/时间戳，拿不到采样步数；进度唯一来源是 ComfyUI WebSocket `/ws`
  的 `progress` 事件 `{"value":当前步,"max":总步数,"prompt_id":"...","node":"..."}`（见 server.py `hijack_progress`）。
- 实现：`ComfyProgressListener` 在提交**前**连接 `/ws?clientId=<guid>`，`SubmitAsync` 带同一个 `client_id`
  （execution.py 会把它设为 `server.client_id`，事件定向推给该会话）；读取循环解析事件，
  `ApplyProgress` 按 prompt_id 过滤、数值单调不回退，写入任务对象。
- **坑**：读取循环必须在 `ConnectAsync` 成功后才启动——`ClientWebSocket` 未连接时 State=None，
  过早 `Task.Run` 会立刻退出 while，之后再也不收事件（首版实测进度始终为空就是这个原因）。
- 字段：`StudioTaskDto.Progress`（0-100）、`ProgressStep/ProgressTotal`、`ProgressLabel`（"采样 N/M 步"）；
  WebUI 进度条改为确定百分比，`baihua_studio_task` 输出 `progress*`。连不上 WebSocket 时降级为无进度，不影响生成。
- 实测：任务 `0a754e2ff6bc`（4 步图生图）进度 25→50→75→100 逐级推送到 API，最终 done/100%/221s。

### 10.6 进度卡死的真正根因 + 中文图生图（2026-12-01 17:50）
- **进度停在 1/20 的真因不是进度功能**：ComfyUI main 进程在采样中崩溃（日志 17:08 后断、
  `0/20→1/20` 就没了、端口拒绝连接），但 API 侧无上游检测，任务永远 running/5%。
  已重启 :8189 恢复；僵死任务 `ba253374f8de` 由新部署的看门狗在 17:37 判失败（`error_code=upstream_lost`）。
- **看门狗**：`AwaitComfyResultAsync` 新增可选 `isAlive`，每 30s 探一次 `/system_stats`，
  连续 3 次连不上就抛 `ComfyUpstreamLostException` → 任务 error（`upstream_lost`），不再假装在跑。
  探活与"推理忙导致 /history 超时"分开，只把明确连不上的算数。
- **图生图改原生中文 Qwen-Image-Edit 2509 fp8**（用户要求）：FLUX Kontext 的 T5 只认英文，
  中文必须英译且偶发半截。本机已有 `qwen_2.5_vl_7b_fp8_scaled` 文本编码器 + `qwen_image_vae`，
  只缺扩散模型 → 从 ModelScope `Comfy-Org/Qwen-Image-Edit_ComfyUI` 下载
  `qwen_image_edit_2509_fp8_e4m3fn.safetensors`（20.4 GB，11 分钟），硬链接到
  `models/diffusion_models/`（缓存与 ComfyUI 共用一份，不额外占磁盘）。
- 新工作流 `qwen-image-edit.json`：UNETLoader → CLIPLoader(qwen_image) → VAEEncode(参考图) +
  TextEncodeQwenImageEditPlus(中文 prompt + image1/2/3) → KSampler(cfg=1, euler/simple, 8 步) → VAEDecode。
  `PromptTranslateEnabled` 默认改为 **false**，中文直接提交；英译按钮/逻辑保留作兼容。
- 实测任务 `be0ad04ef816`："把背景改成海边日落，人物开怀大笑，穿白色婚纱" 中文直提，
  501 秒出图（4 步，每步约 90s，20GB 模型分块换入换出比 FLUX 慢），`translatedPrompt` 为空；
  ViewImage 确认结果图正是海边日落+白婚纱+开怀大笑，中文提示词原生生效。
- 速度权衡：Qwen-Edit 20GB 模型在 16GB XPU 上每步约 90s（FLUX 12GB 约 35-50s），但省掉英译且中文语义更准。
  默认 8 步会约 12-15 分钟/张；装 Lightning 4 步 LoRA 可降到约 6 分钟（本机未装）。

### 10.7 画质修复：接入 Lightning 8 步 LoRA

用户反馈 §10.6 的中文图生图「效果很差」。排查结论：**不是模型能力问题，是采样配置欠采样**。
- 对比证据：`be0ad04ef816`（4 步 / cfg 1 / 无 LoRA）语义正确（海边日落＋白婚纱＋大笑）但面部走形、手臂融化、海面条纹伪影；本地官方 `workflows/qwen-edit.api.json` 用的是 **20 步 / cfg 2.5**。本机 16GB XPU 每步约 100 秒、20 步要半小时，故当时折中用 4–8 步，画质代价太大。
- 修复：ModelScope 下载 `Jiangdi/Qwen-Image-Edit-2509-Lightning-8steps-V1.0-bf16`（850MB，硬链接到 `models/loras/`），工作流加节点 12 `LoraLoaderModelOnly`（强度 1.0，UNET→LoRA→KSampler），步数钳制 4–16、默认 8，cfg 保持 1（蒸馏版标准）。
- 实测 `bb6770dc8bdc`：同为「把背景改成海边日落，人物开怀大笑，穿白色婚纱」中文直提，964 秒出图（8 步×~108s）。ViewImage 确认面部保留参考图人物身份且笑容自然、手臂完整、婚纱纹理清晰、背景日落海滩无条纹伪影——画质恢复正常。
- 代价：8 步约 16 分钟/张（比 4 步翻倍），生成期间 20GB 模型分块换入会把系统内存压到 1GB 可用、API 响应变慢（任务结束后恢复），属本机 31.5GB 内存＋16GB XPU 的硬件限制。

### 10.8 用户自选图生图模型

用户希望按资源/质量权衡自己选模型（中文模型占内存大、英文模型占内存小）。新增 `model` 参数，仅对 kind=edit 生效：
- **qwen**（默认）：Qwen-Image-Edit 2509 + Lightning 8 步 LoRA，原生中文，质量高；20GB 模型分块换入占内存大，约 16 分钟/张。
- **flux**：FLUX.1 Kontext fp8（12GB 省资源），T5/CLIP 只认英文——**选 flux 时无论全局 `PromptTranslateEnabled` 开关如何都强制英译**（否则中文等于无指令、原图直出），约 3-4 分钟/张。

贯通链路：
- `StudioGenerateRequest.Model` → `StudioGenerateParams.Model` → `ComfyStudioWorkflows.Build` 按 `IsFluxModel` 分派到 `BuildQwenEdit` / `BuildFluxEdit`（从 git 历史恢复原 FLUX 拓扑，模板 `flux-kontext-edit.json` 一直在）。
- `StudioTaskDto.Model` + MCP `baihua_studio_task.model` 让调用方看到实际模型；任务在 Submit 时就确定模型（排队中也能查）。
- WebUI 图生图表单加「Qwen · 中文/精细 / FLUX · 英文/快速」切换按钮（data-testid=model-qwen / model-flux），带资源与耗时说明；能力 Hint 同步。
- MCP `baihua_studio_generate` 加可选 `model` 参数。

### 验证与状态
- C# 单测：全量 **1382 例通过**（新增模型分派、FLUX 自动英译、多参考图串联、大小写不敏感等 10 例）。
- `bh build-restart` 部署成功；FLUX 路径 `fe2e8b4185bb`（中文「把背景改成海边日落」）自动英译为 "Change the background to a seaside sunset."、4 步 255 秒出图、进度 25→50→75→100 贯通、model=flux；Qwen 路径 `bb6770dc8bdc` 画质判据通过（§10.7）。
- OVMS 已恢复。本轮（§10.8）改动已提交推送。

### 10.9 文生图画质提升（768 + 短提示词增强）

用户反馈文生图质量不高（提示词"道祖老子登临老君山，仙气飘飘"只出普通山景、无人物、512×512）。A/B 实测定位：

- **不是模型能力问题**：同一提示词补一句画质后缀后，768 出图老子人物/云海/金顶齐全（任务 `d5e9e62a87fd`，78 秒）。欠的是"主体描述 + 分辨率"，不是 Turbo 模型不行。
- **步数不是画质旋钮**：查 `object_info/OVQwen21TurboSampling`，`steps` 选项只有 `[8]`（官方固定 sigma schedule），`sampler` 只有 `flow_match_euler_turbo`；原代码允许 1–16 是 bug，用户改步数会直接被 ComfyUI 校验拒绝。已改为固定 8，WebUI 高级区对文生图隐藏步数输入。
- **负面词收益极低**：节点 tooltip 明确 cfg=1 不做负向预测（"Higher CFG enables a second, negative prediction… and is an experiment"）；模板里残留的蜘蛛侠专用负面词已清掉，通用负面词只作兜底。

改动：
- `BuildText2Image` 默认尺寸 512 → 768（保留 384/512/640/768 档位）。
- `ComfyStudioWorkflows.EnhanceText2ImagePrompt` 对 <60 字且无"8K/杰作/电影级"的提示词追加通用画质后缀；Service 在 `text2image` 且 `EnhancePrompt != false` 时应用，记录到 `EffectivePrompt`（页面任务卡片与 MCP `effective_prompt` 可见）；原始 Prompt 不变。
- WebUI 高级区加「画质增强」开关（默认开）、MCP `baihua_studio_generate` 加 `enhance_prompt` 参数。
- 测试：全量 **1396 例通过**；`bh build-restart` 已部署，端到端实测 `d5e9e62a87fd` 出图确认人物/光影/纹理达标。
