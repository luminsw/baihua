// StockAdvisor：截图 + 表头/免责声明对比度 + 检查 page <style> 是否仍泄漏到全局选择器
const { chromium } = require('C:/Users/lumin/src/baihua/node_modules/playwright');
(async () => {
  const r = await fetch('http://localhost:5177/api/auth/cli-token', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' });
  const j = await r.json(); const token = j.token || j.cliToken;
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
  const page = await ctx.newPage();
  await page.goto('http://localhost:5177/login', { waitUntil: 'domcontentloaded' });
  for (const theme of ['light', 'dark']) {
    await page.evaluate(t => localStorage.setItem('webui-theme', t), theme);
    await page.goto(`http://localhost:5177/stock-advisor?cli-token=${token}`, { waitUntil: 'networkidle', timeout: 25000 });
    await page.waitForTimeout(1500);
    await page.evaluate(() => document.querySelector('.health-check-overlay')?.remove());
    await page.screenshot({ path: `C:/Users/lumin/AppData/Local/Temp/sa2-${theme}.png`, fullPage: false });
    const res = await page.evaluate(() => {
      const parse = c => { const m = c.match(/[\d.]+/g); return m ? m.map(Number) : null; };
      const comp = (bg, fg) => { const a = fg[3] === undefined ? 1 : fg[3]; return [fg[0]*a+bg[0]*(1-a), fg[1]*a+bg[1]*(1-a), fg[2]*a+bg[2]*(1-a), 1]; };
      const stack = el => { const chain = []; let n = el; while (n && n !== document.documentElement) { chain.unshift(n); n = n.parentElement; } let bg = [255,255,255,1];
        for (const node of chain) { const p = parse(getComputedStyle(node).backgroundColor); if (!p || (p[3] !== undefined && p[3] === 0)) continue; bg = comp(bg, p); } return bg; };
      const lum = c => { const f = v => { v /= 255; return v <= 0.03928 ? v/12.92 : Math.pow((v+0.055)/1.055, 2.4); }; return 0.2126*f(c[0])+0.7152*f(c[1])+0.0722*f(c[2]); };
      const cr = (a,b) => { const l1 = lum(a), l2 = lum(b); const hi = Math.max(l1,l2), lo = Math.min(l1,l2); return ((hi+0.05)/(lo+0.05)).toFixed(2); };
      const out = { 有根节点: !!document.querySelector('.sa-page') };
      for (const s of ['.sa-page .card.mb-4', '.sa-page .card .table > thead th', '.sa-page .text-muted.small.mt-4', '.sa-page .form-label', '.sa-page .loading-spinner']) {
        const el = document.querySelector(s);
        if (!el) { out[s] = '缺'; continue; }
        const bg = stack(el);
        out[s] = cr(comp(bg, parse(getComputedStyle(el).color)), bg);
      }
      // 泄漏检查：页面外是否还有 .card 被这套规则命中（本页所有 .card 都应在 .sa-page 内）
      out['页面外 .card 数'] = [...document.querySelectorAll('.card')].filter(e => !e.closest('.sa-page')).length;
      out['页面外 details 数'] = [...document.querySelectorAll('details')].filter(e => !e.closest('.sa-page')).length;
      return out;
    });
    console.log(theme.padEnd(6), JSON.stringify(res, null, 0));
  }
  await browser.close();
})();