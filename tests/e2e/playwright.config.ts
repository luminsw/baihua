import { defineConfig } from '@playwright/test';
import * as path from 'path';
import * as fs from 'fs';

// shared-e2e folder sits under tests/shared-e2e relative to this file (tests/e2e)
const sharedE2EPath = path.resolve(__dirname, '..', 'shared-e2e');

// 允许用环境变量指向临时实例（例如本地调试 WebUI 起在 5179），默认仍是 5177。
const baseURL = process.env.PLAYWRIGHT_BASE_URL || 'http://127.0.0.1:5177';

process.env.PLAYWRIGHT_BASE_URL = baseURL;                  // WebUI（仍独立进程）
process.env.API_PORT = process.env.API_PORT || '8788';      // 唯一后端 Baihua.Server
process.env.CATEGORY_NAME = '笔记';

export default defineConfig({
  globalSetup: path.join(sharedE2EPath, 'global-setup.ts'),
  testDir: './tests',
  timeout: 60000,
  expect: { timeout: 15000 },
  fullyParallel: false,
  retries: 1,
  reporter: [['list'], ['json', { outputFile: 'test-results.json' }]],
  use: {
    baseURL,
    headless: true,
    screenshot: 'only-on-failure',
    trace: 'retain-on-failure',
    storageState: './storage-state.json',
    // 固定中文 UI：百花已改为**仅中文**（后端 SupportedCultures 固定 zh-CN，中性 resx 即中文文案，
    // 英文附属资源与语言切换功能已删除）。
    // 该 fixture 同时是回归护栏：Playwright 默认 locale=en-US，浏览器会发送 Accept-Language: en-US；
    // 断言保持中文，等于验证「Accept-Language: en-US 也不会切走英文」。
    locale: 'zh-CN',
    // 浏览器选择策略：PW_CHROMIUM_PATH 优先；Linux 再试系统 snap Chromium（本机 Ubuntu 约定）；
    // 路径不存在（如 GitHub runner）→ 回退 Playwright 自带浏览器（CI 由 `playwright install` 提供）。
    // 旧实现硬编码 snap 路径且无存在性检查，CI 上 launch 即失败（2026-11-05 修复）。
    launchOptions: (() => {
      const args = ['--no-sandbox', '--disable-setuid-sandbox'];
      const candidates = [process.env.PW_CHROMIUM_PATH,
        process.platform === 'linux' ? '/snap/chromium/current/usr/lib/chromium-browser/chrome' : '']
        .filter(Boolean) as string[];
      const exe = candidates.find(c => fs.existsSync(c));
      return exe ? { executablePath: exe, args } : { args };
    })(),
  },
  projects: [
    // 导航系统：页面路由、导航栏、页面间跳转（本地）
    { name: 'navigation', testDir: './tests/navigation', testMatch: /.*\.spec\.ts/ },
    // 搜索功能：搜索页UI、搜索输入、查AI已移除（共享）
    { name: 'search', testDir: './tests/search', testMatch: /.*\.spec\.ts/ },
    // 知识库管理：知识库配置、根路径、Tab切换（共享）
    // { name: 'vaults', testDir: path.join(sharedE2EPath, 'tests/vaults'), testMatch: /.*\.spec\.ts/ },  // TODO: 对应测试目录缺失，待补充后启用
    // AI构建：从问题生成、从笔记拆分、知识库选择（共享）
    { name: 'ai-build', testDir: './tests/generate', testMatch: /.*\.spec\.ts/ },
    // 备份恢复：创建备份、恢复备份、跨平台选项（共享）
    { name: 'backup', testDir: './tests/backup', testMatch: /.*\.spec\.ts/ },
    // 冒烟测试：所有页面能打开、不白屏、不卡spinner（共享）
    // { name: 'smoke', testDir: path.join(sharedE2EPath, 'tests/smoke'), testMatch: /.*\.spec\.ts/ },  // TODO: 对应测试目录缺失，待补充后启用
    // Family 模式：用户类型选择、菜单过滤（共享）
    { name: 'family-mode', testDir: './tests/family-mode', testMatch: /.*\.spec\.ts/ },
    // 知识库浏览：卡片式知识库列表、目录浏览、笔记预览（本地）
    { name: 'browse', testDir: './tests/browse', testMatch: /.*\.spec\.ts/ },
    // 任务管理：任务列表、状态显示、重试、清空（共享）
    // { name: 'tasks', testDir: path.join(sharedE2EPath, 'tests/tasks'), testMatch: /.*\.spec\.ts/ },  // TODO: 对应测试目录缺失，待补充后启用
    // 设置页：AI提供商管理、编辑删除（本地）
    { name: 'settings', testDir: './tests/settings', testMatch: /.*\.spec\.ts/ },
    // 记忆卡片：Anki 卡片生成任务（共享）
    // { name: 'anki', testDir: path.join(sharedE2EPath, 'tests/anki'), testMatch: /.*\.spec\.ts/ },  // TODO: 对应测试目录缺失，待补充后启用
    // 移动端管理：设备注册、发现（本地）
    { name: 'devices', testDir: './tests/family-mode', testMatch: /(devices|server-manage)\.spec\.ts/ },
    // 家长看板：家庭统计、学习趋势、答题分布（本地）
    { name: 'dashboard', testDir: './tests/dashboard', testMatch: /.*\.spec\.ts/, use: { storageState: undefined } },
    // 每日一帖：卡片翻转、难度选择、进度显示（本地）
    { name: 'daily-card', testDir: './tests/daily-card', testMatch: /.*\.spec\.ts/ },
    // 成就墙：成就解锁、学习者管理、统计概览（本地）
    { name: 'achievements', testDir: './tests/achievements', testMatch: /.*\.spec\.ts/ },
    // 赛舟榜：榜单显示、Tab切换、排名（本地）
    { name: 'leaderboard', testDir: './tests/leaderboard', testMatch: /.*\.spec\.ts/ },
    // AI对话：消息列表、输入框、发送按钮（本地）
    { name: 'messages', testDir: './tests/messages', testMatch: /.*\.spec\.ts/ },
    // 记忆卡片：知识库选择、搜索、统计（本地）
    { name: 'cards', testDir: './tests/cards', testMatch: /.*\.spec\.ts/ },
    // 迁移验证：OneHop 路径删除、Nginx 端口、设备管理页、OpenClaw 默认模型
    { name: 'migration', testDir: './tests/migration', testMatch: /.*\.spec\.ts/ },
    // 编程 Agent：页面元素、工具集模式、流水线开关（本地）
    { name: 'codeagent', testDir: './tests/codeagent', testMatch: /.*\.spec\.ts/ },
    // 旧套件迁移（原 tests/Baihua.Web.E2e，已并入）：冒烟/听书/溢出检查（本地）。
    // 依赖 Docker/nginx 部署的用例（deploy-verify/website）在文件内整体 test.describe.skip。
    { name: 'legacy-e2e', testDir: './tests/legacy-e2e', testMatch: /.*\.spec\.ts/ },
    // 生成工作室：页面渲染/服务状态/六模态切换/上传缩略图/本地校验/API 契约（不触发真实生成）
    { name: 'studio', testDir: './tests/studio', testMatch: /.*\.spec\.ts/ },
  ],
});
