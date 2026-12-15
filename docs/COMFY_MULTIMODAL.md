# 本机 ComfyUI 六模态使用指南

本文说明如何在这台 **Windows + Intel Arc 130T（16 GB 共享显存）** 机器上使用已经接好的六种能力。入口统一为 **open-webui**，底层由两个 ComfyUI 实例和 OVMS 提供模型能力。

> 这是本机现行配置的使用文档，不是通用部署教程。模型、脚本和工作流位于 `%USERPROFILE%` 与 `C:\Users\lumin\game`；迁移机器后需要先调整路径。

## 1. 能力与模型

| 能力 | open-webui 模型 ID | 实际模型 | 所需服务 |
|---|---|---|---|
| 文生图 | `comfyui-ov-local:` | OpenVINO Qwen-Image 2.1 Turbo int8 | ComfyUI :8188 |
| 图生图（model=qwen，默认） | `comfyui-main-local:` | Qwen-Image-Edit 2509 fp8 + Lightning 8 步 LoRA（原生中文、质量高、20GB 占内存大） | ComfyUI :8189 |
| 图生图（model=flux） | `comfyui-main-local:` | FLUX.1 Kontext Dev fp8（自动英译、12GB 省资源、快） | ComfyUI :8189 |
| 文生视频 | `comfyui-wan-t2v:` | Wan2.1 T2V 1.3B | ComfyUI :8189 |
| 图生视频 | `comfyui-wan-i2v:` | Wan2.2 TI2V 5B | ComfyUI :8189 |
| 图生文 | `qwen3-vl-4b` | Qwen3-VL-4B-Instruct int4 OV | OVMS :8000 |
| 视频生文 | `qwen3-vl-4b` | 同上，使用六帧有序图片输入 | OVMS :8000 |

open-webui 地址：<http://127.0.0.1:8080>。

**当前视频生文不是原生 MP4 理解。** 当前部署的 OVMS 对 `video_url` 返回 `Unsupported content type`，需要先抽六帧，再按时间顺序上传图片。

## 2. 最重要的使用约束

1. **GPU 重任务默认串行；:8188 与 :8189 可以同开，OVMS 也可与任一个并发。** 2026-11-30 实测：:8188 文生图、:8189 文生视频、:8189 图生视频均可在 OVMS 保持运行时完成，:8188 与 :8189 同时运行也未 OOM。但峰值系统可用内存分别约 1 MB、1.6 GB、252 MB，图生视频中间帧仍有轻微伪影，因此只建议单任务、短时验证运行；不要同时提交多个生成或理解任务（百花工作室的任务队列为单 worker 串行，手工操作时也请一次只跑一个任务）。
2. 图生图、文生视频、图生视频共用 :8189。**切换 Qwen-Image-Edit / Wan2.1 / Wan2.2 模型族时重启 :8189**，避免旧模型继续占用显存。
3. 视频保持 **480×320、3 秒、16 fps、49 帧**。不要直接提高到 832×480 或 5 秒，本机已验证会 OOM。
4. 图生视频当前固定 **seed=42**，用于规避 Arc XPU 上部分随机种子造成的块状伪影；2026-11-30 并发测试仍出现轻微色块/伪影，因此 seed=42 不等于画质保证。
5. HTTP 200 只代表生成完成，不代表结果合格。图片要看画面，视频要抽帧检查，理解任务要核对语义。

## 3. 启动与停止

open-webui 可以保持运行：

```powershell
bh open-webui start
bh open-webui status
```

下面 ComfyUI 命令使用 `-Foreground`，便于在当前终端查看日志并用 `Ctrl+C` 停止。此模式不提供 127.0.0.1 回环中继，健康检查使用 `172.30.208.1`；open-webui 容器也是通过该地址访问。

### 3.1 文生图：启动 :8188

**可以与 OVMS 同时运行（已验证）。** OVMS 保持运行，直接启动 :8188：

```powershell
bh ovms status
pwsh -File "$HOME\.baihua\comfyui-integration\start-comfy-ov.ps1" -Foreground
```

另开终端同时检查两个服务：

```powershell
Invoke-RestMethod http://172.30.208.1:8188/system_stats
(Invoke-RestMethod http://127.0.0.1:8000/v1/models).data.id
```

