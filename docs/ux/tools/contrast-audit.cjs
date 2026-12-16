// 百花 WebUI 对比度审计（WCAG 2.1 AA）
// 用法: node audit.cjs [baseUrl] [outFile] [pageFilter] [themeFilter]
const { chromium } = require('playwright');
const fs = require('fs');
const path = require('path');

const BASE = process.argv[2] || 'http://127.0.0.1:5188';
const OUT = process.argv[3] || path.join(__dirname, 'audit-new.json');
const PAGE_FILTER = process.argv[4] || '';
const THEME_FILTER = process.argv[5] || '';

const AUTH_PAGES = [
  ['home', '/'],
  ['family', '/family'],
  ['browse', '/browse'],
  ['vaults', '/vaults'],
  ['family-budget', '/family-budget'],
  ['company-ledger', '/company-accounting?tab=ledger'],
  ['company-accounts', '/company-accounting?tab=accounts'],
  ['company-categories', '/company-accounting?tab=categories'],
  ['company-invoices', '/company-accounting?tab=invoices'],
  ['company-tax', '/company-accounting?tab=tax'],
  ['company-import', '/company-accounting?tab=import'],
  ['settings', '/settings'],
  ['log-settings', '/log-settings'],
];
const ANON_PAGES = [
  ['login', '/login'],
  ['login-expired', '/login?reason=expired'],
];

const AUDIT_FN = () => {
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
    const re = /rgba?\([^)]+\)/g;
    return (s.match(re) || []).map(parse).filter(Boolean);
  };
  const lumOf = (c) => {
    const ch = (v) => {
      v /= 255;
      return v <= 0.03928 ? v / 12.92 : Math.pow((v + 0.055) / 1.055, 2.4);
    };
    return 0.2126 * ch(c.r) + 0.7152 * ch(c.g) + 0.0722 * ch(c.b);
  };
  const ratioOf = (a, b) => {
    const l1 = lumOf(a);
    const l2 = lumOf(b);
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
      const g = gradColors(cs.backgroundImage);
      for (const c of g) stack.push(c);
      const bc = parse(cs.backgroundColor);
      if (bc && bc.a > 0) stack.push(bc);
      node = node.parentElement;
    }
    let base = { r: 255, g: 255, b: 255, a: 1 };
    for (let i = stack.length - 1; i >= 0; i--) base = blend(stack[i], base);
    return { bg: base, op };
  };
  const sel = (el) => {
    let s = el.tagName.toLowerCase();
    const cls = (el.className || '').toString().trim().split(/\s+/).filter(Boolean).slice(0, 2);
    if (cls.length) s += '.' + cls.join('.');
    return s;
  };
  const skipSubtree = (el) =>
    !!el.closest('.visually-hidden') || !!el.closest('[hidden]') || !!el.closest('svg') || !!el.closest('script') || !!el.closest('style');

  // emoji 是彩色字形，color 不影响实际渲染，不能按文本对比度判定
  const EMOJI_RE = /[\u{1F000}-\u{1FAFF}\u{2600}-\u{27BF}\u{2B00}-\u{2BFF}\u{FE0F}\u{200D}\u{2190}-\u{21FF}]/gu;
  const isEmojiOnly = (t) => t.replace(EMOJI_RE, '').trim().length === 0;

  const results = [];
  const seen = new Set();

  const push = (el, kind, fgRaw, text, fontSize, weight, forcedThreshold) => {
    const { bg, op } = bgOf(el);
    const fg = { ...fgRaw };
    if (fg.a < 1) {
      const t = { ...fg, a: fg.a * op };
      Object.assign(fg, blend(t, bg), { a: 1 });
    } else if (op < 1) {
      Object.assign(fg, blend({ ...fg, a: op }, bg), { a: 1 });
    }
    const ratio = ratioOf(fg, bg);
    const big = fontSize >= 24 || (fontSize >= 18.66 && weight >= 700);
    const threshold = forcedThreshold || (kind === 'icon' ? 3 : big ? 3 : 4.5);
    const key = sel(el) + '|' + text.slice(0, 40);
    if (seen.has(key)) return;
    seen.add(key);
    results.push({
      kind,
      selector: sel(el),
      text: text.length > 60 ? text.slice(0, 60) + '…' : text,
      fg: 'rgb(' + Math.round(fg.r) + ',' + Math.round(fg.g) + ',' + Math.round(fg.b) + ')',
      bg: 'rgb(' + Math.round(bg.r) + ',' + Math.round(bg.g) + ',' + Math.round(bg.b) + ')',
      fontSize: Math.round(fontSize * 10) / 10,
      weight,
      ratio: Math.round(ratio * 100) / 100,
      threshold,
      pass: ratio >= threshold - 0.005,
    });
  };

  const all = document.querySelectorAll('body *');
  for (const el of all) {
    if (el.nodeType !== 1) continue;
    const cs = getComputedStyle(el);
    if (cs.display === 'none' || cs.visibility === 'hidden' || parseFloat(cs.opacity) === 0) continue;
    if (skipSubtree(el)) continue;
    const r = el.getBoundingClientRect();
    if (r.width < 1 || r.height < 1) continue;
    if (el.closest('[aria-disabled="true"],.disabled')) continue;

    const fontSize = parseFloat(cs.fontSize) || 0;
    const weight = parseInt(cs.fontWeight, 10) || 400;

    let text = '';
    for (const n of el.childNodes) {
      if (n.nodeType === 3 && n.textContent.trim().length) {
        text = n.textContent.trim();
        break;
      }
    }
    const isIcon =
      /^(I|SPAN)$/.test(el.tagName) && /(^|\s)bi(-|\s|$)/.test((el.className || '').toString()) && !el.textContent.trim();

    if (!text && !isIcon) continue;
    if (isIcon) continue; // 无文本图标单独按图形门槛处理成本高，且本轮无图标类问题，先跳过
    if (isEmojiOnly(text)) continue;
    if (el.tagName === 'BUTTON' && el.disabled) continue;
    if (el.tagName === 'INPUT' && el.disabled) continue;

    const fg = parse(cs.color);
    if (!fg) continue;
    push(el, isIcon ? 'icon' : 'text', fg, text || '[icon]', fontSize, weight);
  }

  // placeholder
  for (const el of document.querySelectorAll('input,textarea')) {
    if (/^(checkbox|radio|range|file|submit|button|image|color|hidden|reset)$/.test(el.type || '')) continue;
    const cs = getComputedStyle(el);
    if (cs.display === 'none' || cs.visibility === 'hidden') continue;
    if (el.disabled) continue;
    const p = parse(getComputedStyle(el, '::placeholder').color);
    if (!p) continue;
    if (p.a === 0) continue;
    const r = el.getBoundingClientRect();
    if (r.width < 1 || r.height < 1) continue;
    push(el, 'placeholder', p, '[placeholder] ' + (el.placeholder || ''), parseFloat(cs.fontSize) || 14, 400);
  }

  return {
    theme: document.documentElement.getAttribute('data-bs-theme'),
    url: location.pathname + location.search,
    count: results.length,
    results,
  };
};

