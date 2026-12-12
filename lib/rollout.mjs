import { createReadStream } from 'node:fs';
import { access, readdir, realpath, stat } from 'node:fs/promises';
import { homedir } from 'node:os';
import path from 'node:path';
import { createZstdDecompress } from 'node:zlib';
import { Usage } from './usage.mjs';

const home = path.resolve(process.env.CODEX_HOME || path.join(homedir(), '.codex'));
const roots = [path.join(home, 'sessions'), path.join(home, 'archived_sessions')];
const lineLimit = 8 * 1024 * 1024;
const entries = new Map();

function inside(root, file) {
  const rel = path.relative(root, file);
  return rel !== '' && rel !== '..' && !rel.startsWith('..' + path.sep) && !path.isAbsolute(rel);
}

async function safeRollout(file) {
  if (!file || !/^rollout-.*\.jsonl(?:\.zst)?$/i.test(path.basename(file))) return null;
  try {
    const actual = await realpath(file);
    for (const root of roots) {
      const folder = await realpath(root).catch(() => null);
      if (folder && inside(folder, actual) && (await stat(actual)).isFile()) return actual;
    }
  } catch { /* An archived file can move between lookup and open. */ }
  return null;
}

async function fromIndex(id) {
  const dbDir = process.env.CODEX_SQLITE_HOME || home;
  const dbFiles = [path.join(dbDir, 'state_5.sqlite'), path.join(home, 'sqlite', 'codex-dev.db')];
  for (const file of dbFiles) {
    let db;
    try {
      await access(file);
      const { DatabaseSync } = await import('node:sqlite');
      db = new DatabaseSync(file, { readOnly: true });
      const row = db.prepare('SELECT rollout_path FROM threads WHERE id = ? LIMIT 1').get(id);
      const found = await safeRollout(row?.rollout_path);
      if (found) return found;
    } catch { /* Older stores may lack the index or use a different schema. */ }
    finally { db?.close(); }
  }
  return null;
}

async function inDirectory(dir, id) {
  const list = await readdir(dir, { withFileTypes: true }).catch(() => []);
  const names = list.filter(e => e.isFile() && e.name.toLowerCase().includes(id) && /^rollout-.*\.jsonl(?:\.zst)?$/i.test(e.name));
  for (const name of names.sort((a, b) => b.name.localeCompare(a.name))) {
    const file = await safeRollout(path.join(dir, name.name));
    if (file) return file;
  }
  return null;
}

async function locate(id) {
  const indexed = await fromIndex(id);
  if (indexed) return indexed;
  // UUIDv7 starts with the creation time in milliseconds. Include neighboring local dates.
  const epoch = Number.parseInt(id.replaceAll('-', '').slice(0, 12), 16);
  const folders = [];
  if (id[14] === '7' && Number.isFinite(epoch)) {
    for (const delta of [0, -86400000, 86400000]) {
      const day = new Date(epoch + delta).toISOString().slice(0, 10).split('-');
      for (const root of roots) folders.push(path.join(root, ...day));
    }
  }
  folders.push(roots[1]);
  const visited = new Set();
  for (const dir of folders) {
    visited.add(dir);
    const match = await inDirectory(dir, id);
    if (match) return match;
  }
  // Compatibility path for old IDs and resumed rollouts. Only traverse the date tree.
  const stack = roots.map(dir => ({ dir, depth: 0 }));
  while (stack.length) {
    const { dir, depth } = stack.pop();
    if (depth === 3) {
      if (!visited.has(dir)) {
        const match = await inDirectory(dir, id);
        if (match) return match;
      }
      continue;
    }
    const children = await readdir(dir, { withFileTypes: true }).catch(() => []);
    for (const child of children.sort((a, b) => a.name.localeCompare(b.name))) {
      if (child.isDirectory() && (depth === 0 ? /^\d{4}$/ : /^\d{2}$/).test(child.name)) {
        stack.push({ dir: path.join(dir, child.name), depth: depth + 1 });
      }
    }
  }
  return null;
}

class Lines {
  constructor(id) {
    this.usage = new Usage(id);
    this.pieces = [];
    this.bytes = 0;
    this.skipping = false;
  }

  feed(chunk) {
    let pos = 0;
    while (pos < chunk.length) {
      const end = chunk.indexOf(10, pos);
      const piece = chunk.subarray(pos, end < 0 ? chunk.length : end);
      this.bytes += piece.length;
      if (this.bytes > lineLimit) {
        this.pieces = [];
        this.skipping = true;
      }
      if (!this.skipping && piece.length) this.pieces.push(piece);
      if (end < 0) return;
      if (this.skipping) { this.usage.reasoning.recordGap(); this.usage.stats.recordGap(); }
      if (!this.skipping && this.pieces.length) {
        const line = this.pieces.length === 1 ? this.pieces[0] : Buffer.concat(this.pieces);
        const head = line.toString('utf8', 0, Math.min(512, line.length));
        if (/"type"\s*:\s*"(?:event_msg|turn_context|token_usage_record|response_item|compacted|session_meta)"/.test(head)) {
          try { this.usage.accept(JSON.parse(line.toString('utf8'))); }
          catch { this.usage.reasoning.recordGap(); this.usage.stats.recordGap(); }
        }
      }
      this.pieces = [];
      this.bytes = 0;
      this.skipping = false;
      pos = end + 1;
    }
  }
}

