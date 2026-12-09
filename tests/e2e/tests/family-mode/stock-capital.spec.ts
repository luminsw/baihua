import { test, expect } from '@playwright/test';

// 出入金列表：分页 / 汇总不随翻页变化 / 窄屏。
// 与 stock-trades.spec.ts 同样不依赖账本里有多少数据：空账本走空态（列表整块不渲染），
// 有数据时才验证翻页，否则这条用例只能在造了测试数据的环境里跑。
test('出入金列表分页可用', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/stock-advisor');

  const entry = page.getByRole('button', { name: '出入金 →' });
  await expect(entry).toBeVisible({ timeout: 30000 });
  await entry.click();

  // 面板展开即算可用（有没有数据都成立）
  await expect(page.getByText(/入金加到账户现金/)).toBeVisible({ timeout: 15000 });

  const summary = page.locator('#capitalSummary');
  if (await summary.count() === 0) {
    // 空账本：列表整块不渲染，别假装有数据
    return;
  }

  const firstText = await summary.innerText();
  console.log('首页汇总：', firstText);
  expect(firstText).toMatch(/共 \d+ 条 · 第 1\/\d+ 页/);

  const net = await page.locator('#capitalNet').innerText();
  console.log('净入金：', net);
  expect(net).toMatch(/净入金 [\d,]+ 元/);

  const rows = page.locator('#capitalList > div.d-flex.align-items-center:not(.flex-wrap)');
  const firstPageRowCount = await rows.count();
  expect(firstPageRowCount).toBeGreaterThan(0);

  const next = page.locator('#capitalPageNext');
  // 不足一页时按钮整块不渲染（@if HasPrev || HasNext），先判存在再取 disabled，
  // 否则 isDisabled() 会一直等到用例超时——这是「只造了几笔数据」时的既有脆弱点。
  if (await next.count() > 0 && !(await next.isDisabled())) {
    const firstRow = await rows.first().innerText();
    await next.click();
    await expect(summary).toContainText('第 2/', { timeout: 15000 });
    expect(await rows.first().innerText()).not.toBe(firstRow);

    // 汇总按过滤后的全量算，翻页时不能变（变了用户会以为账错了）
    expect(await page.locator('#capitalNet').innerText()).toBe(net);

    await expect(page.locator('#capitalPagePrev')).toBeEnabled();
    await page.locator('#capitalPagePrev').click();
    await expect(summary).toContainText('第 1/', { timeout: 15000 });
  }

  // 窄屏不出现横向溢出（与其余面板同一条验收线）
  await page.setViewportSize({ width: 390, height: 844 });
  const overflow = await page.evaluate(
    () => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(overflow).toBeLessThanOrEqual(1);
});
