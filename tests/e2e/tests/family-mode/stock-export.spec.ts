import { test, expect } from '@playwright/test';

// 导出范围 UI（第 12 条最后一块遗留）：整本 / 最近 7 天 / 最近 30 天 / 自定义起点。
// 不依赖账本里有多少数据——空账本也能导出（0 条），所以这条用例在任何环境都成立。
// 顺带验证 since 参数经 Web 层拼 URL 后能被后端 [FromQuery] DateTime? 正确绑定：
// 若 URL 没编码或时区写错，后端会 400，消息里就不会出现「增量档」。
test('导出范围可选整本与增量，增量档给出 merge 警示', async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  // downloadFile 用 data URL + <a download>，Chrome 可能触发下载事件；吞掉它，别让用例挂起
  page.on('download', () => {});
  await page.goto('/stock-advisor');

  const entry = page.getByRole('button', { name: '账本备份 →' });
  await expect(entry).toBeVisible({ timeout: 30000 });
  await entry.click();

  const scope = page.locator('#stock-export-scope');
  const msg = page.locator('#stock-backup-message');
  const exportBtn = page.locator('#stock-export-btn');
  await expect(scope).toBeVisible({ timeout: 15000 });

  // 默认整本：消息里是「整本」，且不该出现增量档提示
  await expect(scope).toHaveValue('full');
  await exportBtn.click();
  await expect(msg).toContainText('整本', { timeout: 30000 });
  await expect(msg).not.toContainText('增量档');
  await expect(exportBtn).toBeEnabled();

  // 切到最近 7 天：警示出现，导出结果带增量档与 merge 提醒
  await scope.selectOption('7d');
  await expect(page.getByText(/增量档只含该时点之后新增记录/)).toBeVisible();
  await exportBtn.click();
  await expect(msg).toContainText('增量档', { timeout: 30000 });
  await expect(msg).toContainText('合并补缺', { timeout: 15000 });

  // 自定义起点：时间输入框出现且可填
  await scope.selectOption('custom');
  const since = page.locator('#stock-export-since');
  await expect(since).toBeVisible();

  // 窄屏不出现横向溢出（与其余面板同一条验收线）
  await page.setViewportSize({ width: 390, height: 844 });
  const overflow = await page.evaluate(
    () => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(overflow).toBeLessThanOrEqual(1);
});
