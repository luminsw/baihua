# scripts/webui-probe

股票顾问页（`/stock-advisor`）的浏览器探针。用本机 Edge 跑 Playwright，脚本自己取 CLI token，不需要手动登录。

前置：

```powershell
cd C:\Users\lumin\src\baihua
bh start webui          # 5177
bh start server         # 8788，页面数据来自它
```

## stock-advisor-probe.js

明暗两种主题各抓一次，输出：

- `.sa-page` 根节点是否存在（页面级 `<style>` 的作用域锚点）
- 持仓卡、免责声明、表单标签、加载态几个关键元素的实际对比度
- **页面外 `.card` / `details` 命中数**——用来确认页面级样式没有泄漏到全局

```powershell
node scripts/webui-probe/stock-advisor-probe.js
```

正常值（2026-12-10 实测，账本有持仓数据）：

```
light {"有根节点":true,".sa-page .card.mb-4":"15.43",".sa-page .card .table > thead th":"5.83",".sa-page .text-muted.small.mt-4":"5.68",".sa-page .form-label":"6.11",".sa-page .loading-spinner":"缺","页面外 .card 数":0,"页面外 details 数":0}
dark  {"有根节点":true,".sa-page .card.mb-4":"11.58",".sa-page .card .table > thead th":"6.91",".sa-page .text-muted.small.mt-4":"8.29",".sa-page .form-label":"7.47",".sa-page .loading-spinner":"缺","页面外 .card 数":0,"页面外 details 数":0}
```

对照要点：

- `有根节点` 必须 `true`，`页面外` 两项必须 `0`——这三项是「页面级样式已经收敛、没有泄漏」的判据
- `.loading-spinner` 显示「缺」是正常的：数据加载完就消失了；要在加载中抓才看得到（拆分前抓到的基线是 5.68 / 7.47）
- `.card .table > thead th` 只在**有持仓**时才渲染，空账本时也会是「缺」

同时会在 `%TEMP%\sa2-{light,dark}.png` 留两张截图。

## stock-advisor-bind.js

分析条件卡（`StockAnalysisCard`）的**交互**验证。静态渲染证明不了 `@bind` 还活着，这个脚本真点：

- 策略下拉选「成长股」→ 结果卡条件徽标跟着变
- 周期下拉选「短期」→ 同上
- 点「建议卖出」→ 买入按钮降级为 outline、页面进入分析中
- 提示词输入后点「默认」→ 恢复默认文案

```powershell
node scripts/webui-probe/stock-advisor-bind.js
```

注意两点：

1. 下拉被 `app.js` 增强过，原生 `select` 是隐藏的，脚本用**派发 `change` 事件**驱动，验的仍是 Blazor 绑定链路。
2. 点「建议卖出」会真的触发一次 AI 分析（10～60 秒），页面会切到加载态——所以脚本里切完卖出看不到结果卡是正常的，不是 bug。