import { chromium } from 'playwright';

const base = 'http://127.0.0.1:5177';
const png = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==',
  'base64'
);

const browser = await chromium.launch();
const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1440, height: 1000 } });
const page = await context.newPage();
const token = (await (await page.request.post(base + '/api/auth/cli-token')).json()).token;
await page.goto(base + '/?cli-token=' + encodeURIComponent(token));
await page.waitForLoadState('networkidle');

const t0 = Date.now();
await page.goto(base + '/studio');
await page.waitForSelector('.studio-tab', { timeout: 15000 });
console.log('首屏可交互耗时(ms):', Date.now() - t0);

// 图生图：英译按钮存在
await page.locator('.studio-tab', { hasText: '图生图' }).click();
await page.getByTestId('translate-prompt').waitFor({ timeout: 10000 });
await page.locator('textarea').first().fill('改成水彩画');
await page.screenshot({ path: process.env.SHOT_PATH, clip: { x: 280, y: 300, width: 760, height: 200 } });
console.log('英译按钮可见');

// 点英译（线上 AI 可用时应替换成英文；不可用则显示失败提示）
await page.getByTestId('translate-prompt').click();
await page.waitForTimeout(6000);
const prompt = await page.locator('textarea').first().inputValue();
const note = await page.locator('[data-testid=translate-note]').innerText().catch(() => '');
const warn = await page.locator('.text-warning').innerText().catch(() => '');
console.log('翻译后输入框:', JSON.stringify(prompt), '备注:', JSON.stringify(note), '告警:', JSON.stringify(warn));

// 任务卡：秒数平滑递增、无重复
await page.locator('.studio-tab', { hasText: '图生文' }).click();
await page.locator('input[type=file]').setInputFiles({ name: 'p.png', mimeType: 'image/png', buffer: png });
await page.waitForTimeout(600);
await page.getByRole('button', { name: '开始生成' }).click();
const card = page.getByTestId('task-progress');
await card.waitFor({ timeout: 15000 });
const seen = [];
for (let i = 0; i < 8; i++) {
  const text = (await card.innerText().catch(() => '')).replace(/\s+/g, ' ').trim();
  if (!seen.includes(text)) seen.push(text);
  await page.waitForTimeout(1000);
}
console.log('任务卡文案:', JSON.stringify(seen));
console.log('重复秒:', seen.filter(s => /(\d+)\s*秒.*\1\s*秒/.test(s)).length);
await browser.close();
