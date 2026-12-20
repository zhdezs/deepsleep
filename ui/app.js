'use strict';
/* deepsleep 界面层：只负责画面与交互，逻辑全在内核（通过 JSON 协议调用） */

const $ = s => document.querySelector(s);
const petMode = new URLSearchParams(location.search).has('pet');
if (petMode) document.body.classList.add('pet');
// 安卓版：MainActivity 会往 UA 后面加 deepsleep-android/1.0。
// 升级流程和桌面版不同 —— 安卓是下完整 APK 再交给系统安装器，不能自己退出重启。
const IS_ANDROID = /deepsleep-android/.test(navigator.userAgent);

/* ---------------- 与内核的通道 ---------------- */
let seq = 0;
const waiting = new Map();

/* 外壳有两种：
   · Windows 桌面版 = WPF + WebView2 → window.chrome.webview
   · Linux / macOS 桌面版 = Photino（系统自带 WebView）→ window.external
   两边协议完全一样（JSON），所以这里只换通道，界面代码一行不用改。 */
const bridge = (() => {
  const wv = window.chrome && window.chrome.webview;
  if (wv && typeof wv.postMessage === 'function') {
    return {
      kind: 'webview2',
      send: o => { try { wv.postMessage(o); } catch (e) { } },
      on: f => wv.addEventListener('message', e => {
        f(typeof e.data === 'string' ? JSON.parse(e.data) : e.data);
      })
    };
  }
  const ex = window.external;
  if (ex && typeof ex.sendMessage === 'function' && typeof ex.receiveMessage === 'function') {
    return {
      kind: 'photino',
      send: o => { try { ex.sendMessage(JSON.stringify(o)); } catch (e) { } },
      on: f => { try { ex.receiveMessage(s => { try { f(JSON.parse(s)); } catch (e) { } }); } catch (e) { } }
    };
  }
  return { kind: 'none', send: () => { }, on: () => { } };
})();

function host(obj) { bridge.send(obj); }

/* 界面日志：出错/关键点击都发给内核落盘（data\ui.log）。
   之前"点了没反应"完全是个黑盒，只能靠这个查。 */
function uiLog(text) {
  try { bridge.send({ id: -1, cmd: 'uiLog', text: String(text).slice(0, 500) }); } catch (e) { }
}
window.addEventListener('error', e => uiLog('JS错误: ' + (e.message || '') + ' @' + (e.filename || '') + ':' + (e.lineno || '')));
window.addEventListener('unhandledrejection', e => uiLog('未处理拒绝: ' + (e.reason && (e.reason.message || e.reason))));
function call(cmd, args) {
  return new Promise(res => {
    const id = ++seq;
    waiting.set(id, res);
    // 参数先铺开、信封的 id/cmd 后写：以前是 Object.assign({id, cmd}, args)，
    // 谁传了同名的 id（混合 Agent 的 agentId 原来就叫 id）就会把请求号顶掉 ——
    // 内核回包 id 对不上，Promise 永远不 resolve，界面表现就是「点了没反应」。
    host(Object.assign({}, args || {}, { id, cmd }));
  });
}

/* 带错误提示的调用：内核回 {ok:false, err} 时别静默吞掉 ——
   之前"点了没反应"就是因为失败信息全被吞了，界面和日志都看不出问题。 */
function callOk(cmd, args, okText) {
  return call(cmd, args).then(r => {
    if (r && r.ok === false) { toast('操作失败：' + (r.err || '未知错误'), 'error'); return false; }
    if (okText) toast(okText);
    return true;
  }).catch(e => { toast('操作失败：' + (e && e.message || e), 'error'); return false; });
}
bridge.on(m => {
  if (!m) return;
  if (m.ev) handleEvent(m);
  else if (m.id != null) { const r = waiting.get(m.id); if (r) { waiting.delete(m.id); r(m); } }
});

/* 双击 .dslt / .dslp 是「另起一个进程装完就退」，当前进程不会自己知道。
   所以切回窗口时重新扫一次盘：新工具立刻出现在右下角工具清单和设置里，不用重启。 */
let lastRescan = 0;
window.addEventListener('focus', () => {
  const now = Date.now();
  if (now - lastRescan < 2000) return;   // 防止焦点抖动导致连刷
  lastRescan = now;
  call('extRescan').catch(() => { });
});

/* ---------------- 状态 ---------------- */
const S = {
  tab: 0, conv: null, items: [], convs: [], settings: {},
  prompts: [], clusterTemplates: [], skills: [], state: 'idle', agents: [],
  // versionFull = 版本号 + 内部构建（3.2.3 · nebula.4）；build/code 单独留着给诊断信息用
  update: null, pet: true, version: '', versionFull: '', build: 0, code: '', host: null,
  // 最后一次状态快照：切语言时要拿它重画状态行（否则得等下一次状态事件才换成新语言）
  lastStatus: null,
  // 最后一次用量快照（token + 工具通道）：切语言 / 换会话后重画底部那行
  usage: null,
  // 当前会话的设计稿（多模态设计模式）；按 sid 缓存，切回来不用重新拉
  designs: [],
  // 运行时包状态（ffmpeg / Blender），设置页与工作流提示共用
  runtime: null,
  // 本机 AI 程序 / 预设 / 本机 Agent 软件的 API 配置 / 归档会话 / 消息队列
  localAgents: [], aiPresets: [], agentConfigs: [], archives: [], queue: { queued: 0, guidance: 0, items: [] }
};
const kind = () => (S.tab === 1 ? 2 : 0);

/* ---------------- Markdown（轻量渲染，够用） ---------------- */
function esc(s) {
  return String(s == null ? '' : s).replace(/[&<>"]/g,
    c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[c]));
}
function inline(t) {
  const keep = [];
  const stash = html => { keep.push(html); return '\u0001' + (keep.length - 1) + '\u0001'; };
  let s = t.replace(/`([^`]+)`/g, (m, c) => stash('<code>' + c + '</code>'));
  s = s.replace(/\[([^\]]+)\]\((https?:[^)\s]+)\)/g,
    (m, txt, url) => stash('<a href="' + url + '">' + txt + '</a>'));
  s = s.replace(/\*\*([^*]+)\*\*/g, '<b>$1</b>')
    .replace(/(^|[^*])\*([^*\n]+)\*/g, '$1<i>$2</i>');
  s = s.replace(/https?:\/\/[^\s<>"'\u0001]+/g, m => {
    const tail = (m.match(/[.,;:!?)\]}，。；：！？）】]+$/) || [''])[0];
    const url = tail ? m.slice(0, -tail.length) : m;
    return '<a href="' + url + '">' + url + '</a>' + tail;
  });
  return s.replace(/\u0001(\d+)\u0001/g, (m, i) => keep[+i]);
}
function mdText(t) {
  const lines = esc(t).split('\n');
  const out = [];
  let ul = false, ol = false, para = [];
  const closeLists = () => { if (ul) { out.push('</ul>'); ul = false; } if (ol) { out.push('</ol>'); ol = false; } };
  const flush = () => { if (para.length) { out.push('<p>' + inline(para.join('<br>')) + '</p>'); para = []; } };
  for (const raw of lines) {
    const ln = raw.trimEnd();
    let m;
    if (!ln.trim()) { flush(); closeLists(); continue; }
    if ((m = ln.match(/^(#{1,6})\s+(.*)$/))) {
      flush(); closeLists();
      const n = Math.min(3, m[1].length);
      out.push('<h' + n + '>' + inline(m[2]) + '</h' + n + '>');
      continue;
    }
    if (/^\s*(-{3,}|\*{3,})\s*$/.test(ln)) { flush(); closeLists(); out.push('<hr>'); continue; }
    if ((m = ln.match(/^&gt;\s?(.*)$/))) { flush(); closeLists(); out.push('<blockquote>' + inline(m[1]) + '</blockquote>'); continue; }
    if ((m = ln.match(/^\s*[-*+]\s+(.*)$/))) {
      flush(); if (ol) { out.push('</ol>'); ol = false; }
      if (!ul) { out.push('<ul>'); ul = true; }
      out.push('<li>' + inline(m[1]) + '</li>');
      continue;
    }
    if ((m = ln.match(/^\s*\d+[.)]\s+(.*)$/))) {
      flush(); if (ul) { out.push('</ul>'); ul = false; }
      if (!ol) { out.push('<ol>'); ol = true; }
      out.push('<li>' + inline(m[1]) + '</li>');
      continue;
    }
    closeLists();
    para.push(ln);
  }
  flush(); closeLists();
  return out.join('');
}
function md(src) {
  if (!src) return '';
  const parts = String(src).split('```');
  let html = '';
  for (let i = 0; i < parts.length; i++) {
    if (i % 2 === 1) {
      let code = parts[i], lang = '';
      const nl = code.indexOf('\n');
      if (nl >= 0 && !code.slice(0, nl).includes('`')) { lang = code.slice(0, nl).trim(); code = code.slice(nl + 1); }
      html += '<pre><button class="copycode" data-copy>复制</button><code>' +
        esc(code.replace(/\n$/, '')) + '</code></pre>';
    } else {
      html += mdText(parts[i]);
    }
  }
  return html;
}
/* ---------------- 渲染 ---------------- */
function renderConvs() {
  const box = $('#convList');
  box.innerHTML = '';
  if (!S.convs.length) {
    const e = document.createElement('div');
    e.className = 'sysbar'; e.style.margin = '10px auto'; e.textContent = T('还没有对话');
    box.appendChild(e);
  }
  for (const c of S.convs) {
    const d = document.createElement('div');
    d.className = 'conv' + (S.conv && c.sid === S.conv.sid ? ' on' : '');
    d.dataset.sid = c.sid;
    const t = document.createElement('span');
    t.className = 't'; t.textContent = c.title;
    d.appendChild(t);
    if (c.mode === 'design') {
      const m = document.createElement('span');
      m.className = 'm'; m.textContent = T('设计');
      d.appendChild(m);
    }
    if (c.pinned) { const p = document.createElement('span'); p.className = 'p'; p.textContent = ''; d.appendChild(p); }
    d.onclick = () => call('selectConv', { kind: kind(), sid: c.sid });
    d.oncontextmenu = ev => { ev.preventDefault(); convMenu(ev, c); };
    box.appendChild(d);
  }
}

/* ---------------- 多模态设计模式 ---------------- */
const isDesign = () => !!(S.conv && S.conv.mode === 'design');
let designSid = null;    // 当前已经拉过设计稿的会话，避免每次 conv 事件都重复请求

/** 会话切换/新建后同步界面：设计稿按钮、输入框文案、面板数据。 */
function syncConvMode() {
  const on = isDesign();
  const btn = $('#btnDesign');
  if (btn) btn.classList.toggle('hidden', !on);
  const wfb = $('#btnWorkflow');
  if (wfb) wfb.classList.toggle('hidden', !on);
  // PPT 画布也是设计模式专属：素材节点 + 页面节点 → 导出 .pptx
  const ppb = $('#btnPpt');
  if (ppb) ppb.classList.toggle('hidden', !on);
  const ta = $('#input');
  if (ta) {
    ta.placeholder = on
      ? T('描述你要的设计，或直接贴一张参考图…')
      : T('今天帮你做些什么？@ 添加上下文，/ 调用技能与指令');
  }
  // 空会话时输入框上方的模式选择：高亮当前会话的 mode（普通对话 / 多模态设计）
  const cmTop = $('#convModeTop');
  if (cmTop) {
    const cur = (S.conv && S.conv.mode) || 'normal';
    cmTop.querySelectorAll('button[data-cmode]').forEach(b =>
      b.classList.toggle('on', b.dataset.cmode === cur));
  }
  if (!on) {
    $('#designPanel')?.classList.add('hidden');
    designSid = null;
    S.designs = [];
    renderDesigns();
    return;
  }
  if (S.conv && S.conv.sid !== designSid) {
    designSid = S.conv.sid;
    S.designs = [];
    renderDesigns();
    call('designList', { sid: S.conv.sid });
  }
}

function renderDesigns() {
  const grid = $('#designGrid');
  const empty = $('#designEmpty');
  if (!grid) return;
  grid.innerHTML = '';
  const list = S.designs || [];
  if (empty) empty.classList.toggle('hidden', list.length > 0);
  for (const d of list) {
    const it = document.createElement('div');
    it.className = 'dp-item';
    it.title = [d.name + ' v' + d.version, d.note, d.created].filter(Boolean).join('\n');
    const img = d.png
      ? '<img src="' + esc(d.png) + '" alt="" loading="lazy">'
      : '<img alt="">';
    it.innerHTML = img +
      '<div class="dp-meta"><div class="dp-name">' + esc(d.name) + ' · v' + d.version + '</div>' +
      '<div class="dp-sub"><span>' + (d.w || '') + '×' + (d.h || '') + '</span><span>' +
      esc(String(d.created || '').slice(5, 16)) + '</span></div></div>';
    it.onclick = () => {
      // data.local 只有应用内的 WebView 认，交给系统浏览器是打不开的
      if (d.png) openInApp(d.png, d.name + ' · v' + d.version, '设计稿预览 · ' + d.w + '×' + d.h);
      else if (d.html) call('designOpen', { path: d.html });
    };
    grid.appendChild(it);
  }
}

function openDesignPanel() {
  const p = $('#designPanel');
  if (!p) return;
  p.classList.remove('hidden');
  if (S.conv) call('designList', { sid: S.conv.sid });
}

function itemNodes(it) {
  const nodes = [];
  if (it.showTime && !it.thinking) {
    const tl = document.createElement('div');
    tl.className = 'timeline';
    tl.textContent = it.time;
    nodes.push(tl);
  }
  const row = document.createElement('div');
  row.className = 'row' + (it.self ? ' self' : '') + (it.sys ? ' sys' : '');
  row.dataset.id = it.id;
  if (it.sys) {
    const bar = document.createElement('div');
    bar.className = 'sysbar';
    bar.textContent = it.text;
    row.appendChild(bar);
  } else {
    const av = document.createElement('div');
    av.className = 'avatar';
    av.style.background = it.self ? '#007AFF' : (it.color || '#4A90D9');
    av.textContent = it.self ? (it.selfAvatar || '你') : (it.avatar || 'AI');
    row.appendChild(av);
    const b = document.createElement('div');
    b.className = 'bubble' + (it.tool ? ' tool' : '');
    row.appendChild(b);
    const acts = document.createElement('div');
    acts.className = 'acts';
    const cp = document.createElement('button');
    cp.textContent = '复制'; cp.title = '复制';
    cp.onclick = () => navigator.clipboard.writeText(it.text || '');
    const del = document.createElement('button');
    del.textContent = '删除'; del.title = '删除这条消息';
    del.onclick = () => call('deleteMsg', { kind: kind(), item: it.id });
    acts.append(cp, del);
    row.appendChild(acts);
  }
  paintBubble(row, it);
  nodes.push(row);
  return nodes;
}

function paintBubble(row, it) {
  if (!it.sys) {
    const b = row.querySelector('.bubble');
    if (!b) return;
    if (it.tool) { paintTool(b, it); return; }
    if (it.thinking) {
      b.classList.add('thinking');
      if (b.dataset.think !== it.text) {
        b.dataset.think = it.text;
        b.innerHTML = '<span>' + esc(it.text) + '</span><span class="dots"><i></i><i></i><i></i></span>';
      }
      b.style.opacity = it.opacity == null ? '' : it.opacity;
      return;
    }
    b.classList.remove('thinking');
    b.style.opacity = '';
    delete b.dataset.streaming;   // 完整渲染后不再走流式轻量路径
    // 流式过程中正文每次增量都会重刷这个气泡，<details>的展开状态会跟着丢。
    // 思考内容是边生成边刷的，用户想一直看着它，所以这里把展开状态接住。
    // 默认行为：还在思考（正文没开始）时自动展开，让人看见思考在滚；
    // 正文一开始就自动收起，把版面让给答案。用户手动点过就完全听用户的。
    const prevThink = b.querySelector('details.thinkbox');
    const thinkTouched = b.dataset.thinkTouched === '1';
    // 收尾帧之后就不该再显示「正在思考…」：有些模型思考完只调工具、不写正文，
    // 以前 text 一直是空，思考框就永远停在「正在思考」，看起来像卡死。
    const streamingThink = !it.text && !it.done;
    const thinkOpen = thinkTouched ? !!(prevThink && prevThink.open) : streamingThink;
    let html = '';
    if (it.speaker) html += '<div class="who">' + esc(it.speaker) + '</div>';
    else if (it.meta && it.meta !== 'AI' && it.meta !== '你') html += '<div class="who">' + esc(it.meta) + '</div>';
    if (it.thought) html += thinkBox(it.thought, streamingThink, thinkOpen);
    if (it.image) html += '<img src="' + esc(it.image) + '" alt="图片">';
    // 生成的视频：直接用原生播放器（服务端按扩展名给 mp4，data.local 带令牌）
    if (it.video) html += '<video src="' + esc(it.video) + '" controls preload="metadata"></video>';
    if (it.attName) html += '<div class="who">附件：' + esc(it.attName) + '　' + esc(it.attSize) + '</div>';
    html += md(it.text);
    if (it.prep) html += '<div class="prep">' + esc(prepLabel(it.prep)) + '</div>';
    if (it.model) html += '<div class="mtag">' + esc(it.model) + '</div>';
    b.innerHTML = html;
    // 完整渲染即视为「文字已经全部显示」，免得还在跑的打字循环把正文又截回去
    if (typeof it._shown === 'number') it._shown = String(it.text || '').length;
    // 思考还在往外吐时，把思考框自己的滚动条钉在底部（页面滚动是另一套逻辑，这里只管框内）
    if (streamingThink && thinkOpen) {
      const tb = b.querySelector('.thinkbody');
      if (tb) tb.scrollTop = tb.scrollHeight;
    }
  } else {
    const bar = row.querySelector('.sysbar');
    if (bar) bar.textContent = it.text;
  }
}

/* 思考内容（模型 reasoning）：默认折叠在正文上方，不混进正文；
   模型若用英文思考，就在标题里说明，避免用户以为 AI「突然冒出一大段英文」。
   streaming=true 表示正文还没开始（思考还在往外吐）→ 标题写「正在思考…」。 */
function thoughtIsEnglish(t) {
  const s = String(t || '');
  const cjk = (s.match(/[\u4e00-\u9fff]/g) || []).length;
  const lat = (s.match(/[A-Za-z]/g) || []).length;
  return lat > 40 && cjk < lat / 6;
}
function thinkLabel(t, streaming) {
  const n = String(t || '').length;
  const size = n >= 80 ? ' · ' + n + ' 字' : '';
  return streaming ? '正在思考…' + size
    : thoughtIsEnglish(t) ? '已思考（模型用英文思考，已折叠）' + size : '已思考' + size;
}

function thinkBox(t, streaming, open) {
  return '<details class="thinkbox"' + (open ? ' open' : '') + '><summary>' + esc(thinkLabel(t, streaming)) +
    '</summary><div class="thinkbody">' + esc(t) + '</div></details>';
}

/* 思考框已经存在时只换文字：思考是几十毫秒来一帧的全量文本，
   每帧重建 innerHTML + 重跑 esc，几千字就很卡，而且会把用户正在滚动的框顶回顶部。 */
function syncThinkbox(b, t, streaming) {
  const d = b.querySelector('details.thinkbox');
  if (!d) return;
  const tb = d.querySelector('.thinkbody');
  if (tb && tb.textContent !== t) tb.textContent = t;
  const sm = d.querySelector('summary');
  const label = thinkLabel(t, streaming);
  if (sm && sm.textContent !== label) sm.textContent = label;
  if (b.dataset.thinkTouched !== '1') d.open = streaming;   // 用户手动点过就不再自动开合
  if (d.open && tb) tb.scrollTop = tb.scrollHeight;
}

// 用户点过思考框的展开/收起，就记住「这一条别再自动开合」。
// toggle 事件不冒泡，但捕获阶段能拿到；气泡每次重绘会换掉 <details>，所以标记挂在气泡元素上。
document.addEventListener('toggle', e => {
  const d = e.target;
  if (!d || d.tagName !== 'DETAILS' || !d.classList || !d.classList.contains('thinkbox')) return;
  const b = d.closest('.bubble');
  if (b) b.dataset.thinkTouched = '1';
}, true);

function toolSig(it) {
  const detail = it.toolDetail || it.text || '';
  return (it.tool || '') + '::' + (it.toolSummary || '') + '::' + detail.length + '::' + detail.slice(0, 48);
}

function paintTool(b, it) {
  const sig = toolSig(it);
  if (b.dataset.tsig === sig) return;
  const prev = b.querySelector('details.toolcard');
  const open = !!(prev && prev.open);
  b.dataset.tsig = sig;
  const det = document.createElement('details');
  det.className = 'toolcard';
  det.open = open;
  const sum = document.createElement('summary');
  const nm = document.createElement('span');  nm.className = 'tname'; nm.textContent = it.tool || 'tool';
  const tx = document.createElement('span');  tx.className = 'tsum';  tx.textContent = it.toolSummary || '';
  sum.append(nm, tx);
  const body = document.createElement('div'); body.className = 'tbody';
  body.innerHTML = md(it.toolDetail || it.text || '');
  if (it.model) body.insertAdjacentHTML('beforeend', '<div class="mtag">' + esc(it.model) + '</div>');
  // Worker 卡片：直接开它的会话，看这一步到底是怎么干出来的
  if (it.workerSid) body.appendChild(workerOpenBtn(it.workerSid, it.toolSummary || ''));
  // 写入卡：给一个撤销入口 —— 文件退回这次写入之前的样子
  if (it.cpSeq) body.appendChild(undoWriteBtn(it.cpSeq, it.sessionId, it.toolSummary || ''));
  det.append(sum, body);
  b.innerHTML = '';
  b.appendChild(det);
}

/* ---- 命令 / 文件 / 技能聚合卡：同一轮里各并成一张，点开看全部 ----
   技能也走同一套：调用链默认收起，不糊在对话里。 */
function groupKind(it) {
  if (!it || !it.tool || it.thinking) return '';
  const k = it.toolKind;
  return (k === 'cmd' || k === 'file' || k === 'skill' || k === 'split') ? k : '';
}

function groupEntries(items) {
  const out = [];
  for (const it of items) {
    const k = groupKind(it);
    const last = out[out.length - 1];
    if (k && last && last.kind === k) last.items.push(it);
    else if (k) out.push({ g: true, kind: k, items: [it] });
    else out.push({ it });
  }
  return out;
}

function fileNameOf(it) {
  let p = String(it.toolSummary || '');
  p = p.replace(/^已写入[：:]\s*/, '').replace(/[（(][^（()）]*[)）]\s*$/, '').trim();
  const seg = p.split(/[\\/]/).pop();
  return (seg && seg.trim()) ? seg.trim() : (it.tool || '文件');
}

function groupTitle(kind) {
  if (kind === 'cmd') return '运行的命令';
  if (kind === 'skill') return '调用的技能';
  if (kind === 'split') return '拆分的子任务';
  return '编辑的文件';
}

function groupSummary(kind, items) {
  if (kind === 'cmd') return items.length + '条（点开看全部命令与输出）';
  if (kind === 'skill' || kind === 'split') {
    const names = items.map(it => String(it.toolSummary || it.tool || ''));
    return items.length + '个：' + names.slice(0, 4).join('、') + (names.length > 4 ? '等' : '');
  }
  const names = items.map(fileNameOf);
  return items.length + '个：' + names.slice(0, 4).join('、') + (names.length > 4 ? '等' : '');
}

function groupRowItems(row) {
  const ids = String(row.dataset.gids || '').split(' ').filter(Boolean);
  return ids.map(id => S.items.find(x => x.id === id)).filter(Boolean);
}

function paintGroup(row, kind, items) {
  const b = row.querySelector('.bubble');
  if (!b || !items.length) return;
  const sig = kind + '::' + items.length + '::' + items.map(toolSig).join('|');
  if (b.dataset.tsig === sig) return;
  const prev = b.querySelector('details.toolcard');
  const open = !!(prev && prev.open);
  b.dataset.tsig = sig;
  row.dataset.gkind = kind;
  row.dataset.gids = items.map(x => x.id).join(' ');
  const det = document.createElement('details');
  det.className = 'toolcard grp';
  det.open = open;
  const sum = document.createElement('summary');
  const nm = document.createElement('span'); nm.className = 'tname';
  nm.textContent = groupTitle(kind);
  const tx = document.createElement('span'); tx.className = 'tsum';
  tx.textContent = groupSummary(kind, items);
  sum.append(nm, tx);
  const body = document.createElement('div'); body.className = 'tbody';
  items.forEach((it, i) => {
    const sub = document.createElement('div'); sub.className = 'titem';
    const h = document.createElement('div'); h.className = 'titem-h';
    h.textContent = (i + 1) + '. ' + (it.toolSummary || it.tool || '');
    const c = document.createElement('div'); c.className = 'titem-b';
    c.innerHTML = md(it.toolDetail || it.text || '');
    if (it.workerSid) c.appendChild(workerOpenBtn(it.workerSid, it.toolSummary || ''));
    sub.append(h, c);
    body.appendChild(sub);
  });
  det.append(sum, body);
  b.innerHTML = '';
  b.appendChild(det);
}

function groupNodes(entry) {
  const nodes = [];
  const first = entry.items[0];
  if (first.showTime) {
    const tl = document.createElement('div');
    tl.className = 'timeline'; tl.textContent = first.time;
    nodes.push(tl);
  }
  const row = document.createElement('div');
  row.className = 'row';
  row.dataset.gkey = 'g:' + entry.kind + ':' + first.id;
  const av = document.createElement('div');
  av.className = 'avatar';
  av.style.background = first.color || '#4A90D9';
  av.textContent = first.avatar || 'AI';
  row.appendChild(av);
  const b = document.createElement('div'); b.className = 'bubble tool'; row.appendChild(b);
  const acts = document.createElement('div'); acts.className = 'acts';
  const del = document.createElement('button');
  del.textContent = '删除'; del.title = '删除这一组工具结果';
  del.onclick = () => entry.items.forEach(x => call('deleteMsg', { kind: kind(), item: x.id }));
  acts.append(del); row.appendChild(acts);
  row.dataset.gids = entry.items.map(x => x.id).join(' ');
  row.dataset.gkind = entry.kind;
  paintGroup(row, entry.kind, entry.items);
  row.dataset.gids = entry.items.map(x => x.id).join(' ');
  nodes.push(row);
  return nodes;
}

/* ---- 干完之后：把一整轮「干活过程」折成一张卡 ----
   过程 = 连续的工具卡 + 紧跟在工具卡前面的那句「我来…」说明气泡。
   干活中（running）不折，实时看着它干；办完（idle）收成
   「干活过程 · N 步」一张折叠卡，正文答案单独留在下面。 */
function isProcItemAt(list, i) {
  const it = list[i];
  if (!it || it.self || it.sys || it.thinking) return false;
  if (it.tool) return true;
  // AI 的说明气泡：后面紧跟一张工具卡才算过程的一部分；
  // 最终答案气泡后面没有工具卡，会自然留在外面。
  return i + 1 < list.length && !!list[i + 1].tool;
}

function runNodes(entry) {
  // 展开后必须是「原本的样子」：头像、气泡、工具卡都跟正常干活时一模一样，
  // 所以这里不复刻样式，直接把 itemNodes / groupNodes 生成的 .row 塞进折叠容器。
  const nodes = [];
  const first = entry.items[0];
  const wrap = document.createElement('div');
  wrap.className = 'row runrow';
  wrap.dataset.gkey = 'run:' + first.id;
  wrap.dataset.gids = entry.items.map(x => x.id).join(' ');

  const det = document.createElement('details');
  det.className = 'runwrap';

  const sum = document.createElement('summary');
  const nm = document.createElement('span'); nm.className = 'rtitle'; nm.textContent = '干活过程';
  const tx = document.createElement('span'); tx.className = 'rsum';
  tx.textContent = entry.items.length + '步 · 点开看';
  sum.append(nm, tx);
  det.appendChild(sum);

  const body = document.createElement('div'); body.className = 'runbody';
  const inner = groupEntries(entry.items);
  for (const g of inner) {
    const ns = g.g ? groupNodes(g) : itemNodes(g.it);
    ns.forEach(n => body.appendChild(n));
  }
  det.appendChild(body);

  const acts = document.createElement('div'); acts.className = 'acts';
  const del = document.createElement('button');
  del.textContent = '删除'; del.title = '删除这一轮的全部过程记录';
  del.onclick = () => entry.items.forEach(x => call('deleteMsg', { kind: kind(), item: x.id }));
  acts.append(del);
  wrap.append(det, acts);
  nodes.push(wrap);
  return nodes;
}

function captureOpen() {
  const m = {};
  for (const d of document.querySelectorAll('#msgs details.toolcard, #msgs details.runwrap')) {
    const row = d.closest('.row');
    const k = row && (row.dataset.gkey || (row.dataset.id ? 't:' + row.dataset.id : ''));
    if (k) m[k] = d.open;
  }
  return m;
}

function restoreOpen(m) {
  for (const d of document.querySelectorAll('#msgs details.toolcard, #msgs details.runwrap')) {
    const row = d.closest('.row');
    const k = row && (row.dataset.gkey || (row.dataset.id ? 't:' + row.dataset.id : ''));
    if (k && k in m) d.open = m[k];
  }
}

// 老版本存下来的「调用了工具「X」」气泡：不再显示（工具卡片本身就说明了一切）
function isToolCallNotice(it) {
  return !it.self && !it.sys && !it.tool && /^调用了工具「[^」]*」$/.test(String(it.text || '').trim());
}
function renderItems(force) {
  const box = $('#msgs');
  const open = captureOpen();
  box.innerHTML = '';
  const running = S.state === 'running';
  // 干活中：原样实时渲染（能看到每一步往外蹦）；
  // 干完后：连续的过程项（工具卡 + 「我来…」说明气泡）收进一张折叠卡。
  const list = S.items.filter(x => !isToolCallNotice(x));
  const entries = [];
  for (let i = 0; i < list.length; i++) {
    if (!running && isProcItemAt(list, i)) {
      const run = { g: true, run: true, items: [] };
      while (i < list.length && isProcItemAt(list, i)) run.items.push(list[i++]);
      i--;
      entries.push(run);
    } else {
      entries.push({ it: list[i] });
    }
  }
  for (const e of entries)
    for (const n of (e.g ? (e.run ? runNodes(e) : groupNodes(e)) : itemNodes(e.it))) box.appendChild(n);
  restoreOpen(open);
  scrollBottom(force === undefined ? true : force);
  syncComposeLayout();
}

/* 空会话时输入框居中、会话模式选择（普通对话 / 多模态设计）显示在输入框正上方；
   发出第一条消息后自动回到页面底部。工具权限药丸（.mode-pill）一直待在输入框工具条里，
   不要再把它挪进卡片 —— 以前那样挪会让卡片顶部多出一个悬空的下拉，看着像界面错乱。 */
function syncComposeLayout() {
  const box = $('.compose-box');
  // 网页版（web/core）没有这套卡片结构：直接跳过，别给 body 挂下半套样式
  if (!box) return;
  // 「新对话已创建」这类系统提示不算内容：只有系统条时仍然是空会话
  const real = (S.items || []).filter(x => !x.sys);
  const empty = !!(S.conv && real.length === 0) && S.tab !== 1 &&
                !($('#designPanel') && !$('#designPanel').classList.contains('hidden'));
  document.body.classList.toggle('empty-conv', empty);
  placeOpenPops();
}

function addItem(it) {
  if (!S.conv || it.sessionId !== S.conv.sid) return;
  if (isToolCallNotice(it)) return;
  S.items.push(it);
  renderItems(!!it.self);
}

function findRow(conv, id) {
  if (!S.conv || conv !== S.conv.sid) return null;
  const box = $('#msgs');
  return box.querySelector('[data-id="' + id + '"]') || box.querySelector('[data-gids~="' + id + '"]');
}

/* 流式正文：以前每条 delta 都重建整个气泡 + 重跑一遍 Markdown，
   长回答就是 O(n²)，越写越卡。现在同一帧内的增量合并成一次，
   流式期间只改纯文本节点，等后端发来 done 收尾帧再跑一次完整 Markdown。

   第二层：后端 40ms 才发一包，一包可能几十个字，直接贴上去就是「一跳一跳」。
   所以收包只更新目标文本（it.text），真正显示由下面的打字循环推进 it._shown：
   每帧吃掉剩余差距的 1/4（≈4 帧、67ms 追平），正好赶在下一包到达之前滚完，
   小差距时一帧一两个字，看起来就是连续打字；上游突然吐一大段也不会越落越远。 */
const streamPend = new Map();
let streamRaf = 0;
let typeRaf = 0;
const typing = new Map();     // id -> it，正在逐字追赶的消息

function updateText(conv, id, text) {
  if (!S.conv || conv !== S.conv.sid) return;
  const it = S.items.find(x => x.id === id);
  const row = findRow(conv, id);
  if (it) {
    // 文本不接续（重新生成/被替换）就从零重打，正常增量继续往后
    if (typeof it._tgt === 'string' && !text.startsWith(it._tgt) && !it._tgt.startsWith(text))
      it._shown = 0;
    if (typeof it._shown !== 'number' || it._shown > text.length) it._shown = 0;
    it._tgt = text;
    it.text = text;
    it.thinking = false;
  }
  if (!row) return;
  if (it) {
    typing.set(id, it);
    if (!typeRaf) typeRaf = requestAnimationFrame(stepTyping);
  } else {
    streamPend.set(id, { row, it: { text: text } });
    if (!streamRaf) streamRaf = requestAnimationFrame(flushStreamText);
  }
}

/* 每帧显示多少字：按差距的 1/4 走（指数收敛）。这样既不会一次糊一大段，
   也不会因为上游吐得快而永远落后一个身位。 */
function typeStep(gap) {
  if (gap <= 1) return gap;
  return Math.min(gap, Math.ceil(gap / 4));
}

function nudgeScroll() {
  const box = $('#msgs');
  if (!box || !stickBottom) return;
  const max = box.scrollHeight - box.clientHeight;
  if (max - box.scrollTop > 1) { selfScroll = true; box.scrollTop = max; }
}

function stepTyping() {
  typeRaf = 0;
  if (!typing.size || !S.conv) return;
  let painted = false;
  for (const [id, it] of Array.from(typing)) {
    const row = findRow(S.conv.sid, id);
    if (!row || !it) { typing.delete(id); finishTyping(id); continue; }
    const full = String(it.text || '');
    const gap = full.length - it._shown;
    if (gap <= 0) { typing.delete(id); finishTyping(id); continue; }
    it._shown += typeStep(gap);
    const done = it._shown >= full.length;
    if (done) it._shown = full.length;
    const b = row.querySelector('.bubble');
    const body = b && b.dataset.streaming === '1' ? b.querySelector('.stream-body') : null;
    if (body) body.textContent = full.slice(0, it._shown);   // 轻量路径：只换文本节点
    else paintStreamBubble(row, it);                          // 结构还没建好：走一次渲染
    painted = true;
    if (done) { typing.delete(id); finishTyping(id); }
  }
  if (painted) nudgeScroll();
  if (typing.size && !typeRaf) typeRaf = requestAnimationFrame(stepTyping);
}

/* 收尾帧到得比打字快时（还差几个字），别当场切成 Markdown 把字「跳」完，
   让打字循环把最后几个字吐完再换排版。 */
function finishTyping(id) {
  const it = S.items.find(x => x.id === id);
  if (!it || !it._pendingDone) return;
  delete it._pendingDone;
  const row = S.conv ? findRow(S.conv.sid, id) : null;
  if (!row) return;
  const b = row.querySelector('.bubble');
  if (b) delete b.dataset.streaming;
  if (row.dataset.gkind) paintGroup(row, row.dataset.gkind, groupRowItems(row));
  else paintBubble(row, it);
  scrollBottom();
}

/* 工具调用准备进度：只更新一行小字，不碰正文。
   文本 JSON 协议下参数是一大段 JSON，直接流出去就是满屏花括号 —— 用户要的是「它在准备，已经准备了多少」。 */
function prepLabel(n) { return '工具调用准备中…… ' + (n || 0) + ' 字'; }

function setPrep(conv, id, chars) {
  if (!S.conv || conv !== S.conv.sid) return;
  const it = S.items.find(x => x.id === id);
  if (it) it.prep = chars || 0;
  const row = findRow(conv, id);
  if (!row) return;
  streamPend.set(id, { row, it: it || { text: '', prep: chars || 0 } });
  if (!streamRaf) streamRaf = requestAnimationFrame(flushStreamText);
}

function flushStreamText() {
  streamRaf = 0;
  const list = Array.from(streamPend.values());
  streamPend.clear();
  for (const { row, it } of list) {
    if (row.dataset.gkind) paintGroup(row, row.dataset.gkind, groupRowItems(row));
    else paintStreamBubble(row, it);
  }
  scrollBottom();
}

/* 流式期间的轻量气泡：只维护一个纯文本容器，不解析 Markdown。
   结构没变（思考内容相同、没有图片/视频/附件）时连 DOM 都不重建。 */
function paintStreamBubble(row, it) {
  const b = row.querySelector('.bubble');
  if (!b) return;
  if (it.tool) { paintTool(b, it); return; }
  b.classList.remove('thinking');
  b.style.opacity = '';
  const full = String(it.text || '');
  // 打字循环还没走到的地方先不显示，否则结构一重建就整段「跳」出来
  const shown = typeof it._shown === 'number' ? Math.max(0, Math.min(full.length, it._shown)) : full.length;
  const thought = it.thought || '';
  const prep = it.prep || 0;
  const box = b.querySelector('details.thinkbox');
  // 结构已经就位（思考框的有无也对得上）时只改文本节点，不重建整块 HTML
  if (b.dataset.streaming === '1' && !it.image && !it.video && !it.attName &&
      (!!box === !!thought)) {
    const body = b.querySelector('.stream-body');
    if (body) {
      body.textContent = full.slice(0, shown);
      if (box) syncThinkbox(b, thought, !full);
      // 准备进度就挂在这一行小字上；结构没变也照样更新，不然字数会停在第一次
      const p = b.querySelector('.prep');
      if (prep) {
        if (p) p.textContent = prepLabel(prep);
        else b.insertAdjacentHTML('beforeend', '<div class="prep">' + esc(prepLabel(prep)) + '</div>');
      } else if (p) p.remove();
      return;
    }
  }
  const prevThink = b.querySelector('details.thinkbox');
  const touched = b.dataset.thinkTouched === '1';
  const open = touched ? !!(prevThink && prevThink.open) : !it.text;
  let html = '';
  if (it.speaker) html += '<div class="who">' + esc(it.speaker) + '</div>';
  else if (it.meta && it.meta !== 'AI' && it.meta !== '你') html += '<div class="who">' + esc(it.meta) + '</div>';
  if (thought) html += thinkBox(thought, !it.text, open);
  html += '<div class="stream-body"></div>';
  if (prep) html += '<div class="prep">' + esc(prepLabel(prep)) + '</div>';
  b.innerHTML = html;
  b.dataset.streaming = '1';
  b.dataset.sThought = thought;
  const body = b.querySelector('.stream-body');
  if (body) body.textContent = full.slice(0, shown);
  if (!full && open) {
    const tb = b.querySelector('.thinkbody');
    if (tb) tb.scrollTop = tb.scrollHeight;
  }
}

function patchItem(conv, m) {
  const it = S.items.find(x => x.id === m.id);
  if (it) {
    if (m.text != null) it.text = m.text;
    if (m.thinking != null) it.thinking = m.thinking;
    if (m.opacity != null) it.opacity = m.opacity;
    if (m.thought != null) it.thought = m.thought;
    if (m.prep != null) it.prep = m.prep;
    // 拆分任务的子任务卡片是先落一张空的、跑完再回填产出的，所以这两项必须能更新
    if (m.toolDetail != null) it.toolDetail = m.toolDetail;
    if (m.toolSummary != null) it.toolSummary = m.toolSummary;
    if (m.model != null) it.model = m.model;
    if (m.done) it.done = true;
  }
  const row = findRow(conv, m.id);
  if (!row) return;
  if (m.done) {
    // 收尾帧：流式期间是纯文本，这里切回完整 Markdown 渲染。
    // 但如果打字循环还差最后几个字，先让它吐完（最多几十毫秒），别整段「跳」出来。
    if (it && typeof it._shown === 'number' && it._shown < String(it.text || '').length) {
      it._pendingDone = true;
      typing.set(m.id, it);
      if (!typeRaf) typeRaf = requestAnimationFrame(stepTyping);
      return;
    }
    const b = row.querySelector('.bubble');
    if (b) delete b.dataset.streaming;
    typing.delete(m.id);
  }
  const b0 = row.querySelector('.bubble');
  if (row.dataset.gkind) paintGroup(row, row.dataset.gkind, groupRowItems(row));
  else if (it && b0 && b0.dataset.streaming === '1') paintStreamBubble(row, it);  // 正在打字：别全量重渲染把字跳完
  else paintBubble(row, it || m);
}

function removeItem(conv, id) {
  if (!S.conv || conv !== S.conv.sid) return;
  S.items = S.items.filter(x => x.id !== id);
  renderItems(false);
}

/* 贴底跟随：只有「用户自己没往上翻」时才自动滚到底。
   以前滚动监听无条件回弹，导致划到底后再往上滑会被立刻拉回去（用户实测的 bug）。 */
let stickBottom = true;    // 是否跟随新内容自动到底
let selfScroll = false;    // 这次 scroll 事件是不是我们自己设 scrollTop 触发的

function nearBottom(pad) {
  const box = $('#msgs');
  return box.scrollHeight - box.scrollTop - box.clientHeight < pad;
}

function paintBottomBtn() {
  $('#btnBottom').classList.toggle('hidden', nearBottom(40));
}

function scrollBottom(force) {
  const box = $('#msgs');
  if (force) stickBottom = true;
  if (!stickBottom) { paintBottomBtn(); return; }   // 用户在翻历史，别抢他的滚动条
  const jump = () => {
    if (!stickBottom) return;
    const max = box.scrollHeight - box.clientHeight;
    if (max - box.scrollTop > 1) { selfScroll = true; box.scrollTop = max; }
    paintBottomBtn();
  };
  jump();
  requestAnimationFrame(jump);   // 图片/字体晚一步把高度撑开时再补一次
}

function renderStatus(st) {
  if (!st) return;
  S.state = st.state;
  S.lastStatus = st;          // 留一份给切语言时重画
  // 状态文案是内核发来的中文，这里过一遍字典：命中就换成英文，没命中原样显示
  $('#busy').textContent = T(st.busy || '');
  $('#statusLine').textContent = T(st.status || '');
  const b = $('#btnSend');
  // 圆按钮放不下文字，用图标表达状态：运行中=■ 停止，已停=▶ 继续，其余=↑ 发送
  const running = st.state === 'running', stopped = st.state === 'stopped';
  b.textContent = running ? '■' : stopped ? '▶' : '↑';
  b.title = (st.sendLabel ? T(st.sendLabel) : T('发送')) + (window.DS_I18N && DS_I18N.lang === 'en' ? ' (Enter)' : '（Enter）');
  b.className = 'send-circle' + (running ? ' stop' : stopped ? ' resume' : '');
  $('#btnRegen').classList.toggle('off', !st.canRegenerate);
  $('#statusLine').title = st.status || '';
  if (st.usage) { paintUsage(st.usage); paintChannel(st.usage); }
  requestCtx();   // 每轮状态变化后刷新上下文用量环
}

// ---------------- 底部 token 用量 / 工具调用通道 ----------------
// 数字只放「本轮输入 / 输出 + 本会话累计」，其余细节（缓存命中、调用次数、模型名）全塞进 title，
// 这一行本来就只有 11px，多写两列会跟工具栏抢位置。
function fmtTok(n) {
  n = Number(n) || 0;
  if (n >= 1000000) return (n / 1000000).toFixed(n >= 10000000 ? 0 : 1) + 'M';
  if (n >= 1000) return (n / 1000).toFixed(n >= 10000 ? 0 : 1) + 'k';
  return String(n);
}
function fmtNum(n) { return (Number(n) || 0).toLocaleString('en-US'); }
function uiEn() { return !!(window.DS_I18N && DS_I18N.lang === 'en'); }

function paintUsage(u, model) {
  S.usage = u || null;
  const el = $('#usageLine');
  if (!el) return;
  if (!u) { el.classList.add('hidden'); el.textContent = ''; el.removeAttribute('title'); return; }
  const total = (u.totalPrompt || 0) + (u.totalCompletion || 0);
  const any = (u.prompt || 0) + (u.completion || 0) + total > 0;
  if (!any) {
    // 网关一个字都没报：写「未上报」而不是 0，0 会让人以为真没花钱
    if (!u.calls) { el.classList.add('hidden'); el.textContent = ''; el.removeAttribute('title'); return; }
    el.classList.remove('hidden');
    el.textContent = uiEn() ? 'tokens n/a' : 'token 未上报';
    el.title = uiEn() ? 'This endpoint does not return usage for streaming responses.'
                      : '这条线路的流式响应没有返回 usage，数不出来。';
    return;
  }
  el.classList.remove('hidden');
  el.textContent = '↑' + fmtTok(u.prompt) + ' ↓' + fmtTok(u.completion) + (total ? ' · Σ' + fmtTok(total) : '');
  const en = uiEn();
  const lines = [];
  lines.push(en
    ? 'Last call: ' + fmtNum(u.prompt) + ' in · ' + fmtNum(u.completion) + ' out' +
      (u.cached ? ' · ' + fmtNum(u.cached) + ' cached' : '')
    : '本轮：输入 ' + fmtNum(u.prompt) + ' · 输出 ' + fmtNum(u.completion) +
      (u.cached ? ' · 命中缓存 ' + fmtNum(u.cached) : ''));
  lines.push(en
    ? 'This chat: ' + fmtNum(u.totalPrompt) + ' in · ' + fmtNum(u.totalCompletion) + ' out · ' +
      (u.calls || 0) + ' call(s)'
    : '本会话累计：输入 ' + fmtNum(u.totalPrompt) + ' · 输出 ' + fmtNum(u.totalCompletion) +
      ' · 共 ' + (u.calls || 0) + ' 次调用');
  if (!u.reported) lines.push(en ? 'Usage is reported by the endpoint; some gateways omit it.'
                                : '用量由接口上报，个别网关的流式响应不给 usage。');
  const m = u.model || model || '';
  if (m) lines.push(m);
  el.title = lines.join('\n');
}

function paintChannel(u) {
  const el = $('#chanBadge');
  if (!el) return;
  u = u || S.usage;
  const ch = u && u.channel;
  if (!ch) { el.classList.add('hidden'); el.textContent = ''; el.removeAttribute('title'); return; }
  el.classList.remove('hidden', 'native', 'text');
  const en = uiEn();
  if (ch === 'native') {
    el.textContent = en ? 'native tools' : '原生工具';
    el.classList.add('native');
    el.title = (en ? 'Tool calls use the endpoint\'s native function calling (tool_calls / tool_use / functionCall).'
                   : '工具调用走接口原生 function calling（tool_calls / tool_use / functionCall）。') +
               (u.channelWhy ? '\n' + u.channelWhy : '');
  } else {
    el.textContent = en ? 'text JSON' : '文本 JSON';
    el.classList.add('text');
    el.title = (en ? 'The model is asked for {"tool_call":…} JSON in the reply text and it is parsed locally.'
                   : '模型按提示词输出 {"tool_call":…} JSON，由本机解析执行（接口不支持原生工具时的退路）。') +
               (u.channelWhy ? '\n' + u.channelWhy : '');
  }
}

// ---------------- 上下文用量环 ----------------
// 环周长 = 2πr，r=8.5 → 53.4；用 dashoffset 表示"还剩多少没用"。
const CTX_CIRC = 53.4;
let ctxTimer = null;
function requestCtx() {
  clearTimeout(ctxTimer);
  ctxTimer = setTimeout(() => call('ctxUsage'), 600);   // 合并高频触发，别把内核问爆
}
function paintCtxRing(m) {
  const el = $('#ctxRing');
  if (!el || !m) return;
  const p = Math.max(0, Math.min(100, m.percent || 0));
  const bar = el.querySelector('.bar');
  if (bar) bar.style.strokeDashoffset = String(CTX_CIRC * (1 - p / 100));
  el.classList.toggle('warn', p >= 60 && p < 85);
  el.classList.toggle('hot', p >= 85);
  const fmt = n => n >= 1000 ? (n / 1000).toFixed(n >= 10000 ? 0 : 1) + 'k' : String(n);
  el.title = '上下文用量 ' + p + '%（约 ' + fmt(m.used || 0) + ' / ' + fmt(m.window || 0) + ' tokens，' +
    (m.messages || 0) + '条消息）\n' + (m.model || '') + '\n按字符估算，用于判断何时该开新对话。';
  paintCtxPanel(m);
}

// ---------------- 输入区上方的三个展开面板 ----------------
// 用量环 / 模型药丸 / 技能图标都太小，看不清细节；点开成面板看完整信息，
// 用量面板还能直接改上下文上限（模型名里认不出窗口时特别有用）。
let ctxData = null;

function closePops(except) {
  ['ctxPanel', 'skillPanel', 'modelPanel'].forEach(id => {
    if (id === except) return;
    const el = document.getElementById(id);
    if (el) el.classList.add('hidden');
  });
}
/* 弹出面板按输入卡片定位：CSS 里 bottom: calc(100% + 10px) 是锚在 #composer 上的，
   空会话时 #composer 撑满整个聊天区（输入框居中），面板会被顶到屏幕外（模型菜单错位）。
   每次打开时按 .compose-box 的实时位置算偏移：模型 / 用量面板贴卡片右上角上方，
   技能面板贴卡片左上角上方。 */
function placePop(el) {
  const box = document.querySelector('.compose-box');
  const comp = document.getElementById('composer');
  if (!el || !box || !comp) return;
  const cr = comp.getBoundingClientRect(), br = box.getBoundingClientRect();
  const gap = 10, inset = 8;
  // 空会话时输入框上方还有模式选择条：面板要躲到它上面，别压住它
  let top = br.top;
  const cm = document.getElementById('convModeTop');
  if (cm && getComputedStyle(cm).display !== 'none') top = Math.min(top, cm.getBoundingClientRect().top);
  el.style.bottom = Math.round(cr.bottom - top + gap) + 'px';
  // 上方空间不够时压低面板高度（.pop-body 自己滚动），别让面板顶出屏幕上沿
  const avail = Math.max(120, top - gap - 8);
  el.style.maxHeight = Math.round(Math.min(avail, innerHeight * 0.64, 540)) + 'px';
  if (el.classList.contains('skill-pop')) {
    el.style.right = 'auto';
    el.style.left = Math.round(br.left - cr.left + inset) + 'px';
  } else {
    el.style.left = 'auto';
    el.style.right = Math.round(cr.right - br.right + inset) + 'px';
  }
}
function placeOpenPops() {
  ['ctxPanel', 'skillPanel', 'modelPanel'].forEach(id => {
    const el = document.getElementById(id);
    if (el && !el.classList.contains('hidden')) placePop(el);
  });
}
function togglePop(id) {
  const el = document.getElementById(id);
  if (!el) return false;
  const willOpen = el.classList.contains('hidden');
  closePops(willOpen ? id : null);
  el.classList.toggle('hidden', !willOpen);
  if (willOpen) placePop(el);
  return willOpen;
}

function paintCtxPanel(m) {
  if (m) ctxData = m;
  const box = document.getElementById('ctxBody');
  if (!box) return;
  const d = ctxData;
  if (!d) { box.innerHTML = '<div class="pop-hint">正在读取上下文用量…</div>'; return; }
  const used = d.used || 0, win = d.window || 0;
  const p = Math.max(0, Math.min(100, d.percent || 0));
  const cls = p >= 85 ? 'hot' : p >= 60 ? 'warn' : '';
  const ov = d.overrideWindow || 0;
  const auto = d.autoWindow || 0;
  const presets = [[0, '跟随模型'], [32000, '32k'], [64000, '64k'], [128000, '128k'], [200000, '200k'], [1000000, '1M']];
  box.innerHTML =
    '<div class="ctx-top"><b>' + p + '%</b><span class="pct">已用约 ' + fmtTok(used) + ' / ' + fmtTok(win) + ' tokens</span></div>' +
    '<div class="ctx-bar ' + cls + '"><i style="width:' + p + '%"></i></div>' +
    '<div style="margin-top:9px">' +
      '<div class="ctx-kv"><span>消息条数</span><span>' + (d.messages || 0) + '条</span></div>' +
      '<div class="ctx-kv"><span>当前模型</span><span class="kv-model">' +
        (window.DSBrand && d.model ? DSBrand.html(d.model, 'sm') : '') +
        esc(d.model || '未设置') + '</span></div>' +
      '<div class="ctx-kv"><span>上限来源</span><span>' + (ov > 0 ? '手动指定 ' + fmtTok(ov) : '跟随模型（推断 ' + fmtTok(auto) + '）') + '</span></div>' +
    '</div>' +
    '<div class="ctx-sec"><h5>上下文上限</h5>' +
      '<div class="presets">' + presets.map(([w, t]) =>
        '<button class="preset' + (ov === w ? ' on' : '') + '" data-w="' + w + '">' + t + '</button>').join('') + '</div>' +
      '<div class="ctx-custom"><input id="ctxCustom" type="number" min="4096" step="1000" placeholder="自定义 token 数，例如 256000">' +
      '<button id="ctxApply">应用</button></div>' +
      '<div class="pop-hint" style="margin:8px 0 0">改小会让占比立刻变大；名字里带 32k/128k 的模型一般不用动。按字符估算，不是精确 tokenizer。</div>' +
    '</div>';
}

function paintSkillPanel() {
  const box = document.getElementById('skillBody');
  if (!box) return;
  const skills = S.skills || [];
  const prompts = S.prompts || [];
  let h = '<div class="pop-hint">内置 + 已安装的技能（' + skills.length + '个），点一行展开说明与路径。</div>';
  if (!skills.length) {
    h += '<div class="sk-empty">还没有技能。左下角「技能」可从 URL 或文件夹安装。</div>';
  }
  h += skills.map((s, i) =>
    '<div class="sk-row" data-i="' + i + '">' +
      '<button class="sk-head"><span class="sk-arw">▶</span>' +
        '<span class="sk-name">' + esc(s.name || '') + '</span>' +
        '<span class="sk-meta">' + (s.files || 0) + '文件</span></button>' +
      '<div class="sk-body">' + esc(s.description || '（没有写说明）') +
        (s.path ? '<code>' + esc(s.path) + '</code>' : '') + '</div>' +
    '</div>').join('');
  if (prompts.length) {
    h += '<div class="ctx-sec"><h5>快捷指令（点一下填进输入框）</h5>' +
      prompts.map((p, i) =>
        '<div class="sk-row"><button class="sk-head" data-prompt="' + i + '">' +
          '<span class="sk-arw">▶</span><span class="sk-name">' + esc(p.name || '') + '</span>' +
          '<span class="sk-meta">插入</span></button></div>').join('') + '</div>';
  }
  box.innerHTML = h;
}

function paintModelPanel() {
  const list = document.getElementById('modelList');
  const hint = document.getElementById('modelHint');
  if (!list || !hint) return;
  const s = S.settings || {};
  const cur = s.apiModel || '';
  const kw = ((document.getElementById('modelSearch') || {}).value || '').trim().toLowerCase();
  const all = apiModelList || [];
  const hits = kw ? all.filter(m => (m.id + ' ' + (m.label || '')).toLowerCase().includes(kw)) : all;
  // 混合 Agent 也当成「模型」列出来：它本来就是一套模型绑定，从这儿切比翻设置快得多。
  const agents = (s.hybridAgents || []).filter(a => a && a.name);
  const activeAgent = s.activeHybrid || '';
  const agentHits = kw ? agents.filter(a => (a.name + ' ' + (a.chatModel || '')).toLowerCase().includes(kw)) : agents;
  hint.textContent = (all.length || agents.length)
    ? (agents.length ? agents.length + ' 个混合 Agent · ' : '') +
      all.length + ' 个模型（带星标的是免费）· 当前 ' +
      (activeAgent && agents.find(a => a.id === activeAgent) ? (agents.find(a => a.id === activeAgent).name + ' / ') : '') +
      (cur || '未设置') + (ctxData ? ' · 窗口 ' + fmtTok(ctxData.window) : '')
    : (s.apiKey ? '还没有模型列表，点这里重新拉取。' : '还没绑定 API Key —— 先去设置里填供应商。');
  if (!hits.length && !agentHits.length) {
    list.innerHTML = '<div class="sk-empty">' + (all.length || agents.length ? '没有匹配的模型。' : '') + '</div>';
    return;
  }
  let html = '';
  if (agentHits.length) {
    html += '<div class="mgroup">混合 Agent · 一点切整套（对话 + 看图 + 画图…）</div>' +
      agentHits.map(a => {
        const on = a.id === activeAgent;
        const slots = a.hidden ? '内置 · 六个槽位由官方调度'
          : [a.chatModel, a.visionModel, a.imageModel].filter(Boolean).slice(0, 3).join(' · ');
        return '<div class="mrow agent' + (on ? ' cur' : '') + '" data-agent="' + esc(a.id) + '" title="' + esc(a.name + '：' + (a.apiUrl || '内置')) + '">' +
          '<span class="m-left"><span class="mname">' + esc(a.name) + '</span>' +
            '<span class="msub">' + esc(slots || '') + '</span></span>' +
          '<span class="mtag">' + (on ? '使用中' : '') + '</span></div>';
      }).join('');
    if (hits.length) html += '<div class="mgroup">单个模型 · 只换对话模型（退出混合 Agent）</div>';
  }
  html += hits.slice(0, 400).map(m => {
    const isCur = m.id === cur;
    const name = (m.label && m.label !== m.id) ? m.label + '　·　' + m.id : m.id;
    // 图标按模型名认品牌：列表一眼能分出这是哪家的模型，比一串英文 id 好扫。
    const logo = window.DSBrand ? DSBrand.html(m.id + ' ' + (m.label || '')) : '';
    return '<div class="mrow' + (isCur ? ' cur' : '') + '" data-id="' + esc(m.id) + '" title="' + esc(m.id) + '">' +
      '<span class="m-left">' + logo + '<span class="mname">' + (m.free ? ' ' : '') + esc(name) + '</span></span>' +
      '<span class="mtag">' + (isCur ? '当前' : '') + '</span></div>';
  }).join('');
  list.innerHTML = html;
}

function fmtTok(n) {
  n = n || 0;
  if (n >= 1000000) return (n / 1000000).toFixed(n >= 10000000 ? 0 : 1) + 'M';
  if (n >= 1000) return (n / 1000).toFixed(n >= 10000 ? 0 : 1) + 'k';
  return String(n);
}

// 列表一直用缓存显示；缓存超过 6 小时（或压根没有）才顺手联网刷一次。
// 内核会把新结果和缓存比对，真的变了才回 changed=true，界面据此重绘 + 提示。
function modelCacheStale() {
  if (!apiModelList || !apiModelList.length) return true;
  if (!apiModelFetched) return false;             // 不知道时间的旧缓存先用着
  const t = Date.parse(apiModelFetched);
  return !t || (Date.now() - t > 6 * 3600 * 1000);
}
function maybeRefreshModels() {
  const s = S.settings || {};
  if (!s.apiKey) return;                          // 没 Key 联网也拉不回来，直接用缓存
  if (!modelCacheStale()) return;
  call('apiModels', { url: s.apiUrl, key: s.apiKey, format: s.apiFormat });
}

// ---------------- 第 2 期：Router / Worker 会话树 ----------------
/* ---------------- Worker 会话 ----------------
   Worker 看不到主对话，也看不到别的 Worker：它收到的任务 + 自己的产出就是全部上下文。
   点开看这个，才分得清「它真干了活」和「它只是被派了个活」。 */
/* 写入卡上的「撤销这次写入」。
   每次覆盖/新建文件之前，内核已经把原样存成检查点；这个按钮就是把那一格退回来，
   不经过模型、不消耗 token —— 改坏了不用再求 AI「帮我还原」。 */
function undoWriteBtn(seq, sid, summary) {
  const b = document.createElement('button');
  b.className = 'btn sm cp-undo';
  b.type = 'button';
  b.textContent = '撤销这次写入';
  b.title = '把文件退回这次写入之前的样子（检查点 #' + seq + '，回退本身也会留一格，退错了还能再退）';
  b.onclick = async ev => {
    ev.preventDefault(); ev.stopPropagation();
    const name = String(summary || '').replace(/^已写入[：:]\s*/, '').split(/[（(]/)[0].trim();
    if (!confirm('把 ' + (name || '这个文件') + ' 退回写入之前的样子？\n\n检查点 #' + seq + '，回退后还能再退回来。')) return;
    b.disabled = true;
    try {
      const r = await call('restoreCheckpoint', { sid: Number(sid) || 0, seq: Number(seq) });
      if (r && r.ok === false) {
        b.disabled = false;
        toast('撤销失败：' + (r.err || '未知错误'), 'error');
      } else {
        b.textContent = '已撤销';
      }
    } catch (e) {
      b.disabled = false;
      toast('撤销失败：' + (e && e.message || e), 'error');
    }
  };
  return b;
}

function workerOpenBtn(sid) {
  const b = document.createElement('button');
  b.className = 'btn sm worker-open';
  b.type = 'button';
  b.textContent = '查看 Worker 过程';
  b.title = '打开这个 Worker 的会话：收到的任务、产出、以及用的是哪个模型';
  b.onclick = ev => { ev.preventDefault(); ev.stopPropagation(); call('sessionGet', { sid: Number(sid) }); };
  return b;
}

const wStateName = s => ({ active: '进行中', idle: '空闲', stopped: '已停', done: '完成' }[s] || s || '');

function showWorkerSession(m) {
  const rec = m.record || {};
  const body = openModal('worker', 'Worker · ' + (rec.title || ('会话 #' + m.sid)), [
    { t: '关闭' },
    { t: '刷新', fn: () => { call('sessionGet', { sid: m.sid }); return false; } },
  ]);
  if (!m.found) {
    body.appendChild(hintEl('没有找到这个 Worker 的会话记录（名单里删掉不影响历史，但记录可能已被清理）。'));
    return;
  }
  const head = document.createElement('div');
  head.className = 'hint';
  head.style.marginBottom = '10px';
  head.textContent = '会话 #' + rec.sid + ' · ' + wStateName(rec.state) +
    ' · 上级 Router #' + (rec.parentSid || 0) + ' · 每次跑完的摘要：' + (rec.summary || '（无）');
  body.appendChild(head);

  const msgs = rec.messages || [];
  if (!msgs.length) { body.appendChild(hintEl('这个 Worker 还没跑过。')); return; }
  const box = document.createElement('div');
  box.className = 'wsession';
  let turn = 0;
  for (const msg of msgs) {
    const isTask = msg.role === 'user';
    if (isTask) turn++;
    const blk = document.createElement('div');
    blk.className = 'wmsg' + (isTask ? ' task' : '');
    const h = document.createElement('div');
    h.className = 'wmsg-h';
    h.innerHTML = '<span>' + (isTask ? ('第 ' + turn + ' 轮 · 派给它的任务') : ('第 ' + Math.max(turn, 1) + ' 轮产出')) + '</span>' +
      (isTask ? '' : '<em>' + esc(msg.model || '模型未记录') + '</em>');
    const c = document.createElement('div');
    c.className = 'wmsg-b';
    c.innerHTML = md(msg.content || '');
    blk.append(h, c);
    box.appendChild(blk);
  }
  body.appendChild(box);
}

function showSessionTree(m) {
  const body = openModal('sessiontree', 'SuperAgent 架构', [
    { t: '关闭' },
    { t: '刷新', fn: () => { call('sessionTree'); return false; } },
  ]);
  const st = m.stats || {};
  const head = document.createElement('div');
  head.className = 'hint';
  head.style.marginBottom = '10px';
  head.textContent = 'Router ' + (st.routerCount || 0) + '个 · Worker ' + (st.workerCount || 0) +
    '个（活跃 ' + (st.activeWorkers || 0) + ' / 已停 ' + (st.stoppedWorkers || 0) + '）· 主会话 ' +
    (st.mainCount || 0) + '个。Router 只持有共享摘要，Worker 各自独立上下文，互不串味。';
  body.appendChild(head);

  const routers = m.routers || [];
  if (!routers.length) {
    const e = document.createElement('div');
    e.className = 'hint';
    e.textContent = '还没有 Router 记录。在对话里让助手用「拆分任务」跑一次复杂任务，这里就会出现路由层与各路 Worker。';
    body.appendChild(e);
    return;
  }
  const stateName = s => ({ active: '进行中', idle: '空闲', stopped: '已停', done: '完成' }[s] || s || '');
  const stateColor = s => s === 'active' ? 'var(--blue)' : s === 'stopped' ? '#FF3B30' : s === 'done' ? '#34C759' : 'var(--muted)';
  for (const r of routers) {
    const card = document.createElement('div');
    card.style.cssText = 'border:1px solid var(--border);border-radius:12px;padding:10px 12px;margin-bottom:10px';
    const t = document.createElement('div');
    t.style.cssText = 'display:flex;align-items:center;gap:8px;font-size:13px;font-weight:600';
    t.innerHTML = '<span>Router #' + r.sid + '</span>' +
      '<span style="font-size:11px;font-weight:500;color:' + stateColor(r.state) + '">' + esc(stateName(r.state)) + '</span>' +
      '<span style="margin-left:auto;font-size:11px;color:var(--muted);font-weight:400">' + esc(r.title || '') + '</span>';
    card.appendChild(t);
    if (r.summary) {
      const sm = document.createElement('div');
      sm.className = 'hint';
      sm.style.margin = '6px 0 8px';
      sm.textContent = r.summary;
      card.appendChild(sm);
    }
    for (const w of (r.workers || [])) {
      const row = document.createElement('div');
      row.style.cssText = 'display:flex;align-items:flex-start;gap:8px;padding:6px 0 6px 14px;border-left:2px solid var(--border);margin-left:2px;font-size:12.5px;cursor:pointer';
      row.title = '点开看这个 Worker 的会话';
      row.onclick = () => call('sessionGet', { sid: w.sid });
      row.innerHTML = '<span style="color:var(--muted)">└</span>' +
        '<span style="min-width:64px;font-weight:600">' + esc(w.role || ('#' + w.sid)) + '</span>' +
        '<span style="font-size:11px;color:' + stateColor(w.state) + '">' + esc(stateName(w.state)) + '</span>' +
        '<span style="color:var(--muted);font-size:11.5px;flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap" title="' +
        esc(w.summary || '') + '">' + esc(w.summary || '（无产出）') + '</span>' +
        '<span style="color:var(--muted);font-size:11px">#' + w.sid + '</span>';
      card.appendChild(row);
    }
    body.appendChild(card);
  }
}

// GitHub 设备码登录：显示 8 位 code + 打开浏览器 + 复制；后台轮询由内核负责
let loginModalName = '';
function showConnectorLogin(m) {
  if (m.state === 'ok') {
    closeModal(true);
    toast('GitHub 已连接：' + (m.account || '') );
    if (S.settings) { S.settings.connectors = null; call('connectorList'); }
    return;
  }
  if (m.state === 'fail') {
    closeModal(true);
    toast('GitHub 登录未完成：' + (m.msg || ''), 'error');
    return;
  }
  if (m.state === 'waiting') {
    const el = document.getElementById('loginWait');
    if (el) el.textContent = '还在等你授权…（剩余约 ' + (m.left || 0) + '秒）';
    return;
  }
  if (m.state !== 'code') return;

  const body = openModal('connlogin', '用 GitHub 登录', [
    { t: '取消', fn: () => call('connectorLoginCancel') },
  ]);
  const code = String(m.userCode || '');
  body.innerHTML =
    '<div class="hint">在浏览器里打开下面这个地址，输入这 8 位代码，点 Authorize 授权。授权完成后这个窗口会自动关掉。</div>' +
    '<div style="font:700 26px/1.4 ui-monospace,Consolas,monospace;letter-spacing:4px;text-align:center;' +
      'padding:14px;margin:12px 0;border:1px dashed var(--border);border-radius:12px;background:var(--card)">' +
      esc(code) + '</div>' +
    '<div style="display:flex;gap:8px;justify-content:center;margin-bottom:10px">' +
      '<button class="btn pri sm" id="loginOpen">打开授权页</button>' +
      '<button class="btn sm" id="loginCopy">复制代码</button></div>' +
    '<div class="hint" id="loginWait">等待授权…</div>' +
    '<div class="hint">授权页：' + esc(m.url || 'https://github.com/login/device') + '</div>';
  const open = document.getElementById('loginOpen');
  if (open) open.onclick = () => call('openUrl', { url: m.url || 'https://github.com/login/device' });
  const cp = document.getElementById('loginCopy');
  if (cp) cp.onclick = () => { try { navigator.clipboard.writeText(code); toast('代码已复制'); } catch (e) { } };
  // 自动把授权页推给浏览器：用户少一步
  call('openUrl', { url: m.url || 'https://github.com/login/device' });
}

function showRouteDecision(m) {
  const body = openModal('routediag', '路由诊断', [{ t: '关闭' }]);
  if (m.error) {
    const e = document.createElement('div');
    e.className = 'hint';
    e.textContent = m.error;
    body.appendChild(e);
    return;
  }
  const head = document.createElement('div');
  head.style.cssText = 'font-size:13px;font-weight:600;margin-bottom:8px';
  head.textContent = (m.path === 'slow' ? '慢路径 · 拆分并行' : '快路径 · 单个助手直做') +
    '（置信度 ' + m.confidence + '，规划 ' + (m.workers || 1) + '路）';
  body.appendChild(head);
  const ul = document.createElement('div');
  ul.style.cssText = 'font-size:12.5px;line-height:1.75;color:var(--text)';
  ul.innerHTML = (m.reasons || []).map(r => '· ' + esc(r)).join('<br>') +
    ((m.roles || []).length ? '<br><span style="color:var(--muted)">识别到的角色：' + esc(m.roles.join(' / ')) + '</span>' : '');
  body.appendChild(ul);
  const src = document.createElement('div');
  src.className = 'hint';
  src.style.marginTop = '10px';
  src.textContent = '规则判定、毫秒级出结果，不额外花一次模型调用。判定只是建议：助手仍可自行决定要不要调「拆分任务」。';
  body.appendChild(src);
}

function setTabUI(t) {  // 集群标签页已撤掉，界面永远停在「AI 助手」；内核里 kind=2 的历史会话仍能正常读取
  S.tab = 0;
  document.querySelectorAll('#seg button').forEach(b =>
    b.classList.toggle('on', +b.dataset.tab === S.tab));
  $('#btnClusterTpl').classList.add('hidden');
  renderAgents();
  $('#mode').classList.remove('hidden');
  $('#input').placeholder = '今天帮你做些什么？@ 添加上下文，/ 调用技能与指令';
  document.querySelector('#composer').dataset.tab = S.tab;
}

/* ---------------- Agent 名片（集群） ---------------- */
let agentCardSid = 0;
const stCls = s => s === '运行中' ? 'run' : s === '完成' ? 'done' : s === '失败' ? 'bad' :
  s === '已停止' ? 'stop' : 'idle';
const stText = a => a.activity || (a.status === '运行中' ? '正在干活…' :
  a.status === '待命' ? '本轮没上场' : a.status === '空闲' ? '还没派过活' : a.status);

function renderAgents() {
  const box = $('#agents');
  if (!box) return;
  const list = S.tab === 1 ? (S.agents || []) : [];
  if (!list.length) { box.classList.add('hidden'); box.innerHTML = ''; return; }
  box.classList.remove('hidden');
  const running = list.filter(a => a.status === '运行中').length;
  let html = '<div class="ag-head"><span class="ag-title">本场名册 ' + list.length + '人</span>' +
    (running ? '<span class="ag-run">● ' + running + '人正在干活</span>' : '') +
    '<span class="ag-hint">点名片看它在干什么</span></div><div class="ag-list">';
  for (const a of list) {
    html += '<button class="ag-card' + (a.active ? '' : ' off') + '" data-sid="' + a.sid + '">' +
      '<i class="ag-av" style="background:' + esc(a.color || '#4A90D9') + '">' + esc(a.avatar || 'A') + '</i>' +
      '<span class="ag-main"><span class="ag-name">' + esc(a.name) + '</span>' +
      '<span class="ag-act">' + esc(stText(a)) + '</span></span>' +
      '<em class="ag-st ' + stCls(a.status) + '">' + esc(a.status) + '</em></button>';
  }
  box.innerHTML = html + '</div>';
  box.querySelectorAll('.ag-card').forEach(el => {
    el.onclick = () => {
      const a = (S.agents || []).find(x => String(x.sid) === el.dataset.sid);
      if (a) openAgentCard(a);
    };
  });
}

function agentSec(title, text, id, cls) {
  const d = document.createElement('div');
  d.className = 'ac-sec';
  const h = document.createElement('div');
  h.className = 'ac-h'; h.textContent = title;
  const b = document.createElement('div');
  b.className = 'ac-b' + (cls ? ' ' + cls : '');
  if (id) b.id = id;
  b.textContent = text || '（暂无）';
  d.append(h, b);
  return d;
}

function openAgentCard(a) {
  agentCardSid = a.sid;
  const body = openModal('agent', 'Agent 名片 · ' + a.name, [{ t: '关闭' }]);
  const box = document.createElement('div');
  box.className = 'acard';
  const head = document.createElement('div');
  head.className = 'ac-head';
  const av = document.createElement('i');
  av.className = 'ag-av big';
  av.style.background = a.color || '#4A90D9';
  av.textContent = a.avatar || 'A';
  const meta = document.createElement('div');
  meta.className = 'ac-meta';
  const n = document.createElement('div');
  n.className = 'ac-name';
  n.innerHTML = esc(a.name) + ' <em id="acSt" class="ag-st ' + stCls(a.status) + '">' + esc(a.status) + '</em>' +
    (a.active ? '' : ' <em class="ag-st idle">本轮待命</em>');
  const now = document.createElement('div');
  now.className = 'ac-now';
  now.id = 'acNow';
  now.textContent = stText(a);
  meta.append(n, now);
  head.append(av, meta);
  box.appendChild(head);
  if (a.task) box.appendChild(agentSec('分工', a.task, 'acTask'));
  if (a.result) box.appendChild(agentSec('产出（这一轮交给指挥官的）', a.result, 'acRes', 'md'));
  if (a.text && a.text !== a.result) box.appendChild(agentSec('输出', a.text, 'acOut', 'md'));
  box.appendChild(agentSec('过程（工具调用）', a.log, 'acLog', 'log'));
  body.appendChild(box);
}

/* 详情开着的时候跟着实时刷新（不重建，免得打断阅读） */
function refreshAgentCard() {
  if (modalName !== 'agent' || !agentCardSid) return;
  const a = (S.agents || []).find(x => x.sid === agentCardSid);
  if (!a) return;
  const st = $('#acSt');
  if (st) { st.textContent = a.status; st.className = 'ag-st ' + stCls(a.status); }
  const now = $('#acNow'); if (now) now.textContent = stText(a);
  const set = (id, v) => { const e = $('#' + id); if (e && v) e.textContent = v; };
  set('acRes', a.result);
  set('acOut', a.text && a.text !== a.result ? a.text : '');
  set('acLog', a.log);
}

/* ---------------- 任务清单面板 ---------------- */
/* 数据只从内核来（ev:'todo' / conv 里的 todo）。界面不推断、不打勾：
   模型说哪一步做完了就是哪一步——这条链路上撒谎的只可能是模型，不是界面。 */
let todoItems = [];
let todoCollapsed = false;

function todoSig() { return todoItems.map(t => t.status + ':' + t.text).join('\u0001'); }

function setTodo(payload) {
  const panel = $('#todoPanel');
  if (!panel) return;
  const items = (payload && payload.items) || [];
  if (!items.length) {
    todoItems = [];
    const list = $('#todoList');
    if (list) { list.innerHTML = ''; list.dataset.sig = ''; }
    panel.classList.add('hidden');
    panel.classList.remove('busy');
    return;
  }
  todoItems = items;
  panel.classList.remove('hidden');
  panel.classList.toggle('collapsed', todoCollapsed);
  paintTodo(payload);
}

function paintTodo(payload) {
  const items = todoItems;
  const done = payload && typeof payload.done === 'number'
    ? payload.done : items.filter(t => t.status === 'done').length;
  const total = payload && typeof payload.total === 'number' ? payload.total : items.length;
  const cnt = $('#todoCount'); if (cnt) cnt.textContent = done + '/' + total;
  const fill = $('#todoBarFill');
  if (fill) fill.style.width = (total ? Math.round(done / total * 100) : 0) + '%';
  const panel = $('#todoPanel');
  if (panel) panel.classList.toggle('busy', items.some(t => t.status === 'active'));

  const list = $('#todoList');
  if (!list) return;
  const sig = todoSig();
  if (list.dataset.sig === sig) return;    // 只改了计数就不重建 DOM（省得动画一直重放）
  list.dataset.sig = sig;
  const frag = document.createDocumentFragment();
  items.forEach(t => {
    const row = document.createElement('div');
    row.className = 'todo-row ' + (t.status === 'done' ? 'done' : t.status === 'active' ? 'active' : '');
    const dot = document.createElement('span'); dot.className = 'tdot';
    const tx = document.createElement('span'); tx.className = 'ttext'; tx.textContent = t.text || '';
    row.append(dot, tx);
    frag.appendChild(row);
  });
  list.innerHTML = '';
  list.appendChild(frag);
}

/* ---------------- 事件分发 ---------------- */
function handleEvent(m) {
  switch (m.ev) {
    case 'uiReady':
      call('boot');
      break;
    case 'boot':
      S.version = m.version || ''; S.theme = m.theme;
      // 内部构建号 + 代号（v3.2.3 · nebula.4）：同版本号重新打包时，靠它说明手上是哪一次构建
      S.versionFull = m.display || S.version;
      S.previewNotice = m.previewNotice || '';
      S.build = m.build || 0; S.code = m.code || '';
      S.settings = m.settings || {}; S.prompts = m.prompts || [];
      S.clusterTemplates = m.clusterTemplates || []; S.skills = m.skills || [];
      // 上次联网拉到的模型列表（内核按 API 地址缓存在 data/models-cache.json）：
      // 一启动就能显示，不用等网络，也不至于每次开面板都空着转圈。
      if (m.models && m.models.models && m.models.models.length) {
        apiModelList = m.models.models;
        apiModelSource = String((m.settings || {}).apiUrl || '');
        apiModelFetched = m.models.fetchedUtc || '';
      }
      S.pet = m.pet !== false; S.update = m.update || null;
      applySettings();
      setTabUI(m.tab || 0);
      S.convs = m.convs || []; S.conv = m.conv; S.items = (m.items || []).map(x => ({ ...x, done: true }));
      S.agents = m.agents || [];
      renderConvs(); renderItems(); renderAgents(); renderStatus(m.status);
      setTodo(m.todo);
      if (S.update) showUpdatePill(S.update);
      // 启动时也要按当前会话的模式对一次：上次退出停在设计会话，冷启动后
      // boot 里只把 S.conv 换掉、没人调 syncConvMode，设计/工作流按钮就一直藏在 HTML 默认的
      // hidden 里，得先切一次别的对话再切回来才出现（用户 2026-12-13 报的 bug）。
      syncConvMode();
      document.title = 'deepsleep v' + (S.versionFull || S.version);
      break;
    case 'tab':
      // 集群页签在界面上已经撤掉（见 setTabUI）：内核里 kind=2 的会话还在，
      // 但它的 tab/conv 事件不能把「AI 助手」这一页顶掉，否则另一条会话的消息会突然串进来
      if (m.tab === 1) break;
      setTabUI(m.tab || 0);
      S.convs = m.convs || []; S.conv = m.conv; S.items = (m.items || []).map(x => ({ ...x, done: true }));
      S.agents = m.agents || [];
      renderConvs(); renderItems(); renderAgents(); renderStatus(m.status);
      syncConvMode();
      break;
    case 'convs':
      if (m.tab != null && m.tab !== S.tab) break;
      S.convs = m.convs || []; renderConvs();
      break;
    case 'conv':
      // 同上：集群会话的整页替换事件一律不认，避免把当前对话的列表换掉
      if (m.tab === 1) break;
      if (m.tab != null) setTabUI(m.tab);
      S.convs = m.convs || []; S.conv = m.conv; S.items = (m.items || []).map(x => ({ ...x, done: true }));
      S.agents = m.agents || [];
      renderConvs(); renderItems(); renderAgents();
      if (m.status) renderStatus(m.status);
      setTodo(m.todo);
      syncConvMode();
      // 换会话：排队条要跟着换。先把旧的抹掉再问内核要这一条的队列，
      // 否则会短暂挂着上一个会话的排队消息。
      S.queue = { queued: 0, guidance: 0, items: [] };
      paintQueue();
      call('queueGet', { sid: (S.conv || {}).sid || 0 });
      break;
    case 'design':
      if (!S.conv || m.conv !== S.conv.sid) break;
      if (m.item) {
        S.designs = [m.item, ...S.designs.filter(x => x.id !== m.item.id)];
        renderDesigns();
        // 新稿出来就自动把面板亮出来：设计模式下最重要的反馈就是「看到东西」
        $('#designPanel')?.classList.remove('hidden');
      }
      break;
    case 'designs':
      if (!S.conv || m.conv !== S.conv.sid) break;
      S.designs = m.items || [];
      renderDesigns();
      break;
    /* ---- 视频工作流 ---- */
    case 'workflows': wfOnList(m); break;
    case 'workflow': wfOnDoc(m); break;
    case 'wfSaved': wfOnSaved(m); break;
    case 'wfNode': wfOnNode(m); break;
    case 'wfRun': wfOnRun(m); break;
    case 'wfExport': wfOnExport(m); break;
    case 'wfUpload': wfOnUpload(m); break;
    case 'wfMedia': wfOnMedia(m); break;
    case 'runtime': renderRuntime(m.info); break;
    case 'agents':
      if (m.kind !== 2) break;
      if (m.conv != null && S.conv && m.conv !== S.conv.sid) break;
      S.agents = m.agents || [];
      renderAgents();
      refreshAgentCard();
      break;
    case 'add': if (m.kind === kind()) addItem(m.item); break;
    case 'todo':
      // 只认当前会话的清单：后台会话（子智能体 / 另一个页签）的进度不该串到眼前
      if (m.conv == null || !S.conv || m.conv === S.conv.sid) setTodo(m);
      break;
    case 'delta': updateText(m.conv, m.id, m.text); break;
    // 工具调用参数还在生成：只报「已准备多少字」，这段原文不显示（满屏花括号没人看得懂）
    case 'prep': setPrep(m.conv, m.id, m.chars); break;
    case 'msgUpdate': patchItem(m.conv, m); break;
    case 'msgRemove': removeItem(m.conv, m.id); break;
    case 'status': if (m.kind === kind() && (m.conv == null || !S.conv || m.conv === S.conv.sid)) renderStatus(m); break;
    case 'usage':
      // 后台会话（子智能体 / 另一个页签）的用量不上底部那一行
      if (m.kind === kind() && (m.conv == null || !S.conv || m.conv === S.conv.sid)) {
        paintUsage(m.usage); paintChannel(m.usage);
      }
      break;
    case 'mode': $('#mode').value = m.mode; break;
    case 'fast': $('#tgFast').checked = !!m.on; break;
    case 'local': $('#tgLocal').checked = !!m.on; break;
    case 'search': $('#tgSearch').checked = !!m.on; break;
    case 'toast': toast(m.text, m.level); break;
    case 'insert': setInput(m.text); break;
    case 'memory': openMemory(m); break;
    case 'skills': S.skills = m.list || []; if (modalName === 'skills') openSkills(m); paintSkillPanel(); break;
    case 'skinChanged':
      // 皮肤是 #skinStyle 叠加层，EmitSettings 已经即时注入；不需要重载整页
      // （重载会丢掉正在输入的文字、折叠状态和滚动位置）。
      toast(m.id ? '皮肤已应用到当前模式' : '已关闭皮肤，恢复当前模式的默认样式');
      break;
    case 'settings': S.settings = m.settings || {}; applySettings(); if (modalName === 'settings') reopenSettingsSoon(settingsTab); break;
    // 混合 Agent：列表 / 账号 / 额度 / 测通结果都由内核推过来，直接把那一页重画
    case 'hybrid':
    case 'hybridTest':
    case 'gatewayUsage':
      if (m.ev === 'hybrid') { S.hybrid = m; paintLoginBtn(); }
      else if (m.ev === 'hybridTest') S.hybridTest = m;
      else S.gatewayUsage = m;
      if (modalName === 'settings' && settingsTab === 0) reopenSettingsSoon(0);
      else if (modalName === 'login' && m.ev === 'gatewayUsage') openLogin();
      break;
    case 'gatewayAuth':
      paintLoginBtn();
      if (modalName === 'login') { if (m.loggedIn) closeModal(); else openLogin(); }
      else if (m.loggedIn && modalName === 'settings') reopenSettingsSoon(0);
      break;
    // DeepSeek 官方账号（自己的账号，不是 DeepSleep 网关）：状态只在设置页第一页显示
    case 'dsAccount':
      S.dsAccount = m.account || {};
      if (modalName === 'settings' && settingsTab === 0) reopenSettingsSoon(0);
      break;
    case 'dsLogin':
      if (m.ok === false) toast('DeepSeek 登录失败：' + (m.error || '未知错误'), 'error');
      break;
    // 运行轨迹：只更新轨迹窗口，别的弹窗不受影响
    case 'traces':
      S.traces = m;
      if (modalName === 'traces') paintTraces(m);
      break;
    case 'syncState': {
      // 只改那一行文字，不重画整页 —— 否则正在输入的框会被清空
      const when = m.at ? String(m.at).replace('T', ' ').replace('Z', '') : '';
      S.gatewaySync = m.ok
        ? ('设置已同步' + (when ? '（' + when + ' UTC）' : '') + (m.message && m.message !== '已同步' && m.message !== '云端设置已恢复' ? ' · ' + m.message : ''))
        : ('同步失败：' + (m.message || '稍后再试'));
      const line = document.getElementById('gwSyncLine');
      if (line) line.textContent = S.gatewaySync;
      break;
    }
    case 'apiModels': {
      apiModelList = m.ok ? (m.models || []) : null;
      // 没选过模型时内核会默认用列表第一个（列表已是免费优先排序）。
      // 这里把界面同步过来：设置里的输入框、顶部模型按钮、下拉选中项一起更新，
      // 别让用户看到「列表有 80 个模型，但当前模型还是空的」。
      if (m.autoModel) {
        if ($('#apiModel')) $('#apiModel').value = m.autoModel;
        if (S.settings) S.settings.apiModel = m.autoModel;
        renderModelLabel();
      }
      const st = $('#apiModelsStatus');
      if (st) {
        st.textContent = m.ok
          ? ('拉到 ' + m.count + ' 个模型'
             + (m.freeCount ? '，其中 ' + m.freeCount + ' 个确认免费（带星标）' : '')
             + (m.autoModel ? '。已默认选用第一个：' + m.autoModel : '，在下面挑一个即可。'))
          : ('失败：' + (m.error || '未知错误'));
        st.style.color = m.ok ? '' : '#c0392b';
      }
      renderModelPicker();
      if (m.ok) {
        apiModelFetched = m.fetchedUtc || new Date().toISOString();
        // 拉到的列表和上次缓存的不是同一份 → 就地重绘并提示，不用用户再点一次
        if (m.changed) {
          paintModelPanel();
          toast('模型列表已更新：' + m.count + ' 个' + (m.freeCount ? '（' + m.freeCount + ' 个免费）' : ''));
        }
      }
      if (m.autoModel) toast('已默认选用第一个模型：' + m.autoModel);
      if (modelPickerRefresh) modelPickerRefresh();   // 对话框里的选择器开着就地刷新
      releaseBtn('btnFetchModels');   // 结果到了就把按钮恢复，别一直停在「正在拉取…」
      break;
    }
    case 'apiTest': {
      const st = $('#apiTestResult');
      if (st) {
        st.textContent = m.ok
          ? ('连接正常 · ' + m.model + ' · ' + m.ms + ' ms · 模型回了：' + (m.reply || '（空）'))
          : ('失败：' + (m.error || '未知错误'));
        st.style.color = m.ok ? '' : '#c0392b';
      }
      releaseBtn('btnApiTest');
      break;
    }
    case 'oauthBind': {
      const out = $('#oauthResult');
      const btn = $('#btnOAuthBind');
      if (btn) { btn.disabled = false; }
      if (m.phase === 'waiting') break;   // 只是「窗口已开」的进度提示
      if (m.ok) {
        // Key 内核已经落盘了，这里把界面同步过来，让用户看得见填了什么
        const isDs = m.keyTail === 'dsh';
        if ($('#apiKey')) {
          // 这里必须写真正的哨兵值：输入框会被「保存」原样读走，
          // 写一句中文说明进去就会变成下一次请求的 Key。
          $('#apiKey').value = isDs ? 'dsh:' : ('••••••••（已保存，尾号 ' + (m.keyTail || '') + '）');
        }
        if ($('#apiUrl')) $('#apiUrl').value = m.url || '';
        if (m.format && $('#apiFormat')) $('#apiFormat').value = m.format;
        if (out) {
          // 用主题变量，换配色也不用改这里；写死绿色在浅底上会发灰
          out.style.color = 'var(--blue)';
          out.textContent = isDs
            ? ('已登录 ' + m.provider + '，主模型已切到账号额度（余额按官网账号算，不用 API Key）。')
            : ('已绑定 ' + m.provider + '，Key 已保存（尾号 ' + (m.keyTail || '') + '）。'
               + '下面已经自动拉回模型列表，挑一个再点「保存」即可。');
        }
      } else if (out) {
        out.style.color = '#c0392b';
        out.textContent = '绑定失败：' + (m.error || '未知错误') + '　（可以改用下面的「按引导绑定」）';
      }
      break;
    }
    case 'ask': showAsk(m); break;
    case 'askClose': closeAsk(m.askId); break;
    case 'update': S.update = m.update; showUpdatePill(m.update); break;
    case 'ctxUsage': paintCtxRing(m); break;
    case 'sessionTree': showSessionTree(m); break;
    case 'session': showWorkerSession(m); break;
    // 上下文超阈值自动压缩：内核已经插了「 …」系统气泡、也弹过 toast、还刷了占用环。
    // 前端只需要在「当前会话」里滚到底，让那条系统消息可见 —— 聊天区在别处滚动时别打断。
    case 'ctxCompacted':
      if (m.sid != null && S.conv && m.sid === S.conv.sid) scrollBottom();
      break;
    case 'workers':
      if (S.settings) S.settings.workers = m.list || [];
      if (modalName === 'settings' && settingsTab === 1) reopenSettingsSoon(1);
      break;
    case 'connectors':
      if (S.settings) S.settings.connectors = m.list || [];
      if (modalName === 'settings' && settingsTab === 1) reopenSettingsSoon(1);
      break;
    case 'connectorLogin': showConnectorLogin(m); break;
    case 'routeDecision': showRouteDecision(m); break;
    // 入口 Router 的判定（自动路由）：不弹窗，只在状态里挂一句，免得每次发消息都盖一层
    case 'routerPick':
      S.lastRoute = m;
      if (m.path === 'slow') toast('Router：慢路径，拆 ' + (m.workers || 2) + ' 路（' +
        ((m.roles || []).join(' / ') || '执行') + '）');
      break;
    case 'watchdog':
      toast('看门狗收掉 ' + (m.reaped || []).length + ' 个卡死会话');
      break;
    case 'triggerFired':
      toast('触发器触发：' + (m.prompt || ''));
      break;
    case 'triggers':
      if (S.settings) S.settings.triggers = m.list || [];
      if (modalName === 'settings' && settingsTab === 1) reopenSettingsSoon(1);
      break;
    case 'updateLatest': S.update = null; $('#btnUpdate').classList.add('hidden'); toast(m.text); break;
    case 'updateProgress': updateProgress(m.percent, m.status); break;
    case 'updateStatus': updateProgress(null, m.text, m.done); break;
    case 'restarting': restarting(); break;
    case 'openMain': call('showWindow'); break;
    // 文心通道撞上百度安全验证：直接把后台浏览器窗口挪出来，用户过一次就能继续
    case 'wenxinNeedUser': {
      toast((m.text || '文心需要你处理一下') + '：浏览器窗口已经打开，处理完回到这里重发就行', 'error');
      call('wenxinReveal');
      break;
    }
    case 'pet': S.pet = !!m.enabled; if (modalName === 'settings') applySettings(); break;
    // hostInfo 是握手里的一次性信息，设置页里没有它的位置。
    // 原来这里 if (modalName === 'settings') openSettings()，等于每来一次事件就把弹窗整个重建一遍。
    case 'hostInfo': S.host = m; break;
    case 'coreLog': {
      const b = $('#coreLogBox');
      if (b) { b.textContent = (b.textContent + '\n' + m.text).split('\n').slice(-8).join('\n'); b.scrollTop = b.scrollHeight; }
      break;
    }
    // ---- 本机 AI / 配置导入 / 归档 / 引导排队 ----
    // 本机 AI / 配置导入 / 归档：数据到了就地重画那一块，绝不重开弹窗。
    // 以前这里写的是 openSettings(...)：openSettings 一执行又会去 call('localAiList')/('archiveList')，
    // 事件回来再 openSettings —— 弹窗无限重建，看上去就是「设置页狂闪」。同一个坑 hostInfo 也在。
    case 'localAi': S.localAgents = m.list || []; refreshSettingsSub(); break;
    case 'localAiPresets': S.aiPresets = m.list || []; refreshSettingsSub(); break;
    case 'agentConfigScan': S.agentConfigs = m.list || []; refreshSettingsSub(); break;
    case 'localAiTest': {
      const st = $('#laTestResult');
      if (st) {
        st.textContent = m.ok ? ('可用 · ' + (m.reply || '').slice(0, 120)) : ('失败：' + (m.error || '未知'));
        st.style.color = m.ok ? '' : '#c0392b';
      }
      break;
    }
    // 关联豆包本体：检测结果就地重画；拉到的模型走 doubaoModels 分支
    case 'doubaoInfo': S.doubao = m.info || {}; refreshSettingsSub(); break;
    case 'doubaoModels': {
      S.doubaoModels = m;
      if (m.ok) toast('已从豆包本体拉到 ' + m.count + ' 个模型，模型下拉已更新。');
      releaseBtn('btnDoubaoModels');
      refreshSettingsSub();
      break;
    }
    // 豆包网关：把本机豆包 CLI 包成 OpenAI 兼容端点
    case 'doubaoGateway':
      S.doubaoGw = m.data || {};
      if (m.data && m.data.running && m.data.modelCount != null) {
        // 网关启动后同步一次模型下拉
      }
      releaseBtn('btnDoubaoGwStart'); releaseBtn('btnDoubaoGwModels');
      refreshSettingsSub();
      break;
    case 'doubaoGatewayModels':
      releaseBtn('btnDoubaoGwModels');
      if ((m.list || []).length) toast('已从豆包 CLI 拉到 ' + m.list.length + ' 个模型。');
      break;
    case 'archiveList': S.archives = m.list || []; refreshSettingsSub(); break;
    case 'archive': toast(m.archived ? ('已归档「' + (m.title || '对话') + '」· 到设置 → 本机 AI / 归档里找回') : ('已恢复「' + (m.title || '对话') + '」')); break;
    case 'promptQueue': S.queue = { queued: m.queued || 0, guidance: m.guidance || 0, items: m.items || [] }; paintQueue(); break;
  }
  // 扩展点：voice.js 这类独立模块在这里挂自己的事件处理，不要再去覆盖 window.handleEvent。
  // 覆盖式接管依赖「谁后加载」，脚本一乱序就会被反过来盖掉，语音事件从此全丢。
  if (typeof window.DSHandleEvent === 'function') {
    try { window.DSHandleEvent(m); } catch (e) { uiLog && uiLog('语音事件处理失败:' + e); }
  }
}

/* ---------------- 提示 ---------------- */
function toast(text, level) {
  const d = document.createElement('div');
  d.className = 'toast' + (level === 'error' ? ' error' : '');
  d.textContent = text;
  $('#toasts').appendChild(d);
  setTimeout(() => d.remove(), level === 'error' ? 9000 : 4200);
}

function confirmBox(title, text, onYes, yesText) {
  const body = openModal('confirm', title, [
    { t: '取消' },
    { t: yesText || '确定', primary: true, fn: () => { onYes(); } },
  ]);
  const p = document.createElement('div');
  p.style.cssText = 'margin:6px 0 14px;line-height:1.6;font-size:12.5px';
  p.textContent = text;
  body.appendChild(p);
}

/* ---------------- 右键菜单 ---------------- */
let curMenu = null;
function menuAt(x, y, items) {
  closeMenu();
  const m = document.createElement('div');
  m.className = 'menu';
  for (const it of items) {
    if (it.sep) { const s = document.createElement('div'); s.className = 'sep'; m.appendChild(s); continue; }
    const b = document.createElement('button');
    b.textContent = it.text;
    b.onclick = () => { closeMenu(); it.fn(); };
    m.appendChild(b);
  }
  document.body.appendChild(m);
  m.style.left = Math.min(x, innerWidth - m.offsetWidth - 6) + 'px';
  m.style.top = Math.min(y, innerHeight - m.offsetHeight - 6) + 'px';
  curMenu = m;
}
function closeMenu() { if (curMenu) { curMenu.remove(); curMenu = null; } }
addEventListener('click', closeMenu, true);
addEventListener('resize', closeMenu);
addEventListener('resize', placeOpenPops);

function convMenu(ev, c) {
  menuAt(ev.clientX, ev.clientY, [
    { text: c.pinned ? '取消置顶' : '置顶', fn: () => call('pinConv', { sid: c.sid, pinned: !c.pinned }) },
    { text: '上移', fn: () => call('moveConv', { sid: c.sid, dir: -1 }) },
    { text: '下移', fn: () => call('moveConv', { sid: c.sid, dir: 1 }) },
    { sep: true },
    { text: c.archived ? '取消归档' : '归档对话', fn: () => call('archiveConv', { sid: c.sid, archived: !c.archived }) },
    { text: '重命名…', fn: () => renameBox(c) },
    { text: '删除', fn: () => confirmBox('删除对话', '确认删除「' + c.title + '」？删除后不可恢复。', () => call('deleteConv', { sid: c.sid }), '删除') },
  ]);
}

function renameBox(c) {
  const body = openModal('rename', '重命名对话', [
    { t: '取消' },
    { t: '保存', primary: true, fn: () => { const v = $('#rnInput').value.trim(); if (v) call('renameConv', { sid: c.sid, title: v }); } },
  ]);
  const f = document.createElement('div');
  f.className = 'field';
  f.innerHTML = '<input id="rnInput" type="text">';
  body.appendChild(f);
  $('#rnInput').value = c.title;
  setTimeout(() => { $('#rnInput').focus(); $('#rnInput').select(); }, 30);
}
/* ---------------- 弹窗骨架 ---------------- */
let modalName = '';
let tracesTimer = null;   // 轨迹窗口的自动刷新定时器（关窗时停掉）
// internal=true 表示是 openModal 内部在换弹窗，不算「用户自己关掉的」
function closeModal(internal) {
  const wasUpdate = modalName === 'update';
  // 轨迹窗口是每 3 秒自己刷一次：关掉就把定时器停掉，不然它在后台一直发命令
  if (tracesTimer) { clearInterval(tracesTimer); tracesTimer = null; }
  if (activeAsk && modalName.indexOf('ask:') === 0) {
    const id = activeAsk;
    activeAsk = null;
    call('answer', { askId: id, yes: false, remember: false });
  }
  $('#modalRoot').classList.remove('on');
  $('#modalRoot').innerHTML = '';
  modalName = '';
  if (wasUpdate && !internal) updateDismissed = true;
}
function openModal(name, title, buttons) {
  closeModal(true);
  modalName = name;
  const wrap = document.createElement('div');
  wrap.className = 'backdrop';
  const m = document.createElement('div');
  m.className = 'modal';
  const h = document.createElement('h3');
  h.textContent = title;
  const body = document.createElement('div');
  body.className = 'body';
  const foot = document.createElement('div');
  foot.className = 'foot';
  for (const b of (buttons || [{ t: '关闭' }])) {
    const btn = document.createElement('button');
    btn.className = 'btn' + (b.primary ? ' primary' : '') + (b.danger ? ' danger' : '');
    btn.textContent = b.t;
    btn.onclick = () => { if (!b.fn || b.fn() !== false) closeModal(); };
    foot.appendChild(btn);
  }
  m.append(h, body, foot);
  wrap.appendChild(m);
  wrap.onclick = e => { if (e.target === wrap) closeModal(); };
  const root = $('#modalRoot');
  root.innerHTML = '';
  root.appendChild(wrap);
  root.classList.add('on');
  return body;
}
function field(label, id, value, type, hint) {
  const d = document.createElement('div');
  d.className = 'field';
  // textarea 必须显式闭合：以前写成 "<textarea ...>"，提示文字会被当成它的正文塞进去，
  // 结果输入框是空的、提示跑到框里，还查不到（这个坑对「自定义请求体」这种多行框最致命）。
  const tag = type === 'select'
    ? '<select id="' + id + '"></select>'
    : type === 'textarea'
      ? '<textarea id="' + id + '"></textarea>'
      : '<input id="' + id + '" type="' + (type || 'text') + '">';
  d.innerHTML = '<label for="' + id + '">' + esc(label) + '</label>' + tag +
    (hint ? '<div class="hint">' + esc(hint) + '</div>' : '');
  const el = d.querySelector('#' + id);
  if (type !== 'select') el.value = value == null ? '' : value;
  return d;
}
function ck(label, id, on) {
  const d = document.createElement('label');
  d.className = 'ck';
  d.innerHTML = '<input type="checkbox" id="' + id + '"><span>' + esc(label) + '</span>';
  d.querySelector('#' + id).checked = !!on;
  return d;
}
function hintEl(text) {
  const d = document.createElement('div');
  d.className = 'hint';
  d.textContent = text;
  return d;
}
function val(id) { const e = $('#' + id); return e ? e.value.trim() : ''; }
function chk(id) { const e = $('#' + id); return !!(e && e.checked); }

/* 「自定义请求体」输入框：一个 JSON 对象，合并进每次对话请求。
   留空 = 完全不改请求，所以这个功能不配也能用。 */
function extraBodyField(value) {
  const d = field('自定义请求体（JSON 对象，可选）', 'extraBody', value || '', 'textarea',
    '合并进每次对话请求：同名键覆盖，嵌套对象递归合并，数组整体替换。例：{"top_k": 40}。留空 = 不改请求。');
  const el = d.querySelector('#extraBody');
  if (el) {
    el.rows = 4;
    el.placeholder = '{"top_k": 40}';
    el.style.fontFamily = 'ui-monospace, Consolas, monospace';
    el.style.fontSize = '12px';
  }
  const tip = document.createElement('div');
  tip.className = 'hint';
  d.appendChild(tip);
  if (el) el.addEventListener('blur', () => {
    const t = (el.value || '').trim();
    if (!t) { tip.textContent = ''; return; }
    try {
      const o = JSON.parse(t);
      if (!o || typeof o !== 'object' || Array.isArray(o)) throw new Error('顶层必须是一个对象');
      tip.textContent = '✓ JSON 合法，会合并进请求';
      tip.style.color = 'var(--ok, #16a34a)';
    } catch (err) {
      tip.textContent = '✗ 不是合法的 JSON 对象：' + err.message;
      tip.style.color = 'var(--bad, #d93025)';
    }
  });
  return d;
}

/* ---------------- 记忆 ---------------- */
function openMemory(m) {
  if (!m) { call('memoryGet'); return; }
  const body = openModal('memory', '长期记忆（跨会话生效）', [
    { t: '取消' },
    { t: '清空', danger: true, fn: () => call('memoryClear') },
    { t: '保存', primary: true, fn: () => call('memorySave', { text: val('memText') }) },
  ]);
  const f = document.createElement('div');
  f.className = 'field';
  f.innerHTML = '<textarea id="memText" placeholder="每行一条记忆，例如：\n用户是产品经理，偏好简洁的答复\n项目约定：代码要写注释"></textarea>';
  body.appendChild(f);
  $('#memText').value = m.text || '';
  setTimeout(() => { const t = $('#memText'); if (t) t.focus(); }, 30);
}

/* ---------------- 技能 ---------------- */
function openSkills(m) {
  const list = (m && m.list) || S.skills || [];
  const body = openModal('skills', '技能管理', [{ t: '关闭' }]);
  if (!m) call('skills');
  const intro = document.createElement('div');
  intro.style.cssText = 'font-size:12px;color:var(--muted);margin:8px 0';
  intro.textContent = '已安装技能（AI 识别技能名后会自动套用说明）：共 ' + list.length + ' 个';
  body.appendChild(intro);
  for (const s of list) {
    const d = document.createElement('div');
    d.className = 'list-item';
    d.innerHTML = '<div class="n"><div>' + esc(s.name) + '</div><div class="d">' + esc(s.description || '') + '</div></div>';
    const del = document.createElement('button');
    del.className = 'btn danger'; del.textContent = '删除';
    del.onclick = () => call('skillRemove', { name: s.name });
    d.appendChild(del);
    body.appendChild(d);
  }
  const f = document.createElement('div');
  f.className = 'field';
  f.innerHTML = '<label>从 URL 安装（SKILL.md 直链）</label><input id="skillUrl" type="text" placeholder="https://.../SKILL.md">';
  body.appendChild(f);
  const row = document.createElement('div');
  row.style.cssText = 'display:flex;gap:8px;margin:4px 0 12px';
  const b1 = document.createElement('button');
  b1.className = 'btn'; b1.textContent = '从 URL 安装';
  b1.onclick = () => { const u = val('skillUrl'); if (u) call('skillInstallUrl', { url: u }); };
  const b2 = document.createElement('button');
  b2.className = 'btn'; b2.textContent = '从本地文件夹安装';
  b2.onclick = () => call('pickFolder');
  row.append(b1, b2);
  body.appendChild(row);
}
/* ---------------- 超级连接 ---------------- */
let slTimer = null;
function stopSlPoll() { if (slTimer) { clearInterval(slTimer); slTimer = null; } }

/* ---------------- 应用内远程桌面 / 完整控制台 ----------------
   桌面端界面本身就是 WebView2 / Photino 网页，再走 openUrl 会拉起系统浏览器 ——
   等于又开一个外壳：会话不共享、主题对不上、切回来还得 Alt+Tab，手机上更是直接
   跳出去回不来。这里在同一个窗口里用 iframe 承载对端页面。
   只有「在新窗口打开」才真的交给系统浏览器（用户主动要的时候）。 */
const RD_URL = { url: '', title: '' };

function openInApp(url, title, info) {
  const root = $('#rdRoot'), frame = $('#rdFrame');
  if (!root || !frame) { call('openUrl', { url }); return; }   // 老界面兜底：还是开外部浏览器
  RD_URL.url = url;
  RD_URL.title = title || '远程桌面';
  $('#rdTitle').textContent = RD_URL.title;
  $('#rdInfo').textContent = info || '';
  frame.src = url;
  root.classList.remove('hidden');
}

function closeInApp() {
  const root = $('#rdRoot'), frame = $('#rdFrame');
  if (!root || !frame) return;
  root.classList.add('hidden');
  frame.src = 'about:blank';   // 断掉里面的 SSE 推流，别让它在后台继续拉画面
  RD_URL.url = '';
}

function wireRd() {
  const root = $('#rdRoot');
  if (!root) return;
  $('#rdBack').onclick = () => closeInApp();
  $('#rdReload').onclick = () => { const f = $('#rdFrame'); if (f) f.src = f.src; };
  $('#rdOpen').onclick = () => { if (RD_URL.url) call('openUrl', { url: RD_URL.url }); };
  // 内嵌期间 Esc 当「返回」，但别抢输入框和 iframe 里的 Esc（iframe 内的按键不会冒泡到本页，
  // 所以这里只在焦点还留在外层时才生效，安全）。
  document.addEventListener('keydown', e => {
    if (e.key === 'Escape' && !$('#rdRoot').classList.contains('hidden')) {
      const t = e.target;
      if (t && t.tagName === 'IFRAME') return;
      closeInApp();
    }
  });
}

function openSuperLink() {
  const body = openModal('superlink', '超级连接', [{ t: '关闭', fn: stopSlPoll }]);
  const box = document.createElement('div');
  box.innerHTML =
    '<div class="hint">让另一台设备（手机 / 平板 / 另一台电脑）也能用这台机器上的 deepsleep，远程桌面连上就能用：<br>' +
    '· 想让别人连你 → 点「生成配对码」，把 6 位数字给对方；<br>' +
    '· 想连别人 → 在下面输入对方显示的 6 位数字。</div>' +
    '<div class="field" style="display:flex;gap:8px;margin-top:12px">' +
      '<button class="btn" id="slHost">生成配对码</button>' +
      '<button class="btn" id="slStop">断开</button>' +
    '</div>' +
    '<div id="slCodeBox" style="display:none;text-align:center;margin:4px 0 12px">' +
      '<div class="hint">把这 6 位数字给对方（5 分钟内有效）</div>' +
      '<div id="slCode" style="font:700 40px/1.45 ui-monospace,Consolas,monospace;letter-spacing:.22em"></div>' +
    '</div>' +
    '<div class="field"><label>配对：输入对方的 6 位配对码</label>' +
      '<div style="display:flex;gap:8px">' +
        '<input id="slJoinCode" maxlength="6" inputmode="numeric" placeholder="000000" style="flex:1">' +
        '<button class="btn" id="slJoin">连接</button>' +
      '</div></div>' +
    '<div id="slState" class="hint" style="margin-top:12px;min-height:20px"></div>' +
    '<div id="slActions" style="display:none;gap:8px;margin-top:6px">' +
      '<button class="btn" id="slRd">打开远程桌面</button>' +
      '<button class="btn" id="slFull">打开完整控制台</button>' +
    '</div>';
  body.appendChild(box);

  $('#slHost').onclick = () => { $('#slHost').disabled = true; call('superlinkHost').then(updateSl); };
  $('#slStop').onclick = () => call('superlinkStop').then(updateSl);
  $('#slJoin').onclick = () => {
    const c = ($('#slJoinCode').value || '').replace(/\D/g, '');
    if (c.length !== 6) { $('#slState').textContent = '配对码是 6 位数字。'; return; }
    call('superlinkJoin', { code: c }).then(updateSl);
  };
  $('#slJoinCode').addEventListener('input', function () {
    this.value = this.value.replace(/\D/g, '').slice(0, 6);
    if (this.value.length === 6) $('#slJoin').click();
  });

  stopSlPoll();
  slTimer = setInterval(() => {
    if (modalName !== 'superlink') { stopSlPoll(); return; }
    call('superlinkStatus').then(updateSl);
  }, 1500);
  call('superlinkStatus').then(updateSl);
}

function updateSl(st) {
  if (!st || !st.state) return;
  S.sl = st;
  const codeEl = $('#slCode');
  if (!codeEl) return;
  const isHost = st.role === 'host';
  const active = st.state !== 'idle';
  codeEl.textContent = st.code || '';
  $('#slCodeBox').style.display = (isHost && st.code && active) ? 'block' : 'none';
  $('#slHost').disabled = (st.state === 'waiting' || st.state === 'connecting');
  const txt = {
    idle: '没在连接。',
    waiting: st.message || '等对方连过来…',
    connecting: st.message || '正在连…',
    connected: st.message || '已连上。',
    error: st.message || '出错了。',
  }[st.state] || st.message || '';
  $('#slState').textContent = (active && st.role ? '【' + (isHost ? '被连' : '去连') + '】' : '') + txt;
  const acts = $('#slActions');
  if (st.state === 'connected' && st.baseUrl) {
    acts.style.display = 'flex';
    const base = String(st.baseUrl).replace(/\/+$/, '');
    const tk = encodeURIComponent(st.remoteToken || '');
    // 令牌放 # 片段：片段不发给服务器，也不会被隧道商（serveo 免费版）的浏览器警告页
    // 「Continue」表单提交（action=""的 GET）把查询串顶掉 —— 之前 rd.html 报「缺少配对令牌」就是这个原因。
    //
    //  这里用应用内覆盖层承载，不再 openUrl 拉系统浏览器（桌面端本身就是 WebView）。
    const peer = st.peer ? '对端：' + st.peer : '';
    const via = st.p2p ? '点对点直连' : '内置隧道';
    // u 和 t 都放 # 片段：query 会被 serveo 免费隧道那个英文警告页的
    // 「Continue」表单（action=""的 GET 提交）整条顶掉，放片段才不会被带走。
    $('#slRd').onclick = () => openInApp(
      base + '/web/core/rd.html#u=' + encodeURIComponent(base) + '&t=' + tk,
      '远程桌面', via + (peer ? ' · ' + peer : ''));

    // 「完整控制台」是对端内核的整站页面。它需要带 u=（对端地址）才能知道自己该连谁，
    // 且它自己是完整 HTML 页面，塞进 iframe 完全没问题。
    const fullUrl = base + '/web/core/#u=' + encodeURIComponent(base) + '&t=' + tk;
    $('#slFull').onclick = () => openInApp(fullUrl, '完整控制台', via + (peer ? ' · ' + peer : ''));
  } else {
    acts.style.display = 'none';
  }
}

/* ---------------- 设置 ---------------- */
/* 第三方 .dslp 皮肤：叠加在内置界面样式之上的可选层。
   皮肤只许改 CSS 变量和自己的类，别动 body 的类名（body.skin-on 除外）。 */
function applySkin(sk) {
  let st = document.getElementById('skinStyle');
  if (!sk) {
    if (st) st.textContent = '';
    document.body.classList.remove('skin-on');
    return;
  }
  if (!st) {
    st = document.createElement('style');
    st.id = 'skinStyle';
    document.head.appendChild(st);
  }
  document.body.classList.add('skin-on');
  const vars = Object.entries(sk.vars || {}).map(([k, v]) => k + ':' + v + ';').join('');
  //  必须挂到 body.skin-on 上：内置变量定义在 body{}（0,0,1），
  //   直接写 body{--bg:…} 同样是 (0,0,1) 不一定赢；skin-on 是 (0,1,1) 且本 <style>
  //   后插入，能盖住默认值 —— 这正是「皮肤叠加层」该有的优先级。
  const scope = 'body.skin-on';
  let css = (vars ? scope + '{' + vars + '}' : '') + '\n' + (sk.css || '');
  if (sk.wallpaper) {
    css += '\n' + scope + '{background-image:url("' + sk.wallpaper + '");background-size:cover;background-attachment:fixed;}';
  }
  st.textContent = css;
}

/* 右下角「可用工具」：内置 + 用户装的 .dslt 自定义工具。
   工具集变了（装/删扩展）会重新渲染，点一下直接跳到设置里的扩展页。 */
const BUILTIN_TOOLS = [
  '运行命令', '运行Python脚本', '操作电脑', '读取文件', '写入文件', '打开文件',
  '网络搜索', '深度研究', '抓取网页', '看图', '生成图片', '生成视频',
  '记住', '删除记忆', '安装扩展', '制作扩展', '拆分任务'
];

function toolBarText() {
  const ext = ((S.settings && S.settings.extTools) || []).filter(t => t.enabled);
  const names = ext.map(t => t.name);
  let txt = (BUILTIN_TOOLS.length + names.length) + ' 个工具';
  if (names.length) txt += ' · 自定义：' + names.join('、');
  return txt;
}

function toolBarTitle() {
  const ext = ((S.settings && S.settings.extTools) || []).filter(t => t.enabled);
  const lines = ['内置：' + BUILTIN_TOOLS.join('、')];
  if (ext.length) lines.push('自定义：' + ext.map(t => t.name + '（' + (t.description || '无说明') + '）').join('、'));
  lines.push('界面版本：' + (window.__uiVersion || '未知'));
  lines.push('点这里管理扩展（设置 → 扩展）');
  return lines.join('\n');
}

function renderToolBar() {
  const el = $('#toolBar');
  if (!el) return;
  el.textContent = toolBarText();
  el.title = toolBarTitle();
  el.onclick = () => openSettings(S.settings, 1);
}

/* 思考强度：档位按钮的高亮跟着内核下发的 settings.reasoning 走，
   这样在别处（设置页 / 另一台设备同步过来的配置）改了也能对上。 */
function paintReasoning(level) {
  const seg = $('#reasonSeg');
  if (!seg) return;
  const cur = level || 'off';
  seg.querySelectorAll('button[data-level]').forEach(b => {
    b.classList.toggle('on', b.dataset.level === cur);
  });
  const hint = seg.parentElement && seg.parentElement.querySelector('.reason-cur');
  if (hint) hint.textContent = ({ off: '关', low: '低', medium: '中', high: '高' })[cur] || '高';
}

/* 顶栏语言按钮的标签：中文界面显示 EN（点了去英文），英文界面显示「中」 */
function paintLangBtn() {
  const b = $('#btnLang');
  if (!b) return;
  const en = window.DS_I18N && DS_I18N.lang === 'en';
  b.textContent = en ? '中' : 'EN';
  b.title = en ? 'Switch to Chinese / 切回中文' : 'Switch to English / 切换英文';
}

/* 切完语言只做「回填 + 重绘」，顺序不能反：
 *   i18n 已经把 data-t / data-tp / data-tt 的静态节点换好（含切回中文的还原），
 *   但 JS 里用 T() 拼出来的动态文案（状态行、对话列表日期分组、工具条）还得重跑渲染。 */
function repaintAfterLang() {
  paintLangBtn();
  try {
    if (S.lastStatus) renderStatus(S.lastStatus);
    if (S.usage) { paintUsage(S.usage); paintChannel(S.usage); }
    if (S.convs && S.convs.length) renderConvs();
    renderToolBar();
  } catch (e) {
    // 切语言绝不能把界面弄挂：哪块重绘失败就留着旧文字，用户还能继续用
    if (window.console) console.warn('repaint after language switch failed', e);
  }
}

function applySettings() {
  const s = S.settings || {};
  // 语言要先于其它界面刷新：后面的 renderToolBar / renderModelLabel 都会写入文案
  if (window.DS_I18N) {
    const want = String(s.language || 'zh').toLowerCase();
    if (window.DS_I18N.lang !== (want.indexOf('en') === 0 ? 'en' : 'zh')) window.DS_I18N.setLang(want);
  }
  paintLangBtn();
  if ($('#mode') && s.mode) $('#mode').value = s.mode;
  if ($('#tgFast')) $('#tgFast').checked = !!s.fast;
  if ($('#tgLocal')) $('#tgLocal').checked = !!s.local;
  if ($('#tgSearch')) $('#tgSearch').checked = !!s.search;
  paintReasoning(s.reasoning);
  applySkin(s.skin);    // 皮肤：没启用就传 null，等价于清掉自定义样式
  renderToolBar();      // 右下角工具清单（含已装的自定义工具）
  renderModelLabel();   // 顶部「 模型」始终显示当前模型
}

/* ---------------- 外部 API：联网模型列表 ---------------- */
// 上一次「联网获取模型列表」的结果。存在全局是为了弹窗被重建（保存后内核会回推 settings 事件）时不丢。
let apiModelList = null;
let apiModelSource = '';   // 这份列表是从哪个地址拉来的，换平台后要作废
let apiModelFetched = '';  // 上次成功拉取的时间（UTC ISO），用来判断缓存是否过期
let modelPickerRefresh = null;   // 对话框内的模型选择器开着时，拉到列表就地刷新

// 「正在测试…」这类按钮的统一收尾：内核一有结果就恢复。
// 以前只靠 setTimeout 兜底，结果明明回来了按钮还写着「正在测试…」，看着就像卡死了。
const BTN_BUSY = new Map();
function markBtnBusy(btn, busyText) {
  if (!btn) return;
  if (!BTN_BUSY.has(btn)) BTN_BUSY.set(btn, btn.textContent);
  btn.disabled = true;
  btn.textContent = busyText;
}
function releaseBtn(id) {
  const btn = $('#' + id);
  if (!btn) return;
  btn.disabled = false;
  if (BTN_BUSY.has(btn)) { btn.textContent = BTN_BUSY.get(btn); BTN_BUSY.delete(btn); }
}

function renderModelPicker() {
  const wrap = $('#modelPickerWrap');
  const sel = $('#modelPicker');
  if (!wrap || !sel) return;
  const list = apiModelList;
  if (!list || !list.length) { wrap.style.display = 'none'; return; }
  wrap.style.display = '';
  const cur = val('apiModel');
  sel.innerHTML = list.map((m, i) => {
    const name = m.label && m.label !== m.id ? (m.label + ' · ' + m.id) : m.id;
    return '<option value="' + i + '">' + (m.free ? ' ' : '') + esc(name) + '</option>';
  }).join('');
  const hit = list.findIndex(m => m.id === cur);
  sel.value = String(hit >= 0 ? hit : 0);
  sel.onchange = () => { const m = list[+sel.value]; if (m) $('#apiModel').value = m.id; };
}

/* ---------------- 对话框内的模型选择器 ----------------
   以前换模型只能进设置、点「联网获取」、再从下拉里挑 —— 三步而且藏在里面。
   现在顶部就有一个按钮，点开直接搜、直接切；列表没拉过就自动拉一次。 */
function modelShortName() {
  const st = S.settings || {};
  // 没有任何可用模型（没 Key、没登录账号）：别把设置里的旧模型名当成「正在用」
  if (st.modelHidden) return st.effectiveName || '未配置';
  // effectiveModel 才是内核真正在用的那个
  const m = String(st.effectiveModel || st.apiModel || '');
  if (!m) return '模型';
  return m.length > 22 ? m.slice(0, 21) + '…' : m;
}

function renderModelLabel() {
  const el = $('#modelText');
  if (el) el.textContent = modelShortName();
  // 模型名旁边那个图标按名字自动认品牌（gpt / claude / deepseek / glm …），
  // 认不出来就退化成 deepsleep 图标；隐藏模型名时也用它。
  const hidden = !!(S.settings || {}).modelHidden;
  const id = hidden ? '' : String((S.settings || {}).effectiveModel || (S.settings || {}).apiModel || '');
  const box = $('#modelLogo');
  if (box) box.innerHTML = window.DSBrand ? DSBrand.html(id, 'sm') : '';
  const btn = $('#btnModel');
  if (btn) {
    const b = window.DSBrand && id ? DSBrand.of(id) : null;
    btn.title = hidden ? '还没配置模型：去设置绑定供应商，或登录 DeepSeek 账号（免 Key）'
      : id ? (b ? b.n + ' · ' + id : id) : '切换模型（列表联网获取，不用去设置里翻）';
  }
}

function openModelPicker() {
  const s = S.settings || {};
  // closeOnPick：选完就关，不打断会话
  const body = openModal('model', '切换模型', [{ t: '关闭' }]);

  const head = document.createElement('div');
  head.className = 'hint';
  head.textContent = s.modelHidden
    ? '当前：未配置（去设置绑定供应商，或登录 DeepSeek 账号）'
    : '当前：' + (s.apiModel || '（未设置）') + '　·　' + (s.apiUrl || '');
  body.appendChild(head);

  const filter = document.createElement('input');
  filter.type = 'text';
  filter.placeholder = '搜索模型名（例如 flash / qwen / deepseek）';
  filter.style.margin = '10px 0 6px';
  body.appendChild(filter);

  const status = document.createElement('div');
  status.className = 'hint';
  body.appendChild(status);

  const listBox = document.createElement('div');
  listBox.className = 'scroll';
  listBox.style.cssText = 'max-height:46vh;margin-top:6px';
  body.appendChild(listBox);

  function paint() {
    const kw = filter.value.trim().toLowerCase();
    const all = apiModelList || [];
    const hits = kw ? all.filter(m => (m.id + ' ' + (m.label || '')).toLowerCase().includes(kw)) : all;
    if (!hits.length) {
      listBox.innerHTML = '<div class="hint">' + (all.length ? '没有匹配的模型。' : '还没有模型列表。') + '</div>';
      return;
    }
    listBox.innerHTML = hits.slice(0, 400).map(m => {
      const name = (m.label && m.label !== m.id) ? (m.label + '　·　' + m.id) : m.id;
      const cur = m.id === s.apiModel ? ' ✔' : '';
      return '<div class="mrow' + (cur ? ' cur' : '') + '" data-id="' + esc(m.id) + '">'
        + (m.free ? ' ' : '') + esc(name) + cur + '</div>';
    }).join('');
    listBox.querySelectorAll('.mrow').forEach(el => {
      el.onclick = () => {
        call('apiSetModel', { model: el.dataset.id });
        toast('已切换到 ' + el.dataset.id);
        closeModal();
      };
    });
  }

  filter.oninput = paint;
  paint();
  modelPickerRefresh = () => {
    if (modalName !== 'model') { modelPickerRefresh = null; return; }
    status.textContent = '共 ' + (apiModelList || []).length + ' 个模型（带星标的是免费）';
    paint();
  };

  // 列表为空 → 自动联网拉一次（不用手动点）
  if (!apiModelList || apiModelSource !== String(s.apiUrl || '')) {
    if (!s.apiKey) {
      status.textContent = s.modelHidden
        ? '还没有配置模型 —— 去设置绑定一个供应商，或登录 DeepSeek 账号（免 Key）。'
        : '还没有配置 API Key —— 先去设置里绑定一个供应商。';
      return;
    }
    status.textContent = '正在联网获取模型列表…';
    apiModelSource = String(s.apiUrl || '');
    call('apiModels', { url: s.apiUrl, key: s.apiKey, format: s.apiFormat });
  } else {
    status.textContent = '共 ' + apiModelList.length + ' 个模型（带星标的是免费）';
  }
}

let settingsTab = 0;   // 设置弹窗记住上次停留的页签
/* ---------------- 登录 / 注册 ---------------- */
// 顶栏那个按钮的文字和颜色靠它更新，不重画整个界面
function paintLoginBtn() {
  const b = document.getElementById('btnLogin');
  if (!b) return;
  const h = S.hybrid || {};
  // 只领了匿名令牌不等于登录：那种情况按钮还是「登录」，点进去可以升级成账号
  if (h.bound && h.loggedIn) {
    const a = (h.account || '已登录').trim();
    b.textContent = a.length > 20 ? a.slice(0, 19) + '…' : a;
    b.classList.add('on');
    b.dataset.tt = '已登录：' + a + '（点开看额度和设置）';
  } else {
    b.textContent = '登录';
    b.classList.remove('on');
    b.dataset.tt = '登录 / 注册（邮箱验证码）';
  }
}

// 登录弹窗刻意只认右上角的 ×：点遮罩不关、按 Esc 也不关。
// 登录要收邮件、填验证码，手一滑点到外面弹窗就没了，人会以为根本登不进去。
function openLogin() {
  closeModal(true);
  modalName = 'login';
  const h = S.hybrid || {};

  const wrap = document.createElement('div');
  wrap.className = 'backdrop';
  const m = document.createElement('div');
  m.className = 'modal login-modal';

  const head = document.createElement('div');
  head.className = 'login-head';
  const ttl = document.createElement('h3');
  ttl.textContent = h.bound ? '账号' : '登录 deepsleep';
  const x = document.createElement('button');
  x.type = 'button';
  x.className = 'modal-x';
  x.textContent = '×';
  x.title = '关闭';
  x.onclick = () => closeModal();
  head.append(ttl, x);
  m.appendChild(head);

  const body = document.createElement('div');
  body.className = 'body';
  m.appendChild(body);

  // 注意：这里不挂 wrap.onclick —— 点遮罩什么都不做
  wrap.appendChild(m);
  const root = document.getElementById('modalRoot');
  root.innerHTML = '';
  root.appendChild(wrap);
  root.classList.add('on');

  const rows = () => { const d = document.createElement('div'); d.className = 'hbtns'; body.appendChild(d); return d; };
  const btn = (t, fn, pri) => {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'btn sm' + (pri ? ' pri' : '');
    b.textContent = t;
    b.onclick = fn;
    return b;
  };
  const inp = (ph, type, id, max) => {
    const i = document.createElement('input');
    i.className = 'hin';
    i.placeholder = ph;
    if (type) i.type = type;
    if (id) i.id = id;
    if (max) i.maxLength = max;
    return i;
  };
  const note = (t, cls) => {
    const d = document.createElement('div');
    d.className = 'hquota' + (cls ? ' ' + cls : '');
    d.textContent = t;
    body.appendChild(d);
    return d;
  };

  if (h.bound) {
    note('已登录：' + (h.account || '未知账号'), 'login-ok');
    note('额度按这个账号算。换电脑登录同一个账号，设置（模型、供应商、混合 Agent）也会跟过来。');
    const r = rows();
    r.appendChild(btn('刷新额度', () => call('gatewayUsage')));
    r.appendChild(btn('打开设置', () => { closeModal(); openSettings(S.settings, 0); }));
    r.appendChild(btn('退出登录', () => call('gatewayLogout')));
    return;
  }

  note('登录后额度按 DeepSleep 账号算，换电脑不丢。注意：官方网关（含原来的「默认」Agent）已不默认启用 —— 不想花这份钱的话，直接用设置里的「DeepSeek 官方账号」登录（免 API Key）或自己填一家供应商的 Key。');

  const r1 = rows();
  const email = inp('你的邮箱', 'email', 'lgEmail');
  const send = btn('发送验证码', () => {
    const v = (email.value || '').trim();
    if (!v) return toast('先填邮箱。', 'warn');
    send.disabled = true;
    send.textContent = '发送中…';
    call('gatewaySendCode', { email: v });
    let n = 20;                       // 服务端一分钟一封，这里先挡 20 秒，避免连点
    const t = setInterval(() => {
      n--;
      if (n <= 0) { clearInterval(t); send.disabled = false; send.textContent = '重新发送'; }
      else send.textContent = n + 's';
    }, 1000);
  });
  r1.appendChild(email);
  r1.appendChild(send);

  const r2 = rows();
  const code = inp('邮件里的验证码', 'text', 'lgCode', 8);
  const doVerify = () => {
    const e = (email.value || '').trim();
    const c = (code.value || '').trim();
    if (!e) return toast('先填邮箱。', 'warn');
    if (!c) return toast('先填验证码。', 'warn');
    call('gatewayVerify', { email: e, code: c });
  };
  r2.appendChild(code);
  r2.appendChild(btn('验证码登录', doVerify, true));

  note('验证码 10 分钟内有效；没收到先去垃圾箱看一眼。');

  const sep = document.createElement('div');
  sep.className = 'login-sep';
  sep.textContent = '或者用密码登录';
  body.appendChild(sep);

  const r3 = rows();
  const pwd = inp('密码', 'password', 'lgPwd');
  const doPwd = () => {
    const e = (email.value || '').trim();
    const p = (pwd.value || '').trim();
    if (!e) return toast('先填邮箱。', 'warn');
    if (!p) return toast('先填密码。', 'warn');
    call('gatewayPasswordLogin', { email: e, password: p });
  };
  r3.appendChild(pwd);
  r3.appendChild(btn('密码登录', doPwd));

  // 回车就能提交：填邮箱按回车是发码，填了码按回车是登录
  email.addEventListener('keydown', ev => { if (ev.key === 'Enter') { ev.preventDefault(); send.click(); } });
  code.addEventListener('keydown', ev => {
    if (ev.key !== 'Enter') return;
    ev.preventDefault();
    if ((code.value || '').trim()) doVerify(); else send.click();
  });
  pwd.addEventListener('keydown', ev => { if (ev.key === 'Enter') { ev.preventDefault(); doPwd(); } });

  note('还没设过密码？先用验证码登录一次，登录后在 设置 → 混合 Agent 里就能设，以后免等邮件。');
}

/* ---------------- 运行轨迹 ---------------- */
// 每次工具调用 / 模型调用都写进 data/traces/<日期>.jsonl。这个窗口只是那只文件的视图：
// 排查「刚才那步为什么失败」时，聊天记录只有一个气泡，这里才有耗时、退出码和先后顺序。
let traceState = { kind: '', failed: false };

function openTraces() {
  traceState = { kind: '', failed: false };
  const body = openModal('traces', '运行轨迹', [
    { t: '打开文件夹', fn: () => { call('tracesOpen'); return false; } },
    { t: '关闭' },
  ]);
  body.innerHTML =
    '<div class="tr-bar">' +
      '<select id="trDate" class="hin"></select>' +
      '<select id="trKind" class="hin">' +
        '<option value="">全部类型</option>' +
        '<option value="tool">工具调用</option>' +
        '<option value="llm">模型调用</option>' +
      '</select>' +
      '<label class="tr-chk"><input type="checkbox" id="trFail"><span>只看失败</span></label>' +
      '<span class="grow"></span>' +
      '<button id="trRefresh" class="btn sm">刷新</button>' +
    '</div>' +
    '<div id="trHint" class="hquota">正在读取…</div>' +
    '<div id="trList" class="tr-list"></div>';

  const load = () => call('tracesGet', {
    date: $('#trDate') ? $('#trDate').value : '',
    kind: traceState.kind,
    failed: traceState.failed,
    limit: 300,
  });
  const kindSel = $('#trKind'), failChk = $('#trFail'), dateSel = $('#trDate');
  kindSel.onchange = e => { traceState.kind = e.target.value; load(); };
  failChk.onchange = e => { traceState.failed = e.target.checked; load(); };
  dateSel.onchange = e => load();
  $('#trRefresh').onclick = load;
  load();

  if (tracesTimer) clearInterval(tracesTimer);
  tracesTimer = setInterval(() => {
    if (modalName !== 'traces') { clearInterval(tracesTimer); tracesTimer = null; return; }
    load();
  }, 3000);
}

function paintTraces(m) {
  const list = $('#trList');
  if (!list) return;

  // 日期下拉：只在「有哪几天」变化时重建，别打断用户正在选的那一项
  const days = m.days || [];
  const sel = $('#trDate');
  const want = String(m.date || '');
  const sig = days.join(',');
  if (sel && sel.dataset.sig !== sig) {
    sel.dataset.sig = sig;
    const opts = days.length ? days.slice() : [want];
    if (want && opts.indexOf(want) < 0) opts.unshift(want);
    const today = new Date();
    const todayStr = today.getFullYear() + '-' + String(today.getMonth() + 1).padStart(2, '0') +
      '-' + String(today.getDate()).padStart(2, '0');
    sel.innerHTML = opts.map(d =>
      '<option value="' + esc(d) + '">' + esc(d === todayStr ? d + '（今天）' : d) + '</option>').join('');
    sel.value = want || opts[0] || '';
  }

  const rows = m.rows || [];
  const hint = $('#trHint');
  if (hint) {
    hint.textContent = rows.length
      ? ('最近 ' + rows.length + ' 条' + (m.failed ? ' · 只看失败' : '') +
         (m.kind ? ' · 只看' + (m.kind === 'tool' ? '工具' : '模型') : '') +
         ' · 每 3 秒自动刷新')
      : '这段时间还没有记录。轨迹按天写在 ' + (m.dir || 'data/traces') + '，跑一次任务就有了。';
  }

  // 内容没变就不重画：每 3 秒清一次 DOM 会让滚动位置和选中文字都丢掉
  const rowSig = rows.map(r => r.t + '|' + r.name + '|' + (r.ok ? 1 : 0)).join(';');
  if (list.dataset.sig === rowSig) return;
  list.dataset.sig = rowSig;
  const keep = list.scrollTop;

  list.innerHTML = rows.map(r => {
    const ok = r.ok !== false;
    const kind = r.kind === 'llm' ? '模型' : (r.kind === 'tool' ? '工具' : (r.kind || '—'));
    const time = String(r.t || '').slice(11, 19);
    const title = [r.arg, r.note, r.outChars ? ('输出 ' + r.outChars + ' 字') : '']
      .filter(Boolean).join('\n');
    return '<div class="tr-row' + (ok ? '' : ' bad') + '" title="' + esc(title) + '">' +
      '<span class="tr-t">' + esc(time) + '</span>' +
      '<span class="tr-k' + (r.kind === 'llm' ? ' k-llm' : '') + '">' + esc(kind) + '</span>' +
      '<span class="tr-n">' + esc(r.name || '') + '</span>' +
      '<span class="tr-a">' + esc(r.arg || '') + '</span>' +
      '<span class="tr-ms">' + (r.ms ? esc(String(r.ms)) + ' ms' : '') + '</span>' +
      '<span class="tr-x">' + (ok ? '' : '✕') + '</span>' +
      '<span class="tr-sid">#' + (r.sid || 0) + ' · ' + (r.turn || 0) + '</span>' +
      '</div>';
  }).join('');
  list.scrollTop = keep;
}

/* 设置页重画的闸门：hybrid / gatewayUsage / settings / dsAccount 这些事件常常在同一瞬间一起到，
   每个都重画一遍，屏幕上就是「点开设置页一直闪」。这里把它们合并成一次。
   （真正的死循环 —— localAiList → 事件 → 再 openSettings —— 已经改成原地刷新，闸门只抹平打开瞬间的抖动。） */
let _setRefreshTimer = 0;
let _setRefreshTab = 0;
function reopenSettingsSoon(tab) {
  if (modalName !== 'settings') return;
  _setRefreshTab = (typeof tab === 'number') ? tab : settingsTab;
  if (_setRefreshTimer) return;
  _setRefreshTimer = setTimeout(() => {
    _setRefreshTimer = 0;
    if (modalName === 'settings') openSettings(S.settings, _setRefreshTab);
  }, 120);
}

function openSettings(fresh, tabIdx) {
  const s = fresh || S.settings || {};
  const body = openModal('settings', '设置', [
    { t: '取消' },
    { t: '保存', primary: true, fn: () => saveSettings() },
  ]);

  // ---- 设置分标签页：模型 / 图像 / 视频 / 其他 ----
  // 一屏塞几十个输入框太难找，按用途分页；页签状态不持久化，默认回到「模型」。
  const tabBar = document.createElement('div');
  tabBar.className = 'set-tabs';
  // 模型配置现在只有一个地方：混合 Agent。原来的「模型 / 图像 / 视频」三页整块折进
  // 混合 Agent 页底部（它们是「没选中混合 Agent 时」的默认值，不能删，但也不该再占页签）。
  const tabNames = ['混合 Agent', '扩展', '其他'];
  tabBar.innerHTML = tabNames.map((t, i) =>
    '<button type="button" data-tab="' + i + '">' + t + '</button>').join('');
  // 页签条和页容器要挂在弹窗 body 上（此时 pane 还没定义，别挂错）
  body.appendChild(tabBar);
  // 预览版提示：内核 boot 带来文案时，在页签上方常驻一条醒目提醒
  if (S.previewNotice) {
    const notice = document.createElement('div');
    notice.className = 'preview-notice';
    notice.textContent = S.previewNotice;
    body.insertBefore(notice, tabBar);
  }
  const panes = [0, 1, 2].map(() => {
    const d = document.createElement('div');
    d.className = 'set-pane';
    body.appendChild(d);
    return d;
  });
  // 混合 Agent 的内容先建在一个空容器里，老的模型/图像/视频内容挂在它后面、留在文档里
  //（必须已经进 DOM：这些页面里到处用 $('#id') 边建边取，脱离文档就全查不到）
  const hybridHost = document.createElement('div');
  panes[0].appendChild(hybridHost);
  const legacy = document.createElement('div');
  panes[0].appendChild(legacy);
  let pane = legacy;
  const switchTab = i => {
    panes.forEach((p, k) => p.classList.toggle('on', k === i));
    Array.from(tabBar.children).forEach((b, k) => b.classList.toggle('on', k === i));
    pane = panes[i];
    settingsTab = i;                 // 记住停留的页签，重建弹窗时不跳回第一页
  };
  tabBar.onclick = e => { const b = e.target.closest('button'); if (b) switchTab(+b.dataset.tab); };
  //  这里千万不能用 switchTab(tabIdx)：它会把写入指针 pane 也改掉，
  //   而下面整段内容是按 pane = panes[0]/[1]/[2]… 顺序往里塞的 ——
  //   一旦一开始就指向 panes[3]，模型页会被整个塞进「扩展」页（点扩展却看到绑定平台）。
  switchTab(0);
  pane = legacy;     // switchTab 会把写入指针指到 panes[0]，这里再扳回来

  const sect = t => { const d = document.createElement('div'); d.className = 'sect'; d.textContent = t; pane.appendChild(d); };

  // ===== 外部 API：① 选平台 → ② 领 Key 并测试 → ③ 联网选模型 =====
  // 「绑定账号」在各家的技术约束下不可能真做成 OAuth 一键授权（硅基流动等只给控制台建 Key，
  // 不开放第三方应用授权），所以这里做成「半自动三步」：一键跳转申请页 → 粘贴 → 一键测试 + 拉模型列表。
  sect('① 绑定平台（内置 19 家，第一家是「DeepSeek 官方账号」——登录免 Key）');
  const platWrap = document.createElement('div');
  platWrap.className = 'field';
  platWrap.innerHTML = '<label>平台</label><select id="platform"></select><div class="hint" id="platQuota"></div>';
  pane.appendChild(platWrap);

  const platforms = s.platforms || [];
  const selPlat = $('#platform');
  selPlat.innerHTML = platforms
    .map((p, i) => '<option value="' + i + '">' + esc(p.name) + '</option>').join('');
  // 按已保存的地址回选平台；匹配不上就落到最后那个「自定义」
  const matchedIdx = platforms.findIndex(p => p.url && p.url.trim() === String(s.apiUrl || '').trim());
  selPlat.value = String(matchedIdx >= 0 ? matchedIdx : Math.max(0, platforms.length - 1));
  const curPlat = () => platforms[+selPlat.value] || {};
  const showQuota = () => { $('#platQuota').textContent = curPlat().quota || ''; };
  showQuota();

  const keyRow = document.createElement('div');
  keyRow.className = 'field';

  // ---- 一键绑定：只在平台真的开放了第三方 OAuth 时出现 ----
  // 各家对 OAuth 的开放程度差很多：硅基流动、智谱只能在控制台手工建 Key；魔搭虽有 OIDC，
  // 但换回的是身份 token（调不了推理接口）。所以这里按平台能力分两种入口，
  // 不会让用户点了「一键绑定」撞到一个必然报错的授权页。
  const oauthMap = {};
  (s.oauthProviders || []).forEach(p => { oauthMap[p.id] = p; });

  const oneClick = document.createElement('button');
  oneClick.className = 'btn';
  oneClick.id = 'btnOAuthBind';
  oneClick.style.margin = '2px 0 4px';
  oneClick.onclick = () => {
    const p = curPlat();
    const op = oauthTarget(p, oauthMap);
    if (!op) return;
    oneClick.disabled = true;
    oneClick.textContent = '等待授权…请在弹出的窗口里登录并点「同意」';
    const out = $('#oauthResult');
    if (out) { out.textContent = '授权窗口已打开。登录并同意后会**自动**填好 Key，不用手动复制粘贴。'; out.style.color = ''; }
    call('oauthBind', { provider: op.id });
    setTimeout(() => { oneClick.disabled = false; syncOAuthBtn(); }, 330000);
  };
  keyRow.appendChild(oneClick);

  const guide = document.createElement('button');
  guide.className = 'btn';
  guide.textContent = '按引导绑定（跳到官网申请页，手动创建 Key）';
  guide.style.margin = '2px 0 4px';
  guide.onclick = () => {
    const p = curPlat();
    if (p.keyUrl) {
      call('openUrl', { url: p.keyUrl });
      toast('已打开官网申请页 —— 登录后创建 API Key，复制回来粘到下面「API Key」。');
    } else {
      toast('这家没有预设申请页，去官网控制台创建 Key 即可。');
    }
  };
  keyRow.appendChild(guide);

  // 当前平台能不能一键绑定：能 → 显示一键按钮，不能 → 只显示引导按钮
  function oauthTarget(plat, map) {
    if (!plat) return null;
    if (plat.oauthId && map[plat.oauthId]) return map[plat.oauthId];
    return Object.values(map).find(o => o.apiUrl && plat.url && o.apiUrl === plat.url) || null;
  }
  function syncOAuthBtn() {
    const op = oauthTarget(curPlat(), oauthMap);
    oneClick.style.display = op ? '' : 'none';
    guide.style.display = op ? 'none' : '';
    if (op) oneClick.textContent = '一键绑定 ' + op.name.split('（')[0] + '（授权登录，自动拿 Key）';
  }
  const oauthOut = document.createElement('div');
  oauthOut.className = 'hint';
  oauthOut.id = 'oauthResult';
  oauthOut.textContent = s.oauthExplain || '';
  keyRow.appendChild(oauthOut);
  pane.appendChild(keyRow);

  // ---- 一键恢复：这家之前配好过就直接拉回来（Key / 模型 / 协议一起写回）----
  const restoreRow = document.createElement('div');
  restoreRow.className = 'field';
  const bRestore = document.createElement('button');
  bRestore.className = 'btn';
  bRestore.id = 'btnRestoreProfile';
  bRestore.style.margin = '2px 0 4px';
  bRestore.onclick = () => {
    markBtnBusy(bRestore, '正在恢复…');
    call('apiRestore', { url: val('apiUrl') });
    setTimeout(() => releaseBtn('btnRestoreProfile'), 5000);   // 内核会回推 settings，弹窗重建后按钮自然是新的
  };
  restoreRow.appendChild(bRestore);
  const rHint = document.createElement('div');
  rHint.className = 'hint';
  rHint.id = 'profileHint';
  restoreRow.appendChild(rHint);
  pane.appendChild(restoreRow);

  const profiles = s.apiProfiles || [];
  const profileFor = url => profiles.find(x => x.url === String(url || '').trim()) || null;

  function syncRestoreBtn() {
    const p = profileFor(val('apiUrl'));
    if (p) {
      bRestore.style.display = '';
      bRestore.textContent = '↩ 恢复「' + (p.label || p.model || '这家') + '」上次的配置'
        + (p.model ? '（模型 ' + p.model + '）' : '');
      rHint.textContent = '上次保存于 ' + (p.updated || '未知时间') + '，Key 尾号 ' + (p.keyTail || '—')
        + '。点一下就把 Key / 模型 / 协议全部写回并保存。';
    } else {
      bRestore.style.display = 'none';
      rHint.textContent = profiles.length
        ? ('已记住 ' + profiles.length + '家供应商的配置：'
           + profiles.map(x => x.label || x.model || x.url).slice(0, 3).join('、')
           + (profiles.length > 3 ? '等' : '') + '。切到对应平台就能一键恢复。')
        : '填好 Key 并保存一次，这里就会记住这家供应商的配置；以后切换供应商可以一键恢复，不用重填。';
    }
  }
  syncRestoreBtn();

  selPlat.onchange = () => {
    const p = curPlat();
    showQuota();
    if (p.url) {
      $('#apiUrl').value = p.url;
      $('#apiFormat').value = p.format || 'openai';
      $('#apiModel').value = '';          // 各家的模型 ID 不通用，换了平台必须重新选
    }
    apiModelList = null;                  // 旧列表作废
    renderModelPicker();
    syncOAuthBtn();
    syncRestoreBtn();                     // 换平台后，这家有没有存档要重新判
    const st = $('#apiModelsStatus');
    if (st) { st.textContent = '点了「联网获取模型列表」后在这里挑模型。'; st.style.color = ''; }
  };
  syncOAuthBtn();

  sect('② 粘贴 Key 并测试连接');
  pane.appendChild(field('API Key', 'apiKey', s.apiKey, 'password'));
  // 内置免费 Key：和网页版同一把（智谱免费矩阵）。没填自己的 Key 时自动顶上，
  // 覆盖聊天 / 看图 / 画图（**视频不含免费额度**，视频必须用自己的 Key）；共用会被限流，所以给了开关。
  pane.appendChild(ck('没有自己的 Key 时自动使用内置免费 Key（与网页版同一把，共用可能被限流）',
    'useFreeKey', s.useFreeKey !== false));
  const testRow = document.createElement('div');
  testRow.className = 'field';
  const bTest = document.createElement('button');
  bTest.className = 'btn';
  bTest.id = 'btnApiTest';
  bTest.textContent = '测试连接（发一个最小请求验证 Key）';
  bTest.style.margin = '2px 0 4px';
  bTest.onclick = () => {
    markBtnBusy(bTest, '正在测试…');
    const out = $('#apiTestResult');
    if (out) { out.textContent = ''; out.style.color = ''; }
    call('apiTest', { url: val('apiUrl'), key: val('apiKey'), model: val('apiModel'), format: val('apiFormat') });
    setTimeout(() => releaseBtn('btnApiTest'), 35000);   // 兜底：万一事件丢了也别一直卡着
  };
  testRow.appendChild(bTest);
  const testOut = document.createElement('div');
  testOut.className = 'hint';
  testOut.id = 'apiTestResult';
  testRow.appendChild(testOut);
  pane.appendChild(testRow);

  sect('③ 选模型（联网拉取该平台的最新模型列表，不用背模型名）');
  const fetchRow = document.createElement('div');
  fetchRow.className = 'field';
  const bFetch = document.createElement('button');
  bFetch.className = 'btn';
  bFetch.id = 'btnFetchModels';
  bFetch.textContent = '联网获取模型列表';
  bFetch.style.margin = '2px 0 4px';
  bFetch.onclick = () => { fetchModels(true); };
  fetchRow.appendChild(bFetch);
  const mStatus = document.createElement('div');
  mStatus.className = 'hint';
  mStatus.id = 'apiModelsStatus';
  fetchRow.appendChild(mStatus);
  pane.appendChild(fetchRow);

  // 拉模型列表：bind 之后自动调，不必手动点。manual=true 表示用户主动点的。
  function fetchModels(manual) {
    if (!val('apiKey')) {
      if (manual) toast('还没填 API Key —— 先点上面的「免费领取 Key」。', 'error');
      return;
    }
    const st = $('#apiModelsStatus');
    if (st) { st.textContent = '正在拉取模型列表…'; st.style.color = ''; }
    markBtnBusy($('#btnFetchModels'), '正在拉取…');
    apiModelSource = val('apiUrl');
    call('apiModels', { url: val('apiUrl'), key: val('apiKey'), format: val('apiFormat') });
    setTimeout(() => releaseBtn('btnFetchModels'), 35000);
  }

  const pickerWrap = document.createElement('div');
  pickerWrap.className = 'field';
  pickerWrap.id = 'modelPickerWrap';
  pickerWrap.innerHTML = '<label>从列表里挑一个（带星标的是免费）</label><select id="modelPicker"></select>';
  pane.appendChild(pickerWrap);

  pane.appendChild(field('API 模型名', 'apiModel', s.apiModel, 'text',
    '也可以直接手填。少数平台要填的不是模型 ID（如火山方舟填「接入点 ID」）。'));
  const fmt = document.createElement('div');
  fmt.className = 'field';
  fmt.innerHTML = '<label>API 协议格式（选平台时已自动设好，一般不用动）</label><select id="apiFormat">' +
    '<option value="openai">OpenAI 兼容（硅基流动 / 魔搭 / OpenRouter / NVIDIA / Groq / 智谱 / DeepSeek…）</option>' +
    '<option value="anthropic">Anthropic Claude（/v1/messages）</option>' +
    '<option value="gemini">Google Gemini（generateContent 原生接口）</option>' +
    '<option value="responses">OpenAI Responses API（/v1/responses，GPT-5 等新模型）</option>' +
    '</select>';
  pane.appendChild(fmt);
  $('#apiFormat').value = s.apiFormat || 'openai';
  $('#apiFormat').onchange = () => {
    // 只在「自定义平台」下才用格式去猜地址；预设平台有自己的地址，别覆盖掉
    const p = curPlat();
    if (p && p.url) return;
    const map = {
      anthropic: 'https://api.anthropic.com/v1/messages',
      gemini: 'https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent',
      responses: 'https://api.openai.com/v1/responses',
      openai: 'https://api.deepseek.com/chat/completions',
    };
    $('#apiUrl').value = map[$('#apiFormat').value] || map.openai;
  };
  pane.appendChild(field('API 地址', 'apiUrl', s.apiUrl, 'text', '选平台时已自动填好；只有「自定义平台」才需要手动改。'));
  pane.appendChild(extraBodyField(s.extraBody));

  sect('模型快速预设（离线可用，一步填好地址 + 模型 + 协议）');
  const presetSel = document.createElement('div');
  presetSel.className = 'field';
  presetSel.innerHTML = '<label>预设</label><select id="preset"></select>' +
    '<div class="hint">不想联网时可从这里直接选；选定会覆盖上面的地址 / 模型名 / 协议格式。</div>';
  pane.appendChild(presetSel);
  const sel = $('#preset');
  sel.innerHTML = '<option value="-1">（不选）</option>' +
    (s.presets || []).map((p, i) => '<option value="' + i + '">' + esc(p.name) + '</option>').join('');
  sel.onchange = () => {
    const i = +sel.value;
    if (i < 0) return;
    const p = s.presets[i];
    $('#apiUrl').value = p.url;
    $('#apiModel').value = p.model;
    // 协议格式必须一起回填：硅基流动等预设是 openai，但 Gemini/Claude 预设不是，
    // 只改地址和模型名会把上一次的格式留在原地，发请求直接报错。
    if (p.format && $('#apiFormat')) {
      $('#apiFormat').value = p.format;
    }
    apiModelList = null;
    renderModelPicker();
  };

  renderModelPicker();
  // 已经绑好 Key 但还没有模型列表 → 打开设置就自动拉一次，不用手动点。
  // （绑定成功时内核也会推一次 apiModels，这里只是覆盖「上次没拉到 / 换了电脑」的情况。）
  if (!apiModelList && val('apiKey')) fetchModels(false);

  const hint = document.createElement('div');
  hint.className = 'field';
  hint.innerHTML = '<div class="hint">' + esc(s.freeKeyHint || '') + '</div>';
  pane.appendChild(hint);

  sect('本地大模型（Ollama）');
  pane.appendChild(field('快模型名', 'ollamaModel', s.ollamaModel, 'text', '简单任务用，例如 qwen2.5:1.5b'));
  pane.appendChild(field('强模型名', 'ollamaModelStrong', s.ollamaModelStrong, 'text', '复杂任务用，例如 qwen3:4b'));
  pane.appendChild(field('服务地址', 'ollamaUrl', s.ollamaUrl));
  pane.appendChild(ck('启用本地 Ollama 模型（不花 API 额度，适合长任务 / 集群）', 'useOllama', s.useOllama));
  const inst = document.createElement('button');
  inst.className = 'btn'; inst.textContent = '一键安装 Ollama + 大模型（qwen3:4b / qwen2.5:1.5b）';
  inst.style.margin = '6px 0 4px';
  inst.onclick = () => { closeModal(); call('installOllama'); };
  pane.appendChild(inst);

  // ---- Worker 的模型 ----
  // Router 就是主对话本身，用的就是上面的主模型，不再单列（以前单列会把主模型架空）。
  // Worker 是独立第二路，可以单独指模型：主对话用能打的、子任务用便宜快的，是很常见的省钱方式。
  // 「同源」体现在三处：地址/Key 留空就沿用主接口；模型候选直接复用上面那份模型列表；协议跟着地址走。
  const liveCfg = s.routerLive || {};
  const modelOpts = (apiModelList || [])
    .map(m => '<option value="' + esc(m.id) + '">' +
      esc(m.label && m.label !== m.id ? m.label : '') + '</option>')
    .join('');
  const bindingBlock = (title, desc, kind, b, liveModel) => {
    b = b || {};
    sect(title);
    pane.appendChild(hintEl(desc));
    pane.appendChild(hintEl('当前实际在用：' + (liveModel || '（跟随主模型）')));
    const head = document.createElement('div');
    head.className = 'field';
    head.innerHTML = '<label>模型来源</label><select id="' + kind + 'UseMain">' +
      '<option value="1">跟随主模型（' + esc(s.apiModel || '未设置') + '）</option>' +
      '<option value="0">单独指定（可以是同一家网关的另一个模型）</option></select>';
    pane.appendChild(head);
    const own = document.createElement('div');
    own.className = 'bind-own';
    own.innerHTML =
      '<div class="field"><label for="' + kind + 'ApiUrl">接口地址</label>' +
        '<input id="' + kind + 'ApiUrl" type="text" placeholder="' + esc(s.apiUrl || 'https://…/chat/completions') + '">' +
        '<div class="hint">留空就用主接口（「① AI 接口」里那个）。只换模型时不用填。</div></div>' +
      '<div class="field"><label for="' + kind + 'ApiFormat">协议</label>' +
        '<select id="' + kind + 'ApiFormat">' +
        '<option value="openai">OpenAI 兼容</option><option value="anthropic">Anthropic</option>' +
        '<option value="gemini">Gemini</option></select></div>' +
      '<div class="field"><label for="' + kind + 'ApiModel">模型名</label>' +
        '<input id="' + kind + 'ApiModel" type="text" list="' + kind + 'ModelList" autocomplete="off" ' +
          'placeholder="例如 gpt-4.1-mini / glm-4-flash">' +
        '<datalist id="' + kind + 'ModelList">' + modelOpts + '</datalist>' +
        (modelOpts
          ? '<div class="hint">候选就是「① AI 接口」拉到的那份模型列表，点开直接选，也能自己填。</div>'
          : '<div class="hint">还没拉过模型列表：先去上面点「联网获取」，或者直接填模型名。</div>') +
      '</div>' +
      '<div class="field"><label for="' + kind + 'ApiKey">Key（留空沿用主 Key）</label>' +
        '<input id="' + kind + 'ApiKey" type="password" placeholder="' +
          (b.hasKey ? '已保存，留空不改' : '同一家网关时不用再填') + '"></div>';
    pane.appendChild(own);
    const sel = document.getElementById(kind + 'UseMain');
    sel.value = b.useMain === false ? '0' : '1';
    document.getElementById(kind + 'ApiUrl').value = b.apiUrl || '';
    document.getElementById(kind + 'ApiModel').value = b.apiModel || '';
    document.getElementById(kind + 'ApiFormat').value = b.apiFormat || 'openai';
    const sync = () => {
      own.style.display = sel.value === '0' ? 'block' : 'none';
      // 协议只在自带地址时才有意义：用主接口却自带协议，等于偷偷换了一种请求格式
      const fmt = document.getElementById(kind + 'ApiFormat');
      if (fmt) fmt.disabled = !document.getElementById(kind + 'ApiUrl').value.trim();
    };
    sel.onchange = sync;
    document.getElementById(kind + 'ApiUrl').oninput = sync;
    sync();
  };
  bindingBlock('Worker 模型（子任务执行）',
    '拆出来的每个 Worker 用独立上下文跑。同样继承混合 Agent 的接口，只填模型名即可单独换模型。Router 就是主对话、用主模型，这里不单列。混合 Agent 档案里自己填了 Worker 模型时，以档案里的为准。',
    'worker', s.worker, liveCfg.workerModel);

  // 混合 Agent 是模型配置的唯一入口，放最前面
  buildHybridPane(hybridHost, s);

  pane = legacy;     // 图像 / 视频继续写进折叠区
  // ---- 图像 / 识别 / 视频：都能「选平台 → 绑账号」----
  // 这里不做 OAuth（这几家图片/视频接口都只认 API Key），但把「选平台自动填地址 + 模型」
  // 和「一键复用主账号 Key」做齐了，体验上和主模型的绑定是一回事。
  const MEDIA_PRESETS = {
    image: [
      { name: '智谱 CogView', url: 'https://open.bigmodel.cn/api/paas/v4/images/generations', model: 'cogview-3-flash' },
      { name: '硅基流动', url: 'https://api.siliconflow.cn/v1/images/generations', model: 'Kwai-Kolors/Kolors' },
      { name: '豆包 Seedream（火山方舟）', url: 'https://ark.cn-beijing.volces.com/api/v3/images/generations', model: 'doubao-seedream-3-0-t2i-250415' },
      { name: 'OpenAI', url: 'https://api.openai.com/v1/images/generations', model: 'gpt-image-1' },
      { name: '自定义', url: '', model: '' },
    ],
    vision: [
      { name: '智谱 GLM-4.6V', url: 'https://open.bigmodel.cn/api/paas/v4/chat/completions', model: 'glm-4.6v-flash' },
      { name: '硅基流动', url: 'https://api.siliconflow.cn/v1/chat/completions', model: 'Qwen/Qwen2.5-VL-72B-Instruct' },
      { name: 'OpenAI', url: 'https://api.openai.com/v1/chat/completions', model: 'gpt-4o-mini' },
      { name: '自定义', url: '', model: '' },
    ],
    video: [
      { name: '豆包 Seedance（火山方舟）', url: 'https://ark.cn-beijing.volces.com/api/v3/contents/generations/tasks', model: 'doubao-seedance-1-0-pro-250528', poll: 'https://ark.cn-beijing.volces.com/api/v3/contents/generations/tasks/{id}' },
      { name: '智谱 CogVideoX', url: 'https://open.bigmodel.cn/api/paas/v4/videos/generations', model: 'cogvideox-flash', poll: '' },
      { name: '自定义', url: '', model: '', poll: '' },
    ],
  };

  /** 平台下拉：选中就填好地址 / 模型（地址栏仍可手改，等于「自定义」） */
  function mediaPlat(kind, curUrl, urlId, modelId, pollId) {
    const wrap = document.createElement('div');
    wrap.className = 'field';
    wrap.innerHTML = '<label>平台 / 账号</label><select></select>' +
      '<div class="hint">选一家自动填好接口地址和默认模型；「自定义」就自己填地址。Key 是这家的账号凭证。</div>';
    const sel = wrap.querySelector('select');
    const list = MEDIA_PRESETS[kind] || [];
    sel.innerHTML = list.map((p, i) => '<option value="' + i + '">' + esc(p.name) + '</option>').join('');
    const idx = list.findIndex(p => p.url && p.url.trim() === String(curUrl || '').trim());
    sel.value = String(idx >= 0 ? idx : Math.max(0, list.length - 1));
    sel.onchange = () => {
      const p = list[+sel.value] || {};
      if (p.url) { const el = document.getElementById(urlId); if (el) el.value = p.url; }
      if (p.model) { const el = document.getElementById(modelId); if (el) el.value = p.model; }
      if (pollId && p.poll !== undefined) { const el = document.getElementById(pollId); if (el) el.value = p.poll; }
    };
    return wrap;
  }

  /** 一键复用主账号 Key（同一家平台时不用再抄一遍） */
  function bindMainKey(keyId) {
    const b = document.createElement('button');
    b.className = 'btn';
    b.type = 'button';
    b.style.margin = '2px 0 4px';
    b.textContent = '用主账号的 Key（省得再填一遍）';
    b.onclick = () => {
      const main = document.getElementById('apiKey');
      const k = main ? main.value.trim() : '';
      if (!k) return toast('先去「 模型」页把主账号 Key 填好。', 'error');
      const el = document.getElementById(keyId);
      if (el) el.value = k;
      toast('已填入主账号 Key，点「保存」生效。');
    };
    return b;
  }

  sect('图像生成（选平台 → 填 Key 即绑定）');
  pane.appendChild(mediaPlat('image', s.imageApiUrl, 'imageApiUrl', 'imageModel', null));
  pane.appendChild(field('接口地址', 'imageApiUrl', s.imageApiUrl, 'text',
    '任何兼容 images/generations 的地址都行（默认智谱）。'));
  pane.appendChild(field('账号 API Key', 'imageApiKey', s.imageApiKey, 'password'));
  pane.appendChild(field('模型名', 'imageModel', s.imageModel));
  pane.appendChild(bindMainKey('imageApiKey'));

  sect('图像识别（兜底视觉模型：主模型不吃图时才用）');
  pane.appendChild(mediaPlat('vision', s.visionApiUrl, 'visionApiUrl', 'visionModel', null));
  pane.appendChild(field('接口地址', 'visionApiUrl', s.visionApiUrl, 'text',
    '看图默认把图片转成 base64 直接发给上面配的主模型，这里只做兜底（主模型不支持图片时才调用）。'));
  pane.appendChild(field('账号 API Key', 'visionApiKey', s.visionApiKey, 'password'));
  pane.appendChild(field('模型名', 'visionModel', s.visionModel));
  pane.appendChild(bindMainKey('visionApiKey'));
  pane.appendChild(ck('用户上传的图片自动附带给主模型（图片以 base64 内联发送）', 'multimodalMain', s.multimodalMain));

  pane = legacy;
  sect('视频生成（选平台 → 填 Key 即绑定，完全支持自定义 API）');
  pane.appendChild(mediaPlat('video', s.videoApiUrl, 'videoApiUrl', 'videoModel', 'videoPollUrl'));
  pane.appendChild(field('提交地址', 'videoApiUrl', s.videoApiUrl, 'text',
    'POST 提交任务的地址；直接同步返回视频地址的接口也能用。'));
  pane.appendChild(field('查询地址（可选，含 {id}）', 'videoPollUrl', s.videoPollUrl, 'text',
    '留空按智谱协议：把提交地址最后一段换成 async-result/{id}。其它厂商可填 https://…/videos/{id}。'));
  pane.appendChild(field('账号 API Key', 'videoApiKey', s.videoApiKey, 'password',
    '视频没有免费额度：内置免费 Key 不能用于视频，必须是你自己的 Key。留空会复用你的图像 Key（同属智谱时通用）。'));
  pane.appendChild(field('模型名', 'videoModel', s.videoModel));
  pane.appendChild(bindMainKey('videoApiKey'));

  pane = panes[1];
  sect('连接器（把外部账号接进来）');
  pane.appendChild(hintEl('连上之后 AI 才能代表你去调对应能力。凭据只存在本机 data\\connectors.json，且是 DPAPI + AES-256-GCM 加密后的密文；不进配置文件、不上传。'));
  const connList = s.connectors || [];
  if (!connList.length) pane.appendChild(hintEl('当前版本没有可用的连接器。'));
  connList.forEach(c => {
    const row = document.createElement('div');
    row.className = 'extrow' + (c.connected ? ' on' : '');
    row.innerHTML = '<div class="extinfo"><b>' + esc(c.name) + '</b><span>' +
      (c.connected ? ('已连接：' + esc(c.account || '（未知）')) : '未连接') + '</span><em>' +
      esc(c.hint || '') + (c.connected && c.at ? ' · ' + esc(c.at) : '') + '</em></div>';

    if (c.connected) {
      const off = document.createElement('button');
      off.className = 'btn danger sm';
      off.textContent = '断开';
      off.onclick = () => { if (confirm('断开 ' + c.name + '？本机保存的连接信息会被删除。')) call('connectorDisconnect', { connector: c.id }); };
      row.appendChild(off);
      pane.appendChild(row);
      return;
    }

    if (c.kind === 'login') {
      // 登录授权：用户只需要在浏览器点一次 Authorize，不碰令牌
      const on = document.createElement('button');
      on.className = 'btn pri sm';
      on.textContent = '用 ' + c.name + '登录';
      on.onclick = () => { on.disabled = true; on.textContent = '正在申请设备码…'; call('connectorLogin', { connector: c.id });
        setTimeout(() => { on.disabled = false; on.textContent = '用 ' + c.name + '登录'; }, 20000); };
      row.appendChild(on);
      const alt = document.createElement('button');
      alt.className = 'btn sm';
      alt.textContent = '用令牌';
      alt.onclick = () => { const box = row.querySelector('.conn-token'); box.style.display = box.style.display === 'flex' ? 'none' : 'flex'; };
      row.appendChild(alt);
      pane.appendChild(row);

      const tok = document.createElement('div');
      tok.className = 'conn-token';
      tok.style.display = 'none';
      tok.style.flexBasis = '100%';
      tok.innerHTML = '<input type="password" class="conn-input" placeholder="粘贴 ' + esc(c.name) +
        ' PAT（想用更小权限时选这条）" spellcheck="false">';
      const go = document.createElement('button');
      go.className = 'btn pri sm';
      go.textContent = '验证并保存';
      go.onclick = () => {
        const el = tok.querySelector('.conn-input');
        const v = (el.value || '').trim();
        if (!v) return toast('先粘贴令牌', 'error');
        go.disabled = true; go.textContent = '验证中…';
        call('connectorConnect', { connector: c.id, token: v });
        setTimeout(() => { go.disabled = false; go.textContent = '验证并保存'; }, 12000);
      };
      tok.appendChild(go);
      pane.appendChild(tok);
      return;
    }

    if (c.kind === 'local') {
      // 本机程序：自动探测 + 验版本；找不到再让用户填路径
      const on = document.createElement('button');
      on.className = 'btn pri sm';
      on.textContent = '连接';
      on.onclick = () => { on.disabled = true; on.textContent = '正在探测…'; call('connectorConnect', { connector: c.id });
        setTimeout(() => { on.disabled = false; on.textContent = '连接'; }, 25000); };
      row.appendChild(on);

      const box = document.createElement('div');
      box.className = 'conn-token';
      box.style.display = 'none';
      box.style.flexBasis = '100%';
      box.innerHTML = '<input type="text" class="conn-input" placeholder="找不到就手填完整路径，例如 C:////Program Files\\Blender Foundation\\Blender 4.3\\blender.exe" spellcheck="false">';
      const go = document.createElement('button');
      go.className = 'btn pri sm';
      go.textContent = '用这个路径连接';
      go.onclick = () => {
        const v = (box.querySelector('.conn-input').value || '').trim();
        if (!v) return toast('先填路径', 'error');
        call('connectorConnect', { connector: c.id, path: v });
      };
      box.appendChild(go);

      // 「填路径」要一眼能看见，别藏在右键里
      const pick = document.createElement('button');
      pick.className = 'btn sm';
      pick.textContent = '填路径';
      pick.onclick = () => { box.style.display = box.style.display === 'flex' ? 'none' : 'flex'; };
      row.appendChild(pick);
      pane.appendChild(row);
      pane.appendChild(box);
      return;
    }

    // 其它：只能手填令牌
    const on = document.createElement('button');
    on.className = 'btn pri sm';
    on.textContent = '连接';
    on.onclick = () => { const box = row.querySelector('.conn-token'); box.style.display = box.style.display === 'flex' ? 'none' : 'flex'; };
    row.appendChild(on);
    pane.appendChild(row);
    const tok = document.createElement('div');
    tok.className = 'conn-token';
    tok.style.display = 'none';
    tok.style.flexBasis = '100%';
    tok.innerHTML = '<input type="password" class="conn-input" placeholder="粘贴令牌" spellcheck="false">';
    const go = document.createElement('button');
    go.className = 'btn pri sm';
    go.textContent = '验证并保存';
    go.onclick = () => {
      const v = (tok.querySelector('.conn-input').value || '').trim();
      if (!v) return toast('先粘贴令牌', 'error');
      call('connectorConnect', { connector: c.id, token: v });
    };
    tok.appendChild(go);
    pane.appendChild(tok);
  });

  sect('Worker 名单（可增可删）');
  pane.appendChild(hintEl('Router 收到消息后，按这里的角色派人：同名角色复用同一个 Worker 会话（沿用上次的产物与上下文），名单外的角色会自动加进来。跑完可以随时删，会话历史仍保留。'));
  const live = s.routerLive || {};
  if (live.sid) {
    pane.appendChild(hintEl('常驻 Router（就是主会话，用主模型 ' + (live.model || '（未设置）') +
      '）：会话 #' + live.sid + ' · Worker 模型 ' + (live.workerModel || '（跟随主模型）') +
      ' · 名册 ' + (live.workers || 0) + ' 个'));
  }
  const seats = s.workers || [];
  if (!seats.length) pane.appendChild(hintEl('名单是空的：下次拆分时会按任务自己建。'));
  seats.forEach(w => {
    const row = document.createElement('div');
    row.className = 'extrow';
    row.innerHTML = '<div class="extinfo"><b>' + esc(w.role) + '</b><span>' +
      esc(w.note || '（没写备注）') + '</span><em>会话 #' + esc(String(w.sid || 0)) + ' · 跑过 ' +
      esc(String(w.runs || 0)) + '轮' + (w.lastUsed ? ' · 最近 ' + esc(w.lastUsed) : '') +
      (w.model ? ' · 模型 ' + esc(w.model) : '') + '</em></div>';
    if (w.sid > 0) {
      const view = document.createElement('button');
      view.className = 'btn sm';
      view.textContent = '看它干的活';
      view.title = '打开这个 Worker 的会话，看它收到的任务和产出';
      view.onclick = () => call('sessionGet', { sid: w.sid });
      row.appendChild(view);
    }
    const del = document.createElement('button');
    del.className = 'btn danger sm';
    del.textContent = '移除';
    del.onclick = () => { if (confirm('把「' + w.role + '」从 Worker 名单移除？（会话历史保留）')) call('workerRemove', { worker: w.id }); };
    row.appendChild(del);
    pane.appendChild(row);
  });
  const addRow = document.createElement('div');
  addRow.className = 'extrow';
  addRow.innerHTML = '<div class="extinfo"><b>＋ 添加 Worker</b></div>' +
    '<input class="conn-input" id="newWorkerRole" placeholder="角色名，例如 测试" style="flex:1 1 120px">' +
    '<input class="conn-input" id="newWorkerNote" placeholder="备注：擅长什么（可选）" style="flex:2 1 180px">';
  const addBtn = document.createElement('button');
  addBtn.className = 'btn pri sm';
  addBtn.textContent = '加入名单';
  addBtn.onclick = () => {
    const role = (document.getElementById('newWorkerRole') || {}).value || '';
    if (!role.trim()) return toast('先填角色名', 'error');
    const note = (document.getElementById('newWorkerNote') || {}).value || '';
    call('workerAdd', { role: role.trim(), note: note.trim() });
  };
  addRow.appendChild(addBtn);
  pane.appendChild(addRow);

  sect('⏰ 触发器（定时 / 文件变动）');
  pane.appendChild(hintEl('到点或文件一变，就把下面那句话当成「用户消息」交给 Router —— 和你手打完全同一条链路。剪贴板事件没做（内核要跨平台编译，不想为它拖进 WinForms）。'));
  const trs = s.triggers || [];
  if (!trs.length) pane.appendChild(hintEl('还没有触发器。'));
  trs.forEach(t => {
    const row = document.createElement('div');
    row.className = 'extrow' + (t.enabled ? ' on' : '');
    const when = t.kind === 'daily' ? ('每天 ' + esc(t.at || '09:00'))
      : t.kind === 'file' ? ('文件变动（' + esc(t.path || '') + '）')
      : ('每 ' + esc(String(t.everyMinutes || 30)) + '分钟');
    row.innerHTML = '<div class="extinfo"><b>' + when + '</b><span>' + esc(t.prompt || '') +
      '</span><em>' + (t.enabled ? '已启用' : '已停用') + (t.lastFired ? ' · 上次 ' + esc(t.lastFired) : '') + '</em></div>';
    const tg = document.createElement('button');
    tg.className = 'btn sm';
    tg.textContent = t.enabled ? '停用' : '启用';
    tg.onclick = () => call('triggerToggle', { trigger: t.id, on: !t.enabled });
    row.appendChild(tg);
    const del = document.createElement('button');
    del.className = 'btn danger sm';
    del.textContent = '删除';
    del.onclick = () => { if (confirm('删除这个触发器？')) call('triggerRemove', { trigger: t.id }); };
    row.appendChild(del);
    pane.appendChild(row);
  });
  // 添加行分两段排：上面那行是「什么时候」，下面那行是「做什么 + 按钮」，挤成一行会折字
  const trAdd = document.createElement('div');
  trAdd.className = 'extrow';
  trAdd.style.flexDirection = 'column';
  trAdd.style.alignItems = 'stretch';
  trAdd.innerHTML =
    '<div style="font-weight:600;font-size:13px">＋ 添加触发器</div>' +
    '<div style="display:flex;gap:8px;flex-wrap:wrap;align-items:center">' +
      '<select id="trKind" class="conn-input" style="flex:0 0 120px">' +
        '<option value="interval">每隔几分钟</option><option value="daily">每天固定时刻</option>' +
        '<option value="file">文件变动</option></select>' +
      '<input id="trEvery" class="conn-input" type="number" min="1" value="30" title="间隔分钟" style="flex:0 0 90px">' +
      '<input id="trAt" class="conn-input" type="text" value="09:00" title="每天几点（HH:mm）" style="flex:0 0 100px">' +
      '<input id="trPath" class="conn-input" type="text" placeholder="要盯的文件完整路径（仅文件变动需要）" style="flex:1 1 220px;min-width:0">' +
    '</div>' +
    '<div style="display:flex;gap:8px;align-items:center">' +
      '<input id="trPrompt" class="conn-input" type="text" placeholder="到点让助手做什么（写成一句话）" style="flex:1 1 auto;min-width:0">' +
    '</div>';
  const trBtn = document.createElement('button');
  trBtn.className = 'btn pri sm';
  trBtn.textContent = '添加';
  trBtn.style.flex = '0 0 auto';
  trBtn.onclick = () => {
    const v = id => (document.getElementById(id) || {}).value || '';
    if (!v('trPrompt').trim()) return toast('先写一句要助手做什么', 'error');
    call('triggerAdd', {
      kind: v('trKind'), everyMinutes: parseInt(v('trEvery'), 10) || 30,
      at: v('trAt').trim(), path: v('trPath').trim(), prompt: v('trPrompt').trim(),
    });
  };
  trAdd.lastElementChild.appendChild(trBtn);
  pane.appendChild(trAdd);

  sect('运行时包（ffmpeg / Blender）');
  pane.appendChild(hintEl('安装包只带应用本体，体积小。剪辑合成要 ffmpeg、3D 建模要 Blender，这些单独打包成「运行时包」，下载解压后在这里指一下目录就行——识别到之后，AI 的建模工具会自动连上，导出成片也能合成一条。'));
  const rtBox = document.createElement('div');
  rtBox.id = 'rtPackBox';
  rtBox.className = 'extrow';
  rtBox.style.flexDirection = 'column';
  rtBox.style.alignItems = 'stretch';
  rtBox.innerHTML = '<div class="extinfo"><b>正在检查…</b></div>';
  pane.appendChild(rtBox);
  const rtBtns = document.createElement('div');
  rtBtns.style.cssText = 'display:flex;gap:8px;flex-wrap:wrap;margin-top:8px';
  const rtPick = document.createElement('button');
  rtPick.className = 'btn sm';
  rtPick.textContent = '选择运行时包目录';
  rtPick.onclick = () => host({ id: ++seq, cmd: 'runtimePickDir' });
  const rtZip = document.createElement('button');
  rtZip.className = 'btn pri sm';
  rtZip.textContent = '从 zip 安装';
  rtZip.onclick = () => host({ id: ++seq, cmd: 'runtimePickZip' });
  const rtOpen = document.createElement('button');
  rtOpen.className = 'btn sm';
  rtOpen.textContent = '打开目录';
  rtOpen.onclick = () => {
    const d = (S.runtime && S.runtime.dir) || '';
    if (!d) return toast('还没找到运行时包目录');
    call('openPath', { path: d });
  };
  rtBtns.appendChild(rtZip);
  rtBtns.appendChild(rtPick);
  rtBtns.appendChild(rtOpen);
  pane.appendChild(rtBtns);
  call('runtimeInfo').catch(() => { });

  sect('Blender 连接器');
  pane.appendChild(hintEl('Blender 作为连接器使用。在上面的连接器里点「连接」，连上之后 AI 才有建模工具，能写 bpy 脚本，并按扩展名导出 .blend / .glb / .gltf / .obj / .stl / .fbx。当前：' + (s.blenderPath || '（没连）')));

  sect('GitHub 登录（可选）');
  pane.appendChild(hintEl('默认用内置的 GitHub CLI 公开 App 走设备码登录，开箱就能用。想用自己注册的 OAuth App（独立配额 / 自己的应用名）就填它的 Client ID；留空 = 用内置。'));
  pane.appendChild(field('OAuth App Client ID（留空用内置）', 'githubClientId', s.githubClientId,
    'text', 'github.com/settings/developers → New OAuth App，记得勾 Enable Device Flow。'));

  sect('自定义工具（.dslt）');
  pane.appendChild(hintEl('装好的自定义工具会变成 AI 能直接调用的工具。双击 .dslt 文件即可安装，也可以把路径贴到下面点安装。'));
  const extTools = s.extTools || [];
  if (!extTools.length) {
    pane.appendChild(hintEl('还没有安装任何自定义工具。'));
  } else {
    extTools.forEach(t => {
      const row = document.createElement('div');
      row.className = 'extrow';
      row.innerHTML = '<div class="extinfo"><b>' + esc(t.name) + '</b><span>' +
        esc(t.description || '（没有说明）') + '</span><em>' + esc(t.runtime) + ' · ' + esc(t.entry) +
        (t.version ? ' · v' + esc(t.version) : '') + '</em></div>';
      const sw = ck('启用', 'extTool_' + t.id, t.enabled);
      const del = document.createElement('button');
      del.className = 'btn danger sm';
      del.textContent = '删除';
      del.onclick = () => { if (confirm('删除工具「' + t.name + '」？')) call('extRemove', { tool: t.id }); };
      sw.querySelector('input').onchange = e => call('extToolToggle', { tool: t.id, on: e.target.checked });
      row.appendChild(sw);
      row.appendChild(del);
      pane.appendChild(row);
    });
  }

  sect('皮肤（.dslp）');
  pane.appendChild(hintEl('界面有内置的一套 CSS。这里装的是叠加层：可以改配色、圆角、背景，还能加自定义动效（CSS @keyframes），会盖在内置样式之上。双击 .dslp 安装，然后点「使用」。'));
  const extSkins = s.extSkins || [];
  if (!extSkins.length) {
    pane.appendChild(hintEl('还没有安装皮肤，当前用的就是模式的自带样式。'));
  } else {
    if (s.activeSkin) {
      const off = document.createElement('button');
      off.className = 'btn sm';
      off.textContent = '关闭叠加皮肤，恢复当前模式默认';
      off.onclick = () => call('extSkinApply', { skin: '' });
      pane.appendChild(off);
    }
    extSkins.forEach(sk => {
      const row = document.createElement('div');
      row.className = 'extrow' + (s.activeSkin === sk.id ? ' on' : '');
      row.innerHTML = '<div class="extinfo"><b>' + esc(sk.name) + '</b><span>' +
        esc(sk.description || '（没有说明）') + '</span><em>' +
        (sk.version ? 'v' + esc(sk.version) : '') + '</em></div>';
      const use = document.createElement('button');
      use.className = 'btn sm' + (s.activeSkin === sk.id ? '' : ' pri');
      use.textContent = s.activeSkin === sk.id ? '使用中（再点一次重新应用）' : '使用';
      // 不要禁用：之前 activeSkin 已经等于它时按钮被禁用，用户点了毫无反应，
      // 而界面又因为 CSS 优先级问题没变色 —— 看起来就是"这功能坏的"。
      use.onclick = () => {
        uiLog('点击皮肤使用: ' + sk.id + ' (当前 activeSkin=' + (s.activeSkin || '空') + ')');
        toast('正在应用皮肤…');
        try { call('extSkinApply', { skin: sk.id }); }
        catch (e) { toast('应用失败：' + e.message, 'error'); }
      };
      row.appendChild(use);
      const del = document.createElement('button');
      del.className = 'btn danger sm';
      del.textContent = '删除';
      del.onclick = () => { if (confirm('删除皮肤「' + sk.name + '」？')) call('extRemove', { skin: sk.id }); };
      row.appendChild(del);
      pane.appendChild(row);
    });
    pane.appendChild(hintEl('皮肤只叠加、不替换内置 CSS；配色不搭就关掉皮肤。'));
  }

  sect('安装扩展包');
  pane.appendChild(field('文件路径（.dslt / .dslp）', 'extPath', '', 'text',
    '把文件拖进输入框或直接粘贴绝对路径；装好的工具/皮肤在上面列表里管理。'));
  const instBtn = document.createElement('button');
  instBtn.className = 'btn pri';
  instBtn.textContent = '安装这个扩展包';
  instBtn.onclick = () => {
    const p = val('extPath');
    if (!p) return toast('先填扩展包路径', 'error');
    call('extInstall', { path: p });
    $('#extPath').value = '';
  };
  pane.appendChild(instBtn);

  pane = panes[2];
  // 语言放「其他」页第一项：英文用户进来第一眼就能找到切换，不用先翻完中文菜单
  sect('界面语言 / Language');
  const langField = document.createElement('div');
  langField.className = 'field';
  langField.innerHTML = '<label>界面语言 / Language</label>' +
    '<select id="setLanguage">' +
    '<option value="zh">中文</option>' +
    '<option value="en">English</option>' +
    '</select>' +
    '<div class="hint">切换后界面立即变，模型也会改用对应语言的提示词（否则它还会用中文回答）。' +
    '英文覆盖范围：主界面、菜单、状态提示、系统提示词与工具描述；设置页里的长说明目前仍是中文。</div>';
  pane.appendChild(langField);
  $('#setLanguage').value = (String(s.language || 'zh').toLowerCase().indexOf('en') === 0) ? 'en' : 'zh';
  // 立刻预览：不等保存，选完就能看到界面刷新
  $('#setLanguage').onchange = e => {
    if (window.DS_I18N) window.DS_I18N.setLang(e.target.value);
    repaintAfterLang();
  };

  sect('工具权限 / 能力开关');
  // 运行轨迹放在这里也留一个入口：顶栏那个图标不一定人人会点，
  // 而「排查一次失败」通常是从设置页开始的。
  const trRow = document.createElement('div');
  trRow.className = 'field';
  trRow.innerHTML = '<label>运行轨迹</label>' +
    '<div class="hint">每次工具调用 / 模型调用的时间、耗时、参数和成败，都记在 data/traces 里，保留 14 天。</div>';
  const traceBtn = document.createElement('button');
  traceBtn.type = 'button';
  traceBtn.className = 'btn';
  traceBtn.textContent = '打开运行轨迹';
  traceBtn.onclick = () => openTraces();
  trRow.appendChild(traceBtn);
  pane.appendChild(trRow);
  const modeSel = document.createElement('div');
  modeSel.className = 'field';
  modeSel.innerHTML = '<label>AI 助手模式</label><select id="setMode">' +
    '<option value="plan">plan · 只规划（能看不能改）</option>' +
    '<option value="chat">chat · 聊天（不改动电脑）</option>' +
    '<option value="work">work · 命令需确认</option>' +
    '<option value="boom">boom · 全自动（命令免确认）</option></select>';
  pane.appendChild(modeSel);
  $('#setMode').value = s.mode || 'work';
  pane.appendChild(ck('极速模式', 'setFast', s.fast));
  pane.appendChild(ck('网络搜索 / 深度研究', 'setSearch', s.search));

  // ---- 语音：输入 / 输出 ----------------------------------------------
  // 登录 DeepSeek 账号后这里会自动填好（识别 /tools/asr、合成 /tools/tts），
  // 也可以换成别家兼容接口；留空就等于不用语音。
  sect('语音（输入 / 输出）');
  const voiceBox = document.createElement('div');
  voiceBox.className = 'field';
  voiceBox.innerHTML =
    '<label>语音生成接口（TTS）</label>' +
    '<select id="ttsModel" class="hin">' +
      '<option value="stella">stella · 女声（DeepSeek）</option>' +
      '<option value="tide">tide · 男声（DeepSeek）</option>' +
    '</select>' +
    '<input id="ttsApiUrl" type="text" placeholder="https://api.deepseek.com/v1/tools/tts（留空＝按主接口推）">' +
    '<input id="ttsApiKey" type="password" placeholder="TTS 的 Key（留空＝用登录的 DeepSeek 账号；别家接口才需要填）">' +
    '<label>语音识别接口（ASR）</label>' +
    '<input id="asrApiUrl" type="text" placeholder="https://api.deepseek.com/v1/tools/asr（留空＝按主接口推）">' +
    '<input id="asrApiKey" type="password" placeholder="ASR 的 Key（留空＝用登录的 DeepSeek 账号）">' +
    '<div class="hint">正文会<strong>边流边念</strong>：每出现一句就合成一句，音频存在 data\\voice 下，' +
    '气泡上的「重播」下次还能听，不用再花一次额度。顶栏喇叭是硬开关，静音时连请求都不发。' +
    'DeepSeek 计费 3 元/万字符（汉字算 2 字），一轮最多念 3000 字。</div>';
  pane.appendChild(voiceBox);
  const ttsSel = $('#ttsModel');
  if (ttsSel) {
    const cur = String(s.ttsModel || '');
    // 别家音色名不在选项里：补一条，别让用户保存一次就把自己的设置冲掉
    if (cur && !Array.from(ttsSel.options).some(o => o.value === cur)) {
      const o = document.createElement('option');
      o.value = cur; o.textContent = cur;
      ttsSel.appendChild(o);
    }
    ttsSel.value = cur;
  }
  const ttsUrlEl = $('#ttsApiUrl');
  if (ttsUrlEl) ttsUrlEl.value = s.ttsApiUrl || '';
  // Key 不从内核下发（只回「有没有存」）：留空就是「不改」，填了才覆盖
  const ttsKeyEl = $('#ttsApiKey');
  if (ttsKeyEl && s.hasTtsKey) ttsKeyEl.placeholder = '已保存（留空＝不修改）';
  const asrUrlEl = $('#asrApiUrl');
  if (asrUrlEl) asrUrlEl.value = s.asrApiUrl || '';
  const asrKeyEl = $('#asrApiKey');
  if (asrKeyEl && s.hasAsrKey) asrKeyEl.placeholder = '已保存（留空＝不修改）';
  pane.appendChild(ck('流式朗读（回答边出来边念）', 'voiceAuto', s.voiceAuto !== false));
  pane.appendChild(ck('静音（不合成语音，和顶栏喇叭同步）', 'voiceMuted', !!s.voiceMuted));

  sect('OTA 自动更新');
  pane.appendChild(field('更新源（owner/repo 或 update.json 的 URL）', 'updateUrl', s.updateUrl));
  pane.appendChild(ck('启动时自动检查更新', 'autoCheckUpdate', s.autoCheckUpdate));
  const lineBox = document.createElement('div');
  lineBox.className = 'field';
  lineBox.innerHTML = '<label>更新线路（下载走哪边）</label>' +
    '<select id="updateSource">' +
    '<option value="gitee">Gitee 国内源（默认，推荐）</option>' +
    '<option value="github">GitHub</option>' +
    '</select>' +
    '<div class="hint">默认走 Gitee：不探速、直接从 Gitee 下（实测快一个数量级），只有 Gitee 连不上或下不动才回退 GitHub；两条线路下完都用官方 SHA256 校验，装的是同一个包。</div>';
  pane.appendChild(lineBox);
  $('#updateSource').value = s.updateSource === 'github' ? 'github' : 'gitee';
  pane.appendChild(field('录入 GitHub 令牌（多层加密保存，' + (s.tokenSaved ? '已保存' : '未保存') + '）', 'token', '', 'password', '私有仓库或想提高 GitHub API 限额时录入；用 DPAPI 加密存在 data\\github.token，不进配置文件。'));
  const tk = document.createElement('button');
  tk.className = 'btn'; tk.textContent = '加密保存令牌';
  tk.style.margin = '0 0 6px';
  tk.onclick = () => { const v = val('token'); if (v) call('setToken', { token: v }); };
  pane.appendChild(tk);

  // ---- 第 2 期：SuperAgent 架构（Router / Worker 会话）----
  sect('SuperAgent 架构');
  const archBox = document.createElement('div');
  archBox.className = 'field';
  archBox.innerHTML = '<label>路由层与 Worker 会话</label>' +
    '<div class="hint">Router 常驻（就是主会话本身，一直记得上下文），Worker 是一份可增删的名单；' +
    'Router 只下发共享摘要（目标/权限/约束/产物），Worker 私有历史互不可见。</div>';
  pane.appendChild(archBox);

  // 入口自动路由：用户这条消息先交给 Router 判定
  archBox.appendChild(ck('自动路由（发送即交给 Router）', 'routerAuto', s.routerAuto !== false));
  archBox.appendChild(hintEl('开：每条消息先按规则判定，多路任务自动拆给 Worker 并行（会多一次 Router 规划调用）。' +
    '关：只在你手动要求拆分时才拆。斜杠命令永远不路由。'));

  // 看门狗：僵尸会话自愈
  const wd = document.createElement('div');
  wd.className = 'field';
  wd.innerHTML = '<label>看门狗：多久没动静算卡死（分钟，0 = 关）</label>';
  const wdIn = document.createElement('input');
  wdIn.className = 'conn-input';
  wdIn.id = 'setWatchdog';
  wdIn.type = 'number';
  wdIn.min = '0'; wdIn.max = '240';
  wdIn.value = String(s.watchdogMinutes == null ? 10 : s.watchdogMinutes);
  wd.appendChild(wdIn);
  wd.insertAdjacentHTML('beforeend',
    '<div class="hint">只收「状态写着运行中、但本进程根本没在跑」的 Worker 会话（重启遗留、崩溃、卡死）。' +
    '真在跑的长任务不会被误杀。</div>');
  pane.appendChild(wd);
  const archBtn = document.createElement('button');
  archBtn.className = 'btn';
  archBtn.textContent = '查看会话架构';
  archBtn.style.margin = '0 6px 6px 0';
  archBtn.onclick = () => call('sessionTree');
  pane.appendChild(archBtn);

  const diagWrap = document.createElement('div');
  diagWrap.className = 'field';
  diagWrap.innerHTML = '<label>路由诊断（贴一段任务，看会不会被拆、拆几路、为什么）</label>';
  const diagTa = document.createElement('textarea');
  diagTa.id = 'setRouteText';
  diagTa.className = 'mdarea';
  diagTa.rows = 3;
  diagTa.spellcheck = false;
  diagTa.placeholder = '例：把官网首页改版：先出配色方案，再改 CSS，同时补一份改版说明文档';
  diagWrap.appendChild(diagTa);
  pane.appendChild(diagWrap);
  const diagBtn = document.createElement('button');
  diagBtn.className = 'btn';
  diagBtn.textContent = '诊断这段任务';
  diagBtn.style.margin = '0 0 6px';
  diagBtn.onclick = () => {
    const t = (document.getElementById('setRouteText') || {}).value || '';
    call('routeDecide', { text: t });
  };
  pane.appendChild(diagBtn);

  sect('初始提示词（AGENT.md）');
  const mdWrap = document.createElement('div');
  mdWrap.className = 'field';
  mdWrap.innerHTML = '<label>所有对话共享，会话里改不了，只能在这里改</label>';
  const mdTa = document.createElement('textarea');
  mdTa.id = 'setAgentMd';
  mdTa.className = 'mdarea';
  mdTa.rows = 8;
  mdTa.spellcheck = false;
  mdTa.value = s.agentMd || '';
  mdTa.placeholder = '例：\n用中文回答，先给结论再给理由。\n叫我老板。\n所有文件默认写到 D:\\work';
  mdWrap.appendChild(mdTa);
  const mdHint = document.createElement('div');
  mdHint.className = 'hint';
  mdHint.textContent = '存在 data\\AGENT.md，会插到 AI 助手 / Agent 集群 / 桌宠所有对话的系统提示最前面；HTML 注释里的内容不会发给模型。保存后立即生效。';
  mdWrap.appendChild(mdHint);
  pane.appendChild(mdWrap);

  sect('桌面桌宠');
  pane.appendChild(ck('显示桌面鲸鱼桌宠（透明窗口、可拖拽；单击弹出聊天浮窗、右键有菜单）', 'petEnabled', s.petEnabled));

  // 超远程提问：桌面客户端自带内核服务（和内核版 deepsleep-core 是同一份实现）
  if (S.host && S.host.desktop) {
    const h = S.host;
    const link = h.pairLink || h.lanLink || '';
    sect('超远程提问（内网穿透）');
    const box = document.createElement('div');
    box.className = 'field';
    box.innerHTML = '<label>手机 / 别的电脑打开这条链接，就能操控这台电脑</label>' +
      '<div class="hint" style="word-break:break-all;user-select:text">' + esc(link) + '</div>' +
      '<div class="hint">本机服务端口 ' + esc(String(h.corePort || '')) + '，令牌已经带在链接里 —— 等于这台电脑的钥匙，别外传。' +
      (h.tunnelUrl ? '' : '现在这条是局域网地址，只有在同一个网络里能打开。') + '</div>';
    pane.appendChild(box);
    const row = document.createElement('div');
    row.className = 'field';
    const bTun = document.createElement('button');
    bTun.className = 'btn';
    bTun.textContent = h.tunnelUrl ? '关闭公网隧道' : '开启公网隧道（免注册，外网可用）';
    bTun.onclick = () => {
      bTun.disabled = true;
      bTun.textContent = h.tunnelUrl ? '正在关闭…' : '正在建内置隧道…不用下组件，约 10-40 秒';
      call('coreTunnel', { on: !h.tunnelUrl });
    };
    row.appendChild(bTun);
    const bCopy = document.createElement('button');
    bCopy.className = 'btn';
    bCopy.style.marginLeft = '8px';
    bCopy.textContent = '复制配对链接';
    bCopy.onclick = () => { try { navigator.clipboard.writeText(link); toast('配对链接已复制'); } catch (e) { toast('复制失败，手动选中吧'); } };
    row.appendChild(bCopy);
    pane.appendChild(row);
    const logBox = document.createElement('div');
    logBox.className = 'hint';
    logBox.id = 'coreLogBox';
    logBox.style.cssText = 'white-space:pre-wrap;max-height:90px;overflow:auto;font-family:ui-monospace,Consolas,monospace';
    logBox.textContent = h.tunnelUrl ? ('公网地址：' + h.tunnelUrl) : '';
    pane.appendChild(logBox);
  }

  // 老的「模型 / 图像 / 视频」三页：不再单独占页签，整块折进混合 Agent 页底部。
  // 它们仍然是「没有选中混合 Agent 时」生效的默认值，所以不能删。
  if (legacy.children.length) {
    const fold = document.createElement('div');
    fold.className = 'hcard fold';
    fold.style.marginTop = '16px';
    const head = document.createElement('button');
    head.type = 'button';
    head.className = 'fold-head';
    head.innerHTML = '<span>本机默认模型（没选中混合 Agent 时生效）</span><span class="hint">展开 / 收起</span>';
    const inner = document.createElement('div');
    inner.className = 'hidden';
    inner.appendChild(legacy);
    head.onclick = () => inner.classList.toggle('hidden');
    fold.append(head, inner);
    panes[0].appendChild(fold);
  }

  // 本机 AI / 配置导入 / 归档：追加到「其他」页（panes[2]）末尾，不新增页签避免打乱写入指针
  buildLocalAiPane(panes[2]);

  // 所有内容都塞完了，最后再切到请求的页签。
  // 千万别提前调：switchTab 会改写入指针 pane，早调会把后面的段落写进别的页。
  const wantTab = (typeof tabIdx === 'number') ? tabIdx : settingsTab;
  if (wantTab) switchTab(wantTab);
}

/* ================= 本机 AI / 配置导入 / 归档 ================= */

/* 设置页里那三块会自己变的列表：数据到了就原地重画。
   绝对不能在这里再调 openSettings —— 重开弹窗会重新请求列表，请求回来的事件又触发重开，
   就成了「点开设置页，整页一直闪」。 */
function refreshSettingsSub() {
  if (modalName !== 'settings') return;
  const a = document.getElementById('laListBox'); if (a) paintLocalAgents(a);
  const b = document.getElementById('archiveBox'); if (b) paintArchives(b);
  const c = document.getElementById('agentScanBox'); if (c) paintAgentScan(c);
  const d = document.getElementById('doubaoBox'); if (d) paintDoubao(d);
  const g = document.getElementById('doubaoGwBox'); if (g) paintDoubaoGateway(g);
}

/* 豆包网关：把本机豆包 CLI 包装成 OpenAI 兼容的本地端点，让 DeepSleep 借豆包登录态对话。
   状态从 doubaoGateway 事件取，按钮全部走内核命令，原地重绘不重开弹窗。 */
function paintDoubaoGateway(box) {
  if (!box) return;
  box.innerHTML = '';
  const gw = S.doubaoGw || (S.settings && S.settings.doubaoGateway) || {};
  const installed = !!gw.installed, loggedIn = !!gw.loggedIn, running = !!gw.running;
  const dot = running ? '● 运行中' : (installed ? '○ 未启动' : '○ 未安装');
  const row = document.createElement('div');
  row.className = 'extrow' + (running ? ' on' : '');
  const status = !installed ? '未安装豆包 CLI'
    : (loggedIn ? (running ? '已登录 · 网关运行中' : '已登录 · 网关未启动')
                : '已安装但未登录（需扫码一次）');
  row.innerHTML = '<div class="extinfo"><b>豆包网关</b><span>' + dot + ' · ' + esc(status) +
    '</span><em>' + esc(gw.url || 'http://127.0.0.1:8788/v1') + '</em></div>';

  if (!installed) {
    const install = document.createElement('button');
    install.className = 'btn sm';
    install.textContent = '复制安装命令';
    install.onclick = () => {
      const cmd = 'npm install -g @bytedance/doubao-cli --foreground-scripts';
      try { navigator.clipboard.writeText(cmd); toast('安装命令已复制，贴到终端执行即可。'); }
      catch { toast(cmd); }
    };
    row.appendChild(install);
    box.appendChild(row);
    box.appendChild(hintEl('先装豆包 CLI（官方 npm 包），装好后回到这里继续。DeepSleep 会把它包成本地网关，不需要方舟 API Key。'));
    return;
  }

  if (!loggedIn) {
    const login = document.createElement('button');
    login.className = 'btn pri sm';
    login.textContent = '扫码登录豆包';
    login.onclick = () => { login.disabled = true; login.textContent = '等待登录…'; call('doubaoGatewayLogin'); };
    row.appendChild(login);
  } else if (running) {
    const stop = document.createElement('button');
    stop.className = 'btn sm';
    stop.textContent = '停止网关';
    stop.onclick = () => call('doubaoGatewayStop');
    row.appendChild(stop);
  } else {
    const start = document.createElement('button');
    start.className = 'btn pri sm';
    start.id = 'btnDoubaoGwStart';
    start.textContent = '启动网关';
    start.onclick = () => {
      start.disabled = true; start.textContent = '启动中…';
      call('doubaoGatewayStart', { port: 8788, model: gw.model || '', timeoutSec: 180 });
    };
    row.appendChild(start);
  }
  const models = document.createElement('button');
  models.className = 'btn sm';
  models.id = 'btnDoubaoGwModels';
  models.textContent = '刷新模型';
  models.onclick = () => { models.disabled = true; models.textContent = '拉取中…'; call('doubaoGatewayModels'); };
  row.appendChild(models);
  box.appendChild(row);

  const tip = document.createElement('div');
  tip.className = 'hint';
  tip.style.marginTop = '6px';
  if (running) {
    tip.innerHTML = '网关已就绪。到「外部 API / 绑定平台」把 API 地址填成 <code>' +
      esc(gw.url || 'http://127.0.0.1:8788/v1') +
      '</code>、协议选 openai、Key 随便填一个（如 <code>local</code>），模型选下面列表里的 ID，即可让 DeepSleep 直接走豆包。' +
      (gw.modelCount ? ' 已拉到 ' + gw.modelCount + ' 个模型。' : '');
    const use = document.createElement('button');
    use.className = 'btn pri sm';
    use.textContent = '一键设为当前 API';
    use.onclick = () => {
      call('doubaoGatewayUse', { model: gw.model || (gw.models && gw.models[0]) || '' });
      toast('已把当前 API 指向豆包网关。');
    };
    tip.appendChild(document.createElement('br'));
    tip.appendChild(use);
  } else {
    tip.textContent = installed
      ? (loggedIn ? '点「启动网关」后，DeepSleep 就能借豆包登录态对话——不用填方舟 API Key。'
                  : '点「扫码登录豆包」，用豆包 App 扫一次码。登录态由豆包 CLI 自己管理，DeepSleep 不读取也不保存。')
      : '';
  }
  box.appendChild(tip);

  if (gw.models && gw.models.length) {
    const ml = document.createElement('div');
    ml.className = 'hint';
    ml.style.marginTop = '4px';
    ml.textContent = '可用模型：' + gw.models.slice(0, 12).join('、') + (gw.models.length > 12 ? ' …' : '');
    box.appendChild(ml);
  }
}

/* 关联豆包客户端（拉模型 ID）：只做本地发现 + 读缓存拿模型 ID，不读登录凭据。 */
function paintDoubao(box) {
  if (!box) return;
  box.innerHTML = '';   // 原地重绘先清空，否则多次事件会叠出好几张一样的卡
  const db = (S.settings && S.settings.doubao) || S.doubao || {};
  const got = S.doubaoModels;
  const installed = !!db.installed;
  const row = document.createElement('div');
  row.className = 'extrow' + (installed ? ' on' : '');
  let status = installed
    ? ('本机已安装 · 版本 ' + esc(db.version || '未知') + (db.running ? ' · 正在运行' : ' · 未启动'))
    : '本机未检测到豆包客户端';
  row.innerHTML = '<div class="extinfo"><b>豆包客户端</b><span>' + status +
    '</span><em>' + esc(db.path || db.site || 'https://www.doubao.com/') + '</em></div>';

  const fetch = document.createElement('button');
  fetch.className = 'btn pri sm';
  fetch.id = 'btnDoubaoModels';
  fetch.textContent = '从豆包拉取模型 ID';
  fetch.onclick = () => {
    fetch.textContent = '正在读取…';
    fetch.disabled = true;
    call('doubaoModels');
  };
  row.appendChild(fetch);
  const open = document.createElement('button');
  open.className = 'btn sm';
  open.textContent = installed ? '打开豆包' : '访问官网';
  open.onclick = () => call('doubaoOpen');
  row.appendChild(open);
  box.appendChild(row);

  const info = document.createElement('div');
  info.className = 'hint';
  info.style.marginTop = '6px';
  if (got && got.ok) {
    const kinds = {};
    (got.models || []).forEach(m => { kinds[m.kind || 'chat'] = (kinds[m.kind || 'chat'] || 0) + 1; });
    const parts = Object.keys(kinds).map(k => (k === 'chat' ? '对话' : k === 'image' ? '绘图' : k === 'video' ? '视频' : '语音') + ' ' + kinds[k]);
    info.textContent = '已拉到 ' + got.count + ' 个模型（' + parts.join('、') + '）· 来源：' +
      (got.source || '豆包') + '。模型 ID 已进入下拉。';
  } else if (got && got.ok === false) {
    info.textContent = '没拉到模型：' + (got.error || '豆包缓存里没有模型记录') + '。';
    info.style.color = '#c0392b';
  } else {
    info.textContent = installed
      ? '点「从豆包拉取模型 ID」读取它在用的模型清单；不改动豆包本体。'
      : '没装豆包也能拉：会给出火山方舟的常用模型清单。';
  }
  box.appendChild(info);
}

function buildLocalAiPane(pane) {
  const sec = t => { const d = document.createElement('div'); d.className = 'sect'; d.textContent = t; pane.appendChild(d); };
  const hint = t => pane.appendChild(hintEl(t));
  const rp = () => { call('localAiList'); call('archiveList'); };

  // ---- ⓪ 关联 WorkBuddy ----
  // 只做本地跳转：检测到 WorkBuddy 客户端就唤起，没装就打开官网。
  // 不读它的账号/会话/凭据，也不改 ~/.workbuddy 里的任何东西。
  sec('关联 WorkBuddy');
  hint('WorkBuddy 是本机安装的 AI 工作台。连上之后可以直接从这儿唤起它；DeepSleep 不读取它的账号、会话或凭据。');
  const wb = (S.settings && S.settings.workbuddy) || {};
  const wbRow = document.createElement('div');
  wbRow.className = 'extrow' + (wb.installed ? ' on' : '');
  wbRow.innerHTML = '<div class="extinfo"><b>WorkBuddy</b><span>' +
    (wb.installed ? ('本机已安装 · 版本 ' + esc(wb.version || '未知')) : '本机未检测到客户端') +
    '</span><em>' + esc(wb.path || wb.site || 'https://www.workbuddy.cn/') + '</em></div>';
  const wbOpen = document.createElement('button');
  wbOpen.className = 'btn pri sm';
  wbOpen.textContent = wb.installed ? '打开本机 WorkBuddy' : '打开官网';
  wbOpen.onclick = () => call('workbuddyOpen');
  wbRow.appendChild(wbOpen);
  const wbSite = document.createElement('button');
  wbSite.className = 'btn sm';
  wbSite.textContent = '访问官网';
  wbSite.onclick = () => call('openUrl', { url: wb.site || 'https://www.workbuddy.cn/' });
  wbRow.appendChild(wbSite);
  pane.appendChild(wbRow);

  // ---- ⓪b 关联豆包本体 + 拉模型 ----
  // 用户说的「豆包 CLI」就是本机豆包客户端本体。它没有标准 CLI / REST 接口，
  // 但本体缓存里写着当前账号能用的模型；这里检测安装状态、一键把模型清单拉进下拉。
  // 只读豆包的缓存文件，不碰登录凭据、不改它的任何东西。
  sec('豆包网关（借豆包登录态对话）');
  hint('把本机豆包 CLI 包装成一个本地 OpenAI 接口，DeepSleep 直接借豆包登录态对话，不用填方舟 API Key。扫码登录一次即可，登录态由豆包 CLI 自己管理。');
  const gwBox = document.createElement('div');
  gwBox.id = 'doubaoGwBox';
  pane.appendChild(gwBox);
  paintDoubaoGateway(gwBox);
  // 打开设置时查一次 CLI 登录状态（异步回填）
  call('doubaoGatewayStatus');

  sec('关联豆包客户端（拉模型 ID）');
  hint('另一种用法：从豆包客户端缓存里读出你在用的模型 ID，灌进下拉。这些 ID 属于火山方舟体系，真正调用仍需在「混合 Agent → 绑定平台」填方舟 API Key。走上面的网关则不需要。');
  const dbBox = document.createElement('div');
  dbBox.id = 'doubaoBox';
  pane.appendChild(dbBox);
  paintDoubao(dbBox);

  // ---- ① 导入本机 Agent 软件的 API 配置 ----
  sec('导入本机 Agent 软件的 API 配置');
  hint('扫描你电脑上已装的 Claude Code / Codex / Gemini CLI 等，把它们的 API 地址、密钥、模型一键导进来用。密钥只在导入那一刻读取，不显示明文、不上传。');
  const scanBox = document.createElement('div');
  scanBox.id = 'agentScanBox';
  pane.appendChild(scanBox);
  const scanBtn = document.createElement('button');
  scanBtn.className = 'btn sm'; scanBtn.textContent = '重新扫描本机软件';
  scanBtn.onclick = () => { call('agentConfigScan'); toast('正在扫描…'); };
  pane.appendChild(scanBtn);
  paintAgentScan(scanBox);

  // ---- ② 本机 AI 程序（背后代理）----
  sec('本机 AI 程序（让 AI 在背后调用你装的程序）');
  hint('把豆包 CLI / Claude Code / 自己写的脚本加进来，AI 就能用「本机 AI」工具让它在背后答一次话。用 {prompt} 标出塞问题的位置；不写 {prompt} 就从标准输入喂。');
  const laList = document.createElement('div');
  laList.id = 'laListBox';
  pane.appendChild(laList);
  paintLocalAgents(laList);

  const addWrap = document.createElement('div');
  addWrap.className = 'field';
  addWrap.innerHTML = '<label>名称</label><input id="laName" type="text" placeholder="豆包 CLI">' +
    '<label>可执行程序（路径或命令名）</label><input id="laCmd" type="text" placeholder="doubao 或 C:\\path\\to\\ai.exe">' +
    '<label>参数（{prompt} = 问题位置；留空从 stdin 读）</label><input id="laArgs" type="text" value="{prompt}">' +
    '<label>工作目录（可选）</label><input id="laWorkDir" type="text">' +
    '<div id="laTestResult" class="hint"></div>';
  pane.appendChild(addWrap);
  const addBtns = document.createElement('div');
  addBtns.className = 'row';
  const btnAdd = document.createElement('button');
  btnAdd.className = 'btn pri sm'; btnAdd.textContent = '添加';
  btnAdd.onclick = () => {
    const name = $('#laName').value.trim(), cmd = $('#laCmd').value.trim();
    if (!name || !cmd) { toast('名称和可执行程序都要填'); return; }
    call('localAiAdd', { name, command: cmd, args: $('#laArgs').value || '{prompt}', workDir: $('#laWorkDir').value.trim() });
    $('#laName').value = ''; $('#laCmd').value = '';
  };
  addBtns.appendChild(btnAdd);
  const btnTestNew = document.createElement('button');
  btnTestNew.className = 'btn sm'; btnTestNew.textContent = '测试上面这个';
  btnTestNew.onclick = () => {
    const cmd = $('#laCmd').value.trim();
    if (!cmd) { toast('先填可执行程序'); return; }
    call('localAiAdd', { name: $('#laName').value.trim() || '临时测试', command: cmd, args: $('#laArgs').value || '{prompt}', workDir: $('#laWorkDir').value.trim() });
    toast('已添加，请在列表里点「测试」');
  };
  addBtns.appendChild(btnTestNew);
  pane.appendChild(addBtns);

  hint('预设：' + (S.aiPresets || []).map(p => p.name + '（' + p.command + ' ' + p.args + '）').join('；'));
  call('localAiList');
  call('archiveList');

  // ---- ③ 归档会话 ----
  sec('归档的对话（整个会话，可在设置里恢复或删除）');
  const archBox = document.createElement('div');
  archBox.id = 'archiveBox';
  pane.appendChild(archBox);
  paintArchives(archBox);
}

function paintAgentScan(box) {
  if (!box) return;
  const list = S.agentConfigs || [];
  if (!list.length) { box.innerHTML = '<div class="hint">没扫到本机 Agent 配置（可能没装，或配置在别处）。</div>'; return; }
  box.innerHTML = '';
  list.forEach(c => {
    const row = document.createElement('div');
    row.className = 'extrow on';
    row.innerHTML = '<div class="extinfo"><b>' + esc(c.name) + '</b><span>' + esc(c.format) + ' · ' + esc(c.model) + ' · Key ' + esc(c.keyTail) + '</span><em>' + esc(c.baseUrl) + (c.hint ? ' · ' + esc(c.hint) : '') + '</em></div>';
    const btn = document.createElement('button');
    btn.className = 'btn pri sm'; btn.textContent = '导入为主模型';
    btn.onclick = () => { if (confirm('把「' + c.name + '」的 API 配置导入并切换为主模型？当前主模型会被替换（旧配置仍在档案里）。')) call('agentConfigImport', { aid: c.id }); };
    row.appendChild(btn);
    box.appendChild(row);
  });
}

function paintLocalAgents(box) {
  if (!box) return;
  const list = S.localAgents || [];
  if (!list.length) { box.innerHTML = '<div class="hint">还没添加本机 AI 程序。</div>'; return; }
  box.innerHTML = '';
  list.forEach(c => {
    const row = document.createElement('div');
    row.className = 'extrow' + (c.enabled ? ' on' : '');
    row.innerHTML = '<div class="extinfo"><b>' + esc(c.name) + '</b><span>' + (c.enabled ? '已启用' : '已停用') + ' · ' + esc(c.command) + ' ' + esc(c.args || '') + '</span><em>' + esc(c.workDir || '') + '</em></div>';
    const test = document.createElement('button');
    test.className = 'btn sm'; test.textContent = '测试';
    test.onclick = () => { call('localAiTest', { aid: c.id }); };
    const tog = document.createElement('button');
    tog.className = 'btn sm'; tog.textContent = c.enabled ? '停用' : '启用';
    tog.onclick = () => call('localAiToggle', { aid: c.id, enabled: !c.enabled });
    const del = document.createElement('button');
    del.className = 'btn danger sm'; del.textContent = '移除';
    del.onclick = () => { if (confirm('移除本机 AI「' + c.name + '」？')) call('localAiRemove', { aid: c.id }); };
    row.appendChild(test); row.appendChild(tog); row.appendChild(del);
    box.appendChild(row);
  });
}

function paintArchives(box) {
  if (!box) return;
  const list = S.archives || [];
  if (!list.length) { box.innerHTML = '<div class="hint">没有归档的对话。在左侧会话列表右键点「归档对话」即可收进来。</div>'; return; }
  box.innerHTML = '';
  list.forEach(c => {
    const row = document.createElement('div');
    row.className = 'extrow';
    row.innerHTML = '<div class="extinfo"><b>' + esc(c.title) + '</b><span>' + esc(c.created || '') + ' · ' + (c.count || 0) + ' 条消息</span></div>';
    const restore = document.createElement('button');
    restore.className = 'btn pri sm'; restore.textContent = '恢复到列表';
    restore.onclick = () => call('archiveConv', { sid: c.sid, archived: false });
    const del = document.createElement('button');
    del.className = 'btn danger sm'; del.textContent = '删除';
    del.onclick = () => { if (confirm('彻底删除归档对话「' + c.title + '」？不可恢复。')) call('deleteConv', { sid: c.sid }); };
    row.appendChild(restore); row.appendChild(del);
    box.appendChild(row);
  });
}

/* ---------------- 混合 Agent ---------------- */
// 一套档案配齐七个槽位：对话 / 图片识别 / 图片生成 / 视频生成 / 音频识别 / 语音生成 / 视频识别。
// 关键不是「六个模型」，而是它们共用同一条会话历史 —— 换的是绑定，不是引擎。
const HYBRID_SLOTS = [
  { k: 'chatModel', n: '对话（主模型 = Router）', hint: '收消息、判定、派活、调工具，也默认负责看图' },
  // Worker 跟着档案走：换了混合 Agent，子任务用的模型也一起换；留空 = 跟随主模型
  { k: 'workerModel', n: 'Worker（子任务干活）', hint: '留空＝跟随主模型' },
  { k: 'visionModel', n: '图片识别', hint: '留空＝用主模型看' },
  { k: 'imageModel', n: '图片生成', hint: '留空＝这个 Agent 不会画图' },
  { k: 'videoModel', n: '视频生成', hint: '留空＝不会生视频（官方默认就没有）' },
  { k: 'audioModel', n: '音频识别', hint: '留空＝不听语音' },
  // 语音生成：填音色 id（DeepSeek：stella 女声 / tide 男声）。留空＝这个 Agent 不出声
  { k: 'ttsModel', n: '语音生成（TTS）', hint: '留空＝不会合成语音；DeepSeek 登录后自动填 stella' },
  { k: 'videoUnderstandModel', n: '视频识别', hint: '留空＝抽帧后用看图模型兜底' },
];

/** 七个「多模态槽位」：卡片上按这七项算 N/7，Worker 单独算；Router 就是主模型。 */
const HYBRID_MEDIA_SLOTS = ['chatModel', 'visionModel', 'imageModel', 'videoModel', 'audioModel', 'ttsModel', 'videoUnderstandModel'];

let hybridEdit = null;   // null＝没在编辑；{}＝新建；否则＝被编辑的那条

function buildHybridPane(pane, s) {
  const h = S.hybrid || {};
  const agents = h.agents || s.hybridAgents || [];
  const activeId = h.active || '';
  const rp = () => openSettings(S.settings, 0);          // 重画当前页（数据都在内核）
  if (!S.hybrid) call('hybridList');

  const addSect = t => {
    const d = document.createElement('div');
    d.className = 'sect';
    d.textContent = t;
    pane.appendChild(d);
  };
  const mkBtn = (t, fn, pri) => {
    const b = document.createElement('button');
    b.type = 'button';
    b.className = 'btn sm' + (pri ? ' pri' : '');
    b.textContent = t;
    b.onclick = fn;
    return b;
  };

  // ---- ① 账号：这是 DeepSleep 自己的网关，不是 DeepSeek 官方 ----
  addSect('① 官方账号（DeepSleep 网关 · 邮箱登录 · 可选，不登录也能用自己的 Key）');
  const acct = document.createElement('div');
  acct.className = 'hcard';
  const row1 = document.createElement('div');
  row1.className = 'hbtns';
  if (h.bound) {
    row1.innerHTML = '<b>' + esc(h.account || '已登录') + '</b><span class="hint">额度按这个账号算，换电脑也一样</span>';
  } else {
    row1.innerHTML = '<b>未登录设备</b><span class="hint">登录后额度按邮箱算，换设备不丢</span>';
  }
  acct.appendChild(row1);

  if (h.bound) {
    const btns = document.createElement('div');
    btns.className = 'hbtns';
    btns.appendChild(mkBtn('刷新额度', () => call('gatewayUsage')));
    btns.appendChild(mkBtn('退出登录', () => call('gatewayLogout')));
    acct.appendChild(btns);

    // 密码：第一次设置时「当前密码」留空；以后改密码必须先填旧的
    const pwdRow = document.createElement('div');
    pwdRow.className = 'hbtns';
    const oldP = document.createElement('input');
    oldP.type = 'password';
    oldP.className = 'hin';
    oldP.placeholder = '当前密码（第一次留空）';
    const newP = document.createElement('input');
    newP.type = 'password';
    newP.className = 'hin';
    newP.placeholder = '新密码（至少 8 位）';
    pwdRow.appendChild(oldP);
    pwdRow.appendChild(newP);
    pwdRow.appendChild(mkBtn('设置密码', () => {
      const v = (newP.value || '').trim();
      if (v.length < 8) return toast('密码至少 8 位。', 'warn');
      call('gatewaySetPassword', { password: v, oldPassword: (oldP.value || '').trim() });
      oldP.value = '';
      newP.value = '';
    }));
    acct.appendChild(pwdRow);

    const pwdHint = document.createElement('div');
    pwdHint.className = 'hquota';
    pwdHint.textContent = '设了密码以后，换电脑直接用邮箱 + 密码登录，不用再等验证码邮件。';
    acct.appendChild(pwdHint);

    // ---- 设置同步 ----
    const syncRow = document.createElement('div');
    syncRow.className = 'hbtns';
    syncRow.appendChild(mkBtn('从云端恢复', () => call('syncPull')));
    syncRow.appendChild(mkBtn('上传到云端', () => call('syncPush')));
    acct.appendChild(syncRow);
    const syncLine = document.createElement('div');
    syncLine.className = 'hquota';
    syncLine.id = 'gwSyncLine';
    syncLine.textContent = S.gatewaySync || '换电脑登录同一个账号，设置（模型、供应商、混合 Agent）自动跟过来。';
    acct.appendChild(syncLine);

    // 密钥同步的前提是「这次会话里输过密码」：同步密钥由密码派生，服务器只存密文
    const keyLine = document.createElement('div');
    keyLine.className = 'hquota';
    keyLine.id = 'gwKeyLine';
    keyLine.textContent = (S.hybrid && S.hybrid.keySync)
      ? 'API Key 在本地和设备间都是加密的：用只有你知道的密码派生密钥加密后才上传，服务器只有密文，解不开。'
      : 'API Key 现在只存在这台电脑上（用 Windows 凭据加密）。想让它跟到别的电脑，请用「密码登录」，或在这里设个密码 —— 加密密钥由密码派生，服务器解不开。';
    acct.appendChild(keyLine);
  } else {
    const row1b = document.createElement('div');
    row1b.className = 'hbtns';
    const email = document.createElement('input');
    email.id = 'gwEmail';
    email.type = 'email';
    email.className = 'hin';
    email.placeholder = '你的邮箱';
    const send = mkBtn('发送验证码', () => {
      const e = (email.value || '').trim();
      if (!e) return toast('先填邮箱。', 'warn');
      send.disabled = true;
      send.textContent = '发送中…';
      call('gatewaySendCode', { email: e });
      setTimeout(() => { send.disabled = false; send.textContent = '重新发送'; }, 20000);
    });
    row1b.appendChild(email);
    row1b.appendChild(send);
    acct.appendChild(row1b);

    const row2 = document.createElement('div');
    row2.className = 'hbtns';
    const code = document.createElement('input');
    code.id = 'gwCode';
    code.className = 'hin';
    code.placeholder = '邮件里的验证码';
    code.maxLength = 8;
    row2.appendChild(code);
    row2.appendChild(mkBtn('验证码登录', () => {
      const e = (document.getElementById('gwEmail') || {}).value || '';
      const c = (code.value || '').trim();
      if (!e.trim()) return toast('先填邮箱。', 'warn');
      if (!c) return toast('先填验证码。', 'warn');
      call('gatewayVerify', { email: e.trim(), code: c });
    }, true));
    acct.appendChild(row2);

    // 设过密码的人走这里，不用每次等邮件
    const row3 = document.createElement('div');
    row3.className = 'hbtns';
    const pwd = document.createElement('input');
    pwd.id = 'gwPwd';
    pwd.type = 'password';
    pwd.className = 'hin';
    pwd.placeholder = '密码（设过密码的用这个）';
    row3.appendChild(pwd);
    row3.appendChild(mkBtn('密码登录', () => {
      const e = (document.getElementById('gwEmail') || {}).value || '';
      const p = (pwd.value || '').trim();
      if (!e.trim()) return toast('先填邮箱。', 'warn');
      if (!p) return toast('先填密码。', 'warn');
      call('gatewayPasswordLogin', { email: e.trim(), password: p });
      pwd.value = '';
    }));
    acct.appendChild(row3);

    const mailHint = document.createElement('div');
    mailHint.className = 'hquota';
    mailHint.textContent = '注意：验证码邮件有可能被归到垃圾邮件，一分钟没收到先去垃圾箱找一眼；验证码 10 分钟内有效。第一次用验证码登录后，可以在设置里设个密码，以后免等邮件。';
    acct.appendChild(mailHint);
  }

  // 额度：主模型和 gemini 各 100 万 token 一天，图片 2 张
  const u = S.gatewayUsage;
  if (u && u.ok && u.usage && u.usage.usage) {
    const g = u.usage.usage, lim = u.usage.limits || {};
    const fmt = n => (n || 0).toLocaleString('zh-CN');
    const line = document.createElement('div');
    line.className = 'hquota';
    line.textContent = '今日已用　主模型 ' + fmt(g.main) + ' / ' + fmt(lim.main || 1000000) +
      '　·　媒体 ' + fmt(g.media) + ' / ' + fmt(lim.media || 1000000) +
      '　·　图片 ' + (g.images || 0) + ' / ' + (lim.images || 2);
    acct.appendChild(line);
  } else if (u && !u.ok) {
    const line = document.createElement('div');
    line.className = 'hquota';
    line.textContent = '额度没取到：' + (u.message || '稍后再试');
    acct.appendChild(line);
  }
  pane.appendChild(acct);

  // ---- ② DeepSeek 官方账号：登录一次，用账号额度，不填 API Key ----
  // 和上面那个「官方账号」不是同一个东西：
  //   ① 是 DeepSleep 自己的网关（邮箱登录，额度按 DeepSleep 账号算）；
  //   ② 是用户自己的 DeepSeek 账号（platform.deepseek.com），登录后直接吃官网余额 / 赠送额度。
  addSect('② DeepSeek 官方账号（浏览器登录 · 免 API Key · 用账号额度）');
  const dst = S.dsAccount || s.dsAccount || {};
  const dsCard = document.createElement('div');
  dsCard.className = 'hcard';

  const dsHead = document.createElement('div');
  dsHead.className = 'hbtns';
  if (dst.signedIn) {
    const money = dst.balance ? ('余额 ' + dst.balance) : '余额未取到';
    const bonus = dst.bonus ? ('　·　赠送 ' + dst.bonus) : '';
    dsHead.innerHTML = '<b>' + esc(dst.name || 'DeepSeek 账号') + '</b>' +
      '<span class="hint">' + esc(money + bonus) + '</span>';
  } else {
    dsHead.innerHTML = '<b>未登录</b><span class="hint">登录一次，推理直接用账号额度，不用去控制台建 Key</span>';
  }
  dsCard.appendChild(dsHead);

  const dsBtns = document.createElement('div');
  dsBtns.className = 'hbtns';
  if (dst.signedIn) {
    dsBtns.appendChild(mkBtn('刷新余额', () => call('dsAccount')));
    dsBtns.appendChild(mkBtn('用作主模型', () => call('dsUseMain'), true));
    dsBtns.appendChild(mkBtn('退出账号', () => call('dsLogout')));
  } else {
    dsBtns.appendChild(mkBtn('登录 DeepSeek 账号', () => call('dsLogin'), true));
  }
  dsCard.appendChild(dsBtns);

  const dsNote = document.createElement('div');
  dsNote.className = 'hquota';
  dsNote.textContent = dst.error
    ? ('！' + dst.error)
    : dst.signedIn
      ? ('推理走 ' + (dst.inference || 'https://api.deepseek.com/anthropic') + '（x-dsh-auth-token 鉴权）' +
         (dst.checkedAt ? '　·　余额读取于 ' + dst.checkedAt : ''))
      : '登录后主模型会自动切到「DeepSeek 账号」（anthropic 协议）；想换回来点「用作主模型」即可，不影响这里的余额显示。';
  dsCard.appendChild(dsNote);
  pane.appendChild(dsCard);
  // 刚打开设置时 S.dsAccount 可能还没到：拉一次，到了由 dsAccount 事件重画
  if (!S.dsAccount) call('dsAccount');

  // ---- ③ 混合 Agent 列表 ----
  addSect('③ 混合 Agent（七个槽位共用同一条会话历史）');
  const slotHtml = (n, v) => '<span class="hslot"><i>' + n + '</i>' + esc(v || '—') + '</span>';

  agents.forEach(a => {
    const c = document.createElement('div');
    c.className = 'hcard' + (a.id === activeId ? ' on' : '');
    c.innerHTML =
      '<div class="hline"><b>' + esc(a.name) + '</b>' +
        (a.builtIn ? '<span class="tag">内置</span>' : '') +
        (a.id === activeId ? '<span class="tag on">使用中</span>' : '') +
        (a.advCount ? '<span class="tag">' + a.advCount + ' 个独立接口</span>' : '') +
        '<span class="hint">' + (a.slots || 0) + '/7 槽位</span></div>' +
      '<div class="hurl">' + esc(a.apiUrl || (a.providerLabel ? '供应商：' + a.providerLabel : '（未填地址）')) + '</div>' +
      '<div class="hslots">' +
        (a.hidden
          ? '<span class="hslot"><i>六个槽位</i>内置 · 由官方调度</span>'
          : slotHtml('对话', a.chatModel) + slotHtml('看图', a.visionModel) + slotHtml('画图', a.imageModel) +
            slotHtml('视频', a.videoModel) + slotHtml('音频', a.audioModel) + slotHtml('看视频', a.videoUnderstandModel) +
            // Worker 配了才显示：没配就是跟随主模型，不必占位置
            (a.workerModel ? slotHtml('Worker', a.workerModel) : '')) +
      '</div>';

    const row = document.createElement('div');
    row.className = 'hbtns';
    if (a.id !== activeId) row.appendChild(mkBtn('使用它', () => call('hybridSelect', { agentId: a.id }), true));
    row.appendChild(mkBtn('测试', () => {
      S.hybridTest = { id: a.id, pending: true };
      rp();
      call('hybridTest', { agentId: a.id, deep: true });
    }));
    if (!a.builtIn) {
      row.appendChild(mkBtn('编辑', () => { hybridEdit = a; rp(); }));
      row.appendChild(mkBtn('删除', () => {
        if (!confirm('删除混合 Agent「' + a.name + '」？')) return;
        if (hybridEdit && hybridEdit.id === a.id) hybridEdit = null;
        call('hybridDelete', { agentId: a.id });
      }));
    }
    c.appendChild(row);

    const t = S.hybridTest && S.hybridTest.id === a.id ? S.hybridTest : null;
    if (t) {
      const box = document.createElement('div');
      box.className = 'htest';
      box.innerHTML = t.pending
        ? '<span class="hint">正在测六个槽位（画图那项要十几秒）…</span>'
        : (t.items || []).map(i =>
            '<div class="hrow"><span class="' + (i.ok ? 'hok' : 'hbad') + '">' + (i.ok ? '✓' : '✕') + '</span> ' +
            esc(i.slot) + '　' + esc(i.model) + '　' + i.ms + 'ms' +
            (i.note && i.note !== '通' ? '　' + esc(i.note) : '') + '</div>').join('');
      c.appendChild(box);
    }
    pane.appendChild(c);
  });

  // ---- ③ 编辑器（新建 / 编辑）----
  if (hybridEdit === null) {
    const add = document.createElement('div');
    add.className = 'hbtns';
    add.appendChild(mkBtn('＋ 新建混合 Agent（用别人家的六个模型）', () => { hybridEdit = {}; rp(); }));
    pane.appendChild(add);
    return;
  }

  const a = hybridEdit.id ? hybridEdit : {};
  const fld = (id, label, val, ph, type) =>
    '<div class="field"><label>' + label + '</label><input id="' + id + '" type="' + (type || 'text') +
    '" value="' + esc(val || '') + '" placeholder="' + esc(ph || '') + '"></div>';

  // 每个槽位都能点「高级选项」单独指向别家：填地址 + Key 就覆盖档案级的，留空就沿用。
  // 有了它，模型配置只在这一个页面里就够了 —— 不用再去「模型 / 图像 / 视频」页各配一遍。
  const advOf = k => (a.adv && a.adv[k]) || {};
  const advOn = k => { const v = advOf(k); return !!(v.url || v.hasKey || v.format); };
  const FORMATS = ['openai', 'anthropic', 'gemini', 'responses'];
  const slotBlock = sl => {
    const v = advOf(sl.k);
    const on = advOn(sl.k);
    const fmtSel = ['chatModel', 'workerModel'].includes(sl.k)
      ? '<select id="hf_' + sl.k + '">' +
          '<option value="">协议：跟档案（' + esc(a.format || 'openai') + '）</option>' +
          FORMATS.map(f => '<option value="' + f + '"' + (v.format === f ? ' selected' : '') + '>' + f + '</option>').join('') +
        '</select>'
      : '';
    return '<div class="field slot-fld">' +
      '<div class="slot-head"><label>' + esc(sl.n) + '</label>' +
        '<button type="button" class="linkbtn' + (on ? ' on' : '') + '" data-adv="' + sl.k + '">高级选项' +
        (on ? '<i>●</i>' : '') + '</button></div>' +
      '<input id="h_' + sl.k + '" type="text" value="' + esc(a[sl.k] || '') + '" placeholder="' + esc(sl.hint) + '">' +
      '<div class="hadv' + (on ? '' : ' hidden') + '" id="adv_' + sl.k + '">' +
        '<input id="ha_' + sl.k + '" type="text" value="' + esc(v.url || '') + '" placeholder="单独接口地址（留空＝用上面的端点）">' +
        '<input id="hk_' + sl.k + '" type="password" value="" placeholder="' +
          (v.hasKey ? '已保存（尾号 ' + esc(v.keyTail) + '），留空不改' : '单独 API Key（留空＝用上面的）') + '">' +
        fmtSel +
        '<div class="hadv-foot"><button type="button" class="btn sm" data-advclear="' + sl.k + '">清空这一项</button>' +
        '<span class="hint">这个模型单独走另一家：地址 + Key 填这里，留空就沿用档案的。</span></div>' +
      '</div></div>';
  };

  const box = document.createElement('div');
  box.className = 'hcard editing';
  // 3.1.0 那套「供应商档案」直接搬进来选：选一家就不用再抄地址和 Key，
  // 供应商那边换了 Key，这里下次请求自动跟上（内核现取档案，不存第二份）。
  const profiles = ((S.settings || {}).apiProfiles || []).filter(p => p && p.url);
  const urlHost = u => { try { return new URL(u).host; } catch { return u; } };
  const provOpt = p => '<option value="' + esc(p.url) + '"' + (a.providerUrl === p.url ? ' selected' : '') + '>' +
    esc(p.label || urlHost(p.url)) +
    (p.model ? '　·　' + esc(p.model) : '') +
    (p.keyTail ? '　Key ' + esc(p.keyTail) : '') + '</option>';
  const provSel = '<select id="hProv">' +
    '<option value=""' + (a.providerUrl ? '' : ' selected') + '>自定义（手填地址和 Key）</option>' +
    profiles.map(provOpt).join('') + '</select>';
  box.innerHTML =
    '<div class="hline"><b>' + (a.id ? '编辑「' + esc(a.name) + '」' : '新建混合 Agent') + '</b></div>' +
    fld('hName', '名称', a.name, '例：某某云') +
    '<div class="field"><label>绑定供应商（用已记住的供应商，免填地址和 Key）</label>' + provSel +
      '<div class="hint" id="hProvHint"></div></div>' +
    fld('hUrl', '端点地址（OpenAI 兼容）', a.apiUrl, 'https://host/v1') +
    fld('hKey', 'API Key', '', a.hasKey ? '已保存（尾号 ' + a.keyTail + '），留空不改' : 'sk-…', 'password') +
    '<div class="field"><label>自定义请求体（JSON 对象，可选）</label>' +
      '<textarea id="hExtra" rows="3" placeholder=\'{"top_k": 40}\' ' +
        'style="font-family:ui-monospace,Consolas,monospace;font-size:12px">' + esc(a.extraBody || '') + '</textarea>' +
      '<div class="hint">合并进这个档案的对话请求（同名覆盖）。留空 = 不改；填了就优先于设置里那份全局的。</div></div>' +
    '<div class="hint" style="margin:12px 0 2px">模型槽位 —— 想让某个模型单独走别家，就点它右边的「高级选项」。' +
      'Worker 也在这里配：填了就跟着这个档案走，换档案就一起换。Router 就是主模型（对话槽），不单列。</div>' +
    HYBRID_SLOTS.map(slotBlock).join('');

  // 展开 / 收起高级选项、清空某一项（清空要等「保存」才生效）
  const cleared = {};

  // 选了供应商：端点与 Key 由那家档案提供，输入框禁掉，避免让人以为还要填
  // 注意：这一步在 box 还没插进文档时就会跑，查元素必须用 box.querySelector，不能用 document
  const provEl = box.querySelector('#hProv');
  const syncProv = () => {
    const url = provEl ? provEl.value : '';
    const p = profiles.find(x => x.url === url) || null;
    ['hUrl', 'hKey'].forEach(id => {
      const el = box.querySelector('#' + id);
      if (!el) return;
      el.disabled = !!p;
      const f = el.closest('.field');
      if (f) f.classList.toggle('dim', !!p);
    });
    const hint = box.querySelector('#hProvHint');
    if (!hint) return;
    hint.textContent = p
      ? '已绑定「' + (p.label || urlHost(p.url)) + '」：请求用这家的地址和 Key' +
        (p.keyTail ? '（尾号 ' + p.keyTail + '）' : '') + '。要换 Key 去「模型」页改，这里自动跟着变。'
      : (profiles.length
          ? '从上面选一家就不用再填地址和 Key；选「自定义」才用下面这两栏。'
          : '还没有供应商档案 —— 先在「模型」页把某家配好并保存一次，这里就会出现它。');
  };
  if (provEl) { provEl.onchange = syncProv; syncProv(); }

  // 把当前填的内容存进 hybridEdit：换页/重开设置回来时还是这些
  const keepDraft = () => {
    const g = id => { const el = document.getElementById(id); return el ? el.value.trim() : ''; };
    const o = {
      id: a.id || '', name: g('hName'), apiUrl: g('hUrl'), extraBody: g('hExtra'),
      providerUrl: g('hProv'), adv: {},
    };
    HYBRID_SLOTS.forEach(sl => {
      o[sl.k] = g('h_' + sl.k);
      o.adv[sl.k] = { url: g('ha_' + sl.k), format: g('hf_' + sl.k), key: g('hk_' + sl.k) };
    });
    hybridEdit = o;
  };

  box.onclick = e => {
    const t = e.target.closest('[data-adv]');
    if (t) {
      const p = document.getElementById('adv_' + t.dataset.adv);
      if (p) p.classList.toggle('hidden');
      return;
    }
    const c = e.target.closest('[data-advclear]');
    if (c) {
      const k = c.dataset.advclear;
      ['ha_', 'hk_'].forEach(pfx => { const el = document.getElementById(pfx + k); if (el) el.value = ''; });
      const f = document.getElementById('hf_' + k);
      if (f) f.value = '';
      cleared[k] = true;
      toast('已清空这一项的独立接口，点「保存」生效。');
    }
  };

  const row = document.createElement('div');
  row.className = 'hbtns';
  row.appendChild(mkBtn('保存', () => {
    const g = id => { const el = document.getElementById(id); return el ? el.value.trim() : ''; };
    const agent = {
      id: a.id || '', name: g('hName'), apiUrl: g('hUrl'), apiKey: g('hKey'), apiFormat: 'openai',
      extraBody: g('hExtra'), providerUrl: g('hProv'),
    };
    HYBRID_SLOTS.forEach(sl => { agent[sl.k] = g('h_' + sl.k); });
    // 槽位高级选项：只提交填了东西的；显式点过「清空」的也提交，后端才知道要删
    agent.adv = {};
    HYBRID_SLOTS.forEach(sl => {
      const o = { url: g('ha_' + sl.k), format: g('hf_' + sl.k) };
      const k = g('hk_' + sl.k);
      if (k) o.key = k;
      if (cleared[sl.k]) o.clear = true;
      if (o.url || o.key || o.format || o.clear) agent.adv[sl.k] = o;
    });
    if (!agent.name) return toast('给它起个名字。', 'warn');
    if (!agent.providerUrl && !agent.apiUrl) return toast('端点地址不能空 —— 或者选一个已绑定的供应商。', 'warn');
    if (!agent.chatModel) return toast('主模型不能空 —— 其他槽位可以留白。', 'warn');
    hybridEdit = null;
    call('hybridSave', { agent });
  }, true));
  row.appendChild(mkBtn('取消', () => { hybridEdit = null; rp(); }));
  box.appendChild(row);
  pane.appendChild(box);
}

function saveSettings() {
  // 配了外部 Key 就必须有模型名：换平台时模型名会被清空，防止把上一家的模型 ID 带过去。
  // 返回 false 会让弹窗不关闭，用户能接着改（只用 Ollama 的话 apiKey 为空，不受影响）。
  if (val('apiKey') && !val('apiModel')) {
    toast('还没选模型 —— 点「③ 联网获取模型列表」挑一个，或手动填模型名。', 'error');
    return false;
  }
  // Worker 的独立模型绑定（没选「单独指定」就只传 useMain）；Router 用主模型，不单列
  const bindOf = kind => {
    const el = id => document.getElementById(kind + id);
    const o = { useMain: !(el('UseMain') && el('UseMain').value === '0') };
    if (el('ApiUrl')) o.apiUrl = el('ApiUrl').value.trim();
    if (el('ApiModel')) o.apiModel = el('ApiModel').value.trim();
    if (el('ApiFormat')) o.apiFormat = el('ApiFormat').value;
    // Key 留空 = 不改（不把已存的 Key 抹掉）
    if (el('ApiKey') && el('ApiKey').value.trim()) o.apiKey = el('ApiKey').value.trim();
    return o;
  };
  call('settingsSave', {
    language: val('setLanguage'),
    worker: bindOf('worker'),
    blenderPath: val('blenderPath'),
    githubClientId: val('githubClientId'),
    routerAuto: !!(document.getElementById('routerAuto') && document.getElementById('routerAuto').checked),
    watchdogMinutes: parseInt((document.getElementById('setWatchdog') || {}).value, 10) || 0,
    apiUrl: val('apiUrl'), apiModel: val('apiModel'), apiKey: val('apiKey'),
    apiFormat: val('apiFormat'), useFreeKey: chk('useFreeKey'),
    extraBody: val('extraBody'),
    ollamaModel: val('ollamaModel'), ollamaModelStrong: val('ollamaModelStrong'), ollamaUrl: val('ollamaUrl'),
    useOllama: chk('useOllama'),
    imageApiUrl: val('imageApiUrl'), imageApiKey: val('imageApiKey'), imageModel: val('imageModel'),
    visionApiUrl: val('visionApiUrl'), visionApiKey: val('visionApiKey'), visionModel: val('visionModel'),
    videoApiUrl: val('videoApiUrl'), videoPollUrl: val('videoPollUrl'),
    videoApiKey: val('videoApiKey'), videoModel: val('videoModel'),
    multimodalMain: chk('multimodalMain'),
    updateUrl: val('updateUrl'), autoCheckUpdate: chk('autoCheckUpdate'), updateSource: val('updateSource'),
    petEnabled: chk('petEnabled'),
    // 语音：音色 / 接口 / 两个开关（登录 DeepSeek 后地址和 Key 由内核自动填好；
    // 用别家兼容接口时把地址和 Key 填在这里，留空＝不改已存的那把）
    ttsModel: val('ttsModel'), ttsApiUrl: val('ttsApiUrl'), ttsApiKey: val('ttsApiKey'),
    asrApiUrl: val('asrApiUrl'), asrApiKey: val('asrApiKey'),
    voiceAuto: chk('voiceAuto'), voiceMuted: chk('voiceMuted'),
    mode: val('setMode'), fast: chk('setFast'), search: chk('setSearch'),
    agentMd: val('setAgentMd'),
  }).then(() => toast('设置已保存。'));
}
/* ---------------- 权限确认 ---------------- */
let activeAsk = null;
function showAsk(m) {
  activeAsk = m.askId;
  const body = openModal('ask:' + m.askId, m.title || '确认', [
    { t: m.no || '拒绝', fn: () => call('answer', { askId: m.askId, yes: false, remember: false }) },
    { t: m.yes || '允许', primary: true, fn: () => call('answer', { askId: m.askId, yes: true, remember: chk('askRemember') }) },
  ]);
  const d = document.createElement('div');
  d.style.cssText = 'font-size:12.5px;line-height:1.6;white-space:pre-wrap;margin:6px 0;max-height:320px;overflow:auto';
  d.textContent = m.detail || '';
  body.appendChild(d);
  if (m.check) body.appendChild(ck(m.check, 'askRemember', false));
}
function closeAsk(id) {
  if (modalName === 'ask:' + id) { activeAsk = null; closeModal(); }
}

/* ---------------- 升级 ---------------- */
let updateActive = false;     // 这次会话里确实在跑升级（自动弹进度窗的前提）
let updateDismissed = false;  // 用户已经把进度窗关掉了：别再被进度事件顶回来
let updatePct = null;         // 最后一次进度（关掉再打开时接着显示）
let updateMsg = '';
function showUpdatePill(u) {
  if (!u) { $('#btnUpdate').classList.add('hidden'); return; }   // 更新线路被切换：旧提醒作废
  $('#btnUpdate').classList.remove('hidden');
  // display = 版本号 + 内部构建（3.2.3 · nebula.4）：只改构建号推送时，用户能看出确实换了包
  $('#updateText').textContent = updateActive ? '升级中…' : '有新版 v' + (u.display || u.version);
}
function onUpdateClick() {
  if (updateActive) { updateDismissed = false; openUpdateProgress(); return; }
  const u = S.update;
  if (!u) { call('checkUpdate'); return; }
  const body = openModal('updateinfo', '发现新版本 v' + (u.display || u.version), [
    { t: '稍后' },
    // 返回 false：进度窗由 startUpdate 自己开，别让弹窗骨架再关一次
    { t: '立即升级', primary: true, fn: () => { startUpdate(); return false; } },
  ]);
  const d = document.createElement('div');
  d.style.cssText = 'font-size:12.5px;line-height:1.6;white-space:pre-wrap;margin:6px 0 14px';
  d.textContent = '当前版本：v' + (u.currentDisplay || u.current) + '\n\n更新内容：\n' + (u.notes || '（无更新说明）') +
    (IS_ANDROID
      ? '\n\n升级会从服务器下载完整安装包（APK），下完弹出系统安装界面，点「更新」即可。用户数据（API Key、对话历史、记忆）不受影响。\n\n'
      : '\n\n升级会下载安装包，退出后静默覆盖安装并自动重启。用户数据（API Key、对话历史、记忆、自训练模型）不受影响。\n\n') +
    (u.route || '');
  body.appendChild(d);
}
function setModalFoot(buttons) {
  const foot = $('#modalRoot').querySelector('.foot');
  if (!foot) return;
  foot.innerHTML = '';
  for (const b of buttons) {
    const btn = document.createElement('button');
    btn.className = 'btn' + (b.primary ? ' primary' : '') + (b.danger ? ' danger' : '');
    btn.textContent = b.t;
    btn.onclick = () => { if (!b.fn || b.fn() !== false) closeModal(); };
    foot.appendChild(btn);
  }
}
function openUpdateProgress(buttons) {
  const body = openModal('update', '正在升级', buttons || [
    { t: '后台继续', fn: () => toast('升级在后台接着下，点左下角「升级中」随时能看进度。') },
    { t: '取消升级', danger: true, fn: () => call('cancelUpdate') },
  ]);
  body.innerHTML = '<div id="upText" style="font-size:12.5px;margin:8px 0"></div>' +
    '<div class="bar"><i id="upBar"></i></div>';
  paintUpdate();
  return body;
}
function paintUpdate() {
  const t = $('#upText'), b = $('#upBar');
  if (t) t.textContent = updateMsg ? updateMsg + (updatePct == null ? '' : '\n进度 ' + Math.round(updatePct) + '%') : '正在准备下载…';
  if (b && updatePct != null) b.style.width = Math.max(0, Math.min(100, updatePct)) + '%';
}
function startUpdate() {
  updateActive = true; updateDismissed = false;
  updatePct = null; updateMsg = '';
  openUpdateProgress();
  call('runUpdate');
}
function updateProgress(p, text, done) {
  const hidden = updateDismissed, wasActive = updateActive;
  if (done) { updateActive = false; updateDismissed = false; }
  // 关掉过就保持关着，只把进度写到左下角小按钮上
  if (!hidden && wasActive) {
    if (modalName !== 'update') openUpdateProgress(done ? [{ t: '关闭' }] : null);
    else if (done) setModalFoot([{ t: '关闭' }]);
  }
  if (text) updateMsg = text;
  if (p != null) updatePct = p;
  if (done) updatePct = null;
  paintUpdate();
  if (!done) {
    $('#btnUpdate').classList.remove('hidden');
    $('#updateText').textContent = p == null ? '升级中…' : '升级中 ' + Math.round(p) + '%';
  } else {
    if (S.update) showUpdatePill(S.update); else $('#btnUpdate').classList.add('hidden');
    if (hidden) toast(text || '升级已结束。');
  }
}
function restarting() {
  if (IS_ANDROID) { toast('已交给系统安装器，按提示完成更新。'); return; }   // 安卓不自己退，系统装完再打开
  toast('升级程序已启动，deepsleep 即将退出并自动重启…');
  // 升级脚本要等 deepsleep.exe 退出才会继续安装，所以这里必须真的退（光弹提示会卡死）
  setTimeout(() => host({ cmd: 'quitApp' }), 900);
}

/* ---------------- 交互接线 ---------------- */
function autosize() {
  const t = $('#input');
  t.style.height = 'auto';
  t.style.height = Math.min(t.scrollHeight, 170) + 'px';
}
function setInput(text) {
  const t = $('#input');
  t.value = text;
  autosize();
  t.focus();
}
/* 排队条：输入框上方一条一条列出「还没发出去的话」，每条可复制 / 删除。
   AI 忙时按回车进来的消息、点罗盘发出的引导，都先在这儿排队；
   轮到它时这条会从条上消失、作为你的消息出现在对话区里。 */
function paintQueue() {
  const b = $('#queueBar');
  if (!b) return;
  const q = S.queue || { items: [] };
  const items = q.items || [];
  if (!b.dataset.wired) {
    b.dataset.wired = '1';
    b.addEventListener('click', e => {
      const btn = e.target.closest('.q-act');
      if (!btn) return;
      const sid = (S.conv || {}).sid || 0;
      if (btn.dataset.act === 'clear') { call('clearQueue', { sid }); return; }
      const row = btn.closest('.q-item');
      if (!row) return;
      if (btn.dataset.act === 'copy') {
        try { navigator.clipboard.writeText(row.querySelector('.q-text').textContent); toast('已复制这条'); }
        catch (err) { toast('复制失败，手动选中吧'); }
        return;
      }
      // 删除：先本地抹掉再报内核，别等事件回来才消失（手感）
      // 条目号走 qid：信封里的 id 是请求序号，用 id 传会被顶掉（call() 最后才写 id/cmd）。
      const id = +row.dataset.id, kind = row.dataset.kind;
      row.remove();
      if (!b.querySelector('.q-item')) b.classList.add('hidden');
      call('queueRemove', { sid, kind, qid: id });
    });
  }
  b.classList.toggle('hidden', items.length === 0);
  b.innerHTML = items.map(it => {
    const guide = it.kind === 'guide';
    const one = String(it.text || '').replace(/\s+/g, ' ').trim();
    return '<div class="q-item" data-id="' + it.id + '" data-kind="' + (guide ? 'guide' : 'queue') + '">' +
      '<span class="q-ico" data-tt="' + (guide ? '引导：不打断当前任务，下一轮开头并入' : '排队：当前这轮结束后自动发出') + '">' +
      '<svg class="ico" viewBox="0 0 24 24" aria-hidden="true">' +
      '<path d="M4 13.4h3.7l1.3 2h6l1.3-2H20"/>' +
      '<path d="M4 13.4 6.3 6.4a1.6 1.6 0 0 1 1.5-1.1h8.4a1.6 1.6 0 0 1 1.5 1.1l2.3 7v3.6a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2z"/>' +
      '</svg></span>' +
      '<span class="q-text" title="' + esc(it.text || '') + '">' + esc(one) + '</span>' +
      '<button class="q-act" data-act="copy" data-tt="复制这条">复制</button>' +
      '<button class="q-act del" data-act="del" data-tt="从队列里删掉">删除</button>' +
      '</div>';
  }).join('') + (items.length > 1 ? '<button class="q-clear q-act" data-act="clear">全部清空</button>' : '');
}

function doSend() {
  const t = $('#input');
  const text = t.value.trim();
  const st = S.state;
  if (st === 'idle' && !text) return;
  const target = petMode ? 'pet' : 'main';
  if (st === 'running') {
    // 工作中发消息 = 进排队队列（内核 SendAsync 处理）；清空输入框
    if (text) { t.value = ''; autosize(); }
    call('send', { kind: kind(), text, target });
    return;
  }
  t.value = ''; autosize();
  call('send', { kind: kind(), text, target });
}

/* 安全绑定：元素可能不存在。
    网页版（web/core/index.html）没有桌面版顶栏的「 模型」和「 超级连接」两个按钮。
   以前 wire() 里直接写 $('#btnModel').onclick = …，网页版上 $() 返回 null，
   赋 onclick 立刻抛 TypeError，于是 wire() 从这一行就中断了 —— 后面的
   『#btnSend 发送按钮』和『#input 回车发送』绑定全都没执行，表现就是
   「网页版能连上内核、界面也在，但一条消息都发不出去」。
   所以凡是可选控件一律走这个函数：缺了就安静跳过，绝不让一处缺失带崩整个初始化。 */
function bind(id, ev, fn) {
  const el = document.getElementById(id);
  if (el) el[ev] = fn;
  return el;
}

function wire() {
  bind('seg', 'onclick', e => { const b = e.target.closest('button'); if (b) call('tab', { tab: +b.dataset.tab }); });
  bind('btnSettings', 'onclick', () => openSettings());
  // 顶栏账号入口：没登录 → 登录弹窗；已登录 → 直接跳到设置里的账号区
  bind('btnLogin', 'onclick', () => {
    if ((S.hybrid || {}).bound) openSettings(S.settings, 0);
    else openLogin();
  });
  // 顶栏语言开关：先本地切（立刻看到效果），再存进 config（下次启动还是这个语言）。
  // 存储走 settingsSave 只传 language，内核其余字段都有兜底，不会被清空。
  bind('btnLang', 'onclick', () => {
    const cur = (window.DS_I18N && DS_I18N.lang === 'en') ? 'en' : 'zh';
    const next = cur === 'en' ? 'zh' : 'en';
    if (window.DS_I18N) window.DS_I18N.setLang(next);
    repaintAfterLang();
    call('settingsSave', { language: next });
  });
  bind('btnModel', 'onclick', e => {
    e.stopPropagation();
    // 面板里是完整的模型列表（带搜索），比原来那个弹窗更轻，也不打断会话
    if (togglePop('modelPanel')) { paintModelPanel(); maybeRefreshModels(); }
  });
  bind('btnLink', 'onclick', () => openSuperLink());
  bind('btnTraces', 'onclick', () => openTraces());
  wireRd();
  // 空会话输入框上方的模式选择：点一下把当前会话切成普通对话 / 多模态设计（内核 setConvMode 回推 conv 事件）
  const cmTop = $('#convModeTop');
  if (cmTop) cmTop.addEventListener('click', ev => {
    const b = ev.target.closest('button[data-cmode]');
    if (!b || !S.conv) return;
    const mode = b.dataset.cmode;
    if ((S.conv.mode || 'normal') === mode) return;
    call('setConvMode', { sid: S.conv.sid, mode });
  });
  bind('btnNew', 'onclick', ev => {
    ev.stopPropagation();
    const m = $('#newMenu');
    if (m) m.classList.toggle('hidden');
  });
  const nm = $('#newMenu');
  if (nm) nm.addEventListener('click', ev => {
    const b = ev.target.closest('button[data-mode]');
    if (!b) return;
    nm.classList.add('hidden');
    call('newConv', { kind: kind(), mode: b.dataset.mode });
  });
  document.addEventListener('click', ev => {
    if (!ev.target.closest('#newMenu') && !ev.target.closest('#btnNew'))
      $('#newMenu')?.classList.add('hidden');
  });
  bind('btnDesign', 'onclick', () => {
    const p = $('#designPanel');
    if (!p) return;
    if (p.classList.contains('hidden')) openDesignPanel();
    else p.classList.add('hidden');
  });

  // 多模态输入：粘贴或拖入图片 → 交给内核落盘并挂进当前对话（设计模式里当参考图用）
  const upImage = file => {
    if (!file || !String(file.type || '').startsWith('image/')) return;
    const r = new FileReader();
    r.onload = () => call('uploadImage', { name: file.name || 'paste.png', data: r.result, kind: kind() });
    r.readAsDataURL(file);
  };
  const ta0 = $('#input');
  if (ta0) ta0.addEventListener('paste', e => {
    const items = (e.clipboardData && e.clipboardData.items) || [];
    for (const it of items) {
      if (it.kind === 'file' && String(it.type).startsWith('image/')) {
        upImage(it.getAsFile());
        e.preventDefault();
      }
    }
  });
  const chat = $('#chat');
  if (chat) {
    chat.addEventListener('dragover', e => {
      if (e.dataTransfer && Array.from(e.dataTransfer.types || []).includes('Files')) {
        e.preventDefault();
        chat.classList.add('dropping');
      }
    });
    chat.addEventListener('dragleave', e => {
      if (!chat.contains(e.relatedTarget)) chat.classList.remove('dropping');
    });
    chat.addEventListener('drop', e => {
      chat.classList.remove('dropping');
      const files = e.dataTransfer && e.dataTransfer.files;
      if (!files || !files.length) return;
      e.preventDefault();
      for (const f of files) upImage(f);
    });
  }
  bind('btnMemory', 'onclick', () => openMemory());
  bind('btnSkills', 'onclick', () => openSkills());
  bind('btnAttach', 'onclick', () => call('pickFile', { kind: kind() }));
  bind('btnTpl', 'onclick', e => {
    e.stopPropagation();
    if (togglePop('skillPanel')) { paintSkillPanel(); call('skills'); }
  });
  bind('btnClusterTpl', 'onclick', e => {
    menuAt(e.clientX, e.clientY - 10, S.clusterTemplates.map((t, i) => ({
      text: t.name + '（' + t.members.length + '人）',
      fn: () => call('clusterTemplate', { index: i }),
    })));
  });
  bind('mode', 'onchange', e => call('setMode', { mode: e.target.value }));
  bind('tgFast', 'onchange', e => call('setFast', { on: e.target.checked }));
  const reasonSeg = $('#reasonSeg');
  if (reasonSeg) reasonSeg.addEventListener('click', e => {
    const b = e.target.closest('button[data-level]');
    if (!b) return;
    call('setReasoning', { level: b.dataset.level });
  });
  bind('tgLocal', 'onchange', e => call('setLocal', { on: e.target.checked }));
  bind('tgSearch', 'onchange', e => call('setSearch', { on: e.target.checked }));
  bind('btnSend', 'onclick', () => doSend());
  // ---- 三个展开面板内部的交互 ----
  const ctxEl = document.getElementById('ctxPanel');
  if (ctxEl) ctxEl.addEventListener('click', e => {
    const chip = e.target.closest('.preset');
    if (chip) { call('setCtxWindow', { window: Number(chip.dataset.w) || 0 }); return; }
    if (e.target.id === 'ctxApply') {
      const inp = document.getElementById('ctxCustom');
      const v = Number((inp && inp.value) || 0);
      call('setCtxWindow', { window: v > 0 ? Math.round(v) : 0 });
      if (inp) inp.value = '';
    }
  });

  const skEl = document.getElementById('skillPanel');
  if (skEl) skEl.addEventListener('click', e => {
    const pr = e.target.closest('[data-prompt]');
    if (pr) {
      const p = (S.prompts || [])[Number(pr.dataset.prompt)];
      if (p) { setInput(p.prompt); closePops(null); const i = $('#input'); if (i) i.focus(); }
      return;
    }
    const head = e.target.closest('.sk-head');
    if (head) {
      const row = head.closest('.sk-row');
      if (row && row.dataset.i != null) row.classList.toggle('open');
    }
  });

  const mdEl = document.getElementById('modelPanel');
  if (mdEl) {
    mdEl.addEventListener('click', e => {
      const row = e.target.closest('.mrow');
      if (!row) return;
      // 混合 Agent 行：整档案切换（内核会回推 settings / hybrid，重绘由那边驱动）
      if (row.dataset.agent) {
        call('hybridSelect', { agentId: row.dataset.agent });
        closePops(null);
        return;
      }
      if (!row.dataset.id) return;
      call('apiSetModel', { model: row.dataset.id });
      if (S.settings) S.settings.apiModel = row.dataset.id;
      renderModelLabel();
      closePops(null);
      requestCtx();                     // 换模型后窗口可能变了，重算用量环
      toast('已切换到 ' + row.dataset.id);
    });
    const ms = document.getElementById('modelSearch');
    if (ms) ms.addEventListener('input', paintModelPanel);
  }

  document.querySelectorAll('[data-close]').forEach(b => {
    b.addEventListener('click', () => {
      const el = document.getElementById(b.dataset.close);
      if (el) el.classList.add('hidden');
    });
  });
  // 点面板外面 / 点消息区 → 全部收起（点面板内部不关）
  document.addEventListener('click', e => {
    if (e.target.closest('.popover')) return;
    if (e.target.closest('#ctxRing') || e.target.closest('#btnModel') || e.target.closest('#btnTpl')) return;
    closePops(null);
  });

  bind('btnPlus', 'onclick', e => {
    e.stopPropagation();
    const m = $('#plusMenu');
    if (m) m.classList.toggle('hidden');
  });
  bind('ctxRing', 'onclick', e => {
    e.stopPropagation();
    // 环本身只有 22px，看不清；点开成面板看明细，顺便能改上下文上限
    if (togglePop('ctxPanel')) { paintCtxPanel(); call('ctxUsage'); }
  });
  document.addEventListener('click', e => {
    const m = $('#plusMenu');
    if (!m || m.classList.contains('hidden')) return;
    if (!e.target.closest('#plusMenu') && !e.target.closest('#btnPlus')) m.classList.add('hidden');
  });
  // 菜单里的操作点完就收起，别挡着输入框
  ['btnAttach', 'btnTpl', 'btnRegen', 'btnClear'].forEach(id => {
    const el = document.getElementById(id);
    if (el) el.addEventListener('click', () => { const m = $('#plusMenu'); if (m) m.classList.add('hidden'); });
  });
  bind('btnRegen', 'onclick', () => call('regenerate', { kind: kind() }));
  bind('btnClear', 'onclick', () => confirmBox('清空当前对话？',
    '清空后当前对话的消息与上下文都会被删掉，其他对话不受影响。', () => call('clear', { kind: kind() }), '清空'));
  bind('btnBottom', 'onclick', () => scrollBottom(true));
  bind('todoHead', 'onclick', () => {
    todoCollapsed = !todoCollapsed;
    const p = $('#todoPanel');
    if (p) p.classList.toggle('collapsed', todoCollapsed);
  });
  const msgs = document.getElementById('msgs');
  if (msgs) msgs.addEventListener('scroll', () => {
    if (selfScroll) { selfScroll = false; paintBottomBtn(); return; }
    stickBottom = nearBottom(40);        // 自己滑回底部附近才恢复自动跟随
    paintBottomBtn();
  });
  bind('convSearch', 'oninput', e => call('searchConv', { kind: kind(), q: e.target.value }));
  bind('btnUpdate', 'onclick', () => onUpdateClick());
  bind('input', 'oninput', autosize);
  bind('input', 'onkeydown', e => {
    if (e.isComposing || e.keyCode === 229) return;   // 输入法组词中，回车/Esc 交给输入法
    if (e.key === 'Escape') { e.preventDefault(); call('stop', { kind: kind() }); return; }
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      // 运行中回车 = 排队（内核 SendAsync 会入队，本轮结束后依次发），不再直接丢弃
      doSend();
    }
  });
  document.addEventListener('click', e => {
    const a = e.target.closest('a');
    if (a) { e.preventDefault(); call('openUrl', { url: a.href }); return; }
    const c = e.target.closest('[data-copy]');
    if (c) {
      const code = c.parentElement.querySelector('code');
      if (code) navigator.clipboard.writeText(code.textContent);
      c.textContent = '已复制';
      setTimeout(() => { c.textContent = '复制'; }, 1200);
    }
  });
}

/* ================= 视频工作流（节点画布） =================
   设计模式下的另一套创作方式：摆节点 → 连线 → 运行 → 导出成片。
   节点坐标是世界坐标，缩放/平移只改 #wfWorld 的 transform；
   连线位置按固定几何算（卡片宽、端口高度、端口间距），不依赖 DOM，
   所以缩放、重建、拖动过程中线都跟得住。

   UI 参考剪辑台：节点是「缩略图卡片」，标题在卡片上方；
   选中节点时头顶浮出一条操作带，底部是常驻的创作面板。 */

const WF_ICONS = {
  text: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M5 6h14M5 12h9M5 18h12"/></svg>',
  image: '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="3" y="5" width="18" height="14" rx="2"/><circle cx="9" cy="10" r="1.5"/><path d="M4 17l5-4 4 3 3-2 4 3"/></svg>',
  video: '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="3" y="6" width="12" height="12" rx="2"/><path d="M15 10l6-3v10l-6-3z"/></svg>',
  clip: '<svg viewBox="0 0 24 24" aria-hidden="true"><rect x="3" y="5" width="18" height="14" rx="2"/><path d="M7 5v14M17 5v14M3 9h4M3 15h4M17 9h4M17 15h4"/></svg>',
  code: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M9 7l-5 5 5 5M15 7l5 5-5 5"/></svg>',
  output: '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M12 4v10m0 0l-4-4m4 4l4-4M4 18h16"/></svg>',
};

const WF_TYPES = {
  text:   { n: '脚本', color: '#007AFF', ins: [], outs: ['text'], ph: '写一句脚本 / 提示词：画面里有什么、镜头怎么走…' },
  image:  { n: '图片', color: '#34C759', ins: [], outs: ['image'], ph: '图片节点接本地图片或本对话的设计稿' },
  video:  { n: '视频', color: '#FF9500', ins: ['text', 'first'], outs: ['video'], ph: '这段镜头怎么拍：主体、运动、光线、风格…' },
  clip:   { n: '素材', color: '#0A84FF', ins: [], outs: ['video'], ph: '选本地视频 / 图片，按连线顺序剪进成片' },
  code:   { n: '代码', color: '#5856D6', ins: ['text'], outs: ['video'], ph: '写一段 Python 画帧（dsanim），本地渲染成片段，不花额度' },
  output: { n: '成片', color: '#AF52DE', ins: ['video'], outs: [], ph: '把镜头和素材接进成片节点，点右上角「导出成片」时按顺序合成' },
};
const WF_IN_LABEL = { text: '提示词', first: '首帧', video: '视频' };

/* 代码动画的示例脚本：import 内置 dsanim 就能画，跑起来不花额度 */
const WF_CODE_TPL = [
  'import dsanim',
  '',
  'def draw(cv, t, i):',
  '    cv.gradient(0, 0, 0, cv.h, (12, 16, 28), (48, 24, 72))',
  '    r = 40 + 30 * dsanim.ease(t / 2)',
  '    cv.circle(cv.w / 2, cv.h / 2, r, (120, 210, 255), fill=False, width=4)',
  '    cv.text_center(cv.w / 2, 56, dsanim.Env().text or "DEEPSLEEP", (255, 255, 255), scale=3)',
  '',
  'dsanim.run(draw)',
].join('\n');const WF_NW = 220;        // 卡片宽（与 .wf-node 一致）
const WF_PORT_TOP = 70;   // 第一个端口离节点顶部（标题 22 + 卡片内 48）
const WF_PORT_GAP = 26;

const WF = {
  open: false, sid: null, doc: null, list: [], sel: null, selEdge: '',
  view: { x: 80, y: 70, z: 1 }, running: false,
  node: {}, outputs: [], dir: '', cm: 'text',
  /* 画布默认是预览态：只显示结构、首帧和提示词，不加载视频；
     导出只做剪辑合成（不调视频接口），rendered=true 后画布切到成片。 */
  rendered: false, exporting: false, shown: {},
  drag: null, link: null, pan: null, pendingImg: null,
  hist: [], space: false, saveTimer: 0,
};

const wfNewId = () => 'wf_' + Date.now().toString(36) + Math.random().toString(36).slice(2, 6);
const wfNodeOf = id => (WF.doc ? WF.doc.nodes.find(n => n.id === id) : null);
const wfNodeEl = id => document.querySelector('#wfNodes .wf-node[data-id="' + id + '"]');

function wfOpen() {
  const el = $('#wfLayer');
  if (!el || !S.conv) return;
  const sid = S.conv.sid;
  el.classList.remove('hidden');
  WF.open = true;
  if (WF.sid !== sid || !WF.doc) {
    WF.sid = sid;
    WF.doc = { id: wfNewId(), sid, name: '未命名工作流', nodes: [], edges: [] };
    WF.sel = null; WF.node = {}; WF.outputs = []; WF.hist = [];
    WF.rendered = false; WF.exporting = false; WF.shown = {};
    WF.autoOpened = false;
    const nm = $('#wfName'); if (nm) nm.value = WF.doc.name;
  }
  wfCmSet(WF.cm);
  call('workflowList', { sid });
  wfRenderAll();
}

function wfClose() {
  clearTimeout(WF.saveTimer);
  if (WF.doc && (WF.doc.nodes || []).length) wfSave(true);
  $('#wfLayer')?.classList.add('hidden');
  WF.open = false;
  WF.link = null; WF.drag = null; WF.pan = null; WF.selEdge = '';
}

function wfStat(text, cls) {
  const el = $('#wfStat');
  if (!el) return;
  el.textContent = text || '';
  el.className = 'wf-stat' + (cls ? ' ' + cls : '');
}

/* ---------- 视图 ---------- */
function wfApplyView() {
  const w = $('#wfWorld');
  if (w) w.style.transform = 'translate(' + WF.view.x + 'px,' + WF.view.y + 'px) scale(' + WF.view.z + ')';
  const v = $('#wfZoomVal');
  if (v) v.textContent = Math.round(WF.view.z * 100) + '%';
  wfPlaceActions();
}

function wfZoomAt(cx, cy, k) {
  const cv = $('#wfCanvas');
  if (!cv) return;
  const r = cv.getBoundingClientRect();
  const z0 = WF.view.z, z1 = Math.max(0.2, Math.min(2.2, z0 * k));
  const px = cx - r.left, py = cy - r.top;
  WF.view.x = px - (px - WF.view.x) * (z1 / z0);
  WF.view.y = py - (py - WF.view.y) * (z1 / z0);
  WF.view.z = z1;
  wfApplyView();
}

/* 缩放到看得见全部节点：打开工作流时先给个全景，别让人对着空白发呆 */
function wfFit() {
  const cv = $('#wfCanvas');
  if (!cv) return;
  const nodes = WF.doc ? WF.doc.nodes : [];
  if (!nodes.length) { WF.view = { x: 80, y: 70, z: 1 }; wfApplyView(); return; }
  const minX = Math.min(...nodes.map(n => n.x));
  const minY = Math.min(...nodes.map(n => n.y));
  const maxX = Math.max(...nodes.map(n => n.x + WF_NW));
  const maxY = Math.max(...nodes.map(n => n.y + 200));
  const pad = 80;
  // 属性面板浮在右边，算可视宽度时把它让出来，别让节点钻到面板底下
  const insp = $('#wfInsp');
  const padR = insp && !insp.classList.contains('hidden') ? 292 : 0;
  const bw = Math.max(240, maxX - minX), bh = Math.max(180, maxY - minY);
  const z = Math.max(0.3, Math.min(1, Math.min((cv.clientWidth - pad * 2 - padR) / bw, (cv.clientHeight - pad * 2 - 120) / bh)));
  WF.view.z = z;
  WF.view.x = (cv.clientWidth - padR - bw * z) / 2 - minX * z;
  WF.view.y = (cv.clientHeight - bh * z) / 2 - minY * z - 20;
  wfApplyView();
}

function wfToWorld(cx, cy) {
  const r = $('#wfCanvas').getBoundingClientRect();
  return { x: (cx - r.left - WF.view.x) / WF.view.z, y: (cy - r.top - WF.view.y) / WF.view.z };
}

function wfViewCenter() {
  const cv = $('#wfCanvas');
  if (!cv) return { x: 300, y: 240 };
  return { x: (cv.clientWidth / 2 - WF.view.x) / WF.view.z, y: (cv.clientHeight / 2 - WF.view.y) / WF.view.z };
}

const wfCurve = (x1, y1, x2, y2) => {
  const dx = Math.max(46, Math.abs(x2 - x1) * 0.5);
  return `M ${x1} ${y1} C ${x1 + dx} ${y1}, ${x2 - dx} ${y2}, ${x2} ${y2}`;
};

const wfEdgeKey = e => e.from + '>' + e.to + '>' + (e.port || '');

/* ---------- 撤销 ---------- */
function wfSnap() {
  if (!WF.doc) return;
  WF.hist.push(JSON.stringify({ nodes: WF.doc.nodes, edges: WF.doc.edges }));
  if (WF.hist.length > 40) WF.hist.shift();
}
function wfPushSnap(str) {
  if (!str) return;
  WF.hist.push(str);
  if (WF.hist.length > 40) WF.hist.shift();
}
function wfUndo() {
  if (!WF.open) return;
  if (!WF.hist.length) { toast('没有可撤销的操作'); return; }
  const s = JSON.parse(WF.hist.pop());
  WF.doc.nodes = s.nodes || [];
  WF.doc.edges = s.edges || [];
  WF.sel = null; WF.selEdge = '';
  wfRenderAll(); wfTouch();
  toast('已撤销');
}

/* ---------- 渲染 ---------- */
function wfRenderAll() {
  wfRenderNodes(); wfRenderEdges(); wfRenderInsp(); wfRenderList(); wfButtons(); wfPlaceActions();
}

function wfNodeTitle(n) {
  if (!WF.doc) return '';
  if (n.type === 'output') return '成片';
  const same = WF.doc.nodes.filter(x => x.type === n.type);
  const i = Math.max(0, same.findIndex(x => x.id === n.id)) + 1;
  const label = n.type === 'video' ? '镜头 ' : n.type === 'text' ? '脚本 '
    : n.type === 'clip' ? '素材 ' : n.type === 'code' ? '动画 ' : '参考图 ';
  return label + i;
}

function wfNodeMeta(n) {
  if (n.type === 'text') return ((n.text || '').length ? (n.text || '').length + ' 字' : '空');
  if (n.type === 'image') return '本地图';
  if (n.type === 'video') return (n.path || '').trim()
    ? (wfIsVideoPath(n.path) ? '本地视频' : '本地图片')
    : n.model ? String(n.model).split('/').pop() : '默认模型';
  if (n.type === 'clip') return wfIsVideoPath(n.path) ? '视频素材' : '图片素材';
  if (n.type === 'code') return ((n.code || '').split('\n').length || 0) + ' 行 · ' + (n.duration || 5) + 's';
  return '导出';
}

const wfIsVideoPath = p => /\.(mp4|mov|webm|mkv|avi|m4v)(\?|$)/i.test(String(p || ''));
const wfIsHtmlPath = p => /\.(html?|htm)(\?|$)/i.test(String(p || ''));

function wfNodeHtml(n) {
  const t = WF_TYPES[n.type] || WF_TYPES.text;
  const st = WF.node[n.id] || {};
  const stateCls = st.state === 'ok' ? ' ok' : st.state === 'err' ? ' err' : st.state === 'run' ? ' run' : '';
  const cls = 'wf-node' + (WF.sel === n.id ? ' sel' : '') + stateCls;
  const ratio = n.ratio || '16:9';
  const mediaCls = 'wf-media' + (ratio === '9:16' ? ' portrait' : ratio === '1:1' ? ' square' : '');

  let media = '', footer = '';

  if (n.type === 'text') {
    media = '<div class="' + mediaCls + '">' +
      (n.text ? '<p>' + esc(n.text) + '</p>' : '<div class="wf-empty">空脚本 · 选中后右边写</div>') + '</div>';
  } else if (n.type === 'image') {
    media = '<div class="' + mediaCls + '">' +
      (n.url ? '<img src="' + esc(n.url) + '" alt="" draggable="false">'
             : '<div class="wf-ph">' + WF_ICONS.image + '<em>未选图</em></div>') + '</div>';
    const base = (n.path || '').split(/[\\/]/).pop() || '';
    footer = '<div class="wf-tb"><div class="wf-one">' + esc(base || '点右边「选择本地图片」') + '</div></div>';
  } else if (n.type === 'video') {
    const lp = (n.path || '').trim();
    const localVid = wfIsVideoPath(lp);
    const posterEdge = (WF.doc.edges || []).find(e => e.to === n.id && e.port === 'first');
    const poster = posterEdge ? (wfNodeOf(posterEdge.from) || {}).url : '';
    // 预览态不加载视频：优先显示首帧图，没有就显示占位；导出（或用户主动重跑该节点）后才切视频
    // 直接挂了本地文件：本身就是素材，不用生成，直接预览
    const showVideo = !!st.video && (WF.rendered || WF.shown[n.id]);
    const inner = lp
      ? (localVid && n.url
          ? '<video src="' + esc(n.url) + '" muted playsinline preload="metadata"></video>'
          : n.url
            ? '<img src="' + esc(n.url) + '" alt="" draggable="false">'
            : '<div class="wf-ph">' + WF_ICONS.video + '<em>本地素材</em></div>')
      : showVideo ? '<video src="' + esc(st.video) + '" muted playsinline preload="metadata"></video>'
      : poster ? '<img src="' + esc(poster) + '" alt="" draggable="false">'
      : '<div class="wf-ph">' + WF_ICONS.video + '<em>' + (posterEdge ? '图生视频' : '文生视频') + '</em></div>';
    media = '<div class="' + mediaCls + '">' + inner +
      '<div class="wf-badges"><span>' + (lp ? '本地' : poster ? '首帧预览' : esc(ratio)) + '</span><span>' + (n.duration || 5) + 's</span></div></div>';
    const fileBase = (lp.split(/[\\/]/).pop() || '');
    let line = lp ? '<div class="wf-one">' + esc(fileBase) + ' · 本地素材，不调接口</div>'
      : n.prompt ? '<div class="wf-2l">' + esc(n.prompt) + '</div>'
      : '<div class="wf-one" style="color:#AEAEB6">' + (poster ? '首帧图只作参考，还没生成片段' : '提示词取上游「脚本」节点') + '</div>';
    if (st.state === 'err') line = '<div class="wf-err">' + esc(st.text || '失败') + '</div>';
    else if (st.state === 'skip') line = '<div class="wf-one" style="color:#B26A00">⏸ ' + esc(st.text || '已跳过') + '</div>';
    else if (st.state === 'ok') line = '<div class="wf-one wf-okline">✓ ' +
      (st.ms ? (st.ms / 1000).toFixed(1) + 's · ' : '') + esc(st.text || '完成') + '</div>';
    footer = '<div class="wf-tb">' + line + '</div>';
  } else if (n.type === 'clip') {
    const isVid = wfIsVideoPath(n.path || n.url);
    const inner = !n.url
      ? '<div class="wf-ph">' + WF_ICONS.clip + '<em>未选素材</em></div>'
      : isVid
        ? '<video src="' + esc(n.url) + '" muted playsinline preload="metadata"></video>'
        : '<img src="' + esc(n.url) + '" alt="" draggable="false">';
    media = '<div class="' + mediaCls + '">' + inner +
      '<div class="wf-badges"><span>' + (isVid ? '视频' : '图片') + '</span>' +
      (isVid ? '' : '<span>' + (n.duration || 3) + 's</span>') + '</div></div>';
    const base = (n.path || '').split(/[\\/]/).pop() || '';
    footer = '<div class="wf-tb"><div class="wf-one">' + esc(base || '点右边「选择视频 / 图片」') + '</div></div>';
  } else if (n.type === 'code') {
    // 预览态只显示代码，不加载产物；生成过（或用户主动重跑）才切视频
    const showVideo = !!st.video && (WF.rendered || WF.shown[n.id]);
    const src = (n.code || '').trim();
    const preview = src
      ? '<pre class="wf-code">' + esc(src.split('\n').slice(0, 7).join('\n')) + '</pre>'
      : '<div class="wf-ph">' + WF_ICONS.code + '<em>还没写脚本</em></div>';
    media = '<div class="' + mediaCls + '">' +
      (showVideo ? '<video src="' + esc(st.video) + '" muted playsinline preload="metadata"></video>' : preview) +
      '<div class="wf-badges"><span>' + esc(ratio) + '</span><span>' + (n.duration || 5) + 's</span></div></div>';
    let line = '<div class="wf-one" style="color:#AEAEB6">代码动画 · ' +
      ((n.cmd || '').trim() ? '渲染命令' : wfIsHtmlPath(n.path) ? '网页场景' : 'Python 画帧') +
      ' · 本地渲染，不花额度</div>';
    if (st.state === 'err') line = '<div class="wf-err">' + esc(st.text || '失败') + '</div>';
    else if (st.state === 'ok') line = '<div class="wf-one wf-okline">✓ ' +
      (st.ms ? (st.ms / 1000).toFixed(1) + 's · ' : '') + esc(st.text || '已生成片段') + '</div>';
    footer = '<div class="wf-tb">' + line + '</div>';
  } else {
    const inner = st.video && WF.rendered
      ? '<video src="' + esc(st.video) + '" muted playsinline preload="metadata"></video>'
      : '<div class="wf-ph">' + WF_ICONS.output + '<em>导出时合成一条</em></div>';
    media = '<div class="' + mediaCls + '">' + inner + '</div>';
    let line = '<div class="wf-one">点右上角「导出成片」按连线顺序合成</div>';
    if (st.state === 'err') line = '<div class="wf-err">' + esc(st.text || '失败') + '</div>';
    else if (st.state === 'skip') line = '<div class="wf-one" style="color:#B26A00">⏸ ' + esc(st.text || '已跳过') + '</div>';
    else if (st.state === 'ok') line = '<div class="wf-one wf-okline">✓ ' + esc(st.text || '就绪') + '</div>';
    footer = '<div class="wf-tb">' + line + '</div>';
  }

  let pins = '';
  (t.ins || []).forEach((k, i) => {
    const top = WF_PORT_TOP + i * WF_PORT_GAP - 5;
    pins += '<div class="wf-port in" data-port="' + k + '" title="' + (WF_IN_LABEL[k] || k) +
      '" style="top:' + top + 'px"></div>' +
      '<span class="wf-port-label" style="top:' + (top + 5) + 'px">' + (WF_IN_LABEL[k] || k) + '</span>';
  });
  (t.outs || []).forEach((k, i) => {
    pins += '<div class="wf-port out" data-port="' + k + '" title="拖出去连线" style="top:' +
      (WF_PORT_TOP + i * WF_PORT_GAP - 5) + 'px"></div>';
  });

  const ring = st.state
    ? '<div class="wf-ring">' + (st.state === 'ok' ? '✓' : st.state === 'err' ? '!' : st.state === 'skip' ? '⏸' : '') + '</div>'
    : '';

  return '<div class="' + cls + '" data-id="' + n.id + '" data-type="' + n.type +
    '" style="left:' + Math.round(n.x) + 'px;top:' + Math.round(n.y) + 'px">' +
    '<div class="wf-nt"><b>' + esc(wfNodeTitle(n)) + '</b><span>' + esc(wfNodeMeta(n)) + '</span></div>' +
    '<div class="wf-card">' + media + ring + footer + '</div>' +
    pins + '</div>';
}

function wfRenderNodes() {
  const box = $('#wfNodes');
  if (!box || !WF.doc) return;
  box.innerHTML = (WF.doc.nodes || []).map(wfNodeHtml).join('');
  const hint = $('#wfHint');
  if (hint) hint.classList.toggle('hidden', (WF.doc.nodes || []).length > 0);
}

function wfRenderEdges() {
  const svg = $('#wfEdges');
  if (!svg || !WF.doc) return;
  const out = [];
  for (const e of WF.doc.edges || []) {
    const a = wfNodeOf(e.from), b = wfNodeOf(e.to);
    if (!a || !b) continue;
    const tB = WF_TYPES[b.type] || WF_TYPES.text;
    const idx = Math.max(0, (tB.ins || []).indexOf(e.port || (tB.ins || [])[0]));
    const ey = b.y + WF_PORT_TOP + idx * WF_PORT_GAP;
    const d = wfCurve(a.x + WF_NW, a.y + WF_PORT_TOP, b.x, ey);
    const on = WF.selEdge === wfEdgeKey(e);
    out.push('<path class="wf-edge' + (on ? ' on' : '') + '" d="' + d + '"></path>' +
      '<polygon class="wf-arrow" points="' + (b.x - 9) + ',' + (ey - 3.4) + ' ' +
      (b.x - 9) + ',' + (ey + 3.4) + ' ' + (b.x - 1) + ',' + ey + '"></polygon>' +
      '<path class="wf-edge-hit" data-e="' + wfEdgeKey(e) + '" d="' + d + '"></path>');
  }
  svg.innerHTML = out.join('');
}

function wfDrawTemp(cx, cy) {
  const svg = $('#wfEdges');
  if (!svg || !WF.link) return;
  const a = wfNodeOf(WF.link.from);
  if (!a) return;
  const w = wfToWorld(cx, cy);
  let p = svg.querySelector('path.wf-tmp');
  if (!p) {
    p = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    p.setAttribute('class', 'wf-tmp');
    svg.appendChild(p);
  }
  p.setAttribute('d', wfCurve(a.x + WF_NW, a.y + WF_PORT_TOP, w.x, w.y));
}

/* ---------- 选中 / 操作条 ---------- */
function wfSelect(id) {
  WF.sel = id || null;
  WF.selEdge = '';
  const box = $('#wfNodes');
  if (box) box.querySelectorAll('.wf-node').forEach(el => el.classList.toggle('sel', el.dataset.id === WF.sel));
  wfRenderInsp();
  wfPlaceActions();
  if (WF.sel) wfReveal(wfNodeOf(WF.sel));
}

/* 选中/新建的节点如果钻到右边属性面板或底部面板底下，就把画布挪一下，
   而不是让用户自己去猜它在哪儿 */
function wfReveal(n) {
  const cv = $('#wfCanvas');
  if (!cv || !n) return;
  const insp = $('#wfInsp');
  const padR = insp && !insp.classList.contains('hidden') ? 300 : 12;
  const z = WF.view.z;
  const left = WF.view.x + n.x * z;
  const right = left + WF_NW * z;
  const el = wfNodeEl(n.id);
  const h = (el ? el.offsetHeight : 190) * z;
  const top = WF.view.y + n.y * z;
  let dx = 0, dy = 0;
  if (right > cv.clientWidth - padR) dx = cv.clientWidth - padR - right;
  if (left + dx < 56) dx = 56 - left;
  if (top < 54) dy = 54 - top;
  if (top + h > cv.clientHeight - 132) dy = cv.clientHeight - 132 - (top + h);
  if (dx || dy) { WF.view.x += dx; WF.view.y += dy; wfApplyView(); }
}

function wfPlaceActions() {
  const bar = $('#wfActions');
  if (!bar) return;
  const n = WF.sel && WF.open ? wfNodeOf(WF.sel) : null;
  if (!n) { bar.classList.add('hidden'); return; }
  bar.classList.remove('hidden');
  const z = WF.view.z;
  const cx = WF.view.x + (n.x + WF_NW / 2) * z;
  let top = WF.view.y + n.y * z - 9;
  const el = wfNodeEl(n.id);
  const hpx = el ? el.offsetHeight * z : 190;
  let below = false;
  if (top < 48) { below = true; top = WF.view.y + n.y * z + hpx + 9; }
  bar.classList.toggle('below', below);
  bar.style.left = Math.round(cx) + 'px';
  bar.style.top = Math.round(top) + 'px';
  const tt = $('#wfActTitle');
  if (tt) tt.textContent = wfNodeTitle(n);
  bar.querySelectorAll('.wf-act').forEach(b => {
    const a = b.dataset.act;
    const off = (a === 'rerun' && n.type !== 'video' && n.type !== 'output' && n.type !== 'code')
      || (a === 'board' && n.type !== 'video');
    b.classList.toggle('off', !!off);
  });
}

/* ---------- 增删改 ---------- */
function wfAddNode(type, wx, wy, extra) {
  if (!WF.doc) return null;
  const n = Object.assign({
    id: 'n' + Date.now().toString(36) + Math.random().toString(36).slice(2, 5),
    type, x: Math.round(wx), y: Math.round(wy),
    text: '', path: '', url: '', prompt: '', code: '', cmd: '', ratio: '16:9', duration: 5, model: '',
  }, extra || {});
  // 代码动画给一段能直接跑的示例，别让人对着空白编辑器发呆
  if (type === 'code' && !(n.code || '').trim()) n.code = WF_CODE_TPL;
  WF.doc.nodes.push(n);
  return n;
}

function wfDelNode(id) {
  if (!WF.doc || !id) return;
  wfSnap();
  WF.doc.nodes = WF.doc.nodes.filter(n => n.id !== id);
  WF.doc.edges = WF.doc.edges.filter(e => e.from !== id && e.to !== id);
  delete WF.node[id];
  if (WF.sel === id) WF.sel = null;
  wfRenderAll(); wfTouch();
}

function wfDelEdge(key) {
  if (!WF.doc || !key) return;
  wfSnap();
  WF.doc.edges = WF.doc.edges.filter(x => wfEdgeKey(x) !== key);
  WF.selEdge = '';
  wfRenderEdges(); wfRenderNodes(); wfTouch();
}

/* 连线：来源的输出口类型必须和目标输入口对得上（text→提示词、image→首帧、video→成片） */
function wfConnect(from, to, port) {
  if (!from || !to || from === to || !WF.doc) return false;
  const a = wfNodeOf(from), b = wfNodeOf(to);
  if (!a || !b) return false;
  const src = ((WF_TYPES[a.type] || {}).outs || [])[0] || '';
  const want = port === 'first' ? 'image' : port === 'video' ? 'video' : 'text';
  if (src !== want) {
    toast('这个口只能接「' + (want === 'image' ? '图片' : want === 'video' ? '视频' : '脚本') + '」节点', 'error');
    return false;
  }
  if (port === 'first') WF.doc.edges = WF.doc.edges.filter(e => !(e.to === to && e.port === 'first'));
  if (!WF.doc.edges.some(e => wfEdgeKey(e) === wfEdgeKey({ from, to, port })))
    WF.doc.edges.push({ from, to, port: port || '' });
  return true;
}

/* ---------- 属性面板 ---------- */
function wfField(label, inner) {
  return '<div class="wf-field"><label>' + label + '</label>' + inner + '</div>';
}

function wfRenderInsp() {
  const box = $('#wfInsp');
  if (!box) return;
  const n = WF.sel ? wfNodeOf(WF.sel) : null;
  if (!n) { box.classList.add('hidden'); box.innerHTML = ''; return; }
  const t = WF_TYPES[n.type] || WF_TYPES.text;
  const base = (n.path || '').split(/[\\/]/).pop() || '';
  box.classList.remove('hidden');

  let html = '<button class="wf-x" data-x="1" title="收起">✕</button>' +
    '<h4>' + WF_ICONS[n.type] + esc(wfNodeTitle(n)) + '</h4>' +
    '<span class="wf-node-tag"><i style="background:' + t.color + '"></i>' + t.n + '</span>';

  if (n.type === 'text') {
    html += wfField('脚本 / 提示词', '<textarea data-f="text" placeholder="画面、镜头运动、风格…">' + esc(n.text) + '</textarea>');
    html += '<div class="wf-path">文字节点会被下游视频当作提示词；空节点则汇总上游文字。</div>';
  } else if (n.type === 'image') {
    html += '<div class="wf-field"><label>图片</label>' +
      '<button class="wf-btn" id="wfPickImg" style="width:100%">选择本地图片</button>' +
      (base ? '<div class="wf-path">' + esc(base) + '</div>' : '') + '</div>';
    const ds = S.designs || [];
    if (ds.length) {
      html += '<div class="wf-field"><label>或从本对话的设计稿里挑</label><div class="wf-picks">' +
        ds.slice(0, 6).map(d => '<button class="wf-pick" data-pick="' + esc(d.id) + '">' +
          (d.png ? '<img src="' + esc(d.png) + '" alt="">' : '') +
          '<span>' + esc(d.name) + ' v' + d.version + '</span></button>').join('') + '</div></div>';
    }
    html += '<div class="wf-path">接到视频节点的「首帧」口，就是图生视频。</div>';
  } else if (n.type === 'clip') {
    html += '<div class="wf-field"><label>素材</label>' +
      '<button class="wf-btn" id="wfPickMedia" style="width:100%">选择本地视频 / 图片</button>' +
      (base ? '<div class="wf-path">' + esc(base) + '</div>' : '') + '</div>';
    if (!wfIsVideoPath(n.path)) {
      html += wfField('图片停留时长（秒）', '<input type="number" min="1" max="60" data-f="duration" value="' + (n.duration || 3) + '">');
    }
    html += '<div class="wf-path">素材按连线顺序进「成片」；图片在导出时按停留时长转成片段，视频统一转成 30fps 后拼接。</div>';
  } else if (n.type === 'code') {
    html += wfField('① Python 脚本（自己画帧，别在这里编码 mp4）',
      '<textarea data-f="code" class="wf-code-edit" spellcheck="false" placeholder="import dsanim…">' + esc(n.code || '') + '</textarea>');
    html += wfField('② 或者：渲染命令（任何能在命令行跑出画面的程序）',
      '<textarea data-f="cmd" class="wf-code-edit" style="min-height:64px" spellcheck="false" ' +
      'placeholder="node render.js --from {from} --dur {dur} --fps {fps} --out &quot;{out}&quot;">' +
      esc(n.cmd || '') + '</textarea>' +
      '<div class="wf-path" style="margin-top:6px">可用变量：<code>{out}</code> <code>{frames}</code> <code>{dir}</code> ' +
      '<code>{work}</code> <code>{from}</code> <code>{dur}</code> <code>{fps}</code> <code>{w}</code> ' +
      '<code>{h}</code> <code>{total}</code>；上游脚本走环境变量 <code>%DS_TEXT%</code>。' +
      '带空格的路径请自己加引号。</div>');
    html += wfField('③ 或者：HTML / three.js 场景入口',
      '<input data-f="path" value="' + esc(n.path || '') + '" placeholder="C:\\项目\\index.html">' +
      '<div class="wf-path" style="margin-top:6px">选一个网页动画入口，逐帧定帧后本地编码。' +
      '页面需要暴露 <code>seekTo(t)</code> + <code>getCanvasDataURL()</code>（或 <code>dsSeek/dsGrab</code>）。</div>');
    html += '<div class="wf-row"><div class="wf-field"><label>画幅</label><select data-f="ratio">' +
      ['16:9', '9:16', '1:1', '4:3', '3:4'].map(r => '<option value="' + r + '"' + (n.ratio === r ? ' selected' : '') + '>' + r + '</option>').join('') +
      '</select></div><div class="wf-field"><label>时长</label><input type="number" min="1" max="60" data-f="duration" value="' + (n.duration || 5) + '"></div></div>';
    html += '<div class="wf-path">三种方式<b>从上往下优先</b>：填了渲染命令就按命令走，其次 HTML 入口，最后才是 Python 脚本。' +
      '上游「脚本」节点的文字会通过 <code>DS_TEXT</code> 传进来。全程本地渲染，<b>不调视频接口、不花额度</b>。</div>';
    html += '<button class="wf-btn" id="wfRunNode" style="width:100%;margin-top:8px">只重跑这个动画</button>';
  } else if (n.type === 'video') {
    const lp = (n.path || '').trim();
    html += '<div class="wf-field"><label>本段素材</label>' +
      '<button class="wf-btn" id="wfPickMedia" style="width:100%">' +
      (lp ? '换一个本地视频 / 图片' : '直接用本地视频 / 图片（不调接口、不要 Key）') + '</button>' +
      (lp ? '<div class="wf-path">' + esc(base) +
        ' · <a href="#" data-clear-media="1" style="color:var(--blue-600)">清除，改回生成</a></div>' : '') + '</div>';
    if (lp) {
      html += '<div class="wf-path">这一段直接用本地文件当素材进成片：不用「生成片段」、不用视频 Key，导出时按连线顺序合成。</div>';
    }
    html += wfField('提示词', '<textarea data-f="prompt" placeholder="留空则用上游「脚本」节点">' + esc(n.prompt) + '</textarea>');
    html += '<div class="wf-row"><div class="wf-field"><label>画幅</label><select data-f="ratio">' +
      ['16:9', '9:16', '1:1', '4:3', '3:4'].map(r => '<option value="' + r + '"' + (n.ratio === r ? ' selected' : '') + '>' + r + '</option>').join('') +
      '</select></div><div class="wf-field"><label>时长</label><select data-f="duration">' +
      [5, 10].map(s => '<option value="' + s + '"' + ((n.duration || 5) === s ? ' selected' : '') + '>' + s + ' 秒</option>').join('') +
      '</select></div></div>';
    html += wfField('模型（留空用「设置 → 视频」里的）', '<input data-f="model" value="' + esc(n.model) + '" placeholder="cogvideox-flash / seedance…">');
    html += '<div class="wf-path">首帧：把「图片」节点连到左边的「首帧」口；不连就是文生视频。</div>';
    html += '<button class="wf-btn" id="wfRunNode" style="width:100%;margin-top:8px">只重跑这个镜头</button>';
  } else {
    html += '<div class="wf-path">把「视频」/「素材」节点连到这里。导出只做剪辑合成，不会去调视频接口；缺镜头会提示先运行。成片会导出到「视频 / DeepSleep」。</div>';
    if (WF.outputs && WF.outputs.length) {
      html += '<div class="wf-field" style="margin-top:10px"><label>上次成片</label>' +
        WF.outputs.slice(0, 3).map(u => '<video src="' + esc(u) + '" controls preload="metadata" style="width:100%;border-radius:7px;margin-bottom:6px"></video>').join('') + '</div>';
    }
  }

  html += '<div style="margin-top:10px"><button class="wf-btn danger" id="wfDelNode" style="width:100%">删除这个节点</button></div>';
  box.innerHTML = html;
}

function wfRenderList() {
  const box = $('#wfList');
  if (!box) return;
  const cur = WF.doc ? WF.doc.id : '';
  const items = WF.list || [];
  box.innerHTML = '<div class="wf-empty" style="padding:2px 6px 8px">我的工作流</div>' + (items.length
    ? items.map(d => '<div class="wf-item' + (d.id === cur ? ' on' : '') + '" data-wid="' + esc(d.id) + '">' +
        '<div class="t">' + esc(d.name || '未命名') + '</div>' +
        '<div class="s">' + (d.nodes || 0) + ' 个节点 · ' + esc(String(d.updated || '').slice(5, 16)) + '</div></div>').join('')
    : '<div class="wf-empty">还没有保存过的工作流。<br>在下面写一句，右边点箭头就能落第一个节点。</div>');
}

function wfButtons() {
  $('#wfStop')?.classList.toggle('hidden', !WF.running);
  $('#wfUndo')?.classList.toggle('disabled', !WF.hist.length);
  const run = $('#wfRun');
  if (run) {
    run.disabled = WF.running || WF.exporting;
    run.textContent = WF.running ? '生成中…' : '▶ 生成片段';
  }
  const ex = $('#wfExport');
  if (ex) {
    ex.disabled = WF.running || WF.exporting;
    ex.textContent = WF.exporting ? '合成中…' : '导出成片';
  }
}

/* ---------- 保存 ---------- */
function wfTouch() {
  if (!WF.open || !WF.doc) return;
  clearTimeout(WF.saveTimer);
  WF.saveTimer = setTimeout(() => wfSave(true), 1400);
}

async function wfSave(silent) {
  if (!WF.doc) return false;
  clearTimeout(WF.saveTimer);
  const nm = $('#wfName');
  WF.doc.name = ((nm && nm.value) || '未命名工作流').trim() || '未命名工作流';
  if (nm) nm.value = WF.doc.name;
  const r = await call('workflowSave', { sid: WF.sid, doc: WF.doc });
  if (!r || r.ok === false) {
    if (!silent) toast('保存失败：' + ((r && r.err) || '未知错误'), 'error');
    return false;
  }
  if (!silent) toast('工作流已保存');
  return true;
}

/* ---------- 运行 ---------- */
async function wfRun() {
  if (WF.running || !WF.doc) return;
  if (!(WF.doc.nodes || []).length) { toast('画布是空的：从左边拖节点，或在下面写一句'); return; }
  if (!(await wfSave(true))) return;
  WF.node = {}; WF.outputs = []; WF.running = true;
  wfStat('正在运行…', 'hot');
  wfButtons(); wfRenderNodes(); wfPlaceActions();
  call('workflowRun', { sid: WF.sid, wid: WF.doc.id });
}

async function wfRunNode(n) {
  if (WF.running || !n) { toast('已经有一个运行在跑，等它结束'); return; }
  if (!(await wfSave(true))) return;
  WF.running = true;
  wfStat('正在重跑「' + wfNodeTitle(n) + '」…', 'hot');
  wfButtons();
  call('workflowRun', { sid: WF.sid, wid: WF.doc.id, node: n.id });
}

function wfNewDoc() {
  if (WF.doc && (WF.doc.nodes || []).length) wfSave(true);
  const sid = WF.sid || (S.conv && S.conv.sid) || 0;
  WF.doc = { id: wfNewId(), sid, name: '新建工作流', nodes: [], edges: [] };
  WF.sel = null; WF.selEdge = ''; WF.node = {}; WF.outputs = []; WF.hist = [];
  WF.rendered = false; WF.exporting = false; WF.shown = {};
  const nm = $('#wfName'); if (nm) nm.value = WF.doc.name;
  wfStat('');
  $('#wfList')?.classList.add('hidden');
  wfRenderAll();
}

/* ---------- 操作条 ---------- */
function wfDoAct(act) {
  const n = WF.sel ? wfNodeOf(WF.sel) : null;
  if (act === 'close') { wfSelect(null); return; }
  if (!n) return;
  if (act === 'del') { wfDelNode(n.id); return; }
  if (act === 'full') { wfFull(n); return; }
  if (act === 'rerun') { wfRunNode(n); return; }
  if (act === 'dup') {
    wfSnap();
    const c = JSON.parse(JSON.stringify(n));
    c.id = 'n' + Date.now().toString(36) + Math.random().toString(36).slice(2, 5);
    c.x += 34; c.y += 44;
    WF.doc.nodes.push(c);
    (WF.doc.edges || []).filter(e => e.to === n.id).forEach(e => WF.doc.edges.push({ from: e.from, to: c.id, port: e.port || '' }));
    wfRenderAll(); wfSelect(c.id); wfTouch();
    return;
  }
  if (act === 'board') { wfBoard(n); return; }
}

/* 分镜拆解：把这条镜头的提示词按近景 / 中景 / 远景拆成三条并排的镜头 */
function wfBoard(n) {
  if (!n || n.type !== 'video') return;
  let base = (n.prompt || '').trim();
  if (!base) {
    const up = (WF.doc.edges || []).filter(e => e.to === n.id && e.port !== 'first')
      .map(e => wfNodeOf(e.from)).find(x => x && x.type === 'text');
    base = up ? (up.text || '').trim() : '';
  }
  if (!base) { toast('这条镜头还没有提示词：先在右边写一句，或连一个脚本节点'); return; }

  wfSnap();
  const shots = ['近景', '中景', '远景'];
  const ups = (WF.doc.edges || []).filter(e => e.to === n.id);
  shots.forEach((s, i) => {
    if (i === 0) { n.prompt = base + '，' + s; return; }
    const c = JSON.parse(JSON.stringify(n));
    c.id = 'n' + Date.now().toString(36) + Math.random().toString(36).slice(2, 5);
    c.x = n.x + i * (WF_NW + 56);
    c.y = n.y;
    c.prompt = base + '，' + s;
    WF.doc.nodes.push(c);
    ups.forEach(e => WF.doc.edges.push({ from: e.from, to: c.id, port: e.port || '' }));
  });
  wfRenderAll(); wfTouch();
  toast('已按近景 / 中景 / 远景拆成 3 个镜头，提示词可以各自改');
}

/* ---------- 全屏预览 ---------- */
function wfFull(n) {
  const st = WF.node[n.id] || {};
  const body = $('#wfViewerBody');
  if (!body) return;
  if (n.type === 'text') body.innerHTML = '<p>' + esc(n.text || '（空脚本）') + '</p>';
  else if (st.video) body.innerHTML = '<video src="' + esc(st.video) + '" controls autoplay loop></video>';
  else if (n.type === 'clip' && n.url) body.innerHTML = wfIsVideoPath(n.path || n.url)
    ? '<video src="' + esc(n.url) + '" controls autoplay loop></video>'
    : '<img src="' + esc(n.url) + '" alt="">';
  else if (n.url) body.innerHTML = '<img src="' + esc(n.url) + '" alt="">';
  else if (st.image) body.innerHTML = '<img src="' + esc(st.image) + '" alt="">';
  else { toast('这个节点还没有产物'); return; }
  $('#wfViewer')?.classList.remove('hidden');
}
function wfCloseViewer() { $('#wfViewer')?.classList.add('hidden'); $('#wfViewerBody').innerHTML = ''; }

/* ---------- 底部创作面板 ---------- */
function wfCmSet(kind) {
  WF.cm = WF_TYPES[kind] ? kind : 'text';
  document.querySelectorAll('.wf-cm-tab').forEach(b => b.classList.toggle('on', b.dataset.cm === WF.cm));
  const ta = $('#wfPrompt');
  if (ta) { ta.placeholder = WF_TYPES[WF.cm].ph; ta.value = ''; wfCmCount(); }
  const isVideo = WF.cm === 'video';
  const isImage = WF.cm === 'image';
  const isCode = WF.cm === 'code';
  ['#wfRatio'].forEach(q => { const el = $(q); if (el) el.disabled = !(isVideo || isImage || isCode); });
  ['#wfDur', '#wfModel'].forEach(q => { const el = $(q); if (el) el.disabled = !(isVideo || isCode); });
  const tip = document.querySelector('.wf-cm-tip');
  if (tip) tip.textContent = isImage ? '点箭头会先落一个图片节点，然后让你选图'
    : isVideo ? '建好节点后，把它连到「提示词 / 首帧」口'
    : isCode ? '落一个代码动画节点（带示例脚本），在右边改代码'
    : WF.cm === 'clip' ? '选本地视频 / 图片，按连线顺序剪进成片'
    : WF.cm === 'output' ? '把镜头和素材接到成片节点，点右上角「导出成片」'
    : '脚本会被下游视频当作提示词';
}
function wfCmCount() {
  const el = $('#wfCount');
  if (!el) return;
  const n = ($('#wfPrompt')?.value || '').length;
  el.textContent = n + ' / 2000';
}

function wfCompose() {
  if (!WF.doc) return;
  const kind = WF.cm;
  const text = ($('#wfPrompt')?.value || '').trim();
  const sel = WF.sel ? wfNodeOf(WF.sel) : null;

  if (kind === 'image') {
    const ip = wfComposePos(sel, false);
    const n = wfAddNode(kind, ip.x, ip.y);
    wfRenderAll(); wfSelect(n.id); wfTouch();
    $('#wfPrompt').value = ''; wfCmCount();
    wfPickImage(n.id);
    return;
  }
  if (kind === 'clip') {
    const cp = wfComposePos(sel, !!sel && sel.type === 'output');
    wfSnap();
    const n = wfAddNode(kind, cp.x, cp.y, { duration: 3 });
    if (sel && sel.type === 'output') wfConnect(n.id, sel.id, 'video');
    wfRenderAll(); wfSelect(n.id); wfTouch();
    $('#wfPrompt').value = ''; wfCmCount();
    wfPickMedia(n.id);
    return;
  }
  if (kind === 'code') {
    // 代码动画：落一个带示例的节点，脚本在右边属性面板里改
    const cp = wfComposePos(sel, !!sel && sel.type === 'output');
    wfSnap();
    const n = wfAddNode(kind, cp.x, cp.y, {
      code: WF_CODE_TPL, duration: Number($('#wfDur')?.value || 5),
      ratio: $('#wfRatio')?.value || '16:9',
    });
    if (sel && sel.type === 'output') wfConnect(n.id, sel.id, 'video');
    wfRenderAll(); wfSelect(n.id); wfTouch();
    $('#wfPrompt').value = ''; wfCmCount();
    toast('已加一个代码动画节点：右边改脚本，改完点「▶ 生成片段」');
    return;
  }
  if (!text && kind !== 'output') { toast(kind === 'text' ? '先写一句脚本' : '先写一句提示词'); return; }

  const feeds = !!sel && (kind === 'text' || kind === 'image') && sel.type === 'video';
  const pos = wfComposePos(sel, feeds);
  wfSnap();
  const extra = {
    text: kind === 'text' ? text : '',
    prompt: kind === 'video' ? text : '',
    ratio: $('#wfRatio')?.value || '16:9',
    duration: Number($('#wfDur')?.value || 5),
    model: ($('#wfModel')?.value || '').trim(),
  };
  const n = wfAddNode(kind, pos.x, pos.y, extra);

  if (sel) {
    if (kind === 'text' && sel.type === 'video') wfConnect(n.id, sel.id, 'text');
    else if (kind === 'image' && sel.type === 'video') wfConnect(n.id, sel.id, 'first');
    else if (kind === 'video' && sel.type === 'output') wfConnect(n.id, sel.id, 'video');
    else if (kind === 'video' && sel.type === 'image') wfConnect(sel.id, n.id, 'first');
    else if (kind === 'video' && sel.type === 'text') wfConnect(sel.id, n.id, 'text');
    else if (kind === 'output' && sel.type === 'video') wfConnect(sel.id, n.id, 'video');
  }

  wfRenderAll(); wfSelect(n.id); wfTouch();
  $('#wfPrompt').value = ''; wfCmCount();
  toast('已加到画布：' + wfNodeTitle(n));
}

function wfComposePos(sel, feeds) {
  const c = wfViewCenter();
  let x = c.x - WF_NW / 2, y = c.y - 120;
  if (sel) {
    x = feeds ? sel.x - WF_NW - 70 : sel.x + WF_NW + 70;
    y = sel.y;
  }
  let guard = 0;
  while ((WF.doc.nodes || []).some(n => Math.abs(n.x - x) < 60 && Math.abs(n.y - y) < 70) && guard++ < 12) y += 210;
  return { x, y };
}

/* ---------- 选素材 / 选图 ---------- */
function wfPickMedia(id) {
  // 走外壳的原生选文件，只把路径交给内核：
  // 视频素材动辄几百 MB，转 base64 过 JSON 会卡死界面。
  const nid = id || WF.sel;
  if (!nid || !WF.doc) return;
  if (bridge.kind === 'none') { wfPickMediaFallback(nid); return; }
  host({ id: ++seq, cmd: 'wfPickMedia', sid: WF.sid, wid: WF.doc.id, node: nid });
}

/* 浏览器里预览界面时没有外壳，退回到 input[type=file] */
function wfPickMediaFallback(id) {
  const inp = document.createElement('input');
  inp.type = 'file';
  inp.accept = 'video/*,image/*';
  inp.onchange = () => {
    const f = inp.files && inp.files[0];
    if (!f) return;
    WF.pendingImg = id || WF.sel;
    const r = new FileReader();
    r.onload = () => call('workflowUploadImage', { name: f.name, data: r.result });
    r.readAsDataURL(f);
  };
  inp.click();
}

function wfPickImage(id) {
  const inp = document.createElement('input');
  inp.type = 'file';
  inp.accept = 'image/*';
  inp.onchange = () => {
    const f = inp.files && inp.files[0];
    if (!f) return;
    WF.pendingImg = id || WF.sel;
    const r = new FileReader();
    r.onload = () => call('workflowUploadImage', { name: f.name, data: r.result });
    r.readAsDataURL(f);
  };
  inp.click();
}

/* ---------- 事件回执 ---------- */
function wfOnList(m) {
  if (!WF.open) return;
  if (m.conv != null && m.conv !== WF.sid) return;
  WF.list = m.items || [];
  wfRenderList();
  // 画布还是空的、但这个会话已经有工作流（很可能是 AI 在后台摆的）→ 直接打开最近一份
  if (!WF.autoOpened && !(WF.doc && (WF.doc.nodes || []).length) && WF.list.length) {
    WF.autoOpened = true;
    call('workflowGet', { sid: WF.sid, wid: WF.list[0].id });
  }
}

function wfOnDoc(m) {
  if (!WF.open || !m.doc) return;
  if (m.conv != null && m.conv !== WF.sid) return;
  WF.doc = m.doc;
  WF.doc.nodes = WF.doc.nodes || [];
  WF.doc.edges = WF.doc.edges || [];
  WF.sel = null; WF.selEdge = ''; WF.node = {}; WF.outputs = []; WF.hist = [];
  WF.rendered = false; WF.exporting = false; WF.shown = {};
  WF.autoOpened = true;
  const nm = $('#wfName'); if (nm) nm.value = WF.doc.name || '';
  wfRenderAll();
  wfFit();
  wfStat((WF.doc.nodes || []).length ? '预览 · 导出时合成' : '', '');
}

function wfOnSaved(m) {
  if (!WF.open || !m.doc) return;
  if (WF.doc && m.doc.id === WF.doc.id) {
    WF.doc.name = m.doc.name;
    WF.doc.updated = m.doc.updated;
  }
  wfRenderList();
}

function wfOnNode(m) {
  if (!WF.open || !WF.doc || m.wf !== WF.doc.id) return;
  WF.node[m.node] = { state: m.state, text: m.text || '', ms: m.ms || 0, video: m.video || '', image: m.image || '' };
  wfRenderNodes();
  wfPlaceActions();
  if (WF.sel === m.node) wfRenderInsp();
}

function wfOnRun(m) {
  if (!WF.doc || m.wf !== WF.doc.id) return;
  if (m.state === 'start') {
    WF.running = true;
    wfStat('正在生成片段…', 'hot');
  } else if (m.state === 'done') {
    WF.running = false;
    if (!m.only) {
      WF.outputs = m.videos || [];
      wfStat('片段就绪 · ' + (m.text || '') + '（点右上角「导出成片」合成）', '');
      toast('片段生成完成：' + (m.text || ''));
    } else {
      // 用户主动重跑单个镜头：只让这个节点显示视频，其余仍是预览态
      if (m.only) WF.shown[m.only] = true;
      wfStat('已重跑这个节点', '');
    }
  } else if (m.state === 'err') {
    WF.running = false;
    wfStat('失败：' + (m.text || ''), 'err');
    toast('生成失败：' + (m.text || ''), 'error');
  } else if (m.state === 'stop') {
    WF.running = false;
    wfStat('已停止', '');
  }
  wfButtons(); wfRenderNodes(); wfPlaceActions();
  if (WF.sel) wfRenderInsp();
}

function wfOnExport(m) {
  if (!WF.doc || m.wf !== WF.doc.id) return;
  WF.exporting = false;
  if (!m.ok) {
    wfStat('导出失败：' + (m.text || ''), 'err');
    toast(m.text || '导出失败', 'error');
    wfButtons();
    return;
  }
  // 导出完成：画布从预览态切到成片
  WF.rendered = true;
  WF.dir = m.dir || '';
  const bar = $('#wfExportBar');
  if (bar) {
    bar.classList.remove('hidden');
    const title = $('#wfExportTitle'), p = $('#wfExportPath');
    if (title) title.textContent = '已导出';
    if (p) p.textContent = (m.text ? m.text + ' · ' : '') + (m.files || []).join('、');
  }
  wfStat('已导出 · 画布已切到成片', '');
  wfRenderNodes(); wfButtons();
  toast('成片已导出：' + (m.files || []).join('、'));
}

function wfOnUpload(m) {
  const n = WF.pendingImg ? wfNodeOf(WF.pendingImg) : null;
  WF.pendingImg = null;
  if (!n) return;
  n.path = m.path || '';
  n.url = m.url || '';
  wfRenderNodes(); wfRenderInsp(); wfTouch();
}

/* 原生选完素材：只补这一个节点，不重推整份文档（否则画布会重新取景、选中状态丢失） */
function wfOnMedia(m) {
  if (!WF.open || !WF.doc || m.wf !== WF.doc.id) return;
  const n = wfNodeOf(m.node);
  if (!n) return;
  n.path = m.path || '';
  n.url = m.url || '';
  if (m.duration) n.duration = m.duration;
  WF.rendered = false;          // 素材换了，上一次的成片作废
  wfRenderNodes(); wfPlaceActions();
  if (WF.sel === n.id) wfRenderInsp();
  wfTouch();
}

/* 运行时包状态：设置页里那块，也供工作流导出失败时判断该提示什么 */
function renderRuntime(info) {
  S.runtime = info || null;
  const box = $('#rtPackBox');
  if (!box) return;
  if (!info) { box.innerHTML = '<div class="extinfo"><b>检查失败</b></div>'; return; }
  const comps = info.components || [];
  let html = '<div class="extinfo"><b>' + (info.found ? '已启用 · ' + esc(info.summary) : '未安装') + '</b>' +
    '<span>' + esc(info.dir || '把运行时包解压到 data\\runtime，或点下面「选择运行时包目录」') + '</span>' +
    (info.version ? '<em>包版本 ' + esc(info.version) + '</em>' : '') + '</div>';
  html += '<div style="display:flex;gap:6px;flex-wrap:wrap;margin-top:8px">' +
    comps.map(c => '<span style="font-size:12px;padding:3px 9px;border-radius:999px;background:' +
      (c.ok ? 'rgba(52,199,89,.12)' : 'rgba(142,142,147,.12)') + ';color:' + (c.ok ? '#248A3D' : '#8E8E93') + '">' +
      esc(c.name) + (c.ok ? ' ' + esc(c.version || '') : ' 缺') + '</span>').join('') + '</div>';
  box.innerHTML = html;
}

/* ---------- 绑定（只做一次） ---------- */
function wfInit() {
  const layer = $('#wfLayer');
  if (!layer || layer.dataset.ready === '1') return;
  layer.dataset.ready = '1';

  $('#btnWorkflow')?.addEventListener('click', wfOpen);
  $('#dpWorkflow')?.addEventListener('click', wfOpen);
  // PPT 画布：入口在「设计稿」面板和设计模式下的工具栏，实现在 ppt.js
  $('#dpPpt')?.addEventListener('click', () => window.openPpt && window.openPpt());
  $('#btnPpt')?.addEventListener('click', () => window.openPpt && window.openPpt());
  $('#wfClose')?.addEventListener('click', wfClose);
  $('#wfSave')?.addEventListener('click', () => wfSave(false));
  $('#wfRun')?.addEventListener('click', wfRun);
  $('#wfStop')?.addEventListener('click', () => call('workflowStop'));
  $('#wfNew')?.addEventListener('click', wfNewDoc);
  $('#wfUndo')?.addEventListener('click', wfUndo);
  $('#wfListBtn')?.addEventListener('click', () => $('#wfList')?.classList.toggle('hidden'));
  $('#wfBack')?.addEventListener('click', () => $('#wfList')?.classList.toggle('hidden'));
  $('#wfExport')?.addEventListener('click', () => {
    if (!WF.doc) return;
    if (!(WF.doc.nodes || []).length) { toast('画布是空的：先摆几个节点'); return; }
    if (WF.running || WF.exporting) { toast('正在生成片段，等它完成'); return; }
    WF.exporting = true;
    wfStat('正在合成…', 'hot');
    wfButtons();
    call('workflowExport', { sid: WF.sid, wid: WF.doc.id });
  });
  $('#wfZoomIn')?.addEventListener('click', () => {
    const r = $('#wfCanvas').getBoundingClientRect();
    wfZoomAt(r.left + r.width / 2, r.top + r.height / 2, 1.15);
  });
  $('#wfZoomOut')?.addEventListener('click', () => {
    const r = $('#wfCanvas').getBoundingClientRect();
    wfZoomAt(r.left + r.width / 2, r.top + r.height / 2, 1 / 1.15);
  });
  $('#wfZoomVal')?.addEventListener('click', () => {
    const r = $('#wfCanvas').getBoundingClientRect();
    wfZoomAt(r.left + r.width / 2, r.top + r.height / 2, 1 / WF.view.z);
  });
  $('#wfFit')?.addEventListener('click', wfFit);
  $('#wfExportX')?.addEventListener('click', () => $('#wfExportBar')?.classList.add('hidden'));
  $('#wfOpenDir')?.addEventListener('click', () => { if (WF.dir) call('openPath', { path: WF.dir }); });
  $('#wfName')?.addEventListener('input', () => { if (WF.doc) { WF.doc.name = $('#wfName').value; wfTouch(); } });
  $('#wfViewerX')?.addEventListener('click', wfCloseViewer);
  $('#wfViewer')?.addEventListener('click', e => { if (e.target.id === 'wfViewer') wfCloseViewer(); });

  // 左工具轨：拖到画布生成节点，点一下加在视野中央
  const lib = $('#wfLibList');
  if (lib) {
    lib.innerHTML = Object.keys(WF_TYPES).map(k => {
      const t = WF_TYPES[k];
      return '<button class="wf-rail-btn" data-t="' + k + '">' + WF_ICONS[k] +
        '<i class="dot" style="background:' + t.color + '"></i>' +
        '<span class="wf-tt">' + t.n + '</span></button>';
    }).join('');
    lib.addEventListener('pointerdown', e => {
      const it = e.target.closest('.wf-rail-btn');
      if (!it || e.button !== 0) return;
      e.preventDefault();
      const type = it.dataset.t;
      const sx = e.clientX, sy = e.clientY;
      let ghost = null;
      const move = ev => {
        if (!ghost && Math.hypot(ev.clientX - sx, ev.clientY - sy) > 5) {
          ghost = document.createElement('div');
          ghost.className = 'wf-rail-btn';
          ghost.style.cssText = 'position:fixed;z-index:99;pointer-events:none;opacity:.9;' +
            'background:#fff;border:1px solid rgba(0,0,0,.14);border-radius:10px;' +
            'box-shadow:0 10px 24px rgba(0,0,0,.18);transform:translate(-50%,-50%)';
          ghost.innerHTML = WF_ICONS[type];
          document.body.appendChild(ghost);
        }
        if (ghost) { ghost.style.left = ev.clientX + 'px'; ghost.style.top = ev.clientY + 'px'; }
      };
      const up = ev => {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
        if (ghost) ghost.remove();
        const cv = $('#wfCanvas');
        const r = cv.getBoundingClientRect();
        const inside = ev.clientX >= r.left && ev.clientX <= r.right && ev.clientY >= r.top && ev.clientY <= r.bottom;
        if (inside) {
          wfSnap();
          const w = wfToWorld(ev.clientX, ev.clientY);
          const n = wfAddNode(type, w.x - WF_NW / 2, w.y - 30);
          wfRenderAll(); wfSelect(n.id); wfTouch();
          if (type === 'clip') wfPickMedia(n.id);
        } else if (!ghost) {
          const c = wfViewCenter();
          wfSnap();
          const n = wfAddNode(type, c.x - WF_NW / 2, c.y - 130);
          wfRenderAll(); wfSelect(n.id); wfTouch();
          if (type === 'clip') wfPickMedia(n.id);
        }
      };
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', up);
    });
  }

  const canvas = $('#wfCanvas');
  if (canvas) {
    canvas.addEventListener('pointerdown', e => {
      if (e.target.closest('.wf-actions,.wf-nav,.wf-composer,.wf-drawer,.wf-insp,.wf-export,.wf-viewer')) return;
      const edgeHit = e.target.closest('.wf-edge-hit');
      if (edgeHit) {
        WF.selEdge = edgeHit.dataset.e;
        wfSelect(null);
        WF.selEdge = edgeHit.dataset.e;
        wfRenderEdges();
        return;
      }
      const out = e.target.closest('.wf-port.out');
      if (out) {
        e.preventDefault();
        WF.link = { from: out.closest('.wf-node').dataset.id };
        wfDrawTemp(e.clientX, e.clientY);
        return;
      }
      const nodeEl = e.target.closest('.wf-node');
      if (nodeEl) {
        if (e.target.closest('.wf-port')) return;
        wfSelect(nodeEl.dataset.id);
        const n = wfNodeOf(nodeEl.dataset.id);
        if (n) {
          const snap = JSON.stringify({ nodes: WF.doc.nodes, edges: WF.doc.edges });
          WF.drag = { id: n.id, sx: e.clientX, sy: e.clientY, nx: n.x, ny: n.y, moved: false, snap };
          nodeEl.classList.add('dragging');
        }
        return;
      }
      if (e.button === 1 || WF.space) {
        WF.pan = { sx: e.clientX, sy: e.clientY, vx: WF.view.x, vy: WF.view.y };
        canvas.classList.add('panning');
        return;
      }
      if (e.button !== 0) return;
      wfSelect(null);
      WF.pan = { sx: e.clientX, sy: e.clientY, vx: WF.view.x, vy: WF.view.y };
      canvas.classList.add('panning');
    });

    canvas.addEventListener('wheel', e => {
      e.preventDefault();
      if (e.ctrlKey || e.metaKey) wfZoomAt(e.clientX, e.clientY, e.deltaY < 0 ? 1.1 : 1 / 1.1);
      else { WF.view.x -= e.deltaX; WF.view.y -= e.deltaY; wfApplyView(); }
    }, { passive: false });
  }

  // 操作带
  $('#wfActions')?.addEventListener('click', e => {
    const b = e.target.closest('.wf-act');
    if (b && !b.classList.contains('off')) wfDoAct(b.dataset.act);
  });

  // 创作面板
  document.querySelectorAll('.wf-cm-tab').forEach(b =>
    b.addEventListener('click', () => wfCmSet(b.dataset.cm)));
  $('#wfPrompt')?.addEventListener('input', wfCmCount);
  $('#wfPrompt')?.addEventListener('keydown', e => {
    if (e.key === 'Enter' && (e.metaKey || e.ctrlKey)) { e.preventDefault(); wfCompose(); }
  });
  $('#wfGen')?.addEventListener('click', wfCompose);

  // 双击连线删除
  $('#wfEdges')?.addEventListener('dblclick', e => {
    const hit = e.target.closest('.wf-edge-hit');
    if (hit) wfDelEdge(hit.dataset.e);
  });

  // 工作流列表
  $('#wfList')?.addEventListener('click', e => {
    const it = e.target.closest('[data-wid]');
    if (!it) return;
    $('#wfList')?.classList.add('hidden');
    call('workflowGet', { sid: WF.sid, wid: it.dataset.wid });
  });

  // 属性面板：输入即改（不重建面板本身，避免输入框失焦）
  const insp = $('#wfInsp');
  if (insp) {
    insp.addEventListener('input', e => {
      const f = e.target.dataset.f;
      if (!f) return;
      const n = WF.sel ? wfNodeOf(WF.sel) : null;
      if (!n) return;
      n[f] = e.target.type === 'number' ? Number(e.target.value) : e.target.value;
      wfRenderNodes(); wfPlaceActions();
    });
    insp.addEventListener('click', e => {
      if (e.target.closest('[data-x]')) { wfSelect(null); return; }
      if (e.target.closest('[data-clear-media]')) {
        e.preventDefault();
        const n0 = WF.sel ? wfNodeOf(WF.sel) : null;
        if (n0) { n0.path = ''; n0.url = ''; wfRenderNodes(); wfRenderInsp(); wfTouch(); }
        return;
      }
      if (e.target.closest('#wfPickImg')) { wfPickImage(WF.sel); return; }
      if (e.target.closest('#wfPickMedia')) { wfPickMedia(WF.sel); return; }
      if (e.target.closest('#wfDelNode')) { wfDelNode(WF.sel); return; }
      if (e.target.closest('#wfRunNode')) { wfRunNode(WF.sel ? wfNodeOf(WF.sel) : null); return; }
      const pick = e.target.closest('[data-pick]');
      if (pick) {
        const d = (S.designs || []).find(x => x.id === pick.dataset.pick);
        const n = WF.sel ? wfNodeOf(WF.sel) : null;
        if (d && n) { n.path = d.path || ''; n.url = d.png || ''; wfRenderNodes(); wfRenderInsp(); wfTouch(); }
      }
    });
  }

  window.addEventListener('resize', wfPlaceActions);
}

/* 拖拽 / 连线 / 平移的全局跟手事件 */
document.addEventListener('pointermove', e => {
  if (WF.drag) {
    const d = WF.drag, n = wfNodeOf(d.id);
    if (!n) { WF.drag = null; return; }
    const dx = (e.clientX - d.sx) / WF.view.z, dy = (e.clientY - d.sy) / WF.view.z;
    if (!d.moved && Math.hypot(dx, dy) > 2) d.moved = true;
    n.x = Math.round(d.nx + dx);
    n.y = Math.round(d.ny + dy);
    const el = wfNodeEl(n.id);
    if (el) { el.style.left = n.x + 'px'; el.style.top = n.y + 'px'; }
    wfRenderEdges();
    wfPlaceActions();
    return;
  }
  if (WF.link) {
    wfDrawTemp(e.clientX, e.clientY);
    const t = document.elementFromPoint(e.clientX, e.clientY);
    document.querySelectorAll('.wf-port.hot').forEach(p => p.classList.remove('hot'));
    const pin = t && t.closest ? t.closest('.wf-port.in') : null;
    if (pin) pin.classList.add('hot');
    return;
  }
  if (WF.pan) {
    WF.view.x = WF.pan.vx + (e.clientX - WF.pan.sx);
    WF.view.y = WF.pan.vy + (e.clientY - WF.pan.sy);
    wfApplyView();
  }
});

document.addEventListener('pointerup', e => {
  if (WF.link) {
    const t = document.elementFromPoint(e.clientX, e.clientY);
    const pin = t && t.closest ? t.closest('.wf-port.in') : null;
    const from = WF.link.from;
    WF.link = null;
    if (pin) {
      const toEl = pin.closest('.wf-node');
      if (toEl) {
        wfSnap();
        if (wfConnect(from, toEl.dataset.id, pin.dataset.port)) { wfRenderAll(); wfTouch(); }
        else WF.hist.pop();
      }
    }
    document.querySelectorAll('.wf-port.hot').forEach(p => p.classList.remove('hot'));
    wfRenderEdges();
  }
  if (WF.drag) {
    const d = WF.drag;
    document.querySelectorAll('.wf-node.dragging').forEach(el => el.classList.remove('dragging'));
    if (d.moved) { wfPushSnap(d.snap); wfTouch(); }
    WF.drag = null;
  }
  if (WF.pan) { WF.pan = null; $('#wfCanvas')?.classList.remove('panning'); }
});

document.addEventListener('keydown', e => {
  if (!WF.open) return;
  const tag = (e.target.tagName || '').toLowerCase();
  if (tag === 'input' || tag === 'textarea' || tag === 'select') return;
  if (e.code === 'Space' && !WF.space) { WF.space = true; $('#wfCanvas')?.classList.add('space'); }
  if (e.key === 'Delete' || e.key === 'Backspace') {
    if (WF.sel) { e.preventDefault(); wfDelNode(WF.sel); }
    else if (WF.selEdge) { e.preventDefault(); wfDelEdge(WF.selEdge); }
  } else if (e.key === 'Escape') {
    if (!$('#wfViewer')?.classList.contains('hidden')) { wfCloseViewer(); return; }
    if (!$('#wfList')?.classList.contains('hidden')) { $('#wfList')?.classList.add('hidden'); return; }
    if (WF.sel) { wfSelect(null); return; }
    wfClose();
  } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'z') {
    e.preventDefault(); wfUndo();
  }
});

document.addEventListener('keyup', e => {
  if (e.code === 'Space') { WF.space = false; $('#wfCanvas')?.classList.remove('space'); }
});

wire();
wfInit();     // 视频工作流画布的绑定（浮层默认隐藏，绑定本身无副作用）
call('hybridList');   // 顶栏「登录 / 账号」要先知道当前有没有登录
paintLoginBtn();
requestCtx();   // 首屏就把上下文用量环填上，别等第一次状态推送

/* Windows 版由外壳在导航完成后推 {"ev":"uiReady"}；Photino 没有导航回调，
   由界面主动报个到（外壳收到 shellReady 会立刻回 uiReady + hostInfo）。 */
if (bridge.kind === 'photino') host({ cmd: 'shellReady' });
