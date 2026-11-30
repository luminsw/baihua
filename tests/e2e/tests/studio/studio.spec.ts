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

  test('服务状态卡展示四个后端与端口', async ({ page }) => {
    await openStudio(page);

    const cards = page.locator('.studio-service');
    await expect(cards).toHaveCount(4);
    await expect(page.locator('.studio-service', { hasText: '文生图' })).toContainText(':8188');
    await expect(page.locator('.studio-service', { hasText: '图生图' })).toContainText(':8189');
    await expect(page.locator('.studio-service', { hasText: '视频生成' })).toContainText(':8189');
    await expect(page.locator('.studio-service', { hasText: '视觉理解' })).toContainText(':8000');

    // 每张卡要么"就绪"要么"未启动"，不能是空白或异常文案
    for (const text of await cards.allInnerTexts()) {
      expect(text).toMatch(/就绪|未启动/);
    }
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

    // 页面所在端口的媒体代理：不存在的文件必须是 404（不能把 HTML 当图片返回）
    const missingMedia = await page.request.get(`${baseURL}/api/studio/results/1999-01-01/none.png`);
    expect(missingMedia.status()).toBe(404);
    const traversal = await page.request.get(`${baseURL}/api/studio/results/../../appsettings.json`);
    expect(traversal.status()).not.toBe(200);
  });
});
