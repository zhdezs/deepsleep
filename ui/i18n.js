/*!
 * deepsleep 界面语言包
 *
 * 设计取向：**用中文原文当 key**，不另造 key。
 * 理由很实际：界面里 600 多处文案，造 key（chat.send、menu.upload…）要改每一处调用、
 * 还容易对不上；用原文当 key 则中文侧一行都不用动，加 T() 只是包一层。
 *
 * 用法：
 *   T('重新生成')                     → 有英文就返回英文，没有原样返回
 *   <button data-t="设置">            → applyDom() 时替换 textContent
 *   <input data-tp="搜索对话">         → 替换 placeholder
 *   <button data-tt="设置">           → 替换 title
 *
 * 语言来源：config.json 的 language 字段（zh / en），由 app.js 在收到 settings 时调 setLang()。
 */
(function () {
  var EN = {
    /* ---- 顶栏 ---- */
    '检查更新': 'Check for updates',
    '发现新版本': 'Update available',
    '正在检查更新…': 'Checking for updates…',
    '已是最新版本': 'Up to date',
    '设置': 'Settings',
    '超级连接（配对码 / 远程桌面）': 'Super Link (pairing · remote desktop)',

    /* ---- 侧栏 ---- */
    '搜索对话': 'Search chats',
    '新建对话': 'New chat',
    '普通对话': 'Chat',
    '多模态设计': 'Multimodal design',
    '长期记忆': 'Long-term memory',
    '技能管理': 'Skills',
    '记忆': 'Memory',
    '技能': 'Skills',
    '还没有对话': 'No chats yet',
    '没有匹配的对话': 'No matching chats',
    '今天': 'Today',
    '昨天': 'Yesterday',

    /* ---- 输入区 ---- */
    '今天帮你做些什么？@ 添加上下文，/ 调用技能与指令': 'What can I do for you today?  @ for context, / for skills',
    '添加上下文 / 更多': 'Add context / more',
    '工具权限模式': 'Tool permission mode',
    'chat · 聊天': 'chat · talk only',
    'plan · 只规划': 'plan · plan only',
    'work · 需确认': 'work · ask first',
    'boom · 全自动': 'boom · full auto',
    '技能与指令（/）': 'Skills & commands (/)',
    '上下文用量': 'Context usage',
    'Token 用量（本会话累计）': 'Token usage (this chat)',
    '切换模型': 'Switch model',
    '模型': 'Model',
    '发送（Enter）': 'Send (Enter)',
    '发送': 'Send',
    '停止': 'Stop',
    '回到底部': 'Back to bottom',
    '任务清单': 'Task list',
    '展开 / 收起任务清单': 'Expand / collapse the task list',

    /* ---- 加号菜单 ---- */
    '上传文件': 'Upload file',
    '极速模式': 'Fast mode',
    '本地模型': 'Local model',
    '联网搜索': 'Web search',
    '思考强度': 'Thinking effort',
    '关': 'Off',
    '低': 'Low',
    '中': 'Med',
    '高': 'High',
    '重新生成': 'Regenerate',
    '清空当前对话': 'Clear this chat',
    '分工模板': 'Team template',

    /* ---- 弹层 ---- */
    '关闭': 'Close',
    '搜索模型名（flash / qwen / deepseek）': 'Search models (flash / qwen / deepseek)',
    '可用工具': 'Available tools',
    '远程桌面': 'Remote desktop',
    '返回（Esc）': 'Back (Esc)',
    '← 返回': '← Back',
    '在系统浏览器里打开': 'Open in browser',
    '在新窗口打开': 'Open in new window',
    '重新加载': 'Reload',

    /* ---- 状态行 ---- */
    '思考中…': 'Thinking…',
    '正在生成…': 'Generating…',
    '已停止': 'Stopped',
    '准备就绪': 'Ready',
    '正在连接…': 'Connecting…',
    '已断开': 'Disconnected',
    '正在读取…': 'Reading…',
    '正在执行…': 'Running…',
    '已完成': 'Done',
    '失败': 'Failed',

    /* ---- 设置 ---- */
    '通用': 'General',
    '模型': 'Model',
    '界面语言': 'Language',
    '中文': 'Chinese',
    'English': 'English',
    '跟随系统': 'Follow system',
    '保存': 'Save',
    '取消': 'Cancel',
    '应用': 'Apply',
    '确定': 'OK',
    '是': 'Yes',
    '否': 'No',

    /* ---- 提示 ---- */
    '已复制': 'Copied',
    '复制': 'Copy',
    '粘贴': 'Paste',
    '删除': 'Delete',
    '重命名': 'Rename'
  };

  var lang = 'zh';

  function T(s) {
    if (lang !== 'en') return s;
    return Object.prototype.hasOwnProperty.call(EN, s) ? EN[s] : s;
  }

  function setLang(next) {
    var v = String(next || '').toLowerCase();
    lang = v.indexOf('en') === 0 ? 'en' : 'zh';
    document.documentElement.lang = lang === 'en' ? 'en' : 'zh-CN';
    if (document.body && document.body.classList) document.body.classList.toggle('lang-en', lang === 'en');
    applyDom(document);
  }

  // 回填必须是**无条件**的：data-t 里存的才是原文，DOM 里的文字可能已经被换成英文。
  // 一旦在切换时跳过，切回中文就永远回不来（英文文本覆盖了原文，且没有第二份拷贝）。
  // T() 在 zh 下原样返回 key，所以无条件执行等价于"恢复原文"。
  function applyDom(root) {
    if (!root) return;
    var nodes = root.querySelectorAll ? root.querySelectorAll('[data-t]') : [];
    for (var i = 0; i < nodes.length; i++) {
      var el = nodes[i];
      var key = el.getAttribute('data-t');
      if (key) el.textContent = T(key);
    }
    var ph = root.querySelectorAll ? root.querySelectorAll('[data-tp]') : [];
    for (var j = 0; j < ph.length; j++) {
      var p = ph[j], pk = p.getAttribute('data-tp');
      if (pk) p.setAttribute('placeholder', T(pk));
    }
    var tt = root.querySelectorAll ? root.querySelectorAll('[data-tt]') : [];
    for (var k = 0; k < tt.length; k++) {
      var t = tt[k], tk = t.getAttribute('data-tt');
      if (tk) t.setAttribute('title', T(tk));
    }
  }

  window.DS_I18N = { T: T, setLang: setLang, applyDom: applyDom, get lang() { return lang; }, dict: EN };
  window.T = T;
})();
