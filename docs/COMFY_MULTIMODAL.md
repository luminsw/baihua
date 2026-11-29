# 本机 ComfyUI 六模态使用指南

本文说明如何在这台 **Windows + Intel Arc 130T（16 GB 共享显存）** 机器上使用已经接好的六种能力。入口统一为 **open-webui**，底层由两个 ComfyUI 实例和 OVMS 提供模型能力。

> 这是本机现行配置的使用文档，不是通用部署教程。模型、脚本和工作流位于 `%USERPROFILE%` 与 `C:\Users\lumin\game`；迁移机器后需要先调整路径。

## 1. 能力与模型

| 能力 | open-webui 模型 ID | 实际模型 | 所需服务 |
|---|---|---|---|
| 文生图 | `comfyui-ov-local:` | OpenVINO Qwen-Image 2.1 Turbo int8 | ComfyUI :8188 |
| 图生图 | `comfyui-main-local:` | FLUX.1 Kontext Dev fp8 | ComfyUI :8189 |
| 文生视频 | `comfyui-wan-t2v:` | Wan2.1 T2V 1.3B | ComfyUI :8189 |
| 图生视频 | `comfyui-wan-i2v:` | Wan2.2 TI2V 5B | ComfyUI :8189 |
| 图生文 | `qwen3-vl-4b` | Qwen3-VL-4B-Instruct int4 OV | OVMS :8000 |
| 视频生文 | `qwen3-vl-4b` | 同上，使用六帧有序图片输入 | OVMS :8000 |

open-webui 地址：<http://127.0.0.1:8080>。

**当前视频生文不是原生 MP4 理解。** 当前部署的 OVMS 对 `video_url` 返回 `Unsupported content type`，需要先抽六帧，再按时间顺序上传图片。

## 2. 最重要的使用约束

1. **GPU 重任务串行执行。** 使用 ComfyUI 前停止 OVMS；使用 OVMS 前停止两个 ComfyUI。不要同时提交多个生成任务。
2. 图生图、文生视频、图生视频共用 :8189。**切换 FLUX / Wan2.1 / Wan2.2 模型族时重启 :8189**，避免旧模型继续占用显存。
3. 视频保持 **480×320、3 秒、16 fps、49 帧**。不要直接提高到 832×480 或 5 秒，本机已验证会 OOM。
4. 图生视频当前固定 **seed=42**，用于规避 Arc XPU 上部分随机种子造成的块状伪影。
5. HTTP 200 只代表生成完成，不代表结果合格。图片要看画面，视频要抽帧检查，理解任务要核对语义。

## 3. 启动与停止

open-webui 可以保持运行：

```powershell
bh open-webui start
bh open-webui status
```

下面 ComfyUI 命令使用 `-Foreground`，便于在当前终端查看日志并用 `Ctrl+C` 停止。此模式不提供 127.0.0.1 回环中继，健康检查使用 `172.30.208.1`；open-webui 容器也是通过该地址访问。

### 3.1 文生图：启动 :8188

```powershell
bh ovms stop
pwsh -File "$HOME\.baihua\comfyui-integration\start-comfy-ov.ps1" -Foreground
```

另开终端检查：

```powershell
Invoke-RestMethod http://172.30.208.1:8188/system_stats
```

用完后在运行 ComfyUI 的终端按 `Ctrl+C`。

### 3.2 图生图、文生视频、图生视频：启动 :8189

先停止 :8188 和 OVMS，再运行：

```powershell
bh ovms stop
pwsh -File "$HOME\.baihua\comfyui-integration\start-comfy-main.ps1" -Foreground -LowVram -CpuVae
```

`-LowVram -CpuVae` 不要省略，尤其 Wan2.2 图生视频需要 CPU VAE 避免解码 OOM。

另开终端检查：

```powershell
Invoke-RestMethod http://172.30.208.1:8189/system_stats
```

用完后按 `Ctrl+C`。切换另一种模型族时，也先停止再重新执行同一条启动命令。

### 3.3 图生文、视频生文：启动 OVMS

先停止 :8188 和 :8189，再运行：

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

- **文生图**：选择 `comfyui-ov-local:`，输入提示词。已验证默认尺寸为 512×512。
- **图生图**：选择 `comfyui-main-local:`，上传原图并描述修改要求。例如：`Turn the photo into a watercolor painting, keeping the same composition`。
- **文生视频**：选择 `comfyui-wan-t2v:`，输入主体、动作和场景提示词。
- **图生视频**：选择 `comfyui-wan-i2v:`，上传起始图片并描述运动。尺寸和时长保持默认值。
- **图生文**：在普通聊天中选择 `qwen3-vl-4b`，上传一张图片，再提问。例如：`请描述图片中的动物、毛色、姿势、位置和光线。`
- **视频生文**：按第 5 节抽帧，在普通聊天中选择 `qwen3-vl-4b`，按顺序上传六张图片并明确说明它们来自同一视频。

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

1. 停止 OVMS 和另一个 ComfyUI。
2. 确认 :8189 启动参数包含 `-LowVram -CpuVae`。
3. 视频恢复为 480×320、3 秒、49 帧。
4. 切换模型族时重启 :8189，不要连续堆积多个模型或任务。

### 图生视频出现块状伪影

确认当前 `wan22-i2v.api.json` 使用 seed=42，并且 open-webui 图生视频连接没有重新添加随机 seed 映射。修复后重新应用连接配置。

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
