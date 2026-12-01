import { test, expect, Page } from '@playwright/test';
import { navigateTo } from '../helpers';

/**
 * 生成工作室（/studio）E2E。
 *
 * 只做「页面能不能用」这一层，不触发真实生成（GPU 耗时、还要排队，已由后端单测/集成测试覆盖）：
 * ① 页面能渲染（回归：曾因 @inject ApiService 未注册导致整个 circuit 挂掉、页面全空）
 * ② 服务状态卡、六模态标签、灵感库、能力切换
 * ③ 上传 → 缩略图能真正解码（回归：媒体在 8788，页面在 5177，缺同源代理时全是破图）
 * ④ 未传图点「开始生成」给本地提示且不发请求
 * ⑤ /api/studio/* 契约冒烟
 */

const CAPABILITY_TABS = ['文生图', '图生图', '文生视频', '图生视频', '图生文', '视频生文'];

async function openStudio(page: Page) {
  await navigateTo(page, '/studio');
  await page.waitForSelector('.studio-page', { timeout: 15000 });
  if (page.url().includes('/onboarding')) {
    throw new Error('被引导页拦截（/onboarding），请先完成或标记 onboarding');
  }
}

function capabilityTab(page: Page, label: string) {
  return page.locator('.studio-tab', { hasText: label });
}

