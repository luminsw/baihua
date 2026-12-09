import { test, expect } from '@playwright/test';

// 交易流水面板：分页 / 筛选 / 窄屏。
// 不依赖账本里有多少条流水——空账本走空态分支，有数据才验证翻页与筛选，
// 否则这条用例只能在造了测试数据的环境里跑。
test('交易流水面板可用', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  await page.goto('/stock-advisor');

  const entry = page.getByRole('button', { name: '交易流水' });
  await expect(entry).toBeVisible({ timeout: 30000 });
  await entry.click();

  const panel = page.locator('#tradeFilterAccount').locator('xpath=ancestor::div[contains(@class,"bg-light")][1]');
  await expect(panel).toBeVisible({ timeout: 15000 });

  // 筛选控件齐备
  await expect(page.locator('#tradeFilterCode')).toBeVisible();
  await expect(page.locator('#tradeFilterFrom')).toBeVisible();
  await expect(page.locator('#tradeFilterTo')).toBeVisible();
  await expect(page.locator('#tradeFilterSearch')).toBeVisible();
  await expect(page.locator('#tradeFilterReset')).toBeVisible();

  const summaryLocator = page.getByText(/共 \d+ 笔/);
  const emptyLocator = panel.getByText(/这个条件下没有流水/);

  // 数据到手（有数据看汇总，没数据看空态说明）
  await expect(summaryLocator.or(emptyLocator)).toBeVisible({ timeout: 30000 });

  if (await emptyLocator.isVisible()) {
    // 空账本：只验空态与重置可用，不假装有数据
    await page.locator('#tradeFilterReset').click();
    await expect(emptyLocator).toBeVisible({ timeout: 15000 });
    return;
  }

  const summary = await summaryLocator.innerText();
  console.log('汇总：', summary);

  // 列头必须说对：流水里是成交价与已实现盈亏，不能沿用持仓表的「现价 / 浮动盈亏」
  const heads = await panel.locator('table thead th').allInnerTexts();
  console.log('表头：', heads.join(' | '));
  expect(heads).toContain('成交价');
  expect(heads).toContain('已实现');
  expect(heads).toContain('成交额');

  const rows = panel.locator('table tbody tr');
  const rowCount = await rows.count();
  console.log('首页行数：', rowCount);
  expect(rowCount).toBeGreaterThan(0);

  // 有第二页才翻页（数据少时下一页是禁用的，翻页会踩空）
  if (!(await page.locator('#tradePageNext').isDisabled())) {
    const firstRow = await rows.first().innerText();
    await page.locator('#tradePageNext').click();
    await expect(page.getByText(/第 2 \/ \d+ 页/)).toBeVisible({ timeout: 15000 });
    expect(await rows.first().innerText()).not.toBe(firstRow);
  }

  // 账户筛选：切到第二个账户后总数应变化（库里只有一个账户时跳过）
  const accountWrapper = page.locator('#tradeFilterAccount').locator('xpath=..');
  await accountWrapper.locator('.enhanced-select-trigger').click();
  const options = accountWrapper.locator('.enhanced-select-option');
  if (await options.count() > 1) {
    await options.nth(1).click();
    await page.locator('#tradeFilterSearch').click();
    await expect(page.getByText(/第 1 \/ \d+ 页/)).toBeVisible({ timeout: 15000 });
    const filtered = await summaryLocator.innerText();
    console.log('筛选后：', filtered);
    expect(filtered).not.toBe(summary);
  } else {
    await page.keyboard.press('Escape');
  }

  // 重置必须回到原始条件，且下拉显示要跟着回来
  // （Blazor 用 property 改值时不派发 change，曾出现「数据回全量、下拉仍写着上个账户」）
  await page.locator('#tradeFilterReset').click();
  await expect(page.getByText(/第 1 \/ \d+ 页/)).toBeVisible({ timeout: 15000 });
  expect(await summaryLocator.innerText()).toBe(summary);
  await expect(accountWrapper.locator('.enhanced-select-trigger')).toHaveText('全部账户');

  // 窄屏：不许横向溢出
  await page.setViewportSize({ width: 390, height: 844 });
  await page.waitForTimeout(500);
  const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  console.log('窄屏横向溢出：', overflow);
  expect(overflow).toBeLessThanOrEqual(1);

  // 分页控件在窄屏也要能点到
  await page.locator('#tradePagePrev').scrollIntoViewIfNeeded();
  await expect(page.locator('#tradePagePrev')).toBeVisible();
  await page.screenshot({ path: 'shots/trades-390-bottom.png' });
});
