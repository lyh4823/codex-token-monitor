import { readFile } from 'node:fs/promises';
import { createInterface } from 'node:readline';
import { threadId } from './usage.mjs';
import { usageFor } from './rollout.mjs';
import { liveFor } from './live.mjs';

const version = '0.6.1';
const modernVersion = '2026-07-28';
const protocols = ['2025-11-25', '2025-06-18', '2025-03-26', '2024-11-05'];
const capabilities = { tools: {}, resources: {} };
const serverInfo = { name: 'codex-token-monitor', title: 'Token 监测', version };
const staticMethods = new Set(['server/discover', 'tools/list', 'resources/list', 'resources/templates/list', 'resources/read']);
const uri = 'ui://codex-token-monitor/monitor.html';
const mimeType = 'text/html;profile=mcp-app';
const resource = { uri, mimeType, name: 'Token 监测' };
const readOnly = { readOnlyHint: true, destructiveHint: false, idempotentHint: true, openWorldHint: false };
const inputSchema = { type: 'object', properties: { threadId: { type: 'string', description: '当前本地聊天的 UUID。宿主一般会自动提供。' } }, additionalProperties: false };
const tools = [
  { name: 'open_monitor', title: 'Token 监测', description: '在当前 Codex 聊天中打开轮数、步数、累计 token、实时输出速度与缓存命中率面板。',
    inputSchema, annotations: readOnly, _meta: { ui: { resourceUri: uri, visibility: ['model', 'app'] }, 'openai/ui': { entrypoints: [{ type: 'thread' }] } } },
  { name: 'token_snapshot', title: '读取 Token 指标', description: '读取本地聊天的最近响应、本轮和累计用量、轮步数、缓存趋势与骤降、上下文和压缩历史、可见输出估速、等待时间及推理和响应均速。只返回数值与状态。',
    inputSchema, annotations: readOnly, _meta: { ui: { visibility: ['model', 'app'] } } }
];
const [template, client] = await Promise.all(['../panel/index.html', '../panel/panel.js'].map(p => readFile(new URL(p, import.meta.url), 'utf8')));
const html = template.replace('<!-- PANEL_SCRIPT -->', () => '<script>' + client + '</script>');
const resourceMeta = { ui: { prefersBorder: false, csp: { connectDomains: [], resourceDomains: [], frameDomains: [] } } };
const pending = new Map();
let liveQueue = Promise.resolve();

function sample(id, usage, identify = false) {
  const key = identify ? 'identify' : id;
  if (pending.has(key)) return pending.get(key);
  const result = liveQueue.then(() => liveFor(id, usage, identify)).catch(() => ({ status: 'unavailable', rate: null }));
  liveQueue = result.then(() => {});
  pending.set(key, result);
  result.finally(() => pending.delete(key));
  return result;
}

function callingThread(meta) {
  if (!meta || typeof meta !== 'object') return null;
  for (const key of ['threadId', 'openai/threadId', 'openai/thread_id', 'codex/thread-id', 'thread_id']) {
    const id = threadId(meta[key]);
    if (id) return id;
  }
  let turn = meta['x-codex-turn-metadata'];
  if (typeof turn === 'string' && turn.length < 4096) {
    try { turn = JSON.parse(turn); } catch { return null; }
  }
  return threadId(turn?.thread_id);
}

function result(value) {
  const fmt = (n, unit) => {
    if (!Number.isFinite(n)) return '—';
    if (unit === '%' && n > 0 && n < .005) return '<0.01%';
    if (unit === '%' && n >= 99.995 && n < 100) return '<100%';
    return +n.toFixed(2) + unit;
  };
  const fields = ['可见输出估速 ' + fmt(value.live?.rate, ' tok/s'), '最近响应均速 ' + fmt(value.average, ' tok/s'),
    '最近响应缓存 ' + fmt(value.response?.percent, '%'), '会话缓存 ' + fmt(value.session?.percent, '%')];
  if (value.stats) {
    const s = value.stats, count = n => Number.isSafeInteger(n) ? n.toLocaleString('zh-CN') : '—';
    const prefix = s.partial ? '约 ' : '';
    fields.push('当前会话 ' + prefix + count(s.turns) + ' 轮 ' + count(s.steps) + ' 步（按已上报的模型响应统计）',
      '累计用量 ' + prefix + count(s.tokens) + ' token');
    if (s.compactions > 0) fields.push('已记录 ' + count(s.compactions) + ' 次压缩，其已上报用量计入累计');
    if (s.partial) fields.push('部分历史记录无法完整统计');
    for (const [name, part] of [['最近普通响应', s.last], ['本轮', s.current], ['整个会话', s]]) {
      if (!part) continue;
      fields.push(name + ' ' + count(part.tokens) + ' token（输入 ' + count(part.input) + '，输出 ' +
        count(part.output) + '，含推理 ' + count(part.reasoning) + '），' + count(part.steps) + ' 步');
    }
    const t = s.trend, c = s.context;
    fields.push('本轮缓存 ' + fmt(s.current?.percent, '%') + '，近 5 步 ' + fmt(t.five, '%') + '，近 10 步 ' + fmt(t.ten, '%'));
    if (t.drop !== null) fields.push('缓存命中率下降 ' + fmt(t.drop, ' 个百分点'));
    fields.push('上下文 ' + count(c.used) + ' / ' + count(c.capacity) + '，剩余 ' + fmt(c.remaining, '%') +
      (c.nearLimit ? '，即将到达容量上限' : ''));
    const h = s.history.at(-1);
    if (h) fields.push('最近压缩 ' + count(h.tokens) + ' token，上下文 ' + count(h.before) + ' → ' + count(h.after) +
      '，缓存率 ' + fmt(h.cacheBefore, '%') + ' → ' + fmt(h.cacheAfter, '%'));
  }
  if (value.active && !Number.isFinite(value.live?.rate)) {
    if (value.waitingForTool) fields.push('正在等待工具返回');
    else if (Number.isSafeInteger(value.waitSeconds)) fields.push('已等待 ' + value.waitSeconds + ' 秒');
  }
  if (value.reasoning) {
    const { scope, rate, tokens, durationMs } = value.reasoning;
    fields.push((scope === 'response' ? '本次推理均速' : '上次推理均速') + '约 ' + fmt(rate, ' tok/s') +
      '（' + tokens.toLocaleString('zh-CN') + ' 个推理 token / ' + (durationMs / 1000).toFixed(2) + ' 秒）');
  }
  const label = !value.threadId ? '等待绑定聊天。可以在面板输入当前聊天 ID。' :
    value.logStatus === 'ready' ? fields.join('，') :
    value.logStatus === 'loading' ? '正在读取本地用量。' : '暂时无法读取本地用量。';
  return { content: [{ type: 'text', text: label }], structuredContent: value };
}

