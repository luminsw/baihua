import { test, expect } from '@playwright/test';

// 登出回归：真实登出路径在 wwwroot/js/fab-menu.js 的 logoutAndRedirect（fetch + .finally 跳转）。
// 注意它**不是** Blazor 方法——MainLayout 里曾有一个无调用点的 LogoutAsync，已删。
// 这条用例钉住「点退出登录一定离开受保护页面」，防的是以后有人把 JS 的 .finally 改成 .then，
// 那样接口一挂用户就卡在页面上。
// 用独立的一次性 cli-token 走 /?cli-token= 换 cookie（与 globalSetup 同流程），
// 不碰 storage-state.json 里的登录态。
test('登出后必定跳到登录页（即使登出接口失败）', async ({ browser }) => {
  const base = 'http://127.0.0.1:5177';
  const ctx = await browser.newContext();
  const page = await ctx.newPage();

  // 关键：让登出接口直接失败。实现若是 .finally 就照样跳；若被改成 .then，
  // 用户会卡在页面上——这正是这条用例要拦的回归。
  await page.route('**/api/auth/logout', route => route.abort());

  const resp = await page.request.post(base + '/api/auth/cli-token');
  const { token } = (await resp.json()) as { token: string };
  await page.goto(`${base}/?cli-token=${encodeURIComponent(token)}`);
  await page.waitForLoadState('networkidle');

  await page.goto(base + '/stock-advisor');
  const btn = page.getByRole('button', { name: '退出登录' });
  await expect(btn).toBeVisible({ timeout: 30000 });

  await btn.click();
  await page.waitForURL(/\/login/, { timeout: 20000 });

  await ctx.close();
});
