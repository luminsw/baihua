# 百花 · mac 实机验收（第 4 轮）

- 版本：b94ed86
- 时间：2026-12-16 12:19
- 环境：macOS 27.2.1（Build 26B131）、Mac mini（Mac18,5，Apple M6，16 GB）、屏幕 1920x1080
- 安装状态：C（见第 1 节）
- 一句话结论：双击入口（通过）

## 0. 开工前自证：系统与用户目录

```text
$ uname -s
Darwin
$ sw_vers -productVersion
27.2.1
$ echo $HOME
/Users/yanglumin
```

## 1. 初始安装状态（执行 bh install 前）

```text
$ which bh
/Users/yanglumin/.local/bin/bh

$ bh status
[bh] server: running pid=68350 plist=/Users/yanglumin/Library/LaunchAgents/com.baihua.server.plist
[bh] webui: running pid=64881 plist=/Users/yanglumin/Library/LaunchAgents/com.baihua.webui.plist
[bh] health: server OK (8788)
[bh] health: webui OK (5177)
[bh] database: /Users/yanglumin/.baihua/db/baihua.db (780.0K)
[bh] git: b94ed86 (main) dirty=false

$ ls -la ~/Applications/百花.app 2>&1
ls: /Users/yanglumin/Applications/百花.app: No such file or directory

$ ls -la ~/Library/LaunchAgents/com.baihua.*
com.baihua.mlx-vlm.plist
com.baihua.mlx.plist
com.baihua.server.plist
com.baihua.webui.plist

$ git -C /Users/yanglumin/Developer/baihua rev-parse --short HEAD
b94ed86
$ git -C /Users/yanglumin/Developer/baihua status --porcelain
（空）
```

判定为 **C**：`~/Applications/百花.app` 不存在，但 `bh` 可用；因此允许执行 `bh install`。

### bh install 终端输出（EXIT=0）

```text
[install] 已安装 /Users/yanglumin/.local/bin/bh（自包含定位器，仓库改名/移动后无需重装）
[install] /Users/yanglumin/.local/bin 已在 ~/.zprofile，无需重复写入
[install] 已把 /Users/yanglumin/.local/bin 追加到 ~/.zshrc（重新打开终端或 source ~/.zshrc 后生效）
[install] launchd 单元已写入 /Users/yanglumin/Library/LaunchAgents
[install] 已创建桌面入口：/Users/yanglumin/Applications/百花.app（可在启动台/聚焦搜索「百花」打开）
[install] 服务已加载（RunAtLoad）
[install] 接下来: bh deploy（或 bh start，缺少产物会自动构建）
```

执行后：`~/Applications/百花.app` 已生成（bundle id `com.baihua.launcher`，`Contents/MacOS/baihua` 1286 字节、`Contents/Resources/AppIcon.icns` 2430576 字节）；`bh status` 仍为 server / webui 双 running、health 均 OK；此时 `~/.baihua/logs/launcher.log` 尚不存在。

## 一、双击入口验收

- 访达 / 聚焦搜索 / 启动台：**访达找到**；**聚焦搜索无法验证**；**启动台无法验证**。
  - 访达：`~/Applications` 中显示唯一图标「百花」，AX 为 `图像 百花, URL: file:///Users/yanglumin/Applications/百花.app/`。截图 `docs/ux/shots/mac/m1-01-finder.png`。
  - 聚焦搜索：⌘空格（经 Finder / System Events）未产生 Spotlight 进程或窗口；`open -a Spotlight` 报 `Launch failed ... NSPOSIXErrorDomain Code 162 ... Launchd job spawn failed`；未能获得搜索结果或截图。
  - 启动台：macOS 27.2.1（26B131）无 `/System/Applications/Launchpad.app`，仅有 `/System/Applications/Apps.app`（bundle `com.apple.apps.launcher`）；CUA / `open` 均无法打开，未能验证与截图。
- 第一次双击：**5.77 秒**观察到首页（点击时刻 12:10:31.596，含 CUA 截图耗时；`launcher.log` 在 12:10:32 即已写入），中途是否需要终端：**否**。
  - 无任何对话框弹出。
  - Safari 自动打开新窗口，最终落在 `http://192.168.3.19/`，标题「首页」。截图 `docs/ux/shots/mac/m1-03-first-open.png`。
  - `~/.baihua/logs/launcher.log` 写入 token 获取成功及 URL（URL 形如 `http://192.168.3.19/?cli-token=...`）。