function invalid(text, code = -32602) { return Object.assign(new Error(text), { rpcCode: code }); }

async function call(p) {
  if (!tools.some(t => t.name === p.name)) throw invalid('未知工具');
  const args = p.arguments ?? {};
  if (typeof args !== 'object' || Array.isArray(args) || Object.keys(args).some(k => k !== 'threadId')) throw invalid('不支持的参数');
  const given = threadId(args.threadId);
  if ('threadId' in args && !given) throw invalid('聊天 ID 必须是 UUID');
  const host = callingThread(p._meta);
  if (host && given && given !== host) throw invalid('该面板属于另一个聊天，请重新打开当前聊天的面板。');
  let id = host || given || threadId(process.env.CODEX_THREAD_ID);
  let source = host ? 'host' : given ? 'selected' : id ? 'environment' : 'unknown';
  if (!id && p.name === 'token_snapshot') {
    const current = await sample(null, null, true);
    if (current.threadId) { id = current.threadId; source = 'window'; }
  }
  if (!id) return result({ threadId: null, binding: 'unknown' });
  const usage = await usageFor(id);
  const live = p.name === 'open_monitor' ? { status: 'loading', rate: null } : await sample(id, usage);
  return result({ threadId: id, binding: source, ...usage, live });
}

async function dispatch(method, p) {
  switch (method) {
    case 'server/discover':
      return { supportedVersions: [modernVersion], capabilities, _meta: { 'io.modelcontextprotocol/serverInfo': serverInfo } };
    case 'initialize':
      return { protocolVersion: protocols.includes(p.protocolVersion) ? p.protocolVersion : protocols[0], capabilities, serverInfo };
    case 'ping': return {};
    case 'tools/list': return { tools };
    case 'tools/call': return call(p);
    case 'resources/list': return { resources: [{ ...resource, _meta: resourceMeta }] };
    case 'resources/templates/list': return { resourceTemplates: [] };
    case 'resources/read':
      if (p.uri !== uri) throw invalid('未知资源');
      return { contents: [{ ...resource, text: html, _meta: resourceMeta }] };
    default: throw invalid('Method not found', -32601);
  }
}

function write(data) { process.stdout.write(JSON.stringify({ jsonrpc: '2.0', ...data }) + '\n'); }
async function respond(line) {
  let msg;
  try { msg = JSON.parse(line); } catch { write({ id: null, error: { code: -32700, message: 'Parse error' } }); return; }
  if (!msg || msg.jsonrpc !== '2.0' || typeof msg.method !== 'string') return;
  if (msg.id === undefined) return;
  try {
    const data = await dispatch(msg.method, msg.params ?? {});
    if (msg.method === 'server/discover' || msg.params?._meta?.['io.modelcontextprotocol/protocolVersion'] === modernVersion) {
      data.resultType = 'complete';
      if (staticMethods.has(msg.method)) Object.assign(data, { ttlMs: 60000, cacheScope: 'public' });
    }
    write({ id: msg.id, result: data });
  } catch (err) { write({ id: msg.id, error: { code: err.rpcCode || -32603, message: err.rpcCode ? err.message : '读取本机指标失败' } }); }
}

const input = createInterface({ input: process.stdin, crlfDelay: Infinity });
input.on('line', line => { if (line.trim()) void respond(line); });
input.on('close', () => process.exit(0));
process.stdout.on('error', () => process.exit(0));
