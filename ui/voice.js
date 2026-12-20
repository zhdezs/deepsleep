/* ==========================================================================
   deepsleep · 语音层
   --------------------------------------------------------------------------
   三件事，一个文件：
     1. 静音开关（顶栏喇叭）—— 关掉就连合成请求都不发；
     2. 语音输入（输入框麦克风）—— 浏览器录 16bit PCM，封成 WAV 交给内核识别；
     3. 打电话 —— 说一句、它答一句、答完接着听，循环到挂断。

   录音不用 MediaRecorder：它给的是 webm/opus，DeepSeek 的识别接口不收。
   这里直接拿 WebAudio 的原始采样，降采样到 16k 单声道、封 WAV —— 不依赖任何外部工具。
   ========================================================================== */
(function () {
  const V = {
    muted: false, auto: true, ttsOk: false, asrOk: false, call: false,
    voice: '', rec: false, playing: false, inCall: false, callTick: 0,
    timer: 0, seq: 0, parts: [], active: null,
    turn: false, answered: false, awaiting: false   // turn = 正在录一轮；answered = 答完了；awaiting = 已发上去等回音
  };
  window.DSVoice = V;

  const $ = s => document.querySelector(s);
  // S 是 app.js 里的顶层 const，同处一个全局作用域，这里直接用，不能声明同名变量把它遮住
  const state = () => (typeof S !== 'undefined' && S) || {};

  /* ---------------- 顶栏 / 输入框的按钮 ---------------- */
  function paintMute() {
    const btn = $('#btnMute');
    if (!btn) return;
    const iconOn = $('#icoVolOn'), iconOff = $('#icoVolOff');
    if (iconOn) iconOn.classList.toggle('hidden', V.muted);
    if (iconOff) iconOff.classList.toggle('hidden', !V.muted);
    btn.classList.toggle('on', V.muted);
    btn.dataset.tt = V.muted ? '已静音（点一下恢复）' : '静音（不再合成语音）';
  }

  function paintCallBtn() {
    const btn = $('#btnCall');
    if (btn) btn.classList.toggle('live', V.inCall);
  }

  function applyState(st) {
    if (!st) return;
    const wasMuted = V.muted;
    V.muted = !!st.muted;
    if (V.muted && !wasMuted) { stopPlayback(); hideMini(); }   // 静音 = 立刻停，不等这句话念完
    V.auto = st.auto !== false;
    V.ttsOk = !!st.ttsOk;
    V.asrOk = !!st.asrOk;
    V.voice = st.voice || '';
    V.call = !!st.call;
    paintMute();
    paintCallBtn();
  }

  /* ---------------- 录音：原始采样 → 16k 单声道 WAV ---------------- */
  const Rec = {
    ctx: null, stream: null, node: null, src: null,
    chunks: [], rate: 48000, active: false,

    async start() {
      if (this.active) return;
      this.stream = await navigator.mediaDevices.getUserMedia({
        audio: { channelCount: 1, echoCancellation: true, noiseSuppression: true, autoGainControl: true }
      });
      this.ctx = new (window.AudioContext || window.webkitAudioContext)();
      this.rate = this.ctx.sampleRate;
      this.src = this.ctx.createMediaStreamSource(this.stream);
      this.node = this.ctx.createScriptProcessor(4096, 1, 1);
      this.chunks = [];
      this.node.onaudioprocess = e => {
        if (!this.active) return;
        this.chunks.push(new Float32Array(e.inputBuffer.getChannelData(0)));
        if (window.DSVoice && window.DSVoice.onLevel) {
          let sum = 0; const d = e.inputBuffer.getChannelData(0);
          for (let i = 0; i < d.length; i += 8) sum += d[i] * d[i];
          window.DSVoice.onLevel(Math.sqrt(sum / (d.length / 8)));
        }
      };
      this.src.connect(this.node);
      this.node.connect(this.ctx.destination);
      this.active = true;
    },

    async stop() {
      this.active = false;
      try { this.node && this.node.disconnect(); } catch (e) { }
      try { this.src && this.src.disconnect(); } catch (e) { }
      try { this.stream && this.stream.getTracks().forEach(t => t.stop()); } catch (e) { }
      const rate = this.rate;
      const chunks = this.chunks;
      try { this.ctx && this.ctx.close(); } catch (e) { }
      this.ctx = null; this.node = null; this.src = null; this.stream = null; this.chunks = [];
      return b64Of(wavOf(merge(chunks), rate));
    }
  };

  function merge(chunks) {
    let n = 0;
    for (const c of chunks) n += c.length;
    const out = new Float32Array(n);
    let o = 0;
    for (const c of chunks) { out.set(c, o); o += c.length; }
    return out;
  }

  /* 线性插值降到 16k：识别接口只要 16bit PCM，采样率越低上传越快 */
  function resample(data, from, to) {
    if (from === to) return data;
    const ratio = from / to;
    const n = Math.floor(data.length / ratio);
    const out = new Float32Array(n);
    for (let i = 0; i < n; i++) {
      const p = i * ratio, i0 = Math.floor(p), i1 = Math.min(i0 + 1, data.length - 1);
      out[i] = data[i0] + (data[i1] - data[i0]) * (p - i0);
    }
    return out;
  }

  function wavOf(samples, fromRate) {
    const pcm = resample(samples, fromRate || 48000, 16000);
    const n = pcm.length;
    const buf = new ArrayBuffer(44 + n * 2);
    const v = new DataView(buf);
    const wr = (off, s) => { for (let i = 0; i < s.length; i++) v.setUint8(off + i, s.charCodeAt(i)); };
    wr(0, 'RIFF'); v.setUint32(4, 36 + n * 2, true); wr(8, 'WAVE');
    wr(12, 'fmt '); v.setUint32(16, 16, true); v.setUint16(20, 1, true); v.setUint16(22, 1, true);
    v.setUint32(24, 16000, true); v.setUint32(28, 32000, true); v.setUint16(32, 2, true); v.setUint16(34, 16, true);
    wr(36, 'data'); v.setUint32(40, n * 2, true);
    for (let i = 0; i < n; i++) {
      let s = Math.max(-1, Math.min(1, pcm[i]));
      v.setInt16(44 + i * 2, s < 0 ? s * 0x8000 : s * 0x7FFF, true);
    }
    return new Uint8Array(buf);
  }

  function b64Of(u8) {
    let s = '';
    const CH = 0x8000;
    for (let i = 0; i < u8.length; i += CH)
      s += String.fromCharCode.apply(null, u8.subarray(i, i + CH));
    return btoa(s);
  }

  /* ---------------- 语音输入（点一下开始，再点一下结束） ---------------- */
  let micBusy = false;

  async function toggleMic() {
    if (micBusy) return;
    // 通话中麦克风归通话循环管：这里再插一脚就会两边抢麦，录出来的都是半句
    if (V.inCall) { toast('通话中不用按麦克风 —— 直接说话就行，说完我会自己接。', 'warn'); return; }
    const btn = $('#btnMic');
    if (V.rec) {
      V.rec = false;
      btn && btn.classList.remove('rec');
      micBusy = true;
      try {
        const b64 = await Rec.stop();
        showMini('识别中…');
        await call('voiceAsr', { audio: b64 });
      } catch (e) {
        hideMini(); toast('录音失败：' + (e && e.message || e), 'error');
      } finally { micBusy = false; }
      return;
    }
    if (!V.asrOk) { toast('还没配语音识别：登录 DeepSeek 账号即可自动接上。', 'warn'); return; }
    try {
      await Rec.start();
      V.rec = true;
      btn && btn.classList.add('rec');
      showMini('在听… 说完点一下麦克风');
    } catch (e) {
      toast('打不开麦克风：' + (e && e.message || e) + '（检查系统麦克风权限）', 'error');
    }
  }

  /* ---------------- 播放：一段一段接着放 ---------------- */
  const Q = { list: [], busy: false };

  function enqueue(urls, opts) {
    if (!urls || !urls.length) return;
    if (V.muted && !(opts && opts.force)) return;
    Q.list.push(...urls);
    if (!Q.busy) next();
  }

  function next() {
    const url = Q.list.shift();
    if (!url) {
      Q.busy = false; V.playing = false;
      paintPlayBtn();
      // 只有「这一轮答完了」才接着录：一句话一个音频包，包与包之间不能抢麦
      if (V.inCall && V.answered) resumeCall();
      return;
    }
    Q.busy = true; V.playing = true;
    const a = new Audio(url);
    V.active = a;
    // 一段音频只推进一次：play() 被拒时 onerror 往往也会跟着触发，
    // 以前两个回调各自调 next()，队列就会一次跳掉两段（听感上像是漏了一句）。
    let done = false;
    const step = () => {
      if (done) return;
      done = true;
      V.active = null;
      next();
    };
    a.onended = a.onerror = step;
    a.play().catch(step);
  }

  function stopPlayback() {
    Q.list.length = 0;
    if (V.active) {
      try { V.active.pause(); } catch (e) { }
      try { V.active.src = ''; } catch (e) { }   // 断开网络/文件占用，别让它挂在后台
      V.active = null;
    }
    Q.busy = false; V.playing = false;
  }

  function paintPlayBtn() { /* 播放状态由按钮自身管理，这里只留钩子 */ }

  /* ---------------- 气泡上的「重播」 ---------------- */
  function syncBubbles() {
    const box = $('#msgs');
    if (!box) return;
    const items = (state().items || []);
    if (!items.length) return;
    for (const it of items) {
      if (!it.voice || !it.voice.length) continue;
      const row = box.querySelector('[data-id="' + it.id + '"]');
      if (!row) continue;
      const bubble = row.querySelector('.bubble') || row;
      if (bubble.querySelector('.msg-play')) continue;
      const btn = document.createElement('button');
      btn.className = 'msg-play';
      btn.dataset.tt = '重播这段语音（' + it.voice.length + ' 段，已存本地）';
      btn.innerHTML = '<svg class="ico" viewBox="0 0 24 24" aria-hidden="true"><path d="M8 5.5l10 6.5-10 6.5z"/></svg><span>重播</span>';
      btn.onclick = ev => {
        ev.stopPropagation();
        if (V.playing) { stopPlayback(); btn.classList.remove('playing'); return; }
        btn.classList.add('playing');
        enqueue(it.voice.slice(), { force: true });
        const t = setInterval(() => {
          if (!V.playing) { clearInterval(t); btn.classList.remove('playing'); }
        }, 400);
      };
      bubble.appendChild(btn);
    }
  }

  let syncTimer = 0;
  function scheduleSync() {
    if (syncTimer) return;
    syncTimer = setTimeout(() => { syncTimer = 0; syncBubbles(); }, 120);
  }

  /* ---------------- 打电话 ---------------- */
  function setCallState(text, dot) {
    const s = $('#callState'); if (s) s.textContent = text;
    const d = $('#callDot'); if (d) d.className = 'call-dot' + (dot ? ' ' + dot : '');
  }

  function callTimerStart() {
    V.callTick = Date.now();
    clearInterval(V.timer);
    V.timer = setInterval(() => {
      const n = Math.floor((Date.now() - V.callTick) / 1000);
      const el = $('#callTimer');
      if (el) el.textContent = String(Math.floor(n / 60)).padStart(2, '0') + ':' + String(n % 60).padStart(2, '0');
    }, 500);
  }

  async function startCall() {
    if (V.inCall) { endCall(); return; }
    if (V.muted) { toast('先关掉静音再打电话。', 'warn'); return; }
    if (!V.asrOk) { toast('打电话需要语音识别：登录 DeepSeek 账号即可。', 'warn'); return; }
    if (!V.ttsOk) { toast('打电话需要语音生成（登录 DeepSeek 账号会自动接上）。', 'warn'); return; }

    V.inCall = true;
    paintCallBtn();
    // 先告诉内核「进通话了」：它据此把语音引擎切成必须出声（即使流式朗读是关着的），
    // 否则第一句回答要等到第一轮录音传上去之后才会开口。
    call('voiceCallBegin', { conv: (state().conv && state().conv.sid) || 0 }).catch(() => { });
    // 通话条顶替输入框（就地展开，不盖全屏）
    $('#callPanel') && $('#callPanel').classList.remove('hidden');
    $('#composer') && $('#composer').classList.add('talking');
    $('#callHeard') && ($('#callHeard').textContent = '');
    $('#callSaid') && ($('#callSaid').textContent = '');
    const w = $('.call-wave'); w && w.classList.add('on');
    callTimerStart();
    // 直接开录第一句（不再先发一条空录音，那条会被界面当成「没听清」）
    setTimeout(startTurn, 80);
  }

  function endCall() {
    V.inCall = false;
    V.awaiting = false;
    V.answered = false;
    paintCallBtn();
    clearInterval(V.timer);
    stopPlayback();
    if (V.rec) { V.rec = false; Rec.stop().catch(() => { }); }
    $('#callPanel') && $('#callPanel').classList.add('hidden');
    $('#composer') && $('#composer').classList.remove('talking');
    const w = $('.call-wave'); w && w.classList.remove('on');
    call('voiceCallEnd').catch(() => { });
  }

  /* 录一句：检测到说话、然后静了 800ms 就收；8 秒没声音就重来 */
  async function recordUtterance() {
    await Rec.start();
    V.rec = true;
    setCallState('在听…', 'live');
    return new Promise(resolve => {
      let spoke = false, silence = 0, waited = 0;
      V.onLevel = rms => {
        if (rms > 0.02) { spoke = true; silence = 0; }
        else if (spoke) silence += 1;
      };
      const frame = setInterval(() => {
        waited += 120;
        if (!V.inCall) {
          clearInterval(frame); V.onLevel = null;
          // 退出通话要立刻关麦，不能留着一条「看不见的录音」在跑
          V.rec = false; Rec.stop().catch(() => { });
          resolve('');
          return;
        }
        const quiet = spoke && silence >= 7;          // 7×120ms ≈ 840ms
        const tooLong = waited > 20000;
        const noSpeech = !spoke && waited > 9000;
        if (quiet || tooLong || noSpeech) {
          clearInterval(frame); V.onLevel = null;
          // 一直没人说话：连上传都省了，直接关麦重来
          resolve(noSpeech ? finish(false) : finish(true));
        }
      }, 120);

      async function finish(hasAudio) {
        V.rec = false;
        // 两种分支都要关麦：静音那段也在占着麦克风，不关掉下一轮 start 会直接抛错
        const b64 = await Rec.stop().catch(() => '');
        return hasAudio ? b64 : '';
      }
    });
  }

  async function startTurn() {
    if (!V.inCall || V.turn) return;
    // awaiting：这一轮已经传上去、还没等到回音。没有这个锁的话，
    // 「没听清」的重试定时器和 answered 会各开一次录音，两路抢麦。
    if (V.awaiting) return;
    if (V.playing) return;                            // 还在念，等播完
    V.turn = true;
    V.answered = false;
    try {
      await runTurn();
    } finally {
      V.turn = false;
    }
  }

  async function runTurn() {
    let b64 = '';
    try {
      b64 = await recordUtterance();
    } catch (e) {
      setCallState('麦克风打不开：' + (e && e.message || e), '');
      setTimeout(() => V.inCall && startTurn(), 2000);
      return;
    }
    if (!V.inCall) return;
    if (!b64 || b64.length < 2000) { setTimeout(() => V.inCall && startTurn(), 200); return; }
    setCallState('在想…', 'think');
    V.awaiting = true;
    call('voiceCallTurn', { audio: b64, conv: (state().conv && state().conv.sid) || 0 })
      .catch(e => { V.awaiting = false; setCallState('出错：' + (e && e.message || e), ''); });
  }

  function resumeCall() {
    if (!V.inCall) return;
    setCallState('在听…', 'live');
    setTimeout(() => { if (V.inCall && !V.playing && V.answered) startTurn(); }, 150);
  }

  /* ---------------- 小条：录音 / 播放提示 ---------------- */
  let miniTimer = 0;
  function showMini(text) {
    const el = $('#voiceMini');
    $('#voiceMiniText') && ($('#voiceMiniText').textContent = text);
    el && el.classList.remove('hidden');
    clearTimeout(miniTimer);
    miniTimer = setTimeout(hideMini, 60000);
  }
  function hideMini() { const el = $('#voiceMini'); el && el.classList.add('hidden'); }

  /* ---------------- 事件 ---------------- */
  // 由 app.js 的 handleEvent 在末尾统一回调（见那边的 DSHandleEvent 扩展点）。
  // 以前这里覆盖 window.handleEvent 再转调原函数 —— 那套写法要求本文件必须晚于 app.js 执行，
  // 一旦脚本乱序（或缓存策略变了）就会被 app.js 反过来覆盖，语音事件全部丢失。
  window.DSHandleEvent = function (m) {
    switch (m.ev) {
      case 'voiceState':
        applyState(m); break;
      case 'voice': {
        // 一段合成好了：挂到那条气泡上（落盘后重开也还在），并接着播
        const it = (state().items || []).find(x => x.id === m.id);
        if (it && m.url) { it.voice = it.voice || []; if (it.voice.indexOf(m.url) < 0) it.voice.push(m.url); }
        if (m.url) {
          if (V.inCall) $('#callSaid') && (($('#callSaid').textContent += (m.text || '')));
          enqueue([m.url]);
          scheduleSync();
        }
        break;
      }
      case 'voiceSay':
        if (m.url) enqueue([m.url], { force: true });
        break;
      case 'asr':
        hideMini();
        if (m.ok) {
          const input = $('#input');
          if (input) {
            const t = (input.value || '');
            input.value = (t ? t + (t.endsWith(' ') ? '' : ' ') : '') + m.text;
            input.dispatchEvent(new Event('input', { bubbles: true }));
            input.focus();
          }
          toast('已转成文字（' + Math.round((m.ms || 0) / 100) / 10 + ' 秒）', 'info');
        } else {
          toast('没听清：' + (m.error || '识别失败'), 'error');
        }
        break;
      case 'call':
        if (m.phase === 'heard') {
          V.awaiting = false;
          $('#callHeard') && ($('#callHeard').textContent = '你：' + m.text);
          $('#callSaid') && ($('#callSaid').textContent = '');
          setCallState('在想…', 'think');
        } else if (m.phase === 'answered') {
          // 答完了：语音可能还在播，等播完 next() 会接着录音
          V.answered = true;
          V.awaiting = false;
          if (!V.playing) resumeCall();
        } else if (m.phase === 'idle') {
          // 这一轮没听清 / 录音没送到。以前这里只调 resumeCall()，而 resumeCall 要求
          // answered 为真 —— 但这一轮根本没答过，于是通话就永久停在「在听…」，再也不开麦。
          V.awaiting = false;
          $('#callHeard') && ($('#callHeard').textContent = m.silent ? '' : ('没听清' + (m.note ? '：' + m.note : '')));
          if (V.inCall) {
            setCallState('在听…', 'live');
            setTimeout(() => { if (V.inCall && !V.playing) startTurn(); }, 400);
          }
        } else if (m.phase === 'ended') {
          V.inCall = false; V.awaiting = false; paintCallBtn();
        }
        break;
      default:
        return;   // 不是语音事件：交给 app.js 自己的分支处理（它已经跑完了才轮到我们）
    }
    // 其它事件之后顺手补一次重播按钮（消息刚渲染出来时还没有它）
    scheduleSync();
  };

  /* ---------------- 绑定 ---------------- */
  function on(id, ev, fn) {
    const el = document.getElementById(id);
    if (el) el.addEventListener(ev, fn);
  }

  on('btnMute', 'click', () => call('voiceMute', { muted: !V.muted }).catch(e => uiLog('静音失败:' + e)));
  on('btnMic', 'click', toggleMic);
  on('btnCall', 'click', startCall);
  on('callEnd', 'click', endCall);
  on('callMute', 'click', () => {
    call('voiceMute', { muted: !V.muted }).catch(() => { });
    const b = $('#callMute'); if (b) b.classList.toggle('on', !V.muted);
  });
  on('voiceMiniStop', 'click', () => { stopPlayback(); hideMini(); if (V.rec) toggleMic(); });

  /* 首次进来问一次状态（内核那边是源头，静音/音色/是否登录都以它为准） */
  function boot() {
    call('voiceState').catch(() => { });
    const box = $('#msgs');
    if (box && window.MutationObserver) {
      new MutationObserver(() => scheduleSync()).observe(box, { childList: true, subtree: true });
    }
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot);
  else setTimeout(boot, 300);
})();