- 第二次双击：先关闭 Safari 窗口（保留 Safari 进程），点击时刻 12:11:32.402，**3.29 秒**后截图已显示首页（`launcher.log` 12:11:32 追加新 token），比第一次观察值快；只出现一个「首页」窗口，无重复窗口。截图 `docs/ux/shots/mac/m1-04-second-open.png`。
- 失败原话（如有）：**无**（无错误对话框、无需终端）。
- 判定：**通过**（30 秒内出现首页，中途不需要打开终端）。

## 二、`bh dashboard` 单独行为

- 服务在跑时：
  ```text
  [dashboard] CLI token 获取成功（5 分钟内可重复打开）
  [dashboard] URL: http://192.168.3.19/?cli-token=<redacted>
  EXIT=0
  ```
  Safari 自动打开新窗口并进入 `http://192.168.3.19/` 首页（标题「首页」）。截图 `docs/ux/shots/mac/m2-01-dashboard-running.png`。
- 服务没跑时：先 `bh status`（running）→ `bh stop` 输出 `[stop] stop 完成：server webui` → `bh status`（server/webui stopped，health 无响应）→ 执行 `bh dashboard`（12:11:52 开始，12:12:00 结束，约 8 秒，EXIT=0）：
  ```text
  [dashboard] CLI token 获取失败（WebUI 未就绪？先 bh start / bh logs webui）
  [dashboard] URL: http://192.168.3.19/
  ```
  浏览器仍自动打开窗口，标题与页面仅显示 `502 Bad Gateway` / `nginx/1.31.10`，地址为 `http://192.168.3.19/`。截图 `docs/ux/shots/mac/m2-02-dashboard-stopped.png`。
- 有没有主动提示「服务未启动」：**终端有**（约 8 秒后输出 `WebUI 未就绪？先 bh start / bh logs webui`）；**浏览器页面没有**，只给了 nginx 502 页面，从执行 `bh dashboard` 到看到终端提示约 8 秒；若只看浏览器，无法从页面得知是服务没起而不是其他 502。
- 测完恢复：执行 `bh start`，输出 server ready（8788）/ webui ready（5177）/ `[start] start 完成：server webui`；`bh status` 确认恢复：
  ```text
  [bh] server: running pid=15092 ...
  [bh] webui: running pid=15108 ...
  [bh] health: server OK (8788)
  [bh] health: webui OK (5177)
  ```
  （PID 因重启变化，两个服务均恢复运行。）

## 三、两条候选缺陷结论

| 编号 | 结论（成立/不成立/无法验证） | 证据 |
|---|---|---|
| 4.1 OCR 文案 | 无法验证 | `curl -sS -m 2 http://127.0.0.1:8000/v1/models` 连接失败（exit 7），但本机视觉模型实际并未停：`lsof` 显示 `python3.1` PID 35242 监听 `*:8011`，`launchctl print gui/$(id -u)/com.baihua.mlx-vlm` 为 state=running（program `/Users/yanglumin/.baihua/mlx-vl/venv/bin/python`）。进入 公司记账 → 发票 → 新增发票，上传真实电子发票图 `/Users/yanglumin/Downloads/baihua-invoices/笔记本.png`，约 26.8 秒后界面显示成功文案「已识别并填入表单，请核对后保存；所选原件将随发票一起保存（不会自动保存）」，并预填发票号码 `26222000000083048881`、对方名称 `杨禄敏（个人）`、项目 `电子计算机*笔记本电脑`、税率 `0.01`、不含税金额 `5345.54`、税额 `53.46`、价税合计 `5399.00`；无红字，未出现「这不是可识别的发票」。任务书「8000 无响应=视觉模型没在跑」的前提在 mac 上不完整，未能在允许的启停范围内制造「服务挂了」分支，故无法验证该错误文案。截图 `docs/ux/shots/mac/m3-01-ocr-result.png`、`docs/ux/shots/mac/m3-02-ocr-prefilled.png`。 |
| 4.2 提示不一致 | 成立 | `sed -n '605,612p' tools/bh/mac/native/bh.sh` 第 609 行原文：`osascript -e 'display dialog "百花暂时无法打开。请查看 ~/.baihua/logs/launcher.log，或在终端运行 bh doctor。" buttons {"好"} default button 1 with icon caution'`；授权页（`/login?returnUrl=%2F`）AX 检查 `hasBhDoctor=false`、`hasMacLinuxText=false`，页面及截图 `docs/ux/shots/mac/m5-01-auth.png` 均无 `bh doctor`。一边有一边没有 → 成立（口径不一致，非阻断）。 |

