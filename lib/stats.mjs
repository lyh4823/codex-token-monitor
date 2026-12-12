import { Insights } from './insights.mjs';

// Session accounting is separate from response timing. A response ID is the
// modern identity; cross-carrier aliases additionally need the same turn,
// model-output boundary, compatible usage and advancing cumulative counters.
const fields = ['input', 'output', 'cached', 'reasoning'];
const counter = n => Number.isSafeInteger(n) && n >= 0 ? n : null;
const identifier = s => typeof s === 'string' && s.length > 0 && s.length <= 512 ? s : null;
const zero = () => ({ input: 0, output: 0, cached: 0, reasoning: 0, total: 0 });

function usageOf(value) {
  if (!value || typeof value !== 'object') return null;
  const input = counter(value.input_tokens), output = counter(value.output_tokens);
  if (input === null || output === null || !Number.isSafeInteger(input + output)) return null;
  const cached = counter(value.cached_input_tokens), reasoning = counter(value.reasoning_output_tokens);
  return { input, output, total: input + output,
    cached: cached !== null && cached <= input ? cached : null,
    reasoning: reasoning !== null && reasoning <= output ? reasoning : null };
}

function combine(a, b, sign = 1) {
  const result = {};
  for (const key of fields) {
    const n = a[key] !== null && b[key] !== null ? a[key] + sign * b[key] : null;
    result[key] = Number.isSafeInteger(n) ? n : null;
  }
  result.total = result.input !== null && result.output !== null &&
    Number.isSafeInteger(result.input + result.output) ? result.input + result.output : null;
  return result;
}

const fingerprint = u => u.input + '/' + u.output;
const covers = (a, b) => a && b && a.input >= b.input && a.output >= b.output;
const compatible = (a, b) => fingerprint(a) === fingerprint(b) &&
  ['cached', 'reasoning'].every(k => a[k] === null || b[k] === null || a[k] === b[k]);

// A source's raw cumulative counter may restart. Its projected value is kept
// separately, so a smaller new counter does not hide consumption after resume.
class CounterSource {
  constructor() { this.epoch = 0; }
  preview(total, usage, at) {
    if (!total) return { valid: false, stale: false, reset: false };
    const stale = this.at !== undefined && Number.isFinite(at) && at < this.at;
    const reset = this.raw && (total.input < this.raw.input || total.output < this.raw.output);
    const change = this.raw && !reset ? combine(total, this.raw, -1) : total;
    return { valid: !stale && covers(change, usage), stale, reset: Boolean(reset) };
  }
  observe(total, usage, entry, book, at, revision = false) {
    if (!total) return null;
    const state = this.preview(total, usage, at);
    if (state.stale || (revision && this.entry !== entry)) return null;
    if (!this.raw || state.reset) {
      if (state.reset) this.epoch++;
      const anchor = entry?.end || book;
      this.value = covers(total, anchor) ? total : anchor;
    } else {
      this.value = combine(this.value, combine(total, this.raw, -1));
      // A verified alias anchors both counters at the same physical response.
      if (entry?.end && entry.latest && covers(entry.end, this.value)) this.value = entry.end;
    }
    this.raw = total; this.entry = entry;
    if (Number.isFinite(at)) this.at = at;
    return this.value;
  }
  rebase(total, book, at) {
    this.epoch++; this.raw = total; this.value = book; this.entry = null;
    if (Number.isFinite(at)) this.at = at;
  }
}

export class SessionStats {
  constructor(id) {
    this.id = id;
    this.turns = new Set();
    this.metrics = new Insights();
    this.fallbackRows = [];
    this.modern = new Map();
    this.legacy = new Map();
    this.pendingModern = new Map();
    this.pendingLegacy = new Map();
    this.compactionIds = new Set();
    this.modernCounter = new CounterSource();
    this.legacyCounter = new CounterSource();
    this.baseline = zero();
    this.fallbackTurn = 0;
    this.groupNumber = 0;
    this.running = false;
    this.seenRecord = false;
    this.gap = false;
    this.unclassifiedCompaction = false;
    this.dirty = true;
  }

