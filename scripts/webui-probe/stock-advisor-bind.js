// 分析条件卡拆成子组件后的**交互**验证。这里的下拉被 app.js 增强过（原生 select 被隐藏），
// 所以用直接派发 change 事件的方式驱动，验证的仍是 Blazor 的绑定链路。
const { chromium } = require('C:/Users/lumin/src/baihua/node_modules/playwright');

(async () => {
  const r = await fetch('http://localhost:5177/api/auth/cli-token', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}' });
  const j = await r.json(); const token = j.token || j.cliToken;
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  const ctx = await browser.newContext({ viewport: { width: 1440, height: 1000 } });
  const page = await ctx.newPage();
  await page.goto('http://localhost:5177/login', { waitUntil: 'domcontentloaded' });
  await page.evaluate(() => localStorage.setItem('webui-theme', 'light'));
  await page.goto(`http://localhost:5177/stock-advisor?cli-token=${token}`, { waitUntil: 'networkidle', timeout: 25000 });
  await page.waitForTimeout(1200);
  await page.evaluate(() => document.querySelector('.health-check-overlay')?.remove());

  const out = {};
  // 结果卡（含条件徽标的那张）：找 header 里带「建议」两个字的卡片
  const badgeText = () => page.evaluate(() => {
    const h = [...document.querySelectorAll('.sa-page .card-header')]
      .find(e => /建议(购买|卖出)/.test(e.textContent));
    const b = h && h.querySelector('.badge');
    return b ? b.textContent.trim() : '(未找到徽标)';
  });
  const cardTitle = () => page.evaluate(() => {
    const h = [...document.querySelectorAll('.sa-page .card-header')]
      .find(e => /建议(购买|卖出)/.test(e.textContent));
    return h ? h.textContent.replace(/\s+/g, ' ').trim().slice(0, 24) : '(未找到)';
  });
  const setSelect = (idx, value) => page.evaluate(([i, v]) => {
    const sels = [...document.querySelectorAll('.sa-page select.form-select')];
    const el = sels[i];
    el.value = v;
    el.dispatchEvent(new Event('change', { bubbles: true }));
    return sels.length;
  }, [idx, value]);

  out['下拉数量'] = await page.evaluate(() => document.querySelectorAll('.sa-page select.form-select').length);
  out['初始卡头'] = await cardTitle();
  out['初始徽标'] = await badgeText();

  // 1) 策略 → 成长股
  await setSelect(0, 'growth');
  await page.waitForTimeout(900);
  out['改策略后徽标'] = await badgeText();

  // 2) 持有周期 → 短期
  await setSelect(2, 'short');
  await page.waitForTimeout(900);
  out['改周期后徽标'] = await badgeText();

  // 3) 切「建议卖出」：标题与两个方向按钮的高亮应互换
  await page.getByRole('button', { name: '建议卖出' }).first().click();
  await page.waitForTimeout(900);
  out['卖出后卡头'] = await cardTitle();
  out['买入按钮 class'] = await page.getByRole('button', { name: '建议买入' }).first().getAttribute('class');
  out['卖出按钮 class'] = await page.getByRole('button', { name: '建议卖出' }).first().getAttribute('class');

  // 4) 提示词：输入后点「默认」应恢复默认文案
  const input = page.locator('.sa-page input.form-control').first();
  const def = await input.inputValue();
  out['默认提示词非空'] = def.length > 0;
  await input.fill('测试写入的内容');
  await page.waitForTimeout(400);
  out['输入后前 6 字'] = (await input.inputValue()).slice(0, 6);
  await page.getByRole('button', { name: '默认' }).first().click();
  await page.waitForTimeout(900);
  out['点默认后恢复原值'] = (await input.inputValue()) === def;

  // 5) 收尾切回买入
  await page.getByRole('button', { name: '建议买入' }).first().click();
  await page.waitForTimeout(600);
  out['切回买入后卡头'] = await cardTitle();

  console.log(JSON.stringify(out, null, 1));
  await page.screenshot({ path: 'C:/Users/lumin/AppData/Local/Temp/sa3-analysis.png', fullPage: false });
  await browser.close();
})();