class Tail {
  constructor(id) {
    this.id = id;
    this.data = new Usage(id).snapshot();
    this.checked = 0;
    this.lookupAt = 0;
    this.path = null;
    this.status = 'loading';
  }

  async update() {
    const now = Date.now();
    if (now >= this.lookupAt) {
      this.path = await locate(this.id);
      this.lookupAt = now + (this.path ? 15000 : 6000);
    }
    if (!this.path) {
      this.status = 'missing';
      this.reader = null;
      return;
    }
    const info = await stat(this.path);
    const identity = [this.path, info.dev, info.ino, info.birthtimeMs].join('|');
    const packed = this.path.endsWith('.zst');
    const changed = identity !== this.identity || info.size !== this.offset || info.mtimeMs !== this.mtime;
    if (!changed && this.reader) { this.status = 'ready'; return; }
    const restart = !this.reader || identity !== this.identity || info.size <= this.offset || packed;
    const start = restart ? 0 : this.offset;
    const reader = restart ? new Lines(this.id) : this.reader;
    if (info.size > start) {
      const input = createReadStream(this.path, { start, end: info.size - 1, highWaterMark: 128 * 1024 });
      let stream = input;
      try {
        if (packed) {
          stream = createZstdDecompress();
          input.on('error', error => stream.destroy(error));
          input.pipe(stream);
        }
        for await (const chunk of stream) reader.feed(chunk);
        if (packed && reader.bytes) reader.feed(Buffer.from('\n'));
      } finally {
        input.destroy();
        if (stream !== input) stream.destroy();
      }
    }
    this.reader = reader;
    this.data = reader.usage.snapshot();
    this.offset = info.size;
    this.identity = identity;
    this.mtime = info.mtimeMs;
    this.status = 'ready';
  }

  async snapshot() {
    this.touched = Date.now();
    if (!this.pending && this.touched >= this.checked) {
      this.checked = this.touched + 400;
      this.pending = this.update().catch(() => {
        this.reader = null;
        this.lookupAt = 0;
        this.checked = Date.now() + 2000;
        this.status = 'unreadable';
      }).finally(() => { this.pending = null; });
    }
    if (this.pending) {
      let timeout;
      try {
        await Promise.race([this.pending, new Promise(resolve => { timeout = setTimeout(resolve, 120); })]);
      } finally { clearTimeout(timeout); }
    }
    const since = this.data.waitStartedAt, now = Date.now();
    const logStatus = this.pending ? 'loading' : this.status;
    if (logStatus !== 'ready') return { logStatus, sampledAt: now, active: null, stats: null,
      response: null, session: null, average: null, reasoning: null };
    return { ...this.data, logStatus, sampledAt: now,
      waitSeconds: Number.isFinite(since) && since <= now ? Math.floor((now - since) / 1000) : null };
  }
}

// Only disambiguate a small set of same-title local threads. Compare the visible
// assistant suffix in memory. Never select a candidate on recency or missing evidence.
export async function matchVisibleReply(ids, visible) {
  const suffix = text => typeof text === 'string'
    ? text.normalize('NFC').replace(/[^\p{L}\p{N}]/gu, '').slice(-64) : '';
  const needle = suffix(visible);
  if (ids.length < 2 || ids.length > 6 || needle.length < 48) return null;
  const matches = await Promise.all(ids.map(async id => {
    const file = await fromIndex(id);
    if (!file || file.endsWith('.zst')) return null;
    const info = await stat(file);
    const chunks = [];
    const start = Math.max(0, info.size - 256 * 1024);
    for await (const chunk of createReadStream(file, { start, end: info.size })) chunks.push(chunk);
    const lines = Buffer.concat(chunks).toString('utf8').split('\n');
    for (let i = lines.length - 1; i >= (start ? 1 : 0); --i) {
      if (!lines[i].trim()) continue;
      const r = JSON.parse(lines[i]);
      if (r.type !== 'response_item' || r.payload?.type !== 'message') continue;
      if (r.payload.role === 'user') return null;
      if (r.payload.role !== 'assistant') continue;
      const tail = suffix(r.payload.content?.map(c => c.text ?? '').join(''));
      return tail.length >= 48 ? tail.endsWith(needle) : null;
    }
    return null;
  }));
  if (matches.includes(null) || matches.filter(Boolean).length !== 1) return null;
  return ids[matches.indexOf(true)];
}

export async function usageFor(id) {
  let tail = entries.get(id);
  if (!tail) {
    for (const [key, value] of entries) {
      if (!value.pending && (Date.now() - value.touched > 60000 || entries.size >= 12)) entries.delete(key);
    }
    tail = new Tail(id);
    entries.set(id, tail);
  }
  return tail.snapshot();
}
