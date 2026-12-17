# 百花文档中心

只收录**现行**设计/配置/使用文档。一次性计划、已完成快照、排障记录一律不写进文档，以 git 历史为准。

## 现行文档

| 文档 | 内容 |
|---|---|
| [DSH_INTEGRATION.md](DSH_INTEGRATION.md) | DSH 插件生态集成（桥接 / 运维 / 绘图 / 本地 AI / MCP） |
| [DSH_DEV_SETUP.md](DSH_DEV_SETUP.md) | DSH 开发环境配置（新机器/新开发者的安装与配置清单） |
| [COMPUTE_POOL_DRAW.md](COMPUTE_POOL_DRAW.md) | 算力池文生图/文生视频（ComfyUI 网关）使用 |
| [COMFY_MULTIMODAL.md](COMFY_MULTIMODAL.md) | 本机 ComfyUI 六模态使用：启停、open-webui、API、视频抽帧与排障 |
| [LAN_COMPUTE_POOL.md](LAN_COMPUTE_POOL.md) | 局域网算力池整体架构 |
| [LINUX_NATIVE.md](LINUX_NATIVE.md) | Linux 原生部署（systemd + SQLite）、PostgreSQL 迁移、备份/排障 |
| [MACOS_NATIVE.md](MACOS_NATIVE.md) | macOS 原生部署（launchd + SQLite）、MLX/MLX-VLM 本地推理、备份/恢复 |
| [BUG_BH_SERVER_LOG_LOCK.md](BUG_BH_SERVER_LOG_LOCK.md) | 服务日志锁问题的根因与启动器日志策略（`bh-launch` / 轮换 / 改道） |
| [CONFIG_STORAGE_ARCHITECTURE.md](CONFIG_STORAGE_ARCHITECTURE.md) | 配置与存储架构（单文件 SQLite / 密钥加密 / 数据目录） |
| [sync_protocol.md](sync_protocol.md) | 移动端与后端同步协议（manifest → 文件 → 本地写入） |
| [mobile_vault_distribution.md](mobile_vault_distribution.md) | 移动端知识库分发/导入（多库 vaultId 隔离） |
| [openclaw-openvino-integration.md](openclaw-openvino-integration.md) | OpenClaw 本地 AI（OVMS / llama.cpp / Ollama / LM Studio）集成 |
| [BAISHI_MASTER_SKILL.md](BAISHI_MASTER_SKILL.md) | 「拜师」AI 导师方法论（出题→批改→落库→跨会话续学），对应 DSH preset `baihua-baishi` + skill `baishi-master` |
| [CODE_MIRRORING.md](CODE_MIRRORING.md) | 代码镜像到华为云 CodeHub / 阿里云 Codeup（双远程持续同步建议） |
| [COMPANY_ACCOUNTING.md](COMPANY_ACCOUNTING.md) | 一人公司记账需求与设计（流水 / 发票 / 税务估算 / 导出 / MCP） |
| [STOCK_API_REFERENCE.md](STOCK_API_REFERENCE.md) | 股票账本 API 与配置参考（`/api/stock/*`、认证、参数与返回口径） |
| [MOBILE_DEVICE_TOKEN_ROLLOUT.md](MOBILE_DEVICE_TOKEN_ROLLOUT.md) | 移动端设备令牌（`X-Device-Token`）现状与客户端约定 |
| [SECURITY_ISSUES_2026-12-17.md](SECURITY_ISSUES_2026-12-17.md) | 安全问题台账与修复跟踪（2026-12-17） |
| [SECURITY_TEST_2026-12-17.md](SECURITY_TEST_2026-12-17.md) | 安全测试报告（代码审计 + 动态探测，2026-12-17） |

## 其它文档位置

- 项目概览与启动：根目录 `README.md`
- CLI 与排障：`tools/bh/README.md`
- Linux 原生部署：`docs/LINUX_NATIVE.md`
- 开发约定（架构 / 命名 / 测试）：`AGENTS.md`
- 移动端：`arkts/docs/`（鸿蒙）、`kotlin/docs/`（安卓）