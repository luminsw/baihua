# 图生 3D 接入百花：待办与结论

> 状态：**未接入，仅有调研结论**（2026-12-25）。本文替代一次性实现，等有明确需求时按下面的清单推进。
> 相关文档：`docs/COMFY_MULTIMODAL.md`（六模态工作台的现行配置与用法）。

## 一、结论：不整仓合并，只认领“图生 3D”这一个能力

`C:\Users\lumin\game\ComfyUI-OpenVINO`（Mac 上是 `~/Developer/lumin-comfy`）**不应该合并进百花仓库**，理由按重要性排列：

1. **它不是代码库，是挂在华为云 CodeHub 上的对外教程站**（Apache-2.0，`index.html` + 每模型一目录的图文教程 + 实测数据）。百花是私有部署仓，合并会把公开发布物和私有服务仓混在一起，两套 CI（CodeHub 静态站 / GitHub Release）也会互相触发。
2. **依赖在代码层面已经断开**。`ComfyStudioService.cs:24` 注释写明“参照 ComfyUI-OpenVINO/studio/server.py 的编排逻辑，用 .NET 原生组件重写”，工作流也是 C# 内嵌（`ComfyStudioWorkflows.cs`），不读那边的 `studio/workflows/*.json`。合并不会减少任何真实依赖。
3. **体积不可叠加**：磁盘 43.3 GB，其中 41.5 GB 是 `Qwen-Image-2.1-Turbo/runtime/`（venv + ComfyUI + 权重，已被 `.gitignore` 排除）；git 实际跟踪 136 MB / 744 文件，大头是 benchmark 证据图。百花目前只有 33 MB / 1208 文件。
4. **生命周期不同**：那边在持续换模型（MOSS-Image → Qwen-Image-2.1 → TripoSR / TripoSG）并产出 benchmark，每次都要动主仓。

**真实依赖只有两条**：`HTTP :8188/:8189` 和“磁盘上某个模型与运行时目录”。两者都与“是否合并仓库”无关。

### 唯一值得接的能力

百花 studio 现有能力是 `text2image / edit / t2v / i2v / vision / video2text`，**没有图生 3D**。而模型仓里跑通了两个图像→网格后端，且产物是“可直接进游戏的 glb”（对应 `山海争霸` 的资产管线）。这是唯一的接入口。

## 二、链路分层：哪些该 C# 化，哪些必须留 Python

| 来源 | 做的事 | 判断 |
|---|---|---|
| `TripoSR/scripts/inference_triposg_mac.py`（70 行）/ `image_to_3d.py` 的编排部分 | 选设备、传参、串联步骤、导出 | **必须 C# 化**——编排本就是 studio 的职责 |
| `TripoSR/scripts/pad_object.py` | 裁白边 + 居中留白 28%（修 FLUX 出图顶边导致轮廓残缺） | **值得 C# 化**，ImageSharp 约 30 行，且是所有图生 3D 的通用前置 |
| `TripoSR/scripts/pack_mesh.py` | glb → 量化内联 JS 模块（`{p,n,c,i}`） | **值得 C# 化**——直接喂“山海争霸”的资产管线，纯数据变换 |
| `TripoSR/vendor/preview.py` + ImageMagick montage | Blender 渲四视角 + 拼 2×2 | **可 C# 化**（SkiaSharp 正交投影）以砍掉 Blender + ImageMagick 两个重依赖；代价是渲染质量降级 |
| `triposg/` 整包、`TripoSR/vendor/run.py`、`briarmbg.py` | 模型推理（1.5B rectified flow / 0.5B TSR / RMBG） | **不可 C# 化**，就是模型本身 |
| `TripoSG/scripts/image_process.py` | 抠图 + RMBG 归一化 + 双路 resize + Otsu + `remove_small_objects(200)` + bbox + padding | **必须留 Python**：与模型输入强耦合，任何偏差都会让输出几何变形 |
| `to_game.py` 的减面（pymeshlab 二次误差边折叠）、削底裙边（`slice_mesh_plane`+cap）、顶点色回填（scipy cKDTree） | 网格几何处理 | **留 Python**：C# 无等价库，硬写不值得 |
| `assemble_scene.py` | Blender 场景组装出效果图（程序化地形、黄金时刻打光） | **不接**：美术出图，不是服务能力 |
| `TripoSG/.git`、`assets/`(18 MB)、`outputs/`、`__pycache__` | — | 不接 |

## 三、环境事实（2026-12-25 实测）

### Windows（本机 DESKTOP-M2BD5HT）

