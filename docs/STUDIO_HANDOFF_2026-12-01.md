# 生成工作室（Studio）交接文档 — 2026-12-01

> 给接手的 AI/开发者：这份文档记录当前进度、根因、已验证/未验证的部分、环境现状与下一步。
> 仓库分支 `main`，最新提交 `12d26b0`，工作区干净。

---

## 1. 一句话现状

用户报的两个问题都已定位并修复、部署、推送（`c10a364`）：
**① 图生图中文提示词被模型忽略（输出=原图）→ 现在提交前自动英译**；
**② 任务卡片"已等待 N 秒"重复且不实时 + 页面卡顿 → 改为页面本地 1 秒平滑计时，首屏不再被服务探测拖住**。
唯一没跑完的是**一次干净的双参考图端到端出图验证**（GPU 约 15 分钟/张，见 §5）。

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

## 5. 正在进行的那次生成（接手第一件事）

> 状态更新（11:52）：任务 `5cdc1e5b0cc4` **已因 OVMS 同时占显存 OOM**（`errorCode=oom`，提示词英译正常）。
> 已 `bh ovms stop` 并重跑：**当前任务 id `2b3815a453a1`**（如果进程重启过，先查它，可能已丢失）。

- 任务 id：`2b3815a453a1`（上一条失败的是 `5cdc1e5b0cc4`）
- 查询：`curl http://127.0.0.1:8788/api/studio/task/2b3815a453a1`
  - 期望：`status=done`、`translatedPrompt` 为英文、
    `result.url=/api/studio/results/2026-12-01/xxxx.png`
- 判据：把该结果图与输入图 `C:\Users\lumin\.baihua\comfy-studio\uploads\2026-12-01\c00569ae6515476e82025d7bce018203.png`
  对比 —— **应当明显不同**（婚纱/海边/笑脸，而不是原样的红衣单人照）。
- 若又 `status=error` 且 `errorCode=oom`：确认 `bh ovms status` 是停的、`:8188` 没开，再重跑；
  仍 OOM 就把步数/尺寸调小（见 §7.3）。
- 结果文件：`C:\Users\lumin\.baihua\comfy-studio\results\2026-12-01\`；ComfyUI 原始输出在
  `C:\Users\lumin\Documents\comfy\ComfyUI\outputs\flux-kontext_000NN_.png`。
- **出图后记得 `bh ovms start` 恢复本地 AI 服务**（视觉理解/小任务要用）。

---

## 6. 环境现状（2026-12-01 11:45）

| 项 | 状态 |
|---|---|
| Baihua.Server | :8788 LISTEN |
| Baihua.Web | :5177 LISTEN |
| ComfyUI main | :8189 LISTEN（图生图/视频共用，`--lowvram --cpu-vae`） |
| ComfyUI ov | :8188 未启动（按需） |
| OVMS | :8000 **已停**（为图生图腾显存；验证完记得 `bh ovms start`） |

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