  recordGap() { this.gap = true; this.dirty = true; }
  rememberTurn(value) {
    const turn = identifier(value);
    if (turn) this.turns.add(turn);
    return turn;
  }
  book() { return combine(this.metrics.all.sum(), this.baseline); }
  reconcile(value) {
    const sum = this.metrics.all.sum(), book = combine(sum, this.baseline);
    if (!value || value.total <= book.total) return book;
    if (!covers(value, book)) { this.recordGap(); return book; }
    this.baseline = combine(value, sum, -1);
    for (const k of ['cached', 'reasoning']) if (this.baseline[k] < 0) this.baseline[k] = null;
    return combine(sum, this.baseline);
  }

  resolveFallback(turn) {
    if (!this.running || !this.turn?.startsWith('@legacy-turn-')) return;
    const fallback = this.turn;
    this.turns.delete(fallback);
    if (this.group?.turn === fallback) this.group.turn = turn;
    for (const entry of this.fallbackRows) this.metrics.revise(entry, { turn });
    this.fallbackRows = [];
    this.turn = turn;
  }

  outputBoundary() {
    if (this.outputOpen) return;
    this.group = { id: ++this.groupNumber, turn: this.turn || null, evidence: true };
    this.outputOpen = true;
  }
  context(side, turn) {
    if (!this.group || this.group.turn !== turn || this.group[side]) {
      this.group = { id: ++this.groupNumber, turn, evidence: false };
    }
    this.group[side] = true;
    return { group: this.group.id, evidence: this.group.evidence };
  }

  enqueue(entry, side) {
    const pending = side === 'modern' ? this.pendingModern : this.pendingLegacy;
    const key = fingerprint(entry.usage);
    entry.waiting = side; entry.waitKey = key;
    if (!pending.has(key)) pending.set(key, new Set());
    pending.get(key).add(entry);
    if (this.group?.id === entry.group && this.group.turn === entry.turn) this.group[side + 'Entry'] = entry;
  }
  candidates(usage, side) {
    const pending = side === 'modern' ? this.pendingModern : this.pendingLegacy;
    return Array.from(pending.get(fingerprint(usage)) || []).filter(e =>
      e.waiting === side && e.waitKey === fingerprint(usage) &&
      !this.compactionIds.has(e.id));
  }
  take(usage, side, turn, context, valid) {
    const matches = this.candidates(usage, side).filter(e =>
      compatible(e.usage, usage) && turn && e.turn === turn && context.evidence && e.evidence &&
      e.group === context.group && valid && e.valid);
    if (matches.length !== 1) return null;
    const pending = side === 'modern' ? this.pendingModern : this.pendingLegacy;
    const bucket = pending.get(matches[0].waitKey);
    bucket.delete(matches[0]);
    if (!bucket.size) pending.delete(matches[0].waitKey);
    matches[0].waiting = null;
    return matches[0];
  }
  ambiguity(entry, side) {
    const candidates = new Set(this.candidates(entry.usage, side));
    const contextual = this.group?.[side + 'Entry'];
    if (contextual?.waiting === side && entry.group === contextual.group &&
        !this.compactionIds.has(contextual.id)) candidates.add(contextual);
    for (const other of candidates) {
      if (entry.turn && other.turn && entry.turn !== other.turn) continue;
      if (entry.evidence && other.evidence && entry.group !== other.group) continue;
      // An unproved legacy alias is kept for diagnostics, not added to modern
      // usage. It is not silently declared to be the same physical response.
      const legacy = entry.id ? other : entry;
      if (legacy === entry) legacy.suppressed = true;
      else if (!legacy.suppressed) this.metrics.revise(legacy, { suppressed: true });
      this.recordGap();
    }
  }
  newEntry(usage, turn, id, context, valid, side) {
    const entry = { usage, turn, id, ...context, valid, latest: true, compact: this.compactionIds.has(id) };
    this.ambiguity(entry, side === 'modern' ? 'legacy' : 'modern');
    if (!entry.suppressed) {
      if (this.latest) this.latest.latest = false;
      this.latest = entry;
    } else entry.latest = false;
    this.metrics.append(entry);
    if (turn?.startsWith('@legacy-turn-')) this.fallbackRows.push(entry);
    this.enqueue(entry, side);
    return entry;
  }
  finish(entry, source, total, at, revision = false) {
    const before = this.book();
    if (entry.latest && !entry.suppressed) entry.end = before;
    const value = source.observe(total, entry.usage, entry, before, at, revision);
    if (!entry.suppressed) {
      const after = this.reconcile(value);
      if (entry.latest) entry.end = after;
    } else source.rebase(total, before, at);
    if (!revision) this.outputOpen = false;
  }

