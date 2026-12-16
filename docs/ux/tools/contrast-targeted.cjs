// 定向复验：H1 代码块、L3 在线状态点、M2 settings-form 底板、L2 支出选中态
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

const BASE = process.argv[2] || 'http://127.0.0.1:5188';
const OUT = path.join(__dirname, 'targeted.json');

async function login(browser) {
  const ctx = await browser.newContext();
  const res = await ctx.request.post(BASE + '/api/auth/cli-token');
  const { token } = await res.json();
  const page = await ctx.newPage();
  await page.goto(BASE + '/?cli-token=' + encodeURIComponent(token));
  await page.waitForTimeout(1200);
  const state = await ctx.storageState();
  await ctx.close();
  return state;
}

async function open(browser, state, url, theme) {
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 1000 }, storageState: state });
  await ctx.addInitScript((t) => {
    try {
      localStorage.setItem('webui-theme', t);
    } catch (e) {}
  }, theme);
  const page = await ctx.newPage();
  await page.goto(BASE + url, { waitUntil: 'domcontentloaded', timeout: 30000 });
  await page.waitForTimeout(1400);
  return { ctx, page };
}

const MEASURE = ({ sel, showHidden }) => {
  const parse = (s) => {
    if (!s) return null;
    const m = /rgba?\(([^)]+)\)/.exec(s);
    if (!m) return null;
    const p = m[1].split(',').map((v) => parseFloat(v));
    if (p.length < 3 || p.some((v) => Number.isNaN(v))) return null;
    return { r: p[0], g: p[1], b: p[2], a: p.length > 3 ? p[3] : 1 };
  };
  const gradColors = (s) => {
    if (!s || s === 'none' || s.indexOf('gradient') === -1) return [];
    return (s.match(/rgba?\([^)]+\)/g) || []).map(parse).filter(Boolean);
  };
  const lumOf = (c) => {
    const ch = (v) => {
      v /= 255;
      return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4);
    };
    return 0.2126 * ch(c.r) + 0.7152 * ch(c.g) + 0.0722 * ch(c.b);
  };
  const ratioOf = (a, b) => {
    const l1 = lumOf(a),
      l2 = lumOf(b);
    return (Math.max(l1, l2) + 0.05) / (Math.min(l1, l2) + 0.05);
  };
  const blend = (top, bot) => ({
    r: top.r * top.a + bot.r * (1 - top.a),
    g: top.g * top.a + bot.g * (1 - top.a),
    b: top.b * top.a + bot.b * (1 - top.a),
    a: 1,
  });
  const bgOf = (el) => {
    const stack = [];
    let op = 1;
    let node = el;
    while (node && node.nodeType === 1) {
      const cs = getComputedStyle(node);
      const o = parseFloat(cs.opacity);
      if (!Number.isNaN(o) && o < 1) op *= o;
      for (const c of gradColors(cs.backgroundImage)) stack.push(c);
      const bc = parse(cs.backgroundColor);
      if (bc && bc.a > 0) stack.push(bc);
      node = node.parentElement;
    }
    let base = { r: 255, g: 255, b: 255, a: 1 };
    for (let i = stack.length - 1; i >= 0; i--) base = blend(stack[i], base);
    return { bg: base, op };
  };
  const rgb = (c) => 'rgb(' + Math.round(c.r) + ',' + Math.round(c.g) + ',' + Math.round(c.b) + ')';

  const el = document.querySelector(sel);
  if (!el) return { selector: sel, missing: true };
  const cs = getComputedStyle(el);
  if (!showHidden) {
    const r = el.getBoundingClientRect();
    if (r.width < 1 || r.height < 1 || cs.display === 'none') return { selector: sel, hidden: true };
  }
  const fgRaw = parse(cs.color);
  const { bg, op } = bgOf(el);
  const fg = fgRaw.a < 1 ? blend({ ...fgRaw, a: fgRaw.a * op }, bg) : op < 1 ? blend({ ...fgRaw, a: op }, bg) : fgRaw;
  const fontSize = parseFloat(cs.fontSize) || 0;
  const weight = parseInt(cs.fontWeight, 10) || 400;
  const big = fontSize >= 24 || (fontSize >= 18.66 && weight >= 700);
  const ratio = ratioOf(fg, bg);
  return {
    selector: sel,
    text: (el.textContent || '').trim().slice(0, 40),
    fg: rgb(fg),
    bg: rgb(bg),
    fontSize: Math.round(fontSize * 10) / 10,
    weight,
    ratio: Math.round(ratio * 100) / 100,
    threshold: big ? 3 : 4.5,
  };
};

