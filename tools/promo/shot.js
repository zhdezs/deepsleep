// 抓一张桌面版真实界面：用本机内核网页（8801）在 Chrome 里渲染后截屏。
const { chromium } = require('playwright');

const URL = process.argv[2] || 'http://127.0.0.1:8801/ui/index.html';
const OUT = process.argv[3] || 'assets/desktop.png';

(async () => {
  const b = await chromium.launch({ channel: 'chrome' });
  const p = await b.newPage({
    viewport: { width: 1500, height: 940 },
    deviceScaleFactor: 2,
  });
  await p.goto(URL, { waitUntil: 'networkidle' });
  await p.waitForTimeout(4500);
  // 隐藏内核状态条，宣传片里不需要
  await p.evaluate(() => {
    document.querySelectorAll('[id^="dsBadge"], .core-badge').forEach(e => e.remove());
  });
  await p.waitForTimeout(400);
  await p.screenshot({ path: OUT });
  console.log('saved', OUT);
  await b.close();
})();