两者都正常即并发就绪，open-webui 无需重启；此时可选择 `comfyui-ov-local:` 进行文生图。不要在生成图片的同时提交 OVMS 图生文/视频生文任务。

用完后在运行 ComfyUI 的终端按 `Ctrl+C`，OVMS 可继续运行。若出现明显内存压力，优先停止 :8188；传统串行模式仍可先执行 `bh ovms stop`。

### 3.2 图生图、文生视频、图生视频：启动 :8189

**文生视频和图生视频可以与 OVMS 同时运行（均已验证）。** :8188 可以保持运行（两实例可同开），OVMS 也可保持运行：

```powershell
bh ovms status
pwsh -File "$HOME\.baihua\comfyui-integration\start-comfy-main.ps1" -Foreground -LowVram -CpuVae
```

`-LowVram -CpuVae` 不要省略，尤其 Wan2.2 图生视频需要 CPU VAE 避免解码 OOM。

另开终端同时检查两个服务：

```powershell
Invoke-RestMethod http://172.30.208.1:8189/system_stats
(Invoke-RestMethod http://127.0.0.1:8000/v1/models).data.id
```

两者都正常后，可在 open-webui 选择 `comfyui-wan-t2v:` 或 `comfyui-wan-i2v:`。一次只运行一个视频任务；切换 Wan2.1 / Wan2.2 模型族时，先按 `Ctrl+C` 停止 :8189，再重新执行同一条启动命令。:8188 可同时运行，但内存吃紧时建议先停它。

用完后按 `Ctrl+C` 停止 :8189，OVMS 可继续运行。若出现明显内存压力，优先停止 :8189。

### 3.3 图生文、视频生文：启动 OVMS

OVMS 可以与 :8188、:8189 同时运行（两者也可彼此同开）。若对应 ComfyUI 已在运行，直接执行：

```powershell
bh ovms start
```

确认视觉模型已加载：

```powershell
(Invoke-RestMethod http://127.0.0.1:8000/v1/models).data.id
```

输出应包含 `qwen3-vl-4b`。

## 4. 在 open-webui 页面使用

打开 <http://127.0.0.1:8080>，在对应的图像、图像编辑或视频生成入口选择第 1 节列出的模型。

- **文生图**：选择 `comfyui-ov-local:`，输入提示词。已验证默认尺寸为 768×768（2026-12-01 从 512 提升）。注：这里直连 open-webui 不会走百花工作室的短提示词画质增强，短句建议自行写全主体与风格。
- **图生图**：选择 `comfyui-main-local:`，上传原图并描述修改要求。例如：`Turn the photo into a watercolor painting, keeping the same composition`。
- **文生视频**：选择 `comfyui-wan-t2v:`，输入主体、动作和场景提示词。
- **图生视频**：选择 `comfyui-wan-i2v:`，上传起始图片并描述运动。尺寸和时长保持默认值。
- **图生文**：在普通聊天中选择 `qwen3-vl-4b`，上传一张图片，再提问。例如：`请描述图片中的动物、毛色、姿势、位置和光线。`
- **视频生文**：按第 5 节抽帧，在普通聊天中选择 `qwen3-vl-4b`，按顺序上传六张图片并明确说明它们来自同一视频。

并发运行时，文生图或视频任务不要与 OVMS 图生文/视频生文同时提交；生成完成并释放内存后再切换任务。

生成较慢时不要重复点击。Wan2.2 图生视频可能需要十几分钟；open-webui 的视频生成超时已配置为 **3600 秒**。

## 5. 视频生文：六帧抽帧方法

对本次已验证的 3 秒、49 帧视频，可抽取第 0、10、20、30、40、48 帧：

```powershell
ffmpeg -i ".\input.mp4" -vf "select='eq(n,0)+eq(n,10)+eq(n,20)+eq(n,30)+eq(n,40)+eq(n,48)'" -fps_mode vfr ".\frame-%02d.png"
```

将 `frame-01.png` 至 `frame-06.png` 按文件名顺序一次上传，并使用下面的提示词：

```text
这六张图片按时间顺序来自同一段视频。请描述主体、场景和动作变化，不要将它们理解为六个无关场景。
```

对于其他帧数的视频，需要相应调整 `select` 中的帧号。该方法保留时序概要，但不包含音频，也不等同于原生视频编码输入。

