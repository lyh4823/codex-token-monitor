(() => {
  'use strict';
  const el = id => document.getElementById(id);
  const pending = new Map();
  const number = new Intl.NumberFormat('zh-CN', { maximumFractionDigits: 2 });
  const count = n => Number.isSafeInteger(n) && n >= 0 ? number.format(n) : '—';
  const percent = n => !Number.isFinite(n) ? '—' : n >= 99.995 && n < 100 ? '<100%' :
    n > 0 && n < .005 ? '<0.01%' : number.format(n) + '%';
  let expiry, lastStats;
  const uuid = /[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}/i;
  let editing = false, boundByHost = false;
  let seq = 0, origin, ready = false, stopped = false, busy = false, timer, id = null, generation = 0;
  const liveMessages = {
    off: '常驻监测尚未连接。可运行「安装插件.cmd」恢复自动启动。',
    unavailable: '暂时读不到 Codex 窗口，面板将自动重连。',
    unsupported: '实时文字采样适用于 Windows 桌面版。',
    'not-visible': '请在 Codex 窗口显示这个聊天。',
    warming: '已定位回复，正在收集新的文字。',
    waiting: '等待可见回复文字增加。', complete: '本轮已结束。', loading: '正在连接采样器…',
    streaming: '正在根据当前回复新增的文字估算。'
  };

  function send(message) {
    window.parent.postMessage({ jsonrpc: '2.0', ...message }, origin && origin !== 'null' ? origin : '*');
  }
  function request(method, params) {
    const key = ++seq;
    return new Promise((resolve, reject) => {
      const timeout = setTimeout(() => { pending.delete(key); reject(Error('宿主响应超时')); }, 15000);
      pending.set(key, { resolve, reject, timeout });
      send({ id: key, method, params });
    });
  }
  function theme(ctx) {
    if (ctx?.theme === 'dark' || ctx?.theme === 'light') document.documentElement.dataset.theme = ctx.theme;
  }
  function cache(key, usage) {
    const p = usage?.percent;
    el(key).textContent = percent(p);
    el(key + '-bar').style.width = (Number.isFinite(p) ? Math.min(100, Math.max(0, p)) : 0) + '%';
    const count = n => Number.isFinite(n) ? n.toLocaleString('zh-CN') : '—';
    el(key + '-count').textContent = usage ? '缓存 ' + count(usage.cached) + ' / 输入 ' + count(usage.input) + ' token' : '等待用量';
  }
  function renderReasoning(s) {
    const wait = el('model-wait');
    let status = '';
    if (s.active === true && !Number.isFinite(s.live?.rate)) {
      if (s.waitingForTool) status = '正在等待工具返回';
      else if (Number.isSafeInteger(s.waitSeconds) && s.waitSeconds >= 0) status = '已等待 ' + number.format(s.waitSeconds) + ' 秒';
    }
    wait.textContent = status;
    wait.hidden = !status;
    const r = s.reasoning;
    const available = Number.isFinite(r?.rate) && Number.isFinite(r.durationMs) && Number.isSafeInteger(r.tokens);
    el('reasoning-block').hidden = !available;
    if (available) {
      const current = r.scope === 'response';
      el('reasoning-label').textContent = current ? '本次推理均速' : '上次推理均速';
      el('reasoning-rate').textContent = '≈' + number.format(r.rate);
      el('reasoning-basis').textContent = number.format(r.tokens) + ' 个推理 token / ' +
        (r.durationMs / 1000).toFixed(2) + ' 秒' + (current ? '' : ' · 同模型、同推理档位');
    }
  }
  function renderStats(s) {
    const count = n => Number.isSafeInteger(n) && n >= 0 ? n.toLocaleString('zh-CN') : '—';
    const prefix = s?.partial ? '≈ ' : '';
    el('session-rounds').textContent = prefix + count(s?.turns) + ' 轮 ' + count(s?.steps) + ' 步';
    el('session-tokens').textContent = prefix + count(s?.tokens);
    el('session-breakdown').textContent = s?.tokens !== null && Number.isSafeInteger(s?.tokens)
      ? '输入 ' + count(s.input) + ' · 输出 ' + count(s.output) + '（其中推理 ' + count(s.reasoning) + '）'
      : '等待读取会话用量';
    el('session-compaction').hidden = !(s?.compactions > 0);
    el('session-compaction').textContent = s?.compactions > 0 ? '已记录 ' + count(s.compactions) + ' 次压缩' +
      (Number.isSafeInteger(s.compactionTokens) ? '，已上报 ' + count(s.compactionTokens) + ' token，已计入累计。' : '，部分压缩用量尚无法配对。') : '';
    el('session-coverage').hidden = !s?.partial;
    el('session-coverage').textContent = s?.partial ? '部分历史记录无法完整统计，当前数值供参考。' : '';
  }
  function element(tag, text, style) {
    const item = document.createElement(tag);
    if (text) item.textContent = text;
    if (style) item.className = style;
    return item;
  }
  function insights(stats, session) {
    const signature = JSON.stringify(stats ?? null);
    if (lastStats === signature) return;
    lastStats = signature;
    const rows = [['用量', 'tokens'], ['命中率', 'percent'], ['输入', 'input'], ['输出', 'output'],
      ['含推理', 'reasoning'], ['步数', 'steps']];
    el('scopes').replaceChildren(...rows.map(([name, key]) => {
      const tr = element('tr');
      tr.append(element('td', name));
      for (const item of [stats?.last, stats?.current, { ...stats, percent: session?.percent }]) {
        tr.append(element('td', key === 'percent' ? percent(item?.[key]) : count(item?.[key])));
      }
      return tr;
    }));
    const t = stats?.trend, points = t?.points ?? [];
    el('samples').textContent = points.length ? '最近 ' + points.length + ' 步' : '暂无普通响应';
    el('turn-hit').textContent = percent(stats?.current?.percent);
    el('five').textContent = percent(t?.five);
    el('ten').textContent = percent(t?.ten);
    el('latest-hit').textContent = percent(stats?.last?.percent);
    el('drop').hidden = t?.drop == null;
    el('drop').textContent = t?.drop == null ? '' : '最近响应比此前 ' + Math.min(points.length - 1, 5) +
      ' 步下降 ' + number.format(t.drop) + ' 个百分点';
    el('chart').hidden = !points.length;
    el('chart').setAttribute('aria-label', '缓存命中率，由旧到新 ' + points.map(percent).join('，'));
    el('chart').replaceChildren(...points.map((value, i) => {
      const bar = element('div', '', 'bar');
      bar.title = '倒数第 ' + (points.length - i) + ' 步 ' + percent(value);
      bar.style.height = (value ?? 0) + '%';
      bar.classList.toggle('missing', value == null);
      bar.classList.toggle('warning', t.drop != null && i === points.length - 1);
      return bar;
    }));
    const c = stats?.context;
    el('remaining').textContent = '剩余 ' + percent(c?.remaining);
    el('context-count').textContent = '已用 ' + count(c?.used) + ' / 容量 ' + count(c?.capacity) + ' token';
    el('context-bar').style.width = (c?.remaining == null ? 0 : 100 - c.remaining) + '%';
    el('context-bar').classList.toggle('warning', !!c?.nearLimit);
    el('near-limit').hidden = !c?.nearLimit;
    const events = stats?.history ?? [];
    el('history-title').textContent = '压缩历史 · ' + count(stats?.compactions) + ' 次';
    el('history').replaceChildren(...events.slice().reverse().map((h, i) => {
      const item = element('div', '', 'event');
      const date = h.at == null ? '时间未知' : new Date(h.at).toLocaleString('zh-CN');
      item.append(element('b', '#' + (events.length - i) + '　' + date + ' · ' + count(h.tokens) + ' tok'),
        element('p', '上下文　' + count(h.before) + ' → ' + count(h.after)),
        element('p', '缓存率　' + percent(h.cacheBefore) + ' → ' + percent(h.cacheAfter)));
      return item;
    }));
  }
  function render(s) {
    if (!s) return;
    clearTimeout(expiry);
    if (s.logStatus === 'ready') {
      const remaining = 3000 - Math.max(0, Date.now() - (s.sampledAt ?? Date.now()));
      if (remaining <= 0) s = { threadId: s.threadId, logStatus: 'expired' };
      else expiry = setTimeout(() => render({ threadId: id, logStatus: 'expired' }), remaining);
    } else {
      s = { threadId: s.threadId, binding: s.binding, logStatus: s.logStatus };
    }
    if (s.threadId) id = s.threadId;
    el('thread').textContent = id ? id.slice(-8) : '';
    el('thread').title = id || '';
    if (s.binding === 'host' || s.binding === 'environment') boundByHost = true;
    el('binding').hidden = Boolean(id) && !editing;
    el('change').hidden = !id || boundByHost || editing;
    el('rate').textContent = Number.isFinite(s.live?.rate) ? '≈' + number.format(s.live.rate) : '—';
    el('avg').textContent = Number.isFinite(s.average) ? number.format(s.average) : '—';
    el('live').textContent = !id ? '等待识别当前聊天，或输入聊天 ID。' : liveMessages[s.live?.status] || '等待读数。';
    el('basis').textContent = Number.isFinite(s.average) && s.response
      ? s.response.output.toLocaleString('zh-CN') + ' 个输出 token / ' + (s.durationMs / 1000).toFixed(2) + ' 秒，含推理'
      : '等待可配对的输出用量与模型计时。';
    renderReasoning(s);
    renderStats(s.stats);
    insights(s.stats, s.session);
    cache('one', s.response); cache('all', s.session);
    const logText = { loading: '正在读取该聊天的用量记录。', missing: '本机尚未找到该聊天的会话日志。',
      unreadable: '暂时无法读取会话日志。', expired: '监测数据已过期，正在重新读取。' }[s.logStatus];
    el('log').hidden = !logText;
    el('log').textContent = logText || '';
    el('status').textContent = s.lastAt ? '最近用量上报 ' + new Date(s.lastAt).toLocaleTimeString('zh-CN') : '';
  }
  function schedule(ms) {
    clearTimeout(timer);
    if (ready && !stopped && !document.hidden) timer = setTimeout(poll, ms);
  }
  async function poll() {
    if (!ready || stopped || document.hidden || busy) return;
    busy = true;
    const epoch = generation;
    let wait = 650;
    try {
      const v = await request('tools/call', { name: 'token_snapshot', arguments: id ? { threadId: id } : {} });
      if (v?.isError || !v?.structuredContent) throw Error('插件暂不可用');
      if (epoch === generation) render(v.structuredContent);
      if (!id || v.structuredContent.live?.status === 'off') wait = 1500;
    } catch {
      if (epoch === generation) {
        render({ threadId: id, logStatus: 'unreadable' });
        el('live').textContent = '与插件的连接暂时中断，正在重连。';
        el('status').textContent = '等待读取最新用量。';
      }
      wait = 1600;
    } finally { busy = false; schedule(epoch === generation ? wait : 0); }
  }
  el('change').addEventListener('click', () => {
    editing = true; el('binding').hidden = false; el('change').hidden = true; el('thread-input').focus();
  });
  el('binding').addEventListener('submit', event => {
    event.preventDefault();
    const match = el('thread-input').value.trim().match(uuid);
    if (!match) { el('bind-error').textContent = '请输入有效的聊天 UUID。'; return; }
    editing = false; id = match[0].toLowerCase(); generation++; el('bind-error').textContent = ''; render({ threadId: id }); schedule(0);
  });
  window.addEventListener('message', event => {
    if (event.source !== window.parent || (origin !== undefined && origin !== event.origin)) return;
    const msg = event.data;
    if (!msg || msg.jsonrpc !== '2.0') return;
    if (msg.id !== undefined && !msg.method && pending.has(msg.id)) {
      origin = event.origin;
      const entry = pending.get(msg.id);
      pending.delete(msg.id); clearTimeout(entry.timeout);
      if (msg.error) entry.reject(Error('宿主返回错误')); else entry.resolve(msg.result);
    } else if (msg.method === 'ui/notifications/tool-result' && msg.params?.structuredContent) {
      generation++; render(msg.params.structuredContent); schedule(0);
    } else if (msg.method === 'ui/notifications/host-context-changed') {
      theme(msg.params);
    } else if (msg.method === 'ui/resource-teardown') {
      stopped = true; clearTimeout(timer); clearTimeout(expiry);
      if (msg.id !== undefined) send({ id: msg.id, result: {} });
    }
  });
  document.addEventListener('visibilitychange', () => { if (document.hidden) clearTimeout(timer); else schedule(0); });
  async function connect() {
    try {
      const host = await request('ui/initialize', { appInfo: { name: 'codex-token-monitor', version: '0.6.0' },
        appCapabilities: {}, protocolVersion: '2026-01-26' });
      theme(host?.hostContext); ready = true;
      send({ method: 'ui/notifications/initialized', params: {} }); schedule(150);
    } catch {
      el('live').textContent = '未连接到 MCP Apps 宿主，可在聊天中请求「读取 Token 指标」。';
    }
  }
  connect();
})();
