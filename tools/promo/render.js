// 逐帧渲染 promo.html → PNG 序列 → mp4
// 用法：
//   node render.js stills 1,6,12,18,24     只出几帧看效果
//   node render.js video                   全片渲染并合成 mp4
//   node render.js video 60                60fps
const { chromium } = require('playwright');
const path = require('path');
const fs = require('fs');
const { execFileSync } = require('child_process');

const FFMPEG = path.resolve(__dirname, '../../worktmp/vidtool/node_modules/@ffmpeg-installer/win32-x64/ffmpeg.exe');
const PAGE = 'file:///' + path.resolve(__dirname, 'promo.html').replace(/\\/g, '/');
const OUTDIR = path.resolve(__dirname, 'out');
const FRAMES = path.join(OUTDIR, 'frames');

const mode = process.argv[2] || 'stills';
const arg = process.argv[3];

(async () => {
  const browser = await chromium.launch({
    channel: 'chrome',
    args: ['--hide-scrollbars', '--force-color-profile=srgb', '--disable-lcd-text'],
  });
  const page = await browser.newPage({
    viewport: { width: 1920, height: 1080 },
    deviceScaleFactor: 1,
  });
  await page.goto(PAGE, { waitUntil: 'load' });
  await page.waitForTimeout(1200);   // 字体与图片

  if (mode === 'stills') {
    fs.mkdirSync(OUTDIR, { recursive: true });
    const times = (arg || '1,6,12,18,24').split(',').map(Number);
    for (const t of times) {
      await page.evaluate(v => window.render(v), t);
      await page.waitForTimeout(120);
      const f = path.join(OUTDIR, `still-${String(t).replace('.', '_')}.png`);
      await page.screenshot({ path: f });
      console.log('still', f);
    }
  } else {
    const fps = Number(arg || 30);
    const dur = 26;
    const total = Math.round(fps * dur);
    fs.rmSync(FRAMES, { recursive: true, force: true });
    fs.mkdirSync(FRAMES, { recursive: true });
    for (let i = 0; i < total; i++) {
      await page.evaluate(v => window.render(v), i / fps);
      await page.screenshot({
        path: path.join(FRAMES, `f${String(i).padStart(4, '0')}.jpg`),
        type: 'jpeg', quality: 96,
      });
      if (i % 60 === 0) console.log(`frame ${i}/${total}`);
    }
    const out = path.resolve(__dirname, '../../release/deepsleep-4.0-promo.mp4');
    execFileSync(FFMPEG, [
      '-y', '-framerate', String(fps), '-i', path.join(FRAMES, 'f%04d.jpg'),
      '-c:v', 'libx264', '-preset', 'slow', '-crf', '17',
      '-pix_fmt', 'yuv420p', '-movflags', '+faststart',
      '-vf', 'scale=1920:1080:flags=lanczos', out,
    ], { stdio: 'inherit' });
    console.log('done', out);
  }
  await browser.close();
})();