- TripoSR 权重在：`game\ComfyUI-OpenVINO\TripoSR\weights\{model.ckpt, config.yaml}`（约 1.5 GB）。
- **TripoSR 没有自己的 venv**，也没有装 torch 的系统 Python（3.12 / 3.13 / 3.14 全部 `import torch` 失败）。
- 实际可用的解释器是**复用 ComfyUI 的 venv**：
  `game\ComfyUI-OpenVINO\Qwen-Image-2.1-Turbo\runtime\.venv\Scripts\python.exe`
  — Python 3.12.14、torch 2.11.0+xpu（`xpu.is_available() = True`）、xatlas 0.0.11、scikit-image 0.26.0、rembg 2.0.89、trimesh 5.2.2、onnxruntime 1.32.0、scipy 1.18.1、numpy 2.4.6。
- `torchmcubes` 未安装，靠 `vendor/torchmcubes.py` 用 scikit-image 的 marching cubes 顶替（注意它做了 `(x,y,z)→(z,y,x)` 翻转，否则模型会镜像扭曲）。
- Blender：`C:\Users\lumin\tools\blender-5.3.0\blender-5.3.0-windows-x64\blender.exe`；ImageMagick：`C:\Program Files\ImageMagick-7.1.2-Q16-HDRI\magick.exe`。
- 历史产物（可作对照）：`TripoSR\outputs\*.glb` 约 0.5–0.6 MB/个，上次记录 `meta.json` 为 320 分辨率 / 6000 面。

### macOS（Mac Mini）

- 仓库在 `~/Developer/lumin-comfy`，比 Windows 版多 `FLUX.1-MLX/`（Mac 专有的 MLX 文生图板块）。
- **`TripoSG/pretrained_weights/` 已清空**，只剩 `outputs/` 里 4 个 `*_sg.glb`（约 360 KB/个）和四视角预览 → 曾经跑通过，权重后被清理。
- `studio/server.py` 里**没有任何 triposg 引用**，即 TripoSG 只是离线 CLI 跑通，从未接入 studio。
- TripoSG 的 `requirements.txt` 钉死 `numpy==1.22.3`，与现代 torch 冲突——这正是需要 `inference_triposg_mac.py` 这份 Mac 专用脚本的原因（它自选 MPS、关掉 CUDA 专属 flash 解码）。

### 许可证（重要）

- TripoSR：`vendor/LICENSE` = MIT（Tripo AI & Stability AI），可商用。
- TripoSG：顶层 MIT，但 `NOTICE` 声明内含 **FlashVDM（腾讯混元社区许可，明确不适用于欧盟/英国/韩国）**，且内置 `triposg/LICENSE` 就是那份腾讯协议。
- **RMBG-1.4 是 `bria-rmbg-1.4` 非商用许可**。TripoSG 链路的抠图默认用它——若要把图生 3D 做成对外/商用服务，这一步必须换掉（例如改用百花已有的 OVMS 视觉模型，或要求用户自备透明底图）。

## 四、待办清单

### P0｜fast 档（TripoSR）接入 studio

目标：`/studio` 多一张「图生 3D」能力卡，上传一张图 → 出 glb + 四视角预览。

1. `Baihua.Contracts/Draw/StudioDtos.cs`：能力标识加 `three`；`StudioGenerateRequest` 加 `Quality`（`fast`/`hq`）；`StudioResultFileDto.Type` 支持 `model`。
2. `Baihua.Core/Services/` 下新建 `ThreeD/` 模块（见第五节接口草案）。
3. `ComfyStudioService` 接入点（照 `vision` 那条“不走 ComfyUI”的先例）：
   - `Capabilities` 加一项：`Kind="three"`、`NeedsImage=true`、`Result="model"`；
   - `IsValidService` 加 `"three"`；`ProbeServiceAsync` 加 `case "three"` → 探测环境（无端口）；
   - `StartCoreAsync` 的 `"three"` 分支直接 return（无常驻进程，环境齐备即就绪，同 `lumin-comfy/studio/server.py` 的 `probe_three()`）；
   - `ServiceLabels` 加 `["three"]="图生 3D"`；`ServicePort` 返回 0；
   - `Submit` 里“必须填提示词”的例外加 `three`（3D 不靠提示词）；
   - `RunTaskAsync` 分发：`three` → 新增 `RunThreeDAsync`；
   - `StudioTask.BuildSteps` 加 3D 模板：`service(检查 3D 环境) → upload(准备图片) → infer(重建网格) → preview(渲染预览) → save(保存 glb)`；
   - `CapabilityLabels` 加 `["three"]="图生 3D"`。