## 6. API 调用

这些端点属于 **open-webui :8080**，不是百花后端 :8788。先启动对应模型服务，并在 open-webui 用户设置中创建 API Key：

```powershell
$env:OPENWEBUI_API_KEY = "替换为你的 API Key"
$headers = @{ Authorization = "Bearer $env:OPENWEBUI_API_KEY" }
```

| 能力 | 方法与端点 | 关键字段 |
|---|---|---|
| 文生图 | `POST /api/v1/images/generations` | `model`、`prompt`、`size: "512x512"` |
| 图生图 | `POST /api/v1/images/edit` | `model`、`prompt`、`image`（图片 data URL） |
| 文生视频 | `POST /api/v1/videos/generations` | `model`、`prompt`、`size: "480x320"`、`seconds: 3` |
| 图生视频 | `POST /api/v1/videos/generations` | 同上，另加 `image`（起始图片 data URL） |
| 图生文 / 视频生文 | `POST /api/v1/chat/completions` | `model: "qwen3-vl-4b"`、OpenAI 格式 `messages` |

文生图示例：

```powershell
$body = @{
    model = "comfyui-ov-local:"
    prompt = "一只橘白猫坐在阳光照进来的窗台上，写实摄影"
    size = "512x512"
} | ConvertTo-Json

Invoke-RestMethod `
    -Uri "http://127.0.0.1:8080/api/v1/images/generations" `
    -Method Post -Headers $headers `
    -ContentType "application/json; charset=utf-8" `
    -Body ([Text.Encoding]::UTF8.GetBytes($body))
```

文生视频示例：

```powershell
$body = @{
    model = "comfyui-wan-t2v:"
    prompt = "一只橘白猫坐在窗台上，缓慢转头看向窗外，写实摄影"
    size = "480x320"
    seconds = 3
} | ConvertTo-Json

Invoke-RestMethod `
    -Uri "http://127.0.0.1:8080/api/v1/videos/generations" `
    -Method Post -Headers $headers `
    -ContentType "application/json; charset=utf-8" `
    -Body ([Text.Encoding]::UTF8.GetBytes($body))
```

图生文也可以绕过 open-webui，直接调用 OVMS `http://127.0.0.1:8000/v1/chat/completions`，模型名仍为 `qwen3-vl-4b`，无需 open-webui API Key。

## 7. 输出位置

浏览器中可以直接下载 open-webui 返回的图片或视频。ComfyUI 原始输出位于：

- 文生图：`C:\Users\lumin\game\ComfyUI-OpenVINO\Qwen-Image-2.1-Turbo\runtime\outputs\`
- 图生图、文生视频、图生视频：`C:\Users\lumin\Documents\comfy\ComfyUI\outputs\`

检查视频元数据：

```powershell
ffprobe -v error -select_streams v:0 `
    -show_entries stream=width,height,r_frame_rate,nb_frames:format=duration `
    -of json ".\output.mp4"
