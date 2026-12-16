const { chromium } = require('playwright');
const fs = require('fs');
const BASE = 'http://127.0.0.1:5177';
const DIR = '/Users/yanglumin/Developer/baihua/docs/ux/shots/mac12';
(async () => {
  fs.mkdirSync(DIR, { recursive: true });
  const browser = await chromium.launch();
  // 先登录拿 state（family 需要）
  const c0 = await browser.newContext();
  const r = await c0.request.post(BASE + '/api/auth/cli-token');
  const { token } = await r.json();
  const p0 = await c0.newPage();
  await p0.goto(BASE + '/?cli-token=' + encodeURIComponent(token));
  await p0.waitForTimeout(1200);
  const state = await c0.storageState(); await c0.close();

  for (const theme of ['light','dark']) {
    // login (匿名) + family (登录)
    for (const [name, url, anon] of [['login','/login',true],['family','/family',false]]) {
      const ctx = await browser.newContext({ viewport:{width:1440,height:1000}, storageState: anon?undefined:state });
      await ctx.addInitScript(t => { try{localStorage.setItem('webui-theme',t)}catch(e){} }, theme);
      const page = await ctx.newPage();
      await page.goto(BASE+url, {waitUntil:'domcontentloaded'});
      await page.waitForTimeout(1200);
      const info = await page.evaluate(() => {
        const g = (sel) => { const e=document.querySelector(sel); if(!e) return null; const cs=getComputedStyle(e); return {color:cs.color, bg:cs.backgroundColor, text:(e.textContent||'').trim().slice(0,30)}; };
        return { themeAttr: document.documentElement.getAttribute('data-bs-theme'), loginCard: g('.login-card'), sectionLink: g('.section-link'), shortcutArrow: g('.shortcut-arrow') };
      });
      const shot = `${DIR}/m5-${name}-${theme}.png`;
      await page.screenshot({path:shot});
      console.log(theme, name, JSON.stringify(info), 'shot='+shot);
      await ctx.close();
    }
  }
  await browser.close();
})().catch(e=>{console.error('FATAL',e);process.exit(1)});
