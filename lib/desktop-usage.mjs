import { createReadStream } from 'node:fs';
import { stat } from 'node:fs/promises';
import { homedir } from 'node:os';
import path from 'node:path';
import { createInterface } from 'node:readline';
import { matchVisibleReply, usageFor } from './rollout.mjs';
import { threadId } from './usage.mjs';

// The foreground document title is the desktop display name. Older thread databases
// often retain the original prompt instead. Never use a recently active thread as a guess.
const home = path.resolve(process.env.CODEX_HOME || path.join(homedir(), '.codex'));
const index = path.join(home, 'session_index.jsonl');
const normalize = s => typeof s === 'string' ? s.normalize('NFC').trim() : '';
let stamp = '', titles = new Map(), byTitle = new Map(), checked = 0;
let databaseHits = new Map();

async function refreshIndex() {
  const now = Date.now();
  if (now < checked) return;
  checked = now + 800;
  let info;
  try { info = await stat(index); } catch {
    titles.clear(); byTitle.clear(); databaseHits.clear(); stamp = ''; return;
  }
  const next = [info.ino, info.size, info.mtimeMs].join('/');
  if (stamp === next) return;
  const rows = new Map();
  const source = createReadStream(index, { encoding: 'utf8' });
  try {
    for await (const line of createInterface({ input: source, crlfDelay: Infinity })) {
      if (line.length > 32768) continue;
      let r;
      try { r = JSON.parse(line); } catch { continue; }
      const id = threadId(r?.id);
      if (id && typeof r.thread_name === 'string') rows.set(id, normalize(r.thread_name));
    }
  } finally { source.destroy(); }
  const names = new Map();
  for (const [id, title] of rows) {
    if (!title) continue;
    if (!names.has(title)) names.set(title, []);
    names.get(title).push(id);
  }
  titles = rows; byTitle = names; stamp = next; databaseHits.clear();
}

async function fromTitle(title) {
  if (!title || title.length > 2048 || /^(?:Codex|ChatGPT|New chat|新聊天|新对话)$/i.test(title)) return [];
  await refreshIndex();
  const known = databaseHits.get(title);
  if (known && known.expires > Date.now()) return known.ids;
  const ids = new Set(byTitle.get(title) ?? []);
  for (const file of [path.join(process.env.CODEX_SQLITE_HOME || home, 'state_5.sqlite'), path.join(home, 'sqlite', 'codex-dev.db')]) {
    let db;
    try {
      const { DatabaseSync } = await import('node:sqlite');
      db = new DatabaseSync(file, { readOnly: true });
      const rows = db.prepare('SELECT id FROM threads WHERE title = ? LIMIT 32').all(title);
      if (rows.length === 32) return [];
      for (const row of rows) {
        const id = threadId(row.id);
        if (id && (!titles.has(id) || titles.get(id) === title)) ids.add(id);
      }
    } catch { /* A host may have just one of these stores. */ }
    finally { db?.close(); }
  }
  if (databaseHits.size > 48) databaseHits.clear();
  databaseHits.set(title, { ids: [...ids], expires: Date.now() + 2500 });
  return [...ids];
}

// Private parent/child stdio. A short reply suffix is requested only for duplicate titles.
for await (const line of createInterface({ input: process.stdin, crlfDelay: Infinity })) {
  let answer = { id: null };
  try {
    const request = JSON.parse(line);
    const route = threadId(request.route);
    const ids = route ? [route] : await fromTitle(normalize(request.title));
    const duplicate = ids.length > 1;
    if (duplicate) answer = { id: null, log: 'ambiguous', duplicate };
    const id = duplicate ? await matchVisibleReply(ids, request.hint) : ids[0];
    if (id) {
      const usage = await usageFor(id);
      answer = { id, duplicate, turn: usage.turnId, active: usage.active, log: usage.logStatus,
        sampledAt: usage.sampledAt, lastAt: usage.lastAt,
        response: usage.response?.percent ?? null, session: usage.session?.percent ?? null,
        stats: usage.stats,
        waitSeconds: usage.waitSeconds, waitingForTool: usage.waitingForTool, reasoning: usage.reasoning };
    }
  } catch { /* Incomplete index or a switching host window: retry on the next sample. */ }
  process.stdout.write(JSON.stringify(answer) + '\n');
}