test.describe('生成工作室', () => {
  let consoleErrors: string[] = [];

  test.beforeEach(async ({ page }) => {
    consoleErrors = [];
    page.on('console', msg => {
      if (msg.type() === 'error') consoleErrors.push(msg.text());
    });
  });

  test('页面渲染成功，无 circuit/JS 错误', async ({ page }) => {
    const pageErrors: string[] = [];
    page.on('pageerror', e => pageErrors.push(String(e)));

    await openStudio(page);

    await expect(page.locator('h1')).toContainText('生成工作室');
    // 该页曾整体渲染失败：body 只剩 Blazor 外壳，这些容器一个都不存在
    await expect(page.locator('.studio-page')).toBeVisible();
    await expect(page.locator('.studio-tab')).toHaveCount(6);
    await expect(page.locator('#blazor-error-ui')).not.toBeVisible();

    expect(pageErrors, `页面 JS 异常: ${pageErrors.join(' | ')}`).toEqual([]);
    expect(
      consoleErrors.filter(e => /unhandled exception on the current circuit/i.test(e)),
      `Blazor 电路异常: ${consoleErrors.join(' | ')}`
    ).toEqual([]);
  });

  test('服务状态卡展示三个后端实例与端口', async ({ page }) => {
    await openStudio(page);

    const cards = page.locator('.studio-service');
    // 按后端实例合并后只有 3 张卡：:8188 文生图、:8189 图生图/视频生成、:8000 视觉理解
    await expect(cards).toHaveCount(3);
    await expect(page.locator('.studio-service[data-service="text2image"]')).toContainText(':8188');
    await expect(page.locator('.studio-service[data-service="vision"]')).toContainText(':8000');

    // :8189 是同一个 ComfyUI 实例，合并成一张卡、一个启停按钮
    const shared = page.locator('.studio-service[data-service="edit"]');
    await expect(shared).toContainText(':8189');
    await expect(shared).toContainText('图生图 / 视频生成');
    await expect(shared.getByRole('button')).toHaveCount(1);

    // 每张卡要么"就绪"要么"未启动"，不能是空白或异常文案
    for (const text of await cards.allInnerTexts()) {
      expect(text).toMatch(/就绪|未启动/);
    }

    // 每张卡都必须有一个可点的启/停按钮（回归：路由用了保留 token {action}，点了必 404）
    for (const key of ['text2image', 'edit', 'vision']) {
      const button = page.locator(`.studio-service button[data-service="${key}"]`);
      await expect(button).toHaveCount(1);
      expect((await button.innerText()).trim()).toMatch(/^(启动|停止|启动中.*|停止中…)$/);
    }
    // 「图生图 / 视频生成」合并成一张卡：卡片标题里就能看出是同一实例，不会误以为有两个按钮互相影响

    // 未操作时不应有进度条
    await expect(page.getByTestId('service-progress')).toHaveCount(0);

    // 手动刷新要有反馈：按钮忙碌文案 + "状态更新于 HH:mm:ss · 用时 N 秒"（否则用户看不出点了没反应）
    const updated = page.getByTestId('status-updated');
    await expect(updated).toContainText('状态更新于');
    const before = await updated.innerText();
    await page.waitForTimeout(1100); // 时间戳精确到秒，隔一秒再点才能看出变化
    await page.getByTestId('refresh-status').click();
    await expect.poll(async () => await updated.innerText(), { timeout: 20000 }).not.toBe(before);
    await expect(updated).toContainText('用时');
    await expect(page.getByTestId('refresh-status')).toHaveText('刷新');
    await expect(page.locator('.studio-service')).toHaveCount(3);
  });

  test('最近生成刷新有反馈', async ({ page }) => {
    await openStudio(page);

    const updated = page.getByTestId('gallery-updated');
    await expect(updated).not.toHaveText('尚未刷新', { timeout: 20000 });
    const before = await updated.innerText();

    await page.waitForTimeout(1100);
    await page.getByTestId('refresh-gallery').click();

    // 忙碌态必须肉眼可见（曾因接口毫秒级返回而永远看不到"刷新中…"，用户以为没反应）
    await expect(page.getByTestId('refresh-gallery')).toHaveText('刷新中…', { timeout: 5000 });

    await expect.poll(async () => await updated.innerText(), { timeout: 20000 }).not.toBe(before);
    await expect(updated).toContainText('共');
    await expect(updated).toContainText('次刷新'); // 第 N 次刷新：每次点击都有可见变化
    await expect(updated).toContainText('ms');
    await expect(page.getByTestId('refresh-gallery')).toHaveText('刷新');
  });

  test('六个能力标签齐全且默认选中文生图', async ({ page }) => {
    await openStudio(page);

    for (const label of CAPABILITY_TABS) {
      await expect(capabilityTab(page, label)).toHaveCount(1);
    }
    await expect(capabilityTab(page, '文生图')).toHaveClass(/active/);
    await expect(page.locator('textarea').first()).toBeVisible();
  });

  test('灵感库已加载，点条目自动填入提示词', async ({ page }) => {
    await openStudio(page);

    const presets = page.locator('.studio-preset');
    await expect(presets.first()).toBeVisible();
    expect(await presets.count()).toBeGreaterThan(0);

    const prompt = page.locator('textarea').first();
    await expect(prompt).toHaveValue('');
    await presets.first().click();
    await expect(prompt).not.toHaveValue('');
  });

  test('切换能力时表单随之变化', async ({ page }) => {
    await openStudio(page);

    // 图生图：需要上传
    await capabilityTab(page, '图生图').click();
    await expect(page.locator('input[type=file]')).toHaveCount(1);
    await expect(page.getByText('上传图片', { exact: false }).first()).toBeVisible();

    // 文生视频：时长档位 + 固定参数说明
    await capabilityTab(page, '文生视频').click();
    await expect(page.getByText('时长', { exact: true })).toBeVisible();
    await expect(page.getByRole('button', { name: '2 秒' })).toBeVisible();
    await expect(page.getByRole('button', { name: '3 秒' })).toBeVisible();
    await expect(page.getByText('固定 480×320 · 16 fps · seed=42')).toBeVisible();

    // 视觉类：问题可留空（后端会用默认提示词）
    await capabilityTab(page, '图生文').click();
    await expect(page.locator('label', { hasText: '你的问题' }).first()).toContainText('可留空');
  });

  test('上传图片后缩略图能正常显示（媒体同源代理回归）', async ({ page }) => {
    await openStudio(page);

    await capabilityTab(page, '图生文').click();
    // 1×1 透明 PNG
    const png = Buffer.from(
      'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
      'base64'
    );
    await page.locator('input[type=file]').setInputFiles({ name: 'tiny.png', mimeType: 'image/png', buffer: png });

    const thumb = page.locator('.studio-thumb').first();
    await expect(thumb).toBeVisible();
    // 图片真的解码出来了：说明 /api/studio/uploads/* 从页面所在端口能取到（而不是 404 破图）
    await expect
      .poll(async () => await thumb.evaluate((el: HTMLImageElement) => el.naturalWidth), { timeout: 10000 })
      .toBeGreaterThan(0);
    await expect(thumb).toHaveAttribute('src', /\/api\/studio\/uploads\//);
  });

  test('图生图未传图点生成只给本地提示，不提交任务', async ({ page }) => {
    await openStudio(page);

    await capabilityTab(page, '图生图').click();
    await page.locator('textarea').first().fill('改成水彩画');

    const submitted: string[] = [];
    page.on('request', req => {
      if (req.method() === 'POST' && req.url().includes('/api/studio/generate')) submitted.push(req.url());
    });

    await page.getByRole('button', { name: '开始生成' }).click();

    await expect(page.locator('.text-warning')).toContainText('请先上传图片');
    await expect(page.locator('.progress')).toHaveCount(0);
    expect(submitted).toEqual([]);
  });

  test('最近生成：点图片即查看（弹窗），删除需二次确认', async ({ page }) => {
    await openStudio(page);

    const first = page.locator('.studio-gallery-item').first();
    await expect(first).toBeVisible({ timeout: 20000 });

    // 不再有独立的「查看」按钮：直接点缩略图/文字就是查看
    await expect(page.locator('[data-preview]')).toHaveCount(0);

    await first.locator('[data-open]').click();
    const modal = page.locator('.studio-modal');
    await expect(modal).toBeVisible();
    await expect(page.getByTestId('preview-delete')).toBeVisible();
    await expect(page.getByTestId('preview-close')).toBeVisible();
    await page.getByTestId('preview-close').click();
    await expect(modal).toHaveCount(0);

    // 删除：必须二次确认；取消后条目数不变（不真的删用户数据）
    const countBefore = await page.locator('.studio-gallery-item').count();
    await first.hover();
    await first.locator('[data-delete]').click();
    await expect(page.getByTestId('confirm-delete')).toBeVisible();
    await expect(page.getByTestId('cancel-delete')).toBeVisible();
    await page.getByTestId('cancel-delete').click();
    await expect(page.locator('.studio-gallery-item')).toHaveCount(countBefore);
  });

  test('图生图支持一张一张添加参考图', async ({ page }) => {
    await openStudio(page);
    await capabilityTab(page, '图生图').click();

    // 上传控件与说明都要表明"1-3 张，可多次添加"
    await expect(page.locator('label', { hasText: '1–3 张' })).toBeVisible();
    await expect(page.locator('label', { hasText: '逐张添加' })).toBeVisible();

    const png = Buffer.from(
      'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
      'base64'
    );
    const picker = page.locator('input[type=file]');

    // 关键：一张一张选，必须累加而不是替换
    await picker.setInputFiles({ name: 'a.png', mimeType: 'image/png', buffer: png });
    await expect(page.locator('.studio-thumb')).toHaveCount(1);
    await picker.setInputFiles({ name: 'b.png', mimeType: 'image/png', buffer: png });
    await expect(page.locator('.studio-thumb')).toHaveCount(2);
    await picker.setInputFiles({ name: 'c.png', mimeType: 'image/png', buffer: png });
    await expect(page.locator('.studio-thumb')).toHaveCount(3);

    // 超出上限：忽略多余并提示
    await picker.setInputFiles({ name: 'd.png', mimeType: 'image/png', buffer: png });
    await expect(page.locator('.studio-thumb')).toHaveCount(3);
    await expect(page.locator('.text-warning')).toContainText('最多 3 张');

    // 单张移除 / 全部清空（同时会删服务器上的上传文件，避免"选了又删"留下垃圾）
    const firstId = await page.locator('[data-remove-image]').first().getAttribute('data-remove-image');
    expect(firstId).toBeTruthy();
    await page.locator('[data-remove-image]').first().click();
    await expect(page.locator('.studio-thumb')).toHaveCount(2);

    const apiBase = process.env.API_PORT ? `http://127.0.0.1:${process.env.API_PORT}` : 'http://127.0.0.1:8788';
    await expect
      .poll(async () => (await page.request.get(`${apiBase}/api/studio/uploads/${encodeURIComponent(firstId!)}`)).status(), { timeout: 15000 })
      .toBe(404); // 服务器上的上传文件已被删除

    await page.locator('[data-clear-images]').click();
    await expect(page.locator('.studio-thumb')).toHaveCount(0);
    await expect(page.locator('.text-warning')).toContainText('请上传 1 张以上图片');

    // 有图后本地校验不应再拦（不真正提交，避免占用 GPU）
    await picker.setInputFiles({ name: 'e.png', mimeType: 'image/png', buffer: png });
    await expect(page.locator('.studio-thumb')).toHaveCount(1);
    await page.locator('textarea').first().fill('把图改成水彩画');
    await expect(page.locator('.text-warning')).toHaveText('');
  });

  test('最近生成有「打开文件夹」入口，且接口能返回结果目录', async ({ page }) => {
    await openStudio(page);

    // 按钮存在（只校验入口；不真的点，避免自动化跑的时候弹出文件管理器）
    await expect(page.getByTestId('open-results-folder')).toBeVisible();

    const apiBase = process.env.API_PORT ? `http://127.0.0.1:${process.env.API_PORT}` : 'http://127.0.0.1:8788';
    const folder = await page.request.get(`${apiBase}/api/studio/folder`);
    expect(folder.status()).toBe(200);
    const body = await folder.json();
    expect(body.path).toContain('comfy-studio');
    expect(body.path).toContain('results');

    // 非法/不存在的日期目录必须 404（不能变成任意路径打开）
    const bad = await page.request.get(`${apiBase}/api/studio/folder?path=..`);
    expect(bad.status()).toBe(404);
    const badOpen = await page.request.post(`${apiBase}/api/studio/folder/open`, {
      data: { path: '1999-01-01' },
      headers: { 'Content-Type': 'application/json' },
    });
    expect(badOpen.status()).toBe(404);
  });

  test('/api/studio/* 接口契约冒烟', async ({ page, baseURL }) => {
    await openStudio(page); // 先完成登录
    const apiBase = process.env.API_PORT ? `http://127.0.0.1:${process.env.API_PORT}` : 'http://127.0.0.1:8788';

    const status = await page.request.get(`${apiBase}/api/studio/status`);
    expect(status.status()).toBe(200);
    const statusBody = await status.json();
    expect(statusBody.capabilities).toHaveLength(6);
    expect(Object.keys(statusBody.services).sort()).toEqual(['edit', 'text2image', 'video', 'vision']);

    const presets = await page.request.get(`${apiBase}/api/studio/presets`);
    expect(presets.status()).toBe(200);
    const presetsBody = await presets.json();
    expect(presetsBody.edit.groups.length).toBeGreaterThan(0);
    expect(presetsBody.text2image.groups.length).toBeGreaterThan(0);

    const gallery = await page.request.get(`${apiBase}/api/studio/gallery`);
    expect(gallery.status()).toBe(200);
    expect(Array.isArray((await gallery.json()).items)).toBe(true);

    const badKind = await page.request.post(`${apiBase}/api/studio/generate`, {
      data: { kind: 'video3d', prompt: 'x' },
      headers: { 'Content-Type': 'application/json' },
    });
    expect(badKind.status()).toBe(400);
    expect((await badKind.json()).error).toContain('未知能力');

    const missingTask = await page.request.get(`${apiBase}/api/studio/task/does-not-exist`);
    expect(missingTask.status()).toBe(404);

    // 启/停路由必须可达（回归：曾用保留 token {action} → 一律 404，按钮点了没反应）
    const startRoute = await page.request.post(`${apiBase}/api/studio/service/gpu2/start`);
    expect(startRoute.status()).toBe(400);           // 未知服务 → 400，而不是 404（404 = 路由不存在）
    expect((await startRoute.json()).error).toContain('未知服务');
    const stopRoute = await page.request.post(`${apiBase}/api/studio/service/gpu2/stop`);
    expect(stopRoute.status()).toBe(400);
    expect((await stopRoute.json()).error).toContain('未知服务');

    // 页面所在端口的媒体代理：不存在的文件必须是 404（不能把 HTML 当图片返回）
    const missingMedia = await page.request.get(`${baseURL}/api/studio/results/1999-01-01/none.png`);
    expect(missingMedia.status()).toBe(404);
    const traversal = await page.request.get(`${baseURL}/api/studio/results/../../appsettings.json`);
    expect(traversal.status()).not.toBe(200);
  });
});

/**
 * 真实服务启停与真实生成：会启动/停止 ComfyUI、OVMS 并占用 GPU，默认跳过。
 * 手动验收时：STUDIO_E2E_SERVICES=1 STUDIO_E2E_GENERATE=1 npx playwright test --project=studio
 */
test.describe('生成工作室 · 真实后端操作', () => {
  const heavy = process.env.STUDIO_E2E_SERVICES === '1' || process.env.STUDIO_E2E_GENERATE === '1';
  test.skip(!heavy, '需要真实后端/GPU：设置 STUDIO_E2E_SERVICES=1 / STUDIO_E2E_GENERATE=1 才运行');

  function serviceCard(page: Page, key: string) {
    return page.locator(`.studio-service[data-service="${key}"]`).first();
  }

  /** 断言点击后立刻出现"正在启动/正在停止"的可见反馈。 */
  async function expectProgressText(page: Page, pattern: RegExp) {
    const progress = page.getByTestId('service-progress');
    await expect(progress).toBeVisible({ timeout: 20000 });
    await expect(progress).toContainText(pattern, { timeout: 20000 });
  }

  test('视觉理解（:8000）：停止 → 启动，进度可见且最终生效', async ({ page }) => {
    test.setTimeout(600000);
    await openStudio(page);
    const vision = serviceCard(page, 'vision');

    // 先确保在运行状态
    if ((await vision.innerText()).includes('未启动')) {
      await vision.getByRole('button', { name: /启动/ }).click();
      await expectProgressText(page, /正在启动/);
      await expect(vision).toContainText('就绪', { timeout: 300000 });
    }

    await vision.getByRole('button', { name: /停止/ }).click();
    await expectProgressText(page, /正在停止/);
    await expect(vision).toContainText('未启动', { timeout: 180000 });
    await expect(page.getByTestId('service-progress')).toContainText('已停止', { timeout: 60000 });

    await vision.getByRole('button', { name: /启动/ }).click();
    await expectProgressText(page, /正在启动/);
    await expect(vision).toContainText('就绪', { timeout: 300000 });
    await expect(page.getByTestId('service-progress')).toContainText('已就绪', { timeout: 30000 });
  });

  test('文生图（:8188）：停止 → 启动，进度可见且最终生效', async ({ page }) => {
    test.setTimeout(900000);
    await openStudio(page);
    const t2i = serviceCard(page, 'text2image');

    if ((await t2i.innerText()).includes('未启动')) {
      await t2i.getByRole('button', { name: /启动/ }).click();
      await expectProgressText(page, /正在启动/);
      await expect(t2i).toContainText('就绪', { timeout: 420000 });
    }

    await t2i.getByRole('button', { name: /停止/ }).click();
    await expectProgressText(page, /正在停止/);
    await expect(t2i).toContainText('未启动', { timeout: 180000 });

    await t2i.getByRole('button', { name: /启动/ }).click();
    await expectProgressText(page, /正在启动/);
    // 冷加载要几分钟：进度里必须持续出现"已等待 N 秒"（视觉服务可能几秒就绪，所以这条放这里验）
    await expect
      .poll(async () => (await page.getByTestId('service-progress').innerText()).match(/已等待 \d+ 秒/)?.[0] ?? '', { timeout: 60000 })
      .not.toBe('');
    await expect(t2i).toContainText('就绪', { timeout: 480000 });
    await expect(page.getByTestId('service-progress')).toContainText('已就绪', { timeout: 30000 });
  });

  test('图生图 / 视频生成（共用 :8189）：一张卡一个按钮，启停都生效', async ({ page }) => {
    test.setTimeout(900000);
    await openStudio(page);
    // 合并后 :8189 只有一张卡（key 取 edit），标题是「图生图 / 视频生成」
    const instance = serviceCard(page, 'edit');
    await expect(instance).toContainText('图生图 / 视频生成');

    if ((await instance.innerText()).includes('未启动')) {
      await instance.getByRole('button', { name: /启动/ }).click();
      await expectProgressText(page, /正在启动/);
      await expect(instance).toContainText('就绪', { timeout: 480000 });
    }

    await instance.getByRole('button', { name: /停止/ }).click();
    await expectProgressText(page, /正在停止/);
    await expect(instance).toContainText('停止中', { timeout: 15000 });
    await expect(instance).toContainText('未启动', { timeout: 180000 });
    await expect(page.getByTestId('service-progress')).toContainText('已停止', { timeout: 30000 });
  });

  test('图生图不需要手动启动服务：提交后自动拉起 :8189 并出图', async ({ page }) => {
    test.skip(process.env.STUDIO_E2E_GENERATE !== '1', '设置 STUDIO_E2E_GENERATE=1 才跑真实生成');
    test.setTimeout(1500000);
    await openStudio(page);

    // 先确保原图能上传
    await capabilityTab(page, '图生图').click();
    const png = Buffer.from(
      'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
      'base64'
    );
    await page.locator('input[type=file]').setInputFiles({ name: 'start.png', mimeType: 'image/png', buffer: png });
    await expect(page.locator('.studio-thumb').first()).toBeVisible({ timeout: 30000 });
    await page.locator('textarea').first().fill('把这张图改成水彩画风格，保留构图');

    const editCard = page.locator('.studio-service[data-service="edit"]').first();
    const wasReady = (await editCard.innerText()).includes('就绪');

    await page.getByRole('button', { name: '开始生成' }).click();

    // 未就绪时任务自己会进入"自动启动"阶段，并把已等待秒数写在任务消息里
    if (!wasReady) {
      const taskCard = page.getByTestId('task-progress');
      await expect(taskCard).toBeVisible({ timeout: 30000 });
      await expect
        .poll(async () => (await taskCard.innerText()).match(/自动启动|已等待 \d+ 秒|正在检查/)?.[0] ?? '', { timeout: 60000 })
        .not.toBe('');
      // 页面轮询会顺带刷新服务状态：自动拉起后卡片最终应显示就绪
      await expect(editCard).toContainText('就绪', { timeout: 900000 });
    }

    const result = page.locator('.studio-result-media').first();
    await expect(result).toBeVisible({ timeout: 900000 });
    await expect
      .poll(async () => await result.evaluate((el: HTMLImageElement) => el.naturalWidth), { timeout: 60000 })
      .toBeGreaterThan(0);
    await expect(page.locator('.alert-danger')).toHaveCount(0);
  });

  test('图生图多参考图：两张图合成一张（真实生成）', async ({ page }) => {
    test.skip(process.env.STUDIO_E2E_GENERATE !== '1', '设置 STUDIO_E2E_GENERATE=1 才跑真实生成');
    // 多参考图在 1MP 输出上每步约 45s，20 步 + 冷加载可能 10-20 分钟
    test.setTimeout(1800000);
    await openStudio(page);
    await capabilityTab(page, '图生图').click();

    // 两张 1×1 PNG（用同一份合法 PNG，避免测试数据本身解码失败）
    const png = Buffer.from(
      'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
      'base64'
    );
    await page.locator('input[type=file]').setInputFiles([
      { name: 'ref1.png', mimeType: 'image/png', buffer: png },
      { name: 'ref2.png', mimeType: 'image/png', buffer: png },
    ]);
    await expect(page.locator('.studio-thumb')).toHaveCount(2);
    await page.locator('textarea').first().fill('把这两张图的颜色合成一张水彩画，保留方形构图');
    await page.getByRole('button', { name: '开始生成' }).click();

    await expect(page.locator('.progress')).toBeVisible({ timeout: 30000 });
    const result = page.locator('.studio-result-media').first();
    await expect(result).toBeVisible({ timeout: 900000 });
    await expect
      .poll(async () => await result.evaluate((el: HTMLImageElement) => el.naturalWidth), { timeout: 60000 })
      .toBeGreaterThan(0);
    await expect(page.locator('.alert-danger')).toHaveCount(0);
  });

  test('文生图端到端：提交 → 完成 → 图片可显示', async ({ page }) => {
    test.skip(process.env.STUDIO_E2E_GENERATE !== '1', '设置 STUDIO_E2E_GENERATE=1 才跑真实生成');
    test.setTimeout(1200000);
    await openStudio(page);

    await capabilityTab(page, '文生图').click();
    await page.locator('textarea').first().fill('一只戴墨镜的柴犬，赛博朋克风格，霓虹灯背景');
    await page.getByRole('button', { name: '384', exact: true }).click(); // 小尺寸，缩短耗时
    await page.getByRole('button', { name: '开始生成' }).click();

    await expect(page.locator('.progress')).toBeVisible({ timeout: 30000 });
    await expect(page.locator('.alert-danger')).toHaveCount(0, { timeout: 15000 });

    // 冷加载 + 推理可能到 7 分钟（实机 432 秒），给足 15 分钟
    const result = page.locator('.studio-result-media').first();
    await expect(result).toBeVisible({ timeout: 900000 });
    await expect
      .poll(async () => await result.evaluate((el: HTMLImageElement) => el.naturalWidth), { timeout: 60000 })
      .toBeGreaterThan(0);
    await expect(page.locator('.alert-danger')).toHaveCount(0);

    // 画廊出现新条目（结果落盘 + 清单写入）
    await expect(page.locator('.studio-gallery-item').first()).toBeVisible();
  });
});