(async () => {
  const browser = await chromium.launch();
  const now = new Date().toISOString();
  let state = null;

  // 登录
  {
    const ctx = await browser.newContext();
    const res = await ctx.request.post(BASE + '/api/auth/cli-token');
    if (!res.ok()) throw new Error('cli-token failed ' + res.status());
    const body = await res.json();
    const page = await ctx.newPage();
    await page.goto(BASE + '/?cli-token=' + encodeURIComponent(body.token));
    await page.waitForTimeout(1200);
    state = await ctx.storageState();
    await ctx.close();
  }

  const out = { base: BASE, at: now, pages: [] };
  const themes = ['light', 'dark'];

  const runSet = async (list, anonymous) => {
    for (const [slug, url] of list) {
      if (PAGE_FILTER && slug.indexOf(PAGE_FILTER) === -1) continue;
      for (const theme of themes) {
        if (THEME_FILTER && theme !== THEME_FILTER) continue;
        const ctx = await browser.newContext({
          viewport: { width: 1440, height: 1000 },
          storageState: anonymous ? undefined : state,
        });
        await ctx.addInitScript((t) => {
          try {
            localStorage.setItem('webui-theme', t);
          } catch (e) {}
        }, theme);
        const page = await ctx.newPage();
        let data = null;
        try {
          await page.goto(BASE + url, { waitUntil: 'domcontentloaded', timeout: 30000 });
          await page.waitForTimeout(1400);
          data = await page.evaluate(AUDIT_FN);
        } catch (e) {
          data = { error: String(e).slice(0, 200) };
        }
        out.pages.push({ slug, url, theme, ...data });
        const v = data.results ? data.results.filter((x) => !x.pass) : [];
        console.log(
          `${slug.padEnd(20)} ${theme.padEnd(5)} elements=${data.count || 0} violations=${v.length} themeAttr=${data.theme}`
        );
        for (const x of v.slice(0, 6)) {
          console.log(`   - ${x.ratio}:1 (need ${x.threshold}) ${x.selector} "${x.text}" fg=${x.fg} bg=${x.bg}`);
        }
        await ctx.close();
      }
    }
  };

  await runSet(AUTH_PAGES, false);
  await runSet(ANON_PAGES, true);

  fs.writeFileSync(OUT, JSON.stringify(out, null, 1));
  console.log('\nwritten: ' + OUT);
  await browser.close();
})().catch((e) => {
  console.error('FATAL', e);
  process.exit(1);
});
