/* 手机 / 窄窗口适配：把侧栏变成抽屉。
   桌面版（Windows / Linux）窗口再宽也不显示这个按钮，行为完全不变。
   安卓壳靠 console 里的 __dsnav 消息同步抽屉状态，用来接管返回键。 */
(function () {
  'use strict';
  if (window.__dsMobileReady) return;
  window.__dsMobileReady = true;

  var topbar = document.getElementById('topbar');
  var sidebar = document.getElementById('sidebar');
  if (!topbar || !sidebar) return;

  var btn = document.createElement('button');
  btn.id = 'btnNav';
  btn.className = 'icon navbtn';
  btn.setAttribute('aria-label', '会话列表');
  btn.innerHTML = '<svg class="ico" viewBox="0 0 24 24" aria-hidden="true">' +
                  '<path d="M4 7h16M4 12h16M4 17h16"/></svg>';
  topbar.insertBefore(btn, topbar.firstChild);

  var mask = document.createElement('div');
  mask.id = 'navMask';
  document.body.appendChild(mask);

  function report(open) {
    try { console.log('__dsnav:' + (open ? 1 : 0)); } catch (e) { }
  }

  function setOpen(open) {
    document.body.classList.toggle('nav-open', !!open);
    report(!!open);
  }

  window.__dsCloseNav = function () { setOpen(false); };

  /* 安卓返回键：先关抽屉，再关设置 / 登录这类弹层，都没开才交回给系统退出。
     返回 true 表示「这次返回我处理了」。 */
  window.__dsBack = function () {
    if (document.body.classList.contains('nav-open')) { setOpen(false); return true; }

    var backs = document.querySelectorAll('.backdrop');
    for (var i = backs.length - 1; i >= 0; i--) {
      var b = backs[i];
      if (b.classList.contains('hidden') || b.style.display === 'none') continue;
      var x = b.querySelector('.modal-x');
      if (x) { x.click(); return true; }
      var btns = b.querySelectorAll('button');
      for (var j = 0; j < btns.length; j++) {
        if (/取消|关闭|稍后/.test(btns[j].textContent || '')) { btns[j].click(); return true; }
      }
      b.remove();
      return true;
    }

    var pops = document.querySelectorAll('.popover:not(.hidden)');
    if (pops.length) { pops[pops.length - 1].classList.add('hidden'); return true; }
    return false;
  };
  window.__dsToggleNav = function () { setOpen(!document.body.classList.contains('nav-open')); };

  btn.addEventListener('click', function () { window.__dsToggleNav(); });
  mask.addEventListener('click', function () { setOpen(false); });

  // 选了会话、或者点了侧栏底部的「记忆 / 技能」，抽屉就该收起来
  sidebar.addEventListener('click', function (e) {
    var t = e.target;
    if (t && t.closest && t.closest('.conv, .side-bottom button')) setOpen(false);
  });

  // 转成宽屏（平板横屏、桌面窗口拉宽）时复位，免得抽屉状态卡住
  var wide = window.matchMedia('(min-width: 781px)');
  function onChange(e) { if (e.matches) setOpen(false); }
  if (wide.addEventListener) wide.addEventListener('change', onChange);
  else if (wide.addListener) wide.addListener(onChange);
})();