  acceptModern(p, at) {
    if (p.thread_id && (typeof p.thread_id !== 'string' || p.thread_id.toLowerCase() !== this.id)) return;
    const id = identifier(p.response_id), usage = usageOf(p.usage);
    if (!id || !usage) { this.recordGap(); return; }
    const turn = this.rememberTurn(p.turn_id) || this.turn, total = usageOf(p.thread_token_usage);
    if (turn && !turn.startsWith('@legacy-turn-')) {
      this.resolveFallback(turn);
      if (!this.turn || (!this.running && !this.modern.has(id) && !this.compactionIds.has(id))) this.turn = turn;
    }
    const state = this.modernCounter.preview(total, usage, at);
    let entry = this.modern.get(id);
    if (entry) {
      const same = compatible(entry.usage, usage) &&
        fields.every(k => entry.usage[k] === usage[k]);
      if (same) {
        const source = this.modernCounter;
        if (source.entry === entry && total && fields.some(k => total[k] !== source.raw?.[k])) {
          this.finish(entry, source, total, at, true);
        }
        return;
      }
      this.metrics.revise(entry, { usage });
      this.finish(entry, this.modernCounter, total, at, true);
      return;
    }
    const context = this.context('modern', turn);
    entry = this.take(usage, 'legacy', turn, context, state.valid);
    if (entry) {
      this.metrics.revise(entry, { id, usage, suppressed: false, compact: this.compactionIds.has(id) });
    } else {
      // Recovered old receipts can already be contained in a retained baseline.
      if (state.stale) {
        if (covers(this.baseline, usage)) this.baseline = combine(this.baseline, usage, -1);
        this.recordGap();
      }
      entry = this.newEntry(usage, turn, id, context, state.valid, 'modern');
    }
    this.modern.set(id, entry);
    if (!state.valid) this.recordGap();
    this.finish(entry, this.modernCounter, total, at);
  }

  acceptLegacy(p, at) {
    const total = usageOf(p.info?.total_token_usage), usage = usageOf(p.info?.last_token_usage);
    if (!usage || !usage.total) return; // Context-size/compaction refresh, not a response.
    if (!total || !covers(total, usage)) { this.recordGap(); return; }
    const source = this.legacyCounter, state = source.preview(total, usage, at);
    if (state.stale) return;
    const turn = this.rememberTurn(p.turn_id) || this.turn || null;
    if (turn && !turn.startsWith('@legacy-turn-')) {
      this.resolveFallback(turn);
      if (!this.turn) this.turn = turn;
    }
    const pendingAlias = this.candidates(usage, 'modern').some(e => compatible(e.usage, usage) && turn && e.turn === turn &&
      e.evidence && this.group?.evidence && e.group === this.group.id && e.valid);
    if (state.reset && !this.outputOpen && !pendingAlias) {
      source.rebase(total, this.book(), at);
      this.recordGap();
      return;
    }
    const epoch = source.epoch + (state.reset ? 1 : 0);
    const key = epoch + '/' + (turn || '') + '/' + fingerprint(total);
    if (this.legacy.has(key)) return;
    // The same cumulative counter may be re-emitted in a later turn.
    if (!state.reset && source.raw && fingerprint(source.raw) === fingerprint(total)) return;
    const context = this.context('legacy', turn);
    let entry = this.take(usage, 'modern', turn, context, state.valid);
    if (!entry) entry = this.newEntry(usage, turn, null, context, state.valid, 'legacy');
    this.legacy.set(key, entry);
    if (!state.valid) this.recordGap();
    this.finish(entry, source, total, at);
  }