```

## 8. 配置修复与排障

### 重新应用六模态连接配置

配置已写好，正常使用不需要执行。只有工作流或连接配置被改坏时才重跑：

```powershell
python "$HOME\.baihua\comfyui-integration\configure-openwebui-all.py"
bh open-webui restart
```

脚本应先输出 `RESULT=OK`，随后由第二条命令重启 open-webui。重启不会删除数据卷 `bh-openwebui-data`。

### 容器连不上 ComfyUI

ComfyUI 实际绑定 `172.30.208.1`，不要只用 127.0.0.1 判断服务状态。容器配置中也不能写 127.0.0.1。

若 WSL 网卡地址发生变化，需要同步修改 `configure-openwebui-all.py` 中的 `OV_URL` / `MAIN_URL`，再重新应用配置。

### OOM 或生成失败

1. 内存吃紧时优先停止正在生成的 ComfyUI（:8188 或 :8189）；两个 ComfyUI 可以同开，但不要同时提交多个重任务；OVMS 可按需保留。
2. 确认 :8189 启动参数包含 `-LowVram -CpuVae`。
3. 视频恢复为 480×320、3 秒、49 帧。
4. 切换模型族时重启 :8189，不要连续堆积多个模型或任务。

### 图生视频出现块状伪影

确认当前 `wan22-i2v.api.json` 使用 seed=42，并且 open-webui 图生视频连接没有重新添加随机 seed 映射。2026-11-30 并发测试中即使 seed=42 仍出现轻微色块/伪影，因此并发成功不等于画质验收通过；必要时停止 OVMS 后串行重试，并检查输入图与提示词。修复后重新应用连接配置。

### 原生视频请求返回 `Unsupported content type`

这是当前 OVMS 的已知限制，不是提示词问题。按第 5 节改用六帧有序图片，不要反复重试 `video_url`。

## 9. 关键文件

| 内容 | 位置 |
|---|---|
| 启动与配置脚本 | `%USERPROFILE%\.baihua\comfyui-integration\` |
| 主 ComfyUI 工作流 | `%USERPROFILE%\Documents\comfy\ComfyUI\workflows\` |
| OVMS 模型注册表 | `%USERPROFILE%\.baihua\models\config.container.json` |
| Qwen3-VL 官方预转换模型 | `%USERPROFILE%\.baihua\models\Qwen3-VL-4B-Instruct-int4-ov-official\1\` |
| open-webui 容器管理 | `bh open-webui start|stop|restart|status|logs` |
| OVMS 容器管理 | `bh ovms start|stop|restart|status|logs` |

OVMS 保持 wslc 容器运行。既有 A/B 测试显示它与 Windows native 的性能差异不足 1%，因此没有迁移运行形态。

## 10. 百花 WebUI 生成工作室（`/studio`）

六模态也可在百花 WebUI 的「AI 实验室 → 生成工作室」页面使用，不必再单独打开 open-webui 或 studio 脚本。页面把提示词、图片、时长/尺寸暴露为主参数，seed / steps / 负面提示词收进高级区，任务在服务端串行队列执行。

| 能力 | 工作流模板 | 后端 |
|---|---|---|
| 文生图 | `qwen21-turbo-ov.json` | ComfyUI :8188 |
| 图生图 | `qwen-image-edit.json`（默认）/ `flux-kontext-edit.json` | ComfyUI :8189 |

- **文生图画质参数**（2026-12-01 实测）：默认尺寸从 512 提到 **768**（512 下山寺建筑/衣纹细节明显不足）；**8 步固定**——`OVQwen21TurboSampling.steps` 的可选值只有 `[8]`（官方 Turbo sigma schedule），传别的值 ComfyUI 直接校验失败，故不再让用户改写步数，WebUI 高级区对文生图隐藏步数输入。
  - **短提示词自动画质增强**：`EnhancePrompt`（默认 true，API/MCP/WebUI 均可关）对 <60 字且未自带画质词的提示词追加"主体清晰突出，电影级构图与光影，细腻纹理，超高清细节，8K，杰作，氛围感强"。实测提示词"道祖老子登临老君山，仙气飘飘"直接提交只出普通山景（**老子人物缺席**）；补后缀后 768 出图人物/云海/金顶齐全。实际提交词回填任务 `effective_prompt`，页面任务卡片可见。
  - **负面词作用有限**：Turbo 节点 `cfg=1.0` 时不做负向预测（tooltip: "Higher CFG enables a second, negative prediction each step and is an experiment"），画质主要靠正向描述+分辨率，负面词只作兜底（已从模板里清掉残留的蜘蛛侠专用负面词）。
| 文生视频 | `wan21-t2v.json` | ComfyUI :8189 |
| 图生视频 | `wan22-i2v.json` | ComfyUI :8189（seed=42） |
| 图生文 / 视频生文 | 视觉端点 `/v1/chat/completions` | 按平台路由：macOS 优先 MLX-VLM :8011，Windows/Linux 用 OVMS :8000（失败按优先级回退） |

后端 API 统一挂在 `/api/studio/*`（status / generate / task / upload / results / gallery / presets / service），契约定义在 `Baihua.Contracts.Draw.StudioDtos.cs`，前后端共用。

配置在 `appsettings.json` 的 `ComfyStudio` 节：两个 ComfyUI 地址、视觉端点（`VisionEndpoints` 或 `OvmsUrl`/`MlxVisionUrl` 默认推导）、启动脚本路径、资源/数据目录、任务超时。工作流与灵感库资源位于 `services/Baihua.Core/ComfyStudio/`，模型文件名变动时通过 `ModelOverrides` 覆盖，不改工作流 JSON。

**服务启停不再互斥**：启动 :8188 或 :8189 时不会停止另一个实例（本机实测可以同开）。但任务队列保持单 worker 串行，避免同时提交多个 GPU 重任务。服务页面的「启动 / 停止」按钮调用 `start-comfy-*.ps1` 与 `bh ovms`；未配置脚本时按钮会立即报错（不再"假装启动"），启动脚本秒退时会把退出码与输出回给页面，脚本输出同时落到 `comfy-studio/logs/studio-service-*.log` 便于排查。

数据与历史：上传图片、生成结果和 `manifest.json` 历史清单默认落在 `%BAIHUA_HOME%\comfy-studio\`（未设置 `BAIHUA_HOME` 时在系统临时目录），与 open-webui 的数据卷相互独立。

## 11. MCP 工具（`mcp__baihua__studio_*`）

六模态已通过百花内置 MCP（`/mcp`，streamable-http）暴露给 DSH / Claude Desktop / Cursor 等 MCP 客户端。实现见 `services/Baihua.Modules.Family/Services/Mcp/BaihuaStudioTools.cs`，注册在 `Baihua.Server/Program.cs` 的 `WithTools<BaihuaStudioTools>()`。工具进程内直调 `ComfyStudioService`，与 WebUI 和 `/api/studio/*` 共用同一套队列与结果存储。

| 工具名 | 用途 |
|---|---|
| `baihua_studio_status` | 服务就绪状态、队列深度、运行任务、能力清单；提交前先确认后端就绪 |
| `baihua_studio_generate` | 提交任务，返回 `task_id`（不阻塞等待），参数 kind/prompt/image_paths/高级参数 |
| `baihua_studio_task` | 按 `task_id` 轮询进度与结果，建议 5-10 秒一次直至终态 |
| `baihua_studio_presets` | 灵感库 61 条提示词，可作为 prompt 来源 |
| `baihua_studio_gallery` | 最近生成历史 |
| `baihua_studio_service` | 启动/停止依赖服务（text2image/edit/video/vision） |

注意：

- **生成是异步两步**：`generate` 只入队返回 `task_id`，必须再用 `baihua_studio_task` 轮询拿结果，不要在单次 MCP 调用里等生成完成（分钟级任务会超时）。
- **图片走服务端本地路径**：`image_paths` 为百花服务所在机器上可读的文件绝对路径，多张用英文逗号分隔（vision 1 张、video2text 按顺序 6 张、edit/i2v 1 张）。工具会读文件并存入工作台上传区，不通过 MCP 传 base64（避免爆 token）。跨机场景需先把图片放到服务端或使用 `/api/studio/upload`。
- `kind` 取值：`text2image` / `edit` / `t2v` / `i2v` / `vision` / `video2text`。
- 这与 DSH 插件的 `baihua_draw` / `baihua_draw_video`（算力池网关、仅文生图/文生视频）是两套入口：前者是百花内置 MCP 的六模态能力，后者走跨机绘图网关，互不冲突。
- MCP 结果地址：配置 `ComfyStudio:PublicBaseUrl`（如 `http://192.168.3.9:8788`）后，`baihua_studio_task` / `baihua_studio_gallery` 返回的 `url` 会拼成完整可访问地址，供跨机 MCP 客户端直接下载；留空则返回相对路径（同机够用）。

## 12. 存储与生命周期

落盘目录（默认 `%BAIHUA_HOME%\comfy-studio\`，可用 `ComfyStudio:DataDirectory` 覆盖）：

```
comfy-studio\
├── uploads\yyyy-MM-dd\   # 上传原图（GUID 命名，按日期分目录）
├── results\yyyy-MM-dd\   # 生成图片/视频（GUID 命名，按日期分目录）
└── manifest.json         # 画廊清单（最近 MaxResults 条）
```

- **按日期分目录**：2026-11-30 起写入 `results/yyyy-MM-dd/`，URL 为 `/api/studio/results/{date}/{name}`；读取端兼容旧的扁平布局，历史文件无需迁移。
- **自动清理**：`RetentionDays`（默认 30，0 = 永久保留）控制文件保留天数。服务启动时与每次生成完成后清理 `results/`、`uploads/` 下超过保留期的文件及空目录，依据文件 `LastWriteTime`。清理失败只记告警、不影响生成。
- **统一历史**：每次生成成功后同时写入 `ComfyArtworks` 数据库表（`IComfyArtworkStore`），与 `/api/comfy/*` 绘图共用一套历史；`manifest.json` 只作 Studio 画廊的快速缓存（最多 `MaxResults` 条，默认 60）。`bh backup` 会连同 `comfy-studio` 一起备份。
- **注意**：`bh stop` 不会清理这些文件；需要立即释放磁盘时，调大清理频率或手动删除对应日期目录（服务会在下次生成时重建）。

- **图生图支持多参考图**：可上传 1–3 张参考图（Qwen-Image-Edit 的 `TextEncodeQwenImageEditPlus` 原生接受 image1/image2/image3），第一张决定输出构图；超过 3 张会被拒。图生视频（Wan2.2 TI2V）只有 `start_image` 一个输入，**仍是单张**；多图首尾帧需要 FLF2V 模型（本机未安装）。
- **图生图原生中文**（2026-12-01 切换）：图生图已从 FLUX.1 Kontext（T5-XXL 只认英文，中文会原图直出）改为 **Qwen-Image-Edit 2509 fp8**，文本编码器 `qwen_2.5_vl_7b_fp8_scaled` 原生理解中文指令，中文提示词直接提交（`PromptTranslateEnabled` 默认关）。
  工作流 `qwen-image-edit.json`：UNETLoader(qwen_image_edit_2509_fp8_e4m3fn) → **LoraLoaderModelOnly(Qwen-Image-Edit-2509-Lightning-8steps-V1.0-bf16，强度 1.0)** → CLIPLoader(qwen_image, qwen_2.5_vl_7b) → VAEEncode(参考图) + TextEncodeQwenImageEditPlus(中文 prompt + 参考图) → KSampler(cfg=1, euler/simple, **8 步**) → VAEDecode。
  **必须用 Lightning LoRA**：原版 2509 官方模板是 20 步 / cfg 2.5，本机 16GB XPU 上每步约 100 秒、20 步要半小时；早期 4 步 cfg 1 无 LoRA 时虽能改图但面部走形、手臂融化、海面条纹伪影（欠采样＋无引导所致，不是模型能力问题）。8 步 + Lightning LoRA 实测画质恢复正常。步数范围钳制 4–16。
  LoRA 850MB 从 ModelScope `Jiangdi/Qwen-Image-Edit-2509-Lightning-8steps-V1.0-bf16` 下载，硬链接到 `models/loras/`，与缓存共用一份。
- **图生图可选模型**（2026-12-01，WebUI/API/MCP 均支持）：提交图生图时传 `model`：
  - `qwen`（默认）：上述原生中文路径，质量高但 20GB 模型占内存大、约 16 分钟/张。
  - `flux`：走保留的 `flux-kontext-edit.json`（FLUX.1 Kontext fp8 12GB，DualCLIPLoader + FluxGuidance + ReferenceLatent 多参考图），约 3-4 分钟/张省资源。**选 flux 时强制英译**（无视 `PromptTranslateEnabled` 开关），因为 T5/CLIP 只认英文；译文回填任务卡片 `translated_prompt`。
  - 页面的「Qwen · 中文/精细」/「FLUX · 英文/快速」按钮切换；MCP `baihua_studio_generate` 传 `model="flux"`；任务查询结果带 `model` 字段。其它能力（文生图/视频）传 model 无效。
  手动「英译」按钮保留作兼容（FLUX 提交会自动英译，Qwen 通常无需）；文生图（Qwen）与视频（umt5）本身懂中文，不翻译。
- **最近生成**：每条记录有「查看」（弹窗看大图/视频/文本 + 提示词 + 下载）与「删除」（二次确认，结果文件一并删除）；列表标题右侧有「打开文件夹」——在**宿主机**的文件管理器里打开结果目录（`GET /api/studio/folder` 返回路径、`POST /api/studio/folder/open` 打开；只接受根目录或 `yyyy-MM-dd` 子目录，拒绝任意路径；服务端无图形界面时会把路径显示出来）。删除不会动上传的原图。
- **失败分类**：任务错误带 `error_code`（`oom` / `timeout` / `bad_image`），页面据此给可执行提示（停服务释放显存、降低尺寸、换一张图）。

## 14. 存储位置与垃圾清理

- **我们的数据**（`ComfyStudio:DataDirectory`，留空 = `%BAIHUA_HOME%\comfy-studio`，再兜底系统临时目录）：
  - `uploads/yyyy-MM-dd/<32位hex>.<ext>`：上传的原图（按 data URL 的 MIME 定后缀）；
  - `results/yyyy-MM-dd/<32位hex>.<ext>`：生成结果（从 ComfyUI 取回后另存一份）；
  - `manifest.json`：画廊清单（最多 `MaxResults` 条，默认 60）。
- **保留期**：`RetentionDays`（默认 30，0 = 永久）。清理在**服务启动时**、**每次生成成功后**、**删除历史后**触发，删除 `uploads/`、`results/` 下超期文件并移除空日期目录。
- **页面移除缩略图会立即删服务器文件**（`DELETE /api/studio/uploads/{id}`）：被排队/运行中任务引用的不删（会提示"该图已被任务引用"），其余立刻回收，避免"选了又删"留垃圾。
- **ComfyUI 侧的副本**：每次上传都会在 ComfyUI 的 `input/` 里留一份（文件名就是我们的 32 位 hex 名）。配置 `ComfyInputDirectory`（本机为 `C:/Users/lumin/Documents/comfy/ComfyUI/input`）后，上面同样的清理时机会按 `ComfyArtifactRetentionDays`（默认 3 天）删除**只匹配 32 位 hex 命名**的文件——用户自己放进 input 的图片（`cat.png`、`example.png`）和其它工具（open-webui 的带横线 uuid）不动。
- **ComfyUI 的 `output/` 不由我们清理**：那是 ComfyUI 自己的历史；我们把结果取回并另存到 `results/`，需要时可在 ComfyUI 界面里自行清理。

## 13. 服务启停策略（按需启动）

ComfyStudio 把三个后端服务（文生图 :8188、图生图/视频 :8189、视觉理解端点）当作可按需拉起的资源：

- **按需自动启动**（`ComfyStudio:AutoStartServices`，默认 true）：任务执行前探测目标服务，未就绪则自动拉起并轮询等待就绪（`AutoStartWaitSeconds`，默认 600 秒）。**所以用图生图/视频不需要先手动点启动**——任务会自己把 :8189 拉起来，任务卡片会显示"正在自动启动 … 已等待 N 秒"；页面轮询同时刷新服务状态。探测→启动在 `_serviceLock` 内串行，多个任务同时到来不会重复启动同一个服务。注意显存：:8188、:8189、OVMS 三者同开可能 OOM（届时任务会给出"显存不足"提示，建议先停掉不用的服务）。
- **手动启停**：生成工作室页顶部的服务面板**按后端实例**展示——共 3 张卡：文生图（:8188）、**图生图 / 视频生成（:8189，同一个 ComfyUI，一张卡一个按钮）**、视觉理解（端口与分组取当前平台的主视觉端点：macOS 默认 `:8011` / `mlx-vlm`，Windows/Linux 默认 `:8000` / `ovms`）。点启动后按钮显示"启动中 Ns"、面板下方出现进度条（已等待秒数 / 就绪耗时 / 失败原因），并每 3 秒刷新状态（ComfyUI 冷加载需 1-4 分钟）；手动点「刷新」会绕过 2 秒缓存并显示更新时间/耗时。手工停止某个实例时，正在使用它的任务会一起中断（避免任务继续轮询、状态面板还显示就绪）。也可通过 MCP `baihua_studio_service` 或 API `POST /api/studio/service/{name}/start` / `POST /api/studio/service/{name}/stop` 操作。
  > 路由注意：属性路由里 `{action}` 是保留 token（按动作名匹配），**不要**写成 `service/{name}/{action}`，否则 /start /stop 一律 404（`StudioRoutesTests` 有回归锁）。
- **同开不互斥**：启动 :8188 不会停止 :8189（本机实测可共存），任务队列仍单 worker 串行，避免同时提交多个 GPU 重任务。共享 :8189 的 edit 与 video 停其一会同时停止该端口的服务。
- **配置**：`StartOvScript` / `StartMainScript` 指向 `~\.baihua\comfyui-integration\start-comfy-*.ps1`（已按本机路径写入 appsettings）；`BhScript` 留空时自动查找 `%BAIHUA_HOME%\bin\bh.ps1` 或从程序集目录向上找仓库 `tools\bh\bh.ps1`（macOS/Linux 找 `bh.sh` 并用 `/bin/bash` 执行），用于 `bh ovms start/stop` / `bh mlx-vlm start/stop`。脚本缺失时按需启动会失败并在任务错误中提示，不会静默挂起。

### 13.1 多平台视觉端点（macOS / Windows / Linux）

视觉理解与发票 OCR 共用 `ComfyStudioVisionClient`，端点由 `VisionEndpointResolver`（`services/Baihua.Core/Services/ComfyStudioVisionEndpoints.cs`）解析：

- **`VisionEndpoints` 非空时优先**：只保留 `Enabled=true`、`Platforms` 匹配当前系统、`BaseUrl`/`Model` 非空的条目；按 `Priority` 升序（同优先级按配置顺序）调用，失败自动回退下一个。无匹配条目时抛出可读错误（提示检查 Enabled / Platforms / BaseUrl / Model）。`Platforms` 为空或 `*` 表示全平台；平台别名 `macos/mac/osx/darwin`、`windows/win/win32/win64`、`linux` 自动归一化。
- **留空则推导默认**：macOS 先加 MLX-VLM（`MlxVisionUrl` / `MlxVisionModel`，默认 `http://127.0.0.1:8011` / `mlx-community/Qwen3-VL-4B-Instruct-4bit`，优先级 10），再加 OVMS（`OvmsUrl` / `VisionModel`，默认 `http://127.0.0.1:8000` / `qwen3-vl-4b`，优先级 20）；Windows/Linux 只有 OVMS。`MlxVisionUrl=""` 可在 macOS 上关掉默认 MLX 端点。
- **端点字段**：`Id`（也作为状态分组，如 `mlx-vlm`/`ovms`）、`Label`（日志/错误里的展示名）、`BaseUrl`（带不带 `/v1` 均可，自动拼成 `/v1/chat/completions`）、`Model`、`Enabled`、`Platforms`、`Priority`、`Runtime`、`ApiKey`（可选 Bearer，远程服务用）、`TimeoutMinutes`（0 = 沿用 `VisionTimeoutMinutes`）。`Runtime` 留空时按 `Id` 推导（`mlx`/`mlx-vlm` → `mlx-vlm`，`ovms` → `ovms`）。
- **调用与报错**：每次请求按解析顺序依次尝试；连接失败 / HTTP 错误 / 超时 / 响应缺字段都回退下一个；单个端点失败保留原异常，全部失败汇总为一条错误并列出每个端点的地址、模型与失败原因。调用方取消不会继续尝试后续端点。成功结果带实际命中的端点，OCR 日志会记录端点与模型。
- **启停与探测**：服务状态里的视觉端口/分组取**主端点**（优先级最高）；`POST /api/studio/service/vision/start|stop` 只会对本机且 `Runtime` 为 `mlx-vlm` 或 `ovms` 的端点执行对应 `bh` 命令（远程地址或未配置受支持运行时报可读错误），探测也只看主端点。`bh.sh` 在 macOS/Linux 用 `/bin/bash` 执行，Windows/`.ps1` 走 `pwsh`。
- **默认配置**：`services/Baihua.Server/appsettings.json` 里的 `VisionEndpoints` 已列出 macOS 的 `mlx-vlm` 与全平台的 `ovms`；新增远程 OpenAI 兼容视觉服务时追加一条 endpoint 即可（例如 `Platforms: ["*"]`、`Priority: 1`、`ApiKey`、`TimeoutMinutes`），无需改代码。
- **平台准备**：macOS 用 `bh mlx-vlm install` 准备 MLX-VLM（见 `docs/MACOS_NATIVE.md`）；Windows/Linux 用 OVMS（`bh ovms install`）。某个视觉端点不可用时，发票 OCR 与工作台会返回明确的失败提示，不影响其它功能。