4. `FamilyModule.cs` 注册（`Configure<ThreeDOptions>` + 三个单例）。
5. `appsettings.json` 加 `ThreeD` 节（与 `ComfyStudio` 平级）。
6. 前端 `Baihua.Web/Pages/Studio.razor`：能力卡 + glb 就地旋转查看（three.js + GLTFLoader 约 500 KB，可从 `lumin-comfy/studio/web/vendor/` 取）。

### P1｜hq 档（TripoSG）

前置：先把权重补回 `TripoSG/pretrained_weights/TripoSG`，并解决 `numpy==1.22.3` 的环境隔离（必须独立 venv，不能与 ComfyUI runtime 混）。

- Mac 必须走 `scripts/inference_triposg_mac.py`；官方 `inference_triposg.py` 写死 cuda/float16，Mac 直接报错。
- 两个脚本内部都会 `snapshot_download`，接入后要用 `HF_HUB_OFFLINE=1` 拦住——缺权重时明确失败，而不是卡在几十 GB 下载上。
- TripoSG 输出轴向与 TripoSR 不同，**不能套用 `to_game.py`**（它假设 x 轴竖直）。

### P2｜游戏资产导出

- `pack_mesh.py` → C#：glb 顶点/法线/顶点色量化 + Uint16/Uint8 索引位宽 + 内联 JS 模块输出。
- `pad_object.py` → C#：裁白边 + 28% 居中留白（所有图生 3D 的通用前置）。
- 可选：用 SkiaSharp 替换 Blender + ImageMagick 做四视角预览，去掉两个外部依赖。

## 五、接口设计草案（未落地，留档）

核心诉求：**一套 interface，不同平台不同实现**。三个接口，各解决一个维度的差异：

```
IImageToMeshBackend      质量档位：fast(TripoSR) / hq(TripoSG) / 未来 Rodin、Hunyuan3D
IThreeDPlatform          操作系统：windows(xpu) / macos(mps) / linux(cuda)
IThreeDPreviewRenderer   渲染方式：Blender / 未来的 C# 软渲染
```

关键取舍（避免过度设计）：

- **平台差异只在两处**：解释器/外部工具的候选路径，以及默认推理设备。子进程执行（UTF-8 编码、超时、取消、逐行回吐）由 `ThreeDPlatformBase` 实现一次，三个子类只覆盖候选路径——不把编排逻辑复制三份。
- **加平台 = 一个新类 + 工厂一个分支**，业务层不动。
- 候选路径一律“一级目录枚举 + 固定相对路径”，**绝不递归扫模型目录**（`runtime/` 是 41 GB / 7 万文件，状态面板每 2 秒探测一次会把磁盘打满）。
- 只有 `IThreeDPreviewRenderer` 需要“缺失时降级”（没 Blender 就只出 glb），因为它本来就是可选的；其余失败一律明确报错，不静默降级（尤其不能“以为用的 hq 其实是 fast”）。

两个必须验证过的实现细节（已在草案中处理，落地时别丢）：

- `Process.WaitForExitAsync` 返回时异步输出事件可能未派发完，**必须再调一次 `WaitForExit()`** 把流读干净，否则输出缺尾。
- Windows 上 Python 输出默认跟 OEM 代码页（简中 936），需要同时设 `PYTHONUTF8=1` / `PYTHONIOENCODING` 与解码编码。

## 六、踩坑记录

1. **TripoSR 在 Windows 上能跑通的前提是借 ComfyUI 的 venv**。给用户装独立环境时，`torch`（xpu 版）+ `xatlas` + `rembg` 三件套缺一不可，`rembg` 还会带 onnxruntime。
2. **`--device` 必须显式给**。Windows 上默认值不可靠，实测需 `--device xpu`。
3. **模型初始化偏慢**：本次尝试端到端复核时，进程在 `Initializing model ...` 阶段输出后就超过 5 分钟没有新日志（XPU 首次编译），未完成端到端验证。因此“fast 档秒级出图”这个数字来自历史产物（`outputs/meta.json` 记录 320 分辨率），**落地前要重新实测并记录**。
4. **别用管道去接长时 Python 进程的输出**（`| Select-Object -Last N` 会缓冲到进程结束，看起来像卡死）。重定向到文件再 tail。
5. TripoSG 的 glb 只有约 360 KB（默认 `--faces -1` 不减面），而 TripoSR 的约 550 KB——体积不是质量指标，验收要看画面。