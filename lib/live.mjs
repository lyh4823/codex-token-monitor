import { connect } from 'node:net';
import { userInfo } from 'node:os';
import { threadId } from './usage.mjs';

const statuses = new Set(['streaming', 'warming', 'waiting', 'complete', 'not-visible', 'unavailable', 'loading']);
const clean = value => value.replace(/[^a-z0-9_-]/gi, '_').toLowerCase();
const empty = status => ({ status, rate: null });

function foreground() {
  const owner = clean(process.env.USERDOMAIN || '') + '.' + clean(userInfo().username);
  return new Promise(resolve => {
    const socket = connect('\\\\.\\pipe\\CodexTokenMonitor.v2.' + owner);
    let data = '', done = false;
    const timer = setTimeout(() => finish(null), 700);
    function finish(value) {
      if (done) return;
      done = true; clearTimeout(timer); socket.destroy(); resolve(value);
    }
    socket.setEncoding('utf8');
    socket.on('data', piece => {
      data += piece;
      if (data.length > 1500) return finish(null);
      if (data.includes('\n')) {
        try { finish(JSON.parse(data.slice(0, data.indexOf('\n')))); } catch { finish(null); }
      }
    });
    socket.on('error', () => finish(null));
    socket.on('close', () => finish(null));
  });
}

export async function liveFor(id, usage, identityOnly = false) {
  if (process.platform !== 'win32') return empty('unsupported');
  if (!identityOnly && usage?.logStatus !== 'ready') return empty(usage?.logStatus === 'loading' ? 'loading' : 'unavailable');
  if (!identityOnly && usage?.active === false) return empty('complete');
  const view = await foreground();
  if (!view) return empty('off');
  const activeId = threadId(view.threadId);
  if (!activeId || (!identityOnly && activeId !== id)) return empty('not-visible');
  if (identityOnly) return { ...empty('identified'), threadId: activeId };
  if (usage?.turnId && view.turn !== usage.turnId) return empty('warming');
  const status = statuses.has(view.status) ? view.status : 'unavailable';
  return { status, rate: status === 'streaming' && Number.isFinite(view.rate) && view.rate >= 0 ? view.rate : null };
}
