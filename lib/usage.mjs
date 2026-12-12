import { durationOf, ReasoningTracker } from './reasoning.mjs';
import { SessionStats } from './stats.mjs';

export const uuidPattern = /^[\da-f]{8}(?:-[\da-f]{4}){3}-[\da-f]{12}$/i;

export function threadId(value) {
  return typeof value === 'string' && uuidPattern.test(value) ? value.toLowerCase() : null;
}

function count(value) {
  return Number.isSafeInteger(value) && value >= 0 ? value : null;
}

function counts(usage) {
  if (!usage || typeof usage !== 'object') return null;
  const input = count(usage.input_tokens);
  const cached = count(usage.cached_input_tokens);
  const output = count(usage.output_tokens);
  return {
    input, cached, output,
    percent: input > 0 && cached !== null && cached <= input ? 100 * cached / input : null
  };
}

export class Usage {
  constructor(id) {
    this.id = id;
    this.stats = new SessionStats(id);
    this.reasoning = new ReasoningTracker();
    this.turn = null;
    this.active = null;
    this.response = null;
    this.session = null;
    this.at = null;
    this.duration = null;
    this.lastKind = null;
    this.lastId = null;
    this.seen = new Set();
    this.legacyKey = null;
    this.lastUsageFingerprint = null;
    this.expectedLegacy = null;
    this.resetInterval();
  }

  resetInterval() {
    this.windows = [];
    this.incomplete = false;
  }

  accept(record) {
    const p = record?.payload;
    if (!p || (p.thread_id && threadId(p.thread_id) !== this.id)) return;
    this.stats.accept(record);
    const kind = record.type === 'event_msg' ? p.type : record.type;
    const turn = typeof p.turn_id === 'string' && /^[a-zA-Z0-9_-]{1,96}$/.test(p.turn_id) ? p.turn_id : null;
    const at = Date.parse(record.timestamp);
    if (kind === 'thread_settings_applied') {
      if (this.active !== true && p.thread_settings) this.reasoning.configure(p.thread_settings);
      return;
    }
    if (kind === 'task_started' || kind === 'turn_started' || kind === 'turn_context') {
      if ((turn && turn !== this.turn) || (kind !== 'turn_context' && this.active !== true)) this.reasoning.begin(at);
      if (kind === 'turn_context' || p.model || p.collaboration_mode?.settings?.model) this.reasoning.configure(p);
      if (turn && turn !== this.turn) {
        this.turn = turn;
        this.expectedLegacy = null;
        this.active = true;
        this.resetInterval();
      } else if (kind !== 'turn_context') {
        this.active = true;
      }
      return;
    }
    if (['task_complete', 'task_completed', 'turn_complete', 'turn_completed', 'turn_aborted'].includes(kind)) {
      if (!turn || !this.turn || turn === this.turn) this.active = false;
      return;
    }
    if (turn && this.turn && turn !== this.turn && kind !== 'token_usage_record') return;
    if (this.active !== false) this.reasoning.observe(kind, p, at);
    if (kind === 'response_item' && ['function_call', 'custom_tool_call'].includes(p.type)) {
      this.incomplete = true;
      return;
    }
    if (kind === 'item_completed') {
      const type = String(p.item?.type ?? '').replaceAll('_', '').toLowerCase();
      if (!['reasoning', 'agentmessage', 'assistantmessage'].includes(type)) return;
      const start = count(p.started_at_ms), end = count(p.completed_at_ms);
      if (end !== null && this.at !== null && end <= this.at) return;
      if (start && end > start && (!this.at || start >= this.at) && this.windows.length < 1024) {
        this.windows.push([start, end]);
      } else {
        this.incomplete = true;
      }
      return;
    }
    const modern = kind === 'token_usage_record';
    if (!modern && kind !== 'token_count') return;
    const usage = modern ? p.usage : p.info?.last_token_usage;
    const last = counts(usage);
    // Context-only refreshes have already been applied to the window tracker.
    if (!last || (!modern && last.input === 0 && last.output === 0)) return;
    const total = counts(modern ? p.thread_token_usage : p.info?.total_token_usage);
    const id = modern && typeof p.response_id === 'string' ? p.response_id : null;
    const reasoningTokens = count(usage.reasoning_output_tokens);
    const key = JSON.stringify([last.input, last.cached, last.output, reasoningTokens]);
    const sameTotal = total && this.session && total.input === this.session.input && total.output === this.session.output && total.cached === this.session.cached;
    const adjacentReport = Number.isFinite(at) && this.at !== null && (at === this.at || (sameTotal && Math.abs(at - this.at) < 2500));
    let revision = id !== null && id === this.lastId && this.lastKind === 'billing';
    const totalKey = total && total.input !== null && total.output !== null ? JSON.stringify([total.input, total.cached, total.output]) : null;
    const reading = { id, key, totalKey, at, tokens: reasoningTokens, output: last.output, modern };
    const ownTurn = !turn || turn === this.turn;
    if (id && this.seen.has(id) && !revision) {
      if (ownTurn && this.reasoning.receipt?.id === id) this.reasoning.report(reading, true);
      return;
    }
    if (!modern) {
      const legacyKey = JSON.stringify([key, total?.input, total?.cached, total?.output]);
      if (this.legacyKey === legacyKey && total) return;
      this.legacyKey = legacyKey;
      // After a resume, legacy and billing counters may have different cumulative baselines.
      if (this.expectedLegacy === key && !this.windows.length && this.at !== null && Math.abs(at - this.at) < 2500) {
        this.expectedLegacy = null;
        return;
      }
    } else if (this.lastKind === 'legacy' && key === this.lastUsageFingerprint &&
               !this.windows.length && adjacentReport) {
      revision = true;
    }
    if (!revision && Number.isFinite(at) && this.at !== null && at < this.at) return;
    if (ownTurn) this.reasoning.report(reading, revision);
    if (!revision) this.duration = this.incomplete ? null : durationOf(this.windows);
    if (id) {
      this.seen.add(id);
      if (this.seen.size > 256) this.seen.delete(this.seen.values().next().value);
    }
    this.lastId = id;
    this.expectedLegacy = modern ? key : null;
    this.lastKind = modern ? 'billing' : 'legacy';
    this.lastUsageFingerprint = key;
    this.at = Number.isFinite(at) ? at : this.at;
    this.response = last;
    this.session = total;
    if (!revision) this.resetInterval();
  }

  snapshot() {
    const stats = this.stats.snapshot();
    const response = stats?.last ?? null;
    const duration = response && this.response && response.input === this.response.input &&
      response.output === this.response.output && response.cached === this.response.cached &&
      !this.stats.compactionIds.has(this.lastId) ? this.duration : null;
    const session = stats && (stats.input !== null || stats.output !== null) ? {
      input: stats.input, cached: stats.cached, output: stats.output,
      percent: stats.input > 0 && stats.cached !== null && stats.cached <= stats.input ? 100 * stats.cached / stats.input : null
    } : null;
    return {
      turnId: this.turn, active: this.active, lastAt: this.at,
      response, session, stats,
      average: duration && response.output > 0 ? response.output * 1000 / duration : null,
      durationMs: duration, ...this.reasoning.snapshot(this.active)
    };
  }
}