(async () => {
  const browser = await chromium.launch();
  const state = await login(browser);
  const report = [];

  // H1: log-settings 展开 details 后量代码块
  for (const theme of ['light', 'dark']) {
    const { ctx, page } = await open(browser, state, '/log-settings', theme);
    const hasDetails = await page.evaluate(() => {
      const d = document.querySelector('details.deploy-hint');
      if (d) d.open = true;
      return !!d;
    });
    await page.waitForTimeout(400);
    const code = await page.evaluate(MEASURE, { sel: 'details.deploy-hint pre code', showHidden: false });
    const pre = await page.evaluate(MEASURE, { sel: 'details.deploy-hint pre', showHidden: false });
    report.push({ id: 'H1', theme, hasDetails, code, pre });
    await ctx.close();
  }

  // L3: 顶栏 AI 在线状态点
  for (const theme of ['light', 'dark']) {
    const { ctx, page } = await open(browser, state, '/', theme);
    const ind = await page.evaluate(MEASURE, { sel: 'span.ai-indicator', showHidden: true });
    const indOnline = await page.evaluate(MEASURE, { sel: 'span.ai-indicator.online', showHidden: true });
    report.push({ id: 'L3', theme, indicator: ind, online: indOnline });
    await ctx.close();
  }

  // M2: settings-form 底板是否已不套底色
  for (const theme of ['light', 'dark']) {
    const { ctx, page } = await open(browser, state, '/settings', theme);
    const form = await page.evaluate(() => {
      const el = document.querySelector('.settings-form');
      if (!el) return { missing: true };
      const cs = getComputedStyle(el);
      const pageEl = document.querySelector('.settings-page') || document.body;
      return {
        formBg: cs.backgroundColor,
        formRadius: cs.borderRadius,
        pageBg: getComputedStyle(pageEl).backgroundColor,
        bodyBg: getComputedStyle(document.body).backgroundColor,
      };
    });
    report.push({ id: 'M2', theme, form });
    await ctx.close();
  }

  // L2: 记账「支出」选中态
  for (const [slug, url] of [
    ['family-budget', '/family-budget'],
    ['company-ledger', '/company-accounting?tab=ledger'],
  ]) {
    for (const theme of ['light', 'dark']) {
      const { ctx, page } = await open(browser, state, url, theme);
      const clicked = await page.evaluate(() => {
        const cands = Array.from(document.querySelectorAll('button, .btn, label, .form-check-input'));
        const hit = cands.find((e) => (e.textContent || '').trim() === '支出' || (e.value || '') === '支出');
        if (hit) {
          hit.setAttribute('data-audit-target', '1');
          hit.click();
          return true;
        }
        return false;
      });
      await page.waitForTimeout(900);
      const sel = await page.evaluate(() => {
        const hit = document.querySelector('[data-audit-target="1"]');
        return hit ? hit.className : null;
      });
      const m = await page.evaluate(MEASURE, { sel: '[data-audit-target="1"]' });
      report.push({ id: 'L2', slug, theme, clicked, activeClass: sel, measured: m });
      await ctx.close();
    }
  }

  fs.writeFileSync(OUT, JSON.stringify(report, null, 1));
  console.log(JSON.stringify(report, null, 1));
  console.log('\nwritten: ' + OUT);
  await browser.close();
})().catch((e) => {
  console.error('FATAL', e);
  process.exit(1);
});