## 四、mac 上复核的三条旧结论

1. 授权页 mac 文案：**不成立（与旧结论不符）**。实际授权页显示「请在服务器本机终端运行以下命令：`bh dashboard`」「命令会自动生成一次性授权链接并在浏览器中打开。」，下方仍是「💡 Windows 命令提示符（cmd）直接用 bh dashboard ，无需 ./ 前缀」；没有出现「在 macOS / Linux 终端直接运行 bh dashboard」。截图 `docs/ux/shots/mac/m5-01-auth.png`。
2. 首页首屏能否概括知识库、家庭账、公司账、税费：**不成立（未体现）**。首屏只看到「百花 / 家庭知识港湾 / 少就是多，把知识装进脑子 / 花记设备 / 扫码配对」及「📚 知识库 / 👨‍👩‍👧 家庭 / 🤖 AI 实验室」入口；页面可访问文本中没有「公司」「公司记账」「税务」「税费」。截图 `docs/ux/shots/mac/m5-02-home-firstscreen.png`。
3. 家庭记账记一笔后「已保存」提示条：**不成立（未见提示条）**。新增测试记录（12.34 / 其他 / 2026-12-16 / 备注 `UX评审-第4轮-mac-1216`）后，本月明细立即由 2 笔变 3 笔、本月支出由 128.50 变 140.84、表单清空，但界面没有出现「已保存」提示条；Playwright 以 50ms 间隔轮询 DOM 中的「已保存 / 保存成功」持续 5 秒无命中，保存后 211ms 仅观察到金额、分类汇总、明细列表等变化，无 toast / snackbar / `aria-live` 提示元素（另新增 `23.45`、`5.67` 两笔测试记录复核，结果相同）。截图 `docs/ux/shots/mac/m5-03-budget-saved.png`（保存后的界面，无提示条）。本段共新增 3 笔测试记录，未删除或修改任何既有记录。

## 五、mac 与 Linux 的行为差异（本轮新增发现）

- OCR 视觉模型路径不同：本机由 launchd `com.baihua.mlx-vlm` 托管 MLX-VLM（python PID 35242，监听 `*:8011`），`127.0.0.1:8000` 无响应并不代表本机视觉模型未运行；因此任务书 4.1 的触发前提在 mac 上不成立，上传真实发票直接识别成功。
- macOS 27.2.1（Build 26B131）没有 `/System/Applications/Launchpad.app`，只有 `/System/Applications/Apps.app`（bundle `com.apple.apps.launcher`，LSUIElement）；本机 Spotlight.app 无法由 CUA / `open -a Spotlight` 拉起（`NSPOSIXErrorDomain Code 162 Launchd job spawn failed`），⌘空格未唤起 Spotlight 进程。因此「聚焦搜索」「启动台」两条查找路径未能验证。
- 双击 `.app` 与 `bh dashboard` 打开的是 LAN 地址 `http://192.168.3.19/?cli-token=...`（经 nginx 反代），不是 `127.0.0.1:5177`；服务停止时浏览器落到 nginx 的 `502 Bad Gateway` 而非直连失败页。
- 安装后本机 LaunchAgents 除 `com.baihua.server/webui` 外，还有 `com.baihua.mlx`、`com.baihua.mlx-vlm` 两个视觉相关单元（见第 1 节）。

## 六、未覆盖 / 无法验证

- **4.1 的「服务挂了 → 不是可识别发票」错误分支**：未能制造。mac 上真正的 OCR 服务是 8011 的 `com.baihua.mlx-vlm`，不属于允许启停的 `bh` 服务清单，未去停止它；实际交互只验证到识别成功路径。如需验证该文案，建议在「允许停 mlx-vlm」或隔离 8011 的条件下补测。
- **聚焦搜索、启动台查找**：受本环境系统/工具限制未能唤起 Spotlight 和 Apps（启动台）窗口，未得到结果与截图；仅在访达确认 `~/Applications/百花.app` 存在。
- **`.app` 失败对话框**：4.2 仅按要求做静态核对（未故意制造启动失败），未实际触发该对话框；授权页已实际打开核对。
- **未覆盖**：多显示器下的表现；PDF / OFD 发票的 OCR；其他 macOS 版本或 Intel mac 的行为。
