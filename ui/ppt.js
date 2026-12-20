/* ==========================================================================
   deepsleep · PPT 画布
   --------------------------------------------------------------------------
   两块东西：
   1) 画布：素材节点（图片）、页面节点（一页幻灯片），页面之间连线决定放映顺序。
   2) 页面编辑器：把页面节点放大，从左边素材栏拖图片进来，可移动 / 缩放 / 删除。
   导出走内核 pptExport：每页渲染成整页图片，打包成 .pptx；最后一页右下角带
   「由 DeepSleep AI 生成」+ logo，页内图片右下角带「deepsleepai生成」水印。
   ========================================================================== */
(function () {
  'use strict';

  var PPT = {
    sid: 0,
    doc: null,
    list: [],
    sel: null,          // 选中的节点
    editing: null,      // 正在编辑的页面节点 id
    link: null,         // 正在拖的连线 {from, x, y}
    uploadWait: null,   // 等 pptUpload 事件的 resolver
    saveTimer: 0,
    exporting: false,
  };

  var $ = function (s) { return document.querySelector(s); };
  var el = function (tag, cls, html) {
    var d = document.createElement(tag);
    if (cls) d.className = cls;
    if (html != null) d.innerHTML = html;
    return d;
  };
  var esc = function (s) {
    return String(s == null ? '' : s).replace(/[&<>"']/g, function (c) {
      return { '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c];
    });
  };
  // 注意：S 是 app.js 里的顶层 const，不是 window.S —— 写 window.S 永远拿不到，会话号会变成 0
  var sid = function () {
    try { return (typeof S !== 'undefined' && S.conv && S.conv.sid) || 0; } catch (e) { return 0; }
  };

  /* ---------------- 打开 / 关闭 ---------------- */

  function pptOpen() {
    var layer = $('#pptLayer');
    if (!layer) return;
    layer.classList.remove('hidden');
    PPT.sid = sid();
    if (!PPT.doc) {
      // 先问列表：有就打开最近一份，没有才新建，别每点一次就多一份空演示
      PPT.awaitList = true;
      call('pptList', { sid: PPT.sid });
    } else {
      pptRender();
    }
  }

  function pptClose() {
    pptSave(true);
    $('#pptLayer')?.classList.add('hidden');
    $('#pptEditor')?.classList.add('hidden');
    PPT.editing = null;
    PPT.link = null;
  }

  function pptSerialize() {
    var d = PPT.doc;
    if (!d) return null;
    return {
      id: d.id,
      sid: d.sid,
      name: (($('#pptName') && $('#pptName').value) || d.name || '未命名演示').trim(),
      w: d.w || 1280,
      h: d.h || 720,
      nodes: (d.nodes || []).map(function (n) {
        return {
          id: n.id, type: n.type, x: n.x, y: n.y, name: n.name || '',
          bg: n.bg || '#ffffff', path: n.path || '', url: n.url || '',
          items: (n.items || []).map(function (i) {
            return { asset: i.asset, x: i.x, y: i.y, w: i.w, h: i.h };
          }),
        };
      }),
      edges: (d.edges || []).map(function (e) { return { from: e.from, to: e.to }; }),
    };
  }

  function pptSave(now) {
    if (!PPT.doc) return Promise.resolve();
    clearTimeout(PPT.saveTimer);
    var run = function () {
      var doc = pptSerialize();
      if (!doc) return Promise.resolve();
      PPT.doc.name = doc.name;
      return call('pptSave', { sid: PPT.sid, doc: doc });
    };
    if (now) return run();
    PPT.saveTimer = setTimeout(run, 500);
    return Promise.resolve();
  }

  /* ---------------- 渲染画布 ---------------- */

  function pageOf(id) {
    return (PPT.doc.nodes || []).filter(function (n) { return n.id === id; })[0];
  }
  function assets() {
    return (PPT.doc.nodes || []).filter(function (n) { return n.type === 'asset'; });
  }
  function pages() {
    return (PPT.doc.nodes || []).filter(function (n) { return n.type === 'page'; });
  }
  function assetById(id) {
    return assets().filter(function (n) { return n.id === id; })[0];
  }

  /** 页面顺序：连线成链；有多条链 / 有环时按 X 补在后面（与后端同一规则）。 */
  function orderedPages() {
    var ps = pages();
    if (ps.length <= 1) return ps;
    var ids = {};
    ps.forEach(function (p) { ids[p.id] = 1; });
    var next = {}, indeg = {};
    (PPT.doc.edges || []).forEach(function (e) {
      if (!ids[e.from] || !ids[e.to] || e.from === e.to) return;
      if (next[e.from]) return;
      next[e.from] = e.to;
      indeg[e.to] = (indeg[e.to] || 0) + 1;
    });
    var heads = ps.filter(function (p) { return !indeg[p.id]; })
                  .sort(function (a, b) { return a.x - b.x || a.y - b.y; });
    var out = [], seen = {};
    heads.forEach(function (h) {
      var cur = h;
      while (cur && !seen[cur.id]) {
        seen[cur.id] = 1; out.push(cur);
        cur = next[cur.id] ? pageOf(next[cur.id]) : null;
      }
    });
    ps.slice().sort(function (a, b) { return a.x - b.x || a.y - b.y; }).forEach(function (p) {
      if (!seen[p.id]) { seen[p.id] = 1; out.push(p); }
    });
    return out;
  }

  function pptRender() {
    var box = $('#pptNodes');
    if (!box || !PPT.doc) return;
    var d = PPT.doc;
    if ($('#pptName') && document.activeElement !== $('#pptName')) $('#pptName').value = d.name || '';
    var order = orderedPages();
    var seq = {};
    order.forEach(function (p, i) { seq[p.id] = i + 1; });

    box.innerHTML = '';
    (d.nodes || []).forEach(function (n) {
      var node = el('div', 'ppt-node ' + n.type + (PPT.sel === n.id ? ' sel' : ''));
      node.dataset.id = n.id;
      node.style.left = (n.x || 0) + 'px';
      node.style.top = (n.y || 0) + 'px';
      if (n.type === 'page') {
        node.dataset.kind = 'page';
        var inside = (n.items || []).map(function (it) {
          var a = assetById(it.asset);
          if (!a || !a.url) return '';
          return '<div class="ph" style="left:' + (it.x * 100) + '%;top:' + (it.y * 100) +
                 '%;width:' + (it.w * 100) + '%;height:' + (it.h * 100) + '%">' +
                 '<img src="' + esc(a.url) + '" alt=""></div>';
        }).join('');
        node.innerHTML =
          '<span class="pn-order">' + (seq[n.id] || 1) + '</span>' +
          '<div class="pn-head"><span class="pn-kind">页面</span>' +
          '<span class="pn-title">' + esc(n.name || ('第 ' + (seq[n.id] || 1) + ' 页')) + '</span>' +
          '<button class="pn-x" data-act="del" title="删掉这一页">✕</button></div>' +
          '<div class="pn-body"><div class="pn-thumb" style="background:' + esc(n.bg || '#fff') + '">' +
          (inside || '<div class="ppt-page-empty">空页面</div>') + '</div>' +
          '<div class="pn-meta"><span>' + (n.items || []).length + ' 张素材</span>' +
          '<button class="pn-edit" data-act="edit">放大编辑</button></div></div>' +
          '<span class="pn-port in" data-port="in"></span>' +
          '<span class="pn-port out" data-port="out" title="从这里拖到另一页，决定放映顺序"></span>';
      } else {
        node.dataset.kind = 'asset';
        node.innerHTML =
          '<div class="pn-head"><span class="pn-kind">素材</span>' +
          '<span class="pn-title">' + esc(n.name || '图片') + '</span>' +
          '<button class="pn-x" data-act="del" title="删掉这张素材">✕</button></div>' +
          '<div class="pn-body">' +
          (n.url ? '<img class="pn-asset" src="' + esc(n.url) + '" alt="">' : '<div class="pn-thumb"></div>') +
          '<div class="pn-meta"><span>拖进页面使用</span></div></div>';
      }
      box.appendChild(node);
    });

    pptEdges();
    var st = $('#pptStat');
    if (st) {
      st.textContent = pages().length + ' 页 · ' + assets().length + ' 张素材';
    }
    $('#pptHint')?.classList.toggle('hidden', (d.nodes || []).length > 0);
  }

  function pptEdges() {
    var svg = $('#pptEdges');
    if (!svg || !PPT.doc) return;
    var paths = [];
    var nodes = PPT.doc.nodes || [];
    var pos = {};
    nodes.forEach(function (n) {
      var e = document.querySelector('.ppt-node[data-id="' + n.id + '"]');
      if (e) pos[n.id] = { x: n.x || 0, y: n.y || 0, w: e.offsetWidth || 240, h: e.offsetHeight || 120 };
    });
    function line(a, b, hot) {
      if (!a || !b) return '';
      var x1 = a.x + a.w, y1 = a.y + a.h / 2, x2 = b.x, y2 = b.y + b.h / 2;
      var dx = Math.max(40, Math.abs(x2 - x1) / 2);
      return '<path class="' + (hot ? 'hot' : '') + '" d="M' + x1 + ' ' + y1 +
             ' C' + (x1 + dx) + ' ' + y1 + ' ' + (x2 - dx) + ' ' + y2 + ' ' + x2 + ' ' + y2 + '"/>';
    }
    (PPT.doc.edges || []).forEach(function (e) {
      paths.push(line(pos[e.from], pos[e.to]));
    });
    if (PPT.link) {
      var a = pos[PPT.link.from];
      if (a) {
        var x1 = a.x + a.w, y1 = a.y + a.h / 2;
        paths.push('<path class="hot" d="M' + x1 + ' ' + y1 + ' L' + PPT.link.x + ' ' + PPT.link.y + '"/>');
      }
    }
    svg.innerHTML = paths.join('');
  }

  /* ---------------- 节点拖动 / 连线 ---------------- */

  function pptBind() {
    var world = $('#pptNodes');
    if (!world) return;

    world.addEventListener('pointerdown', function (ev) {
      var nodeEl = ev.target.closest('.ppt-node');
      if (!nodeEl) return;
      var id = nodeEl.dataset.id;
      var n = pageOf(id) || assets().filter(function (a) { return a.id === id; })[0];
      if (!n) return;

      PPT.sel = id;
      Array.prototype.forEach.call(document.querySelectorAll('.ppt-node'), function (x) {
        x.classList.toggle('sel', x === nodeEl);
      });

      // 从「出」端口拖线
      var port = ev.target.closest('.pn-port.out');
      if (port) {
        var cr = $('#pptWorld').getBoundingClientRect();
        PPT.link = { from: id, x: ev.clientX - cr.left, y: ev.clientY - cr.top };
        ev.preventDefault();
        pptEdges();
        return;
      }
      if (ev.target.closest('button')) return;

      var head = ev.target.closest('.pn-head');
      if (!head) return;
      var startX = ev.clientX, startY = ev.clientY, ox = n.x || 0, oy = n.y || 0;
      var moving = false;
      function move(e2) {
        var dx = e2.clientX - startX, dy = e2.clientY - startY;
        if (!moving && Math.abs(dx) + Math.abs(dy) < 3) return;
        moving = true;
        // 画布没有滚动，1:1 跟手；节点位置落回数据里，事件里直接重画
        n.x = Math.round(ox + dx);
        n.y = Math.round(oy + dy);
        var cur = document.querySelector('.ppt-node[data-id="' + id + '"]');
        if (cur) { cur.style.left = n.x + 'px'; cur.style.top = n.y + 'px'; }
        pptEdges();
      }
      function up() {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
        if (moving) pptSave();
      }
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', up);
      ev.preventDefault();
    });

    // 拖线松开：落在某页上就接上
    document.addEventListener('pointermove', function (ev) {
      if (!PPT.link) return;
      var cr = $('#pptWorld').getBoundingClientRect();
      PPT.link.x = ev.clientX - cr.left;
      PPT.link.y = ev.clientY - cr.top;
      pptEdges();
    });
    document.addEventListener('pointerup', function (ev) {
      if (!PPT.link) return;
      var from = PPT.link.from;
      PPT.link = null;
      var hit = document.elementFromPoint(ev.clientX, ev.clientY);
      var target = hit && hit.closest ? hit.closest('.ppt-node[data-kind="page"]') : null;
      if (target) {
        var to = target.dataset.id;
        if (to && to !== from) {
          var e = PPT.doc.edges || (PPT.doc.edges = []);
          var kept = e.filter(function (x) { return x.from !== from; });
          kept.push({ from: from, to: to });
          PPT.doc.edges = kept;
          pptSave();
        }
      }
      pptRender();
    });

    // 按钮：放大编辑 / 删除页面 / 删除素材
    world.addEventListener('click', function (ev) {
      var btn = ev.target.closest('button[data-act]');
      if (!btn) return;
      var nodeEl = btn.closest('.ppt-node');
      if (!nodeEl) return;
      var id = nodeEl.dataset.id;
      if (btn.dataset.act === 'edit') { pptEditPage(id); return; }
      if (btn.dataset.act === 'del') {
        // 两段式确认：WebView2 里 window.confirm 可能被宿主吞掉，点了毫无反应
        if (btn.dataset.armed !== '1') {
          btn.dataset.armed = '1';
          btn.textContent = '确认删除';
          btn.style.color = '#c9372c';
          btn.style.width = 'auto';
          setTimeout(function () {
            if (btn.dataset.armed === '1') {
              btn.dataset.armed = '';
              btn.textContent = '✕';
              btn.style.color = '';
              btn.style.width = '';
            }
          }, 2500);
          return;
        }
        PPT.doc.nodes = (PPT.doc.nodes || []).filter(function (n) { return n.id !== id; });
        PPT.doc.edges = (PPT.doc.edges || []).filter(function (e) { return e.from !== id && e.to !== id; });
        (PPT.doc.nodes || []).forEach(function (n) {
          if (n.type !== 'page' || !n.items) return;
          n.items = n.items.filter(function (it) { return it.asset !== id; });
        });
        PPT.sel = null;
        pptRender();
        pptSave();
      }
    });
  }

  /* ---------------- 加素材 / 加页面 ---------------- */

  function nextPageX() {
    var ps = pages();
    if (!ps.length) return 360;
    var maxX = Math.max.apply(null, ps.map(function (p) { return p.x || 0; }));
    return maxX + 300;
  }
  function nextPageY() {
    var ps = pages();
    if (!ps.length) return 120;
    return ps[ps.length - 1].y || 120;
  }

  function pptAddPage() {
    var order = orderedPages();
    var last = order[order.length - 1];
    var p = {
      id: 'pg' + Math.random().toString(36).slice(2, 8),
      type: 'page',
      x: last ? (last.x || 0) + 300 : 360,
      y: last ? (last.y || 0) : 120,
      name: '第 ' + (pages().length + 1) + ' 页',
      bg: '#ffffff',
      items: [],
    };
    PPT.doc.nodes.push(p);
    if (last) {
      PPT.doc.edges = (PPT.doc.edges || []).filter(function (e) { return e.from !== last.id; });
      PPT.doc.edges.push({ from: last.id, to: p.id });
    }
    PPT.sel = p.id;
    pptRender();
    pptSave();
  }

  function pptAddAssetNode(name, path, url) {
    var as = assets();
    var n = {
      id: 'as' + Math.random().toString(36).slice(2, 8),
      type: 'asset',
      x: 40,
      y: 60 + as.length * 40,
      name: name || '图片',
      path: path || '',
      url: url || '',
      items: [],
    };
    PPT.doc.nodes.push(n);
    pptRender();
    pptSave();
    return n;
  }

  /** 读文件 → 去水印 + 打新水印 → 传到内核 uploads。 */
  function pptUploadFile(file) {
    return new Promise(function (resolve) {
      var fr = new FileReader();
      fr.onload = function () {
        pptClean(fr.result).then(function (clean) {
          var wait = function (m) { PPT.uploadWait = null; resolve(m); };
          PPT.uploadWait = wait;
          call('pptUploadImage', { name: file.name, data: clean });
          setTimeout(function () {
            if (PPT.uploadWait === wait) { PPT.uploadWait = null; resolve(null); }
          }, 30000);
        }).catch(function () { resolve(null); });
      };
      fr.onerror = function () { resolve(null); };
      fr.readAsDataURL(file);
    });
  }

  function loadImage(src) {
    return new Promise(function (res, rej) {
      var i = new Image();
      i.onload = function () { res(i); };
      i.onerror = rej;
      i.src = src;
    });
  }

  /**
   * 去水印 + 落我们的水印。
   * 原图右下角常见「AI生成」小标：用左侧同尺寸区域镜像盖住并模糊接缝；
   * 然后右下角写 deepsleepai生成。纯 canvas，本地完成，不上传原图给第三方。
   */
  function pptClean(dataUrl) {
    return loadImage(dataUrl).then(function (img) {
      var W = Math.min(1600, img.naturalWidth || img.width || 800);
      var H = Math.round(W * ((img.naturalHeight || img.height || 600) / (img.naturalWidth || img.width || 800)));
      var c = document.createElement('canvas');
      c.width = W; c.height = H;
      var x = c.getContext('2d');
      x.drawImage(img, 0, 0, W, H);

      // 先把原图拍一份快照：直接「把 canvas 画到它自己身上」加滤镜时，
      // 浏览器会边读边写，补丁里会糊出一层原水印的残影（实测踩过）。
      var snap = document.createElement('canvas');
      snap.width = W; snap.height = H;
      snap.getContext('2d').drawImage(c, 0, 0);

      // 右下角常见「AI生成」小标：用左边同尺寸区域镜像盖住。
      // 分几条横向窄带做透明度渐变（0.5 → 1），比整块硬贴的接缝轻得多。
      var rw = Math.max(24, Math.round(W * 0.24));
      var rh = Math.max(16, Math.round(H * 0.09));
      var rx = Math.max(0, W - rw), ry = Math.max(0, H - rh);
      var sx = Math.max(0, rx - rw);
      var band = Math.max(3, Math.round(rh / 6));
      x.save();
      try { x.filter = 'blur(' + Math.max(3, Math.round(W * 0.004)) + 'px)'; } catch (e) { }
      for (var yy = 0; yy < rh; yy += band) {
        var hh = Math.min(band, rh - yy);
        // 只有最上面三成做淡入（接缝），其余实心盖住：不然原水印会透出一层残影
        var a = yy < rh * 0.3 ? 0.55 + 0.45 * (yy / (rh * 0.3)) : 1;
        x.globalAlpha = a;
        x.drawImage(snap, sx, ry + yy, Math.min(rw, W - sx), hh, rx, ry + yy, Math.min(rw, W - rx), hh);
      }
      x.restore();

      var fs = Math.max(13, Math.round(W * 0.017));
      x.save();
      x.font = '600 ' + fs + 'px "Microsoft YaHei","PingFang SC",sans-serif';
      x.textAlign = 'right';
      x.textBaseline = 'bottom';
      x.fillStyle = 'rgba(255,255,255,.92)';
      x.shadowColor = 'rgba(0,0,0,.55)';
      x.shadowBlur = Math.max(2, fs * 0.22);
      x.fillText('deepsleepai生成', W - fs * 0.7, H - fs * 0.55);
      x.restore();
      return c.toDataURL('image/png');
    });
  }

  /* ---------------- 页面编辑器 ---------------- */

  function pptEditPage(pageId) {
    var page = pageOf(pageId);
    if (!page) return;
    PPT.editing = pageId;
    var ed = $('#pptEditor');
    if (!ed) return;
    ed.classList.remove('hidden');
    $('#pptEdTitle').textContent = page.name || '页面';
    $('#pptEdBg').value = page.bg || '#ffffff';
    $('#pptPage').style.background = page.bg || '#ffffff';
    pptRenderTray();
    pptRenderPage();
  }

  function pptRenderTray() {
    var box = $('#pptEdTray');
    if (!box) return;
    var list = assets();
    if (!list.length) {
      box.innerHTML = '<h5>素材</h5><div style="font-size:11.5px;color:#94a0b4;line-height:1.6">还没有素材。关掉这里，点顶部「加素材」上传图片。</div>';
      return;
    }
    box.innerHTML = '<h5>素材（拖到页面里）</h5>' + list.map(function (a) {
      return '<div class="a" draggable="true" data-aid="' + a.id + '" title="' + esc(a.name || '') + '">' +
             (a.url ? '<img src="' + esc(a.url) + '" alt="">' : '') +
             '<span>' + esc(a.name || '图片') + '</span></div>';
    }).join('');
  }

  function pptRenderPage() {
    var page = pageOf(PPT.editing);
    var box = $('#pptPage');
    if (!page || !box) return;
    box.style.background = page.bg || '#ffffff';
    box.innerHTML = '';
    if (!(page.items || []).length) {
      box.appendChild(el('div', 'ppt-page-empty', '把左边的素材拖进来'));
    }
    (page.items || []).forEach(function (it, idx) {
      var a = assetById(it.asset);
      var d = el('div', 'pl-item' + (PPT.editingItem === idx ? ' sel' : ''));
      d.dataset.idx = idx;
      d.style.left = (it.x * 100) + '%';
      d.style.top = (it.y * 100) + '%';
      d.style.width = (it.w * 100) + '%';
      d.style.height = (it.h * 100) + '%';
      d.innerHTML = (a && a.url ? '<img src="' + esc(a.url) + '" alt="">' : '') +
        '<button class="pl-x" title="从页面里移走">✕</button><span class="pl-rs" title="拖动改大小"></span>';
      box.appendChild(d);
    });
  }

  function pptBindEditor() {
    var stage = $('#pptPage');
    if (!stage) return;

    // 点一下也放进去（放页面正中）：拖拽之外的备用入口，触摸屏也顺手
    $('#pptEdTray')?.addEventListener('click', function (ev) {
      var card = ev.target.closest('.a');
      if (!card) return;
      var aid = card.dataset.aid;
      var page = pageOf(PPT.editing);
      if (!aid || !page || !assetById(aid)) return;
      page.items = page.items || [];
      var w = 0.5, h = 0.5;
      page.items.push({ asset: aid, x: 0.25, y: 0.25, w: w, h: h });
      pptRenderPage();
      pptSave();
    });

    stage.addEventListener('dragover', function (ev) {
      ev.preventDefault();
      stage.classList.add('drop-on');
    });
    stage.addEventListener('dragleave', function () { stage.classList.remove('drop-on'); });
    stage.addEventListener('drop', function (ev) {
      ev.preventDefault();
      stage.classList.remove('drop-on');
      var aid = ev.dataTransfer.getData('text/plain');
      if (!aid || !assetById(aid)) return;
      var page = pageOf(PPT.editing);
      if (!page) return;
      var r = stage.getBoundingClientRect();
      var w = 0.5, h = 0.5;
      var x = Math.min(Math.max(0, (ev.clientX - r.left) / r.width - w / 2), 1 - w);
      var y = Math.min(Math.max(0, (ev.clientY - r.top) / r.height - h / 2), 1 - h);
      page.items = page.items || [];
      page.items.push({ asset: aid, x: round3(x), y: round3(y), w: w, h: h });
      pptRenderPage();
      pptSave();
    });

    stage.addEventListener('pointerdown', function (ev) {
      var item = ev.target.closest('.pl-item');
      if (!item) return;
      var page = pageOf(PPT.editing);
      if (!page) return;
      var idx = +item.dataset.idx;
      var it = page.items[idx];
      if (!it) return;

      if (ev.target.classList.contains('pl-x')) {
        page.items.splice(idx, 1);
        PPT.editingItem = null;
        pptRenderPage();
        pptSave();
        return;
      }

      PPT.editingItem = idx;
      Array.prototype.forEach.call(stage.querySelectorAll('.pl-item'), function (x) {
        x.classList.toggle('sel', x === item);
      });

      var r = stage.getBoundingClientRect();
      var resizing = ev.target.classList.contains('pl-rs');
      var sx = ev.clientX, sy = ev.clientY, ox = it.x, oy = it.y, ow = it.w, oh = it.h;
      function move(e2) {
        var dx = (e2.clientX - sx) / r.width;
        var dy = (e2.clientY - sy) / r.height;
        if (resizing) {
          it.w = clamp(ow + dx, 0.06, 1 - ox);
          it.h = clamp(oh + dy, 0.06, 1 - oy);
        } else {
          it.x = clamp(ox + dx, 0, 1 - ow);
          it.y = clamp(oy + dy, 0, 1 - oh);
        }
        item.style.left = (it.x * 100) + '%';
        item.style.top = (it.y * 100) + '%';
        item.style.width = (it.w * 100) + '%';
        item.style.height = (it.h * 100) + '%';
      }
      function up() {
        document.removeEventListener('pointermove', move);
        document.removeEventListener('pointerup', up);
        pptSave();
      }
      document.addEventListener('pointermove', move);
      document.addEventListener('pointerup', up);
      ev.preventDefault();
    });
  }

  function clamp(v, lo, hi) { return Math.min(hi, Math.max(lo, v)); }
  function round3(v) { return Math.round(v * 1000) / 1000; }

  /* ---------------- 事件 ---------------- */

  function pptHandleEvent(m) {
    switch (m.ev) {
      case 'pptList':
        PPT.list = m.list || [];
        pptPaintList();
        if (!PPT.doc && PPT.list.length) call('pptGet', { sid: PPT.sid, pid: PPT.list[0].id });
        else if (!PPT.doc && PPT.awaitList) call('pptNew', { sid: PPT.sid });
        PPT.awaitList = false;
        return true;
      case 'ppt':
        PPT.doc = m.doc;
        PPT.sid = m.sid != null ? m.sid : PPT.sid;
        if (!$('#pptLayer')?.classList.contains('hidden')) pptRender();
        return true;
      case 'pptSaved': {
        var st = $('#pptStat');
        if (st) st.dataset.saved = m.updated || '';
        return true;
      }
      case 'pptUpload':
        if (PPT.uploadWait) PPT.uploadWait(m);
        return true;
      case 'pptExport':
        pptOnExport(m);
        return true;
      default:
        return false;
    }
  }

  function pptOnExport(m) {
    var note = $('#pptNote');
    if (!note) return;
    if (m.stage === 'start') {
      PPT.exporting = true;
      note.classList.remove('hidden');
      note.innerHTML = '<span>正在渲染 ' + (m.pages || 0) + ' 页…</span>';
      return;
    }
    if (m.stage === 'render') {
      note.innerHTML = '<span>正在渲染 ' + (m.done || 0) + ' / ' + (m.pages || 0) + ' 页…</span>';
      return;
    }
    PPT.exporting = false;
    if (m.ok && m.stage === 'done') {
      note.classList.remove('hidden');
      note.innerHTML = '<span>' + esc(m.text || '已导出') + '</span>' +
        '<button id="pptOpenOut">打开文件</button><button id="pptOpenDir">打开目录</button>';
      $('#pptOpenOut').onclick = function () { call('openPath', { path: m.path }); };
      $('#pptOpenDir').onclick = function () { call('openPath', { path: m.dir }); };
      toast(m.text || '已导出 PPT');
    } else {
      note.classList.remove('hidden');
      note.innerHTML = '<span>' + esc(m.text || '导出失败') + '</span>';
      toast(m.text || '导出失败', 'error');
    }
  }

  function pptPaintList() {
    var box = $('#pptList');
    if (!box) return;
    box.innerHTML = '<h4>我的演示</h4>' + (PPT.list || []).map(function (d) {
      return '<div class="row" data-pid="' + d.id + '"><b>' + esc(d.name || '未命名') + '</b>' +
             '<span>' + (d.pages || 0) + ' 页</span></div>';
    }).join('') + '<div class="row" id="pptNewRow"><b>新建一份</b></div>';
  }

  function pptBindTop() {
    $('#pptClose')?.addEventListener('click', pptClose);
    $('#pptBack')?.addEventListener('click', function () {
      $('#pptList')?.classList.toggle('hidden');
      call('pptList', { sid: PPT.sid });
    });
    $('#pptList')?.addEventListener('click', function (ev) {
      var row = ev.target.closest('.row');
      if (!row) return;
      if (row.id === 'pptNewRow') {
        PPT.doc = null;
        call('pptNew', { sid: PPT.sid });
        $('#pptList')?.classList.add('hidden');
        return;
      }
      if (row.dataset.pid) {
        call('pptGet', { sid: PPT.sid, pid: row.dataset.pid });
        $('#pptList')?.classList.add('hidden');
      }
    });
    $('#pptAddPage')?.addEventListener('click', pptAddPage);
    $('#pptAddAsset')?.addEventListener('click', function () { $('#pptFile')?.click(); });
    $('#pptSave')?.addEventListener('click', function () { pptSave(true).then(function () { toast('已保存'); }); });
    $('#pptExport')?.addEventListener('click', function () {
      if (!PPT.doc) { toast('还没有画布内容'); return; }
      if (!pages().length) { toast('先加一页'); return; }
      pptSave(true).then(function () {
        call('pptExport', { sid: PPT.sid, pid: PPT.doc.id });
      });
    });
    $('#pptFile')?.addEventListener('change', function (ev) {
      var files = Array.prototype.slice.call(ev.target.files || []);
      ev.target.value = '';
      if (!files.length) return;
      (function next(i) {
        if (i >= files.length) { pptRender(); return; }
        toast('正在处理素材：' + files[i].name);
        pptUploadFile(files[i]).then(function (m) {
          if (m && m.path) pptAddAssetNode(files[i].name.replace(/\.[^.]+$/, ''), m.path, m.url);
          else toast('素材上传失败：' + files[i].name, 'error');
          next(i + 1);
        });
      })(0);
    });
    $('#pptEdDone')?.addEventListener('click', function () {
      $('#pptEditor')?.classList.add('hidden');
      PPT.editing = null;
      PPT.editingItem = null;
      pptRender();
      pptSave();
    });
    $('#pptEdBg')?.addEventListener('input', function (ev) {
      var page = pageOf(PPT.editing);
      if (!page) return;
      page.bg = ev.target.value;
      $('#pptPage').style.background = page.bg;
      pptSave();
    });
    pptBindEditor();
    pptBind();
  }

  function pptInit() {
    if (!$('#pptLayer') || PPT.ready) return;
    PPT.ready = true;
    pptBindTop();
    // 事件先过 PPT，再交给主界面
    var prev = window.handleEvent;
    window.handleEvent = function (m) {
      if (pptHandleEvent(m)) return;
      return prev.apply(this, arguments);
    };
    window.openPpt = pptOpen;
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', pptInit);
  else pptInit();

  window.openPpt = pptOpen;
  // 调试 / 自测用：拿一张图进去，返回去水印 + 打水印后的 dataURL
  window.__pptClean = pptClean;
})();
