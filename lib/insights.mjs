// All aggregates consume the deduplicated entries maintained by SessionStats.
// An unknown component can become known again after a corrected receipt.
const fields = ['input', 'cached', 'output', 'reasoning'];
const valid = n => Number.isSafeInteger(n) && n >= 0;
const percent = (input, cached) => input > 0 && valid(cached) && cached <= input ? 100 * cached / input : null;
const limit = n => valid(n) && n > 0 ? n : null;

class Totals {
  constructor() {
    this.known = { input: 0, cached: 0, output: 0, reasoning: 0 };
    this.unknown = { ...this.known };
    this.count = this.steps = 0;
  }

  add(entry, sign) {
    this.count += sign;
    if (!entry.compact) this.steps += sign;
    for (const key of fields) {
      if (entry.usage[key] === null) this.unknown[key] += sign;
      else this.known[key] += sign * entry.usage[key];
    }
  }

  sum() {
    const value = {};
    for (const key of fields) value[key] = this.unknown[key] || !valid(this.known[key]) ? null : this.known[key];
    value.total = valid(value.input) && valid(value.output) && valid(value.input + value.output)
      ? value.input + value.output : null;
    return value;
  }

  view() {
    return this.count ? scope(this.sum(), this.steps) : { steps: 0 };
  }
}

function scope(usage, steps) {
  const { input, cached, output, reasoning, total } = usage;
  return { input, cached, output, reasoning, tokens: total, steps, percent: percent(input, cached) };
}

function windowRate(rows) {
  if (!rows.length || rows.some(e => !valid(e.usage.cached))) return null;
  let input = 0, cached = 0;
  for (const { usage } of rows) { input += usage.input; cached += usage.cached; }
  return percent(input, cached);
}

export class Insights {
  constructor() {
    this.all = new Totals();
    this.byTurn = new Map();
    this.rows = [];
    this.legacy = 0;
    this.compressed = new Totals();
    this.events = new Map();
    this.used = this.capacity = this.awaitingContext = null;
    this.history = null;
  }

  adjust(entry, sign) {
    if (entry.suppressed) return;
    this.all.add(entry, sign);
    if (!entry.id) this.legacy += sign;
    if (entry.compact) this.compressed.add(entry, sign);
    if (entry.turn) {
      if (!this.byTurn.has(entry.turn)) this.byTurn.set(entry.turn, new Totals());
      this.byTurn.get(entry.turn).add(entry, sign);
    }
  }

  append(entry) {
    this.rows.push(entry);
    this.adjust(entry, 1);
    if (entry.compact || (this.needsAfter && !entry.suppressed)) this.history = null;
  }

  revise(entry, changes) {
    this.adjust(entry, -1);
    Object.assign(entry, changes);
    this.adjust(entry, 1);
    this.history = null;
  }

  observe(kind, p, at) {
    if (Number.isFinite(at) && at < this.contextTime) return;
    const capacity = limit(p.info?.model_context_window ?? p.model_context_window);
    if (capacity && capacity !== this.capacity) {
      if (this.capacity) this.used = null;
      this.capacity = capacity;
    }
    if (kind !== 'token_count') return;
    // A context refresh after compaction may have zero input and output.
    const used = p.info?.last_token_usage?.total_tokens;
    if (!valid(used)) return;
    if (Number.isFinite(at)) this.contextTime = at;
    this.used = used;
    if (this.awaitingContext) {
      this.awaitingContext.after = used;
      this.awaitingContext = null;
      this.history = null;
    }
  }

  compact(key, id, at, entry) {
    if (this.events.has(key)) return;
    if (entry && !entry.compact) this.revise(entry, { compact: true });
    const event = { at: Number.isFinite(at) ? at : null, id, index: this.rows.length,
      before: this.used, after: null };
    this.events.set(key, event);
    this.awaitingContext = event;
    if (Number.isFinite(at)) this.contextTime = at;
    this.used = this.history = null;
  }

  ordinary(start, direction, stop) {
    for (let i = start; i >= 0 && i < this.rows.length && i !== stop; i += direction) {
      const entry = this.rows[i];
      if (!entry.compact && !entry.suppressed) return entry;
    }
    return null;
  }

  compactionHistory(modern) {
    if (this.history) return this.history;
    const events = [...this.events.values()];
    this.needsAfter = false;
    this.history = events.map(({ at, id, index, before, after }, i) => {
      const prev = this.ordinary(index - 1, -1, (events[i - 1]?.index ?? 0) - 1);
      const next = this.ordinary(index, 1, events[i + 1]?.index);
      if (!next && i === events.length - 1) this.needsAfter = true;
      const rate = entry => entry ? percent(entry.usage.input, entry.usage.cached) : null;
      return { at, tokens: modern.get(id)?.usage.total ?? null, before, after,
        cacheBefore: rate(prev), cacheAfter: rate(next) };
    });
    return this.history;
  }

  snapshot(turn, modern) {
    const recent = [];
    for (let i = this.rows.length - 1; i >= 0 && recent.length < 10; --i) {
      const e = this.rows[i];
      if (!e.suppressed && !e.compact) recent.push(e);
    }
    const last = recent[0] ? scope(recent[0].usage, 1) : null;
    const prior = recent.slice(1, 6);
    const base = prior.length >= 3 ? windowRate(prior) : null;
    const drop = base !== null && last?.percent != null && base - last.percent >= 20 ? base - last.percent : null;
    const trend = { five: windowRate(recent.slice(0, 5)), ten: windowRate(recent), drop,
      points: recent.map(e => percent(e.usage.input, e.usage.cached)).reverse() };
    const { used, capacity } = this;
    const remaining = used !== null && capacity ? Math.max(0, 100 * (capacity - used) / capacity) : null;
    const context = { used, capacity, remaining, nearLimit: remaining !== null && remaining <= 10 };
    return { last, current: turn ? this.byTurn.get(turn)?.view() ?? { steps: 0 } : null,
      trend, context, history: this.compactionHistory(modern) };
  }
}
