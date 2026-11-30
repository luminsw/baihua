// 临时探针（用后即删）：检查「图生图」与「视频生成」（同 :8189）的启停按钮是否互相串台。
import { chromium } from 'playwright';

const base = process.env.STUDIO_BASE || 'http://127.0.0.1:5177';
const shotDir = process.env.SHOT_DIR || '.';

const browser = await chromium.launch();
const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1440, height: 1000 } });
const page = await context.newPage();
const token = (await (await page.request.post(base + '/api/auth/cli-token')).json()).token;
await page.goto(base + '/?cli-token=' + encodeURIComponent(token));
await page.waitForLoadState('networkidle');
await page.goto(base + '/studio');
await page.waitForSelector('.studio-service');

const card = (label) => page.locator('.studio-service', { hasText: label }).first();

async function snap(tag) {
  const info = {};
  for (const label of ['文生图', '图生图', '视频生成', '视觉理解']) {
    info[label] = (await card(label).innerText()).replace(/\s+/g, ' ').trim();
  }
  const progress = await page.getByTestId('service-progress').innerText().catch(() => '(无进度条)');
  console.log(`\n=== ${tag} ===`);
  for (const [k, v] of Object.entries(info)) console.log(`  ${k}: ${v}`);
  console.log(`  progress: ${progress.replace(/\s+/g, ' ')}`);
  await page.screenshot({ path: `${shotDir}/studio-cross-${tag}.png`, clip: { x: 280, y: 80, width: 1160, height: 220 } });
}

await snap('0-初始');

console.log('\n>>> 点击「视频生成」的按钮');
await card('视频生成').getByRole('button').click();
await page.waitForTimeout(800);
await snap('1-点视频生成后0.8s');
await page.waitForTimeout(4000);
await snap('2-点视频生成后4.8s');

console.log('\n>>> 点击「图生图」的按钮');
if (await card('图生图').getByRole('button').isDisabled()) {
  console.log('  图生图按钮仍在禁用（可能有操作未结束），等待…');
  await page.waitForTimeout(60000);
}
await card('图生图').getByRole('button').click();
await page.waitForTimeout(800);
await snap('3-点图生图后0.8s');
await page.waitForTimeout(4000);
await snap('4-点图生图后4.8s');

await browser.close();