  accept(record) {
    const p = record?.payload;
    if (!p || (p.thread_id && (typeof p.thread_id !== 'string' || p.thread_id.toLowerCase() !== this.id))) return;
    const kind = record.type === 'event_msg' ? p.type : record.type;
    const at = Date.parse(record.timestamp);
    if (kind === 'session_meta') { this.seenRecord = true; this.dirty = true; return; }
    if (kind === 'response_item') {
      if (p.type === 'reasoning' || ['function_call', 'custom_tool_call', 'local_shell_call'].includes(p.type) ||
          (p.type === 'message' && p.role === 'assistant')) this.outputBoundary();
      return;
    }
    if (['task_started', 'turn_started', 'turn_context'].includes(kind)) {
      this.seenRecord = true; this.dirty = true;
      this.metrics.observe(kind, p, at);
      const turn = identifier(p.turn_id);
      if (turn) {
        this.resolveFallback(turn);
        if (turn !== this.turn) { this.group = null; this.outputOpen = false; }
        this.turn = this.rememberTurn(turn);
      } else if (kind !== 'turn_context' && !this.running) {
        this.turn = '@legacy-turn-' + ++this.fallbackTurn;
        this.fallbackRows = [];
        this.turns.add(this.turn); this.group = null; this.outputOpen = false;
      }
      if (kind !== 'turn_context' || turn) this.running = true;
      return;
    }
    if (['task_complete', 'task_completed', 'turn_complete', 'turn_completed', 'turn_aborted'].includes(kind)) {
      if (!p.turn_id || p.turn_id === this.turn) { this.running = false; this.outputOpen = false; }
      return;
    }
    if (kind === 'compacted') {
      this.seenRecord = true; this.dirty = true;
      const id = identifier(p.compaction_response_id);
      const key = id || identifier(p.window_id) || identifier(record.timestamp);
      if (key) this.metrics.compact(key, id, at, this.modern.get(id)); else this.recordGap();
      if (id) {
        this.compactionIds.add(id);
        const entry = this.modern.get(id);
        if (entry) entry.waiting = null;
        if (p.latest_token_usage_record?.response_id === id) this.acceptModern(p.latest_token_usage_record, at);
      } else this.unclassifiedCompaction = true;
      return;
    }
    if (kind !== 'token_usage_record' && kind !== 'token_count') return;
    this.seenRecord = true; this.dirty = true;
    if (kind === 'token_usage_record') this.acceptModern(p, at);
    else {
      this.metrics.observe(kind, p, at);
      this.acceptLegacy(p, at);
    }
  }

  snapshot() {
    if (!this.seenRecord) return null;
    if (!this.dirty) return this.cached;
    const { all, legacy, compressed, events } = this.metrics;
    const tokens = this.book();
    const hasUsage = all.count > 0 || this.baseline.total > 0;
    const partial = this.gap || this.unclassifiedCompaction || this.baseline.total > 0 ||
      this.compactionIds.size > compressed.count || (hasUsage && !this.turns.size) || tokens.total === null;
    const cached = counter(tokens.cached), reasoning = counter(tokens.reasoning);
    this.cached = {
      turns: this.turns.size || (hasUsage ? null : 0),
      steps: all.count ? all.steps : hasUsage ? null : 0,
      tokens: hasUsage ? counter(tokens.total) : null,
      input: hasUsage ? counter(tokens.input) : null, output: hasUsage ? counter(tokens.output) : null,
      cached: cached !== null && cached <= tokens.input ? cached : null,
      reasoning: reasoning !== null && reasoning <= tokens.output ? reasoning : null,
      ...this.metrics.snapshot(this.turn, this.modern),
      compactions: events.size,
      compactionTokens: compressed.count ? compressed.sum().total : events.size ? null : 0,
      partial, source: this.modern.size ? (legacy ? 'mixed' : 'modern') : hasUsage ? 'legacy' : 'none'
    };
    this.dirty = false;
    return this.cached;
  }
}
