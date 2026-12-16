# UX 走查记录

这里只保留**当前仍在推进**的材料。历史轮次已清理（2026-12-16，工作区减掉 19 MB）。

| 文件 | 用途 |
|---|---|
| **`round-12-remaining.md`** | **待办清单**（按平台分工：L=Linux / M=mac / W=Windows / D=改代码）。下一步只看这个 |
| `round-12-remaining-reports/` | 各平台实测报告：`mac.md`（M2–M5 + nginx 交 launchd）、`linux.md`（L1–L3 + `bh deploy`，含新发现的 `bh start` 不等就绪） |
| `round-12-task.md` | 第 12 轮任务书 |
| `round-12-fixes.md` | 第 12 轮已完成部分与实测数字（停服窗口、OCR 耗时等） |
| `round-12-recheck-windows.md` | Windows 侧对比度复验与 S1/S2 修复 |
| `round-12-theme-contrast.md` | 主题 / 对比度审计的过程记录 |
| `round-10-deploy-interrupt.md`、`round-10-fixes.md` | 第 12 轮的前序问题来源 |
| `tools/` | 对比度审计脚本（`contrast-audit.cjs` / `contrast-targeted.cjs`，靠 Playwright + `cli-token` 登录） |
| `shots/mac12/`、`shots/mac12-win/` | 上述文档引用的截图 |

## 已清理的内容怎么找回

第 1–11 轮的验收报告、任务书（`UX_REVIEW_TASK*`）和 97 张历史截图（`shots/mac`、`mac5`–`mac8`、`mac10`、`mac11` 及根目录散图）已从工作区移除，**git 历史里都在**：

```bash
git log --diff-filter=D --oneline -- docs/ux          # 找到清理那次提交
git show <commit>^:docs/ux/round-7-mac-issues.md      # 取回单个文件
git checkout <commit>^ -- docs/ux/shots/mac7          # 取回整目录
```

## 约定

- 一轮走查做完、问题闭环后，把报告挪出这里或直接删除；只留"下一次要动手的东西"。
- 截图按 `shots/<平台><轮次>/` 归档，命名 `s<轮次>.<小节>-<序号>-<内容>.png`，报告里用相对路径引用。
