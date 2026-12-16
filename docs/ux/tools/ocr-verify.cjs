// 百花 mac 侧发票 OCR 复验（round-12 M2/M3）
// 用法: node bh-ocr-verify.cjs <图片绝对路径> <输出前缀> <等待秒数>
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

const IMG = process.argv[2];
const PREFIX = process.argv[3] || 'ocr';
const WAIT_SEC = parseInt(process.argv[4] || '150', 10);
const BASE = 'http://127.0.0.1:5177';
const SHOT_DIR = '/Users/yanglumin/Developer/baihua/docs/ux/shots/mac12';

(async () => {
  fs.mkdirSync(SHOT_DIR, { recursive: true });
  const browser = await chromium.launch();
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 1000 } });

  // cli-token 登录
  const res = await ctx.request.post(BASE + '/api/auth/cli-token');
  if (!res.ok()) throw new Error('cli-token failed ' + res.status());
  const { token } = await res.json();
  const boot = await ctx.newPage();
  await boot.goto(BASE + '/?cli-token=' + encodeURIComponent(token));
  await boot.waitForTimeout(1500);
  console.log('LOGIN ok, url=' + boot.url());
  await boot.close();

  const page = await ctx.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push('pageerror: ' + e.message));
  page.on('console', m => { if (m.type() === 'error') errors.push('console.error: ' + m.text()); });

  await page.goto(BASE + '/company-accounting?tab=invoices', { waitUntil: 'domcontentloaded' });
  await page.waitForTimeout(1200);
  console.log('PAGE url=' + page.url());

  const fileInput = page.locator('#ca-inv-ocr-file');
  await fileInput.waitFor({ state: 'attached', timeout: 15000 });

  const t0 = Date.now();
  await fileInput.setInputFiles(IMG);
  console.log('UPLOADED ' + IMG + ' at t=0');

  // 轮询：等 busy 结束且出现 ocr message
  let done = false;
  let last = '';
  const deadline = Date.now() + WAIT_SEC * 1000;
  while (Date.now() < deadline) {
    await page.waitForTimeout(1000);
    const msg = page.locator('#ca-inv-ocr-message');
    const busy = page.locator('#ca-inv-ocr-busy');
    const busyVisible = await busy.count() ? await busy.isVisible().catch(() => false) : false;
    const msgCount = await msg.count();
    if (msgCount && !busyVisible) {
      const text = (await msg.textContent() || '').trim();
      if (text && text !== last) {
        last = text;
        const elapsed = ((Date.now() - t0) / 1000).toFixed(1);
        console.log('MSG @' + elapsed + 's: ' + text);
      }
      if (text) { done = true; break; }
    }
  }
  const elapsed = ((Date.now() - t0) / 1000).toFixed(1);

  // 读表单字段
  const fields = {};
  for (const id of ['ca-inv-number', 'ca-inv-counterparty', 'ca-inv-kind', 'ca-inv-date',
                    'ca-inv-excl', 'ca-inv-tax', 'ca-inv-total', 'ca-inv-taxrate', 'ca-inv-item']) {
    const loc = page.locator('#' + id);
    if (await loc.count()) {
      fields[id] = (await loc.inputValue().catch(() => '')) || '';
    }
  }

  // 读 ocr 提示 role/css
  let notice = null;
  const msg = page.locator('#ca-inv-ocr-message');
  if (await msg.count()) {
    notice = {
      text: (await msg.textContent() || '').trim(),
      role: await msg.getAttribute('role'),
      cls: await msg.getAttribute('class'),
    };
  }

  const shotPath = path.join(SHOT_DIR, PREFIX + '-result.png');
  await page.screenshot({ path: shotPath, fullPage: false });

  const out = {
    image: IMG,
    prefix: PREFIX,
    done,
    elapsedSec: elapsed,
    notice,
    fields,
    errors,
    screenshot: shotPath,
    at: new Date().toISOString(),
    commit: '1942d70',
  };
  fs.writeFileSync(path.join(SHOT_DIR, PREFIX + '-result.json'), JSON.stringify(out, null, 2));
  console.log('\n=== RESULT ===');
  console.log(JSON.stringify(out, null, 2));

  await browser.close();
})().catch(e => { console.error('FATAL', e); process.exit(1); });
