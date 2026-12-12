// Both output averages use the union of the recorded item intervals.
export function durationOf(windows) {
  let end = 0, elapsed = 0;
  for (const [start, stop] of windows.sort((a, b) => a[0] - b[0])) {
    elapsed += Math.max(0, stop - Math.max(start, end));
    end = Math.max(end, stop);
  }
  return elapsed >= 100 ? elapsed : null;
}

function label(value) {
  return typeof value === 'string' && value.length <= 256 ? value.trim() || null : null;
}

function profileOf(settings) {
  const fallback = settings?.collaboration_mode?.settings;
  const model = label(settings?.model) || label(fallback?.model);
  const effort = label(settings?.effort) || label(settings?.reasoning_effort) ||
    (model === label(fallback?.model) ? label(fallback?.reasoning_effort) : null);
  return model && effort ? JSON.stringify([model, effort.toLowerCase()]) : null;
}

function validTime(value) { return Number.isSafeInteger(value) && value > 0; }

const calls = new Set(['function_call', 'custom_tool_call', 'local_shell_call']);
const outputs = new Set(['function_call_output', 'custom_tool_call_output', 'local_shell_call_output']);

// One instance per chat. Usage accepts/deduplicates the usage carriers before passing a receipt here.
export class ReasoningTracker {
  constructor() {
    this.history = new Map();
    this.begin(null);
  }

  begin(at) {
    this.profile = null;
    this.receipt = null;
    this.boundary = validTime(at) ? at : null;
    this.waitSince = this.boundary;
    this.tools = new Set();
    this.unnamedTools = 0;
    this.settled = false;
    this.lastMessage = null;
    this.resetTiming();
  }

  resetTiming() {
    this.timed = new Map();
    this.wireIds = new Set();
    this.unnamedWire = 0;
    this.badTiming = false;
    this.itemResponse = null;
    this.hadCall = false;
    this.unbilledReturn = null;
    this.crossedRequest = false;
  }

  recordGap() {
    this.badTiming = true;
    this.waitSince = null;
    this.settled = false;
  }

  configure(settings) {
    const next = profileOf(settings);
    if (this.profile !== next && (this.timed.size || this.wireIds.size || this.unnamedWire)) this.badTiming = true;
    this.profile = next;
  }

  get inTool() { return this.tools.size > 0 || this.unnamedTools > 0; }

  toolEvent(type, item, at) {
    const id = label(item.call_id) || label(item.id);
    if (calls.has(type)) {
      if (id) this.tools.add(id);
      else this.unnamedTools++;
      this.hadCall = true;
      this.settled = false;
      this.waitSince = null;
    } else if (outputs.has(type)) {
      if (!id || !this.tools.delete(id)) {
        if (!this.unnamedTools) return;
        this.unnamedTools--;
      }
      if (!this.inTool) {
        this.waitSince = validTime(at) ? at : null;
        if (this.hadCall) this.unbilledReturn = this.waitSince;
        this.settled = false;
      }
    }
  }

  messageDone(item, at) {
    const id = label(item.id);
    if (this.inTool || this.settled || (id && this.lastMessage === id)) return;
    this.lastMessage = id;
    const interim = item.phase === 'commentary' || item.phase === 'partial_answer';
    this.waitSince = interim && validTime(at) ? at : null;
  }

  observe(kind, p, at) {
    if (kind === 'response_item') {
      if (p.type === 'reasoning') {
        const id = label(p.id);
        if (id && this.wireIds.size < 1024) this.wireIds.add(id);
        else if (!id) this.unnamedWire++;
        else this.badTiming = true;
      } else if (p.type === 'message' && p.role === 'assistant') {
        this.messageDone(p, at);
      } else {
        if (calls.has(p.type) && this.unbilledReturn !== null) this.crossedRequest = true;
        this.toolEvent(p.type, p, at);
      }
      return;
    }
    if (kind === 'model_rerouted' || kind === 'model_reroute') {
      // A routed model can use a different effort default. Require a fresh explicit pair.
      this.configure({ model: p.to_model ?? p.toModel, reasoning_effort: p.reasoning_effort });
      return;
    }
    if (kind !== 'item_completed') return;
    const type = String(p.item?.type ?? '').replaceAll('_', '').toLowerCase();
    if (type === 'agentmessage' || type === 'assistantmessage') {
      if (this.unbilledReturn !== null && p.started_at_ms >= this.unbilledReturn) this.crossedRequest = true;
      this.messageDone(p.item, validTime(p.completed_at_ms) ? p.completed_at_ms : at);
      return;
    }
    if (type !== 'reasoning') return;
    const id = label(p.item?.id);
    const start = p.started_at_ms, end = p.completed_at_ms;
    if (!validTime(start) || !validTime(end) || end < start || (this.boundary && start < this.boundary) ||
        (this.timed.size >= 1024 && !this.timed.has(id))) {
      this.badTiming = true;
      return;
    }
    if (this.unbilledReturn !== null && start >= this.unbilledReturn) this.crossedRequest = true;
    if (this.settled && !this.inTool && this.waitSince === null) this.waitSince = start;
    const response = label(p.response_id) || label(p.item?.response_id);
    if (response) {
      if (this.itemResponse && response !== this.itemResponse) this.badTiming = true;
      this.itemResponse = response;
    }
    this.timed.set(id ?? this.timed.size, [start, end]);
    this.settled = false;
  }

  duration(id, at) {
    if (this.badTiming || this.crossedRequest || !this.timed.size || !validTime(at) ||
        (id && this.itemResponse && id !== this.itemResponse) ||
        this.wireIds.size + this.unnamedWire > this.timed.size) return null;
    for (const wireId of this.wireIds) if (!this.timed.has(wireId)) return null;
    const spans = [...this.timed.values()];
    return spans.some(([, end]) => end > at) ? null : durationOf(spans);
  }

  setSample(receipt, tokens, output) {
    const old = receipt.sample;
    if (old && receipt.profile && this.history.get(receipt.profile) === old) {
      if (receipt.previous) this.history.set(receipt.profile, receipt.previous);
      else this.history.delete(receipt.profile);
    }
    receipt.sample = null;
    if (receipt.ms === null || !Number.isSafeInteger(tokens) || tokens < 0 ||
        (Number.isSafeInteger(output) && tokens > output)) return;
    receipt.sample = { tokens, durationMs: receipt.ms, rate: tokens * 1000 / receipt.ms };
    if (receipt.profile) this.history.set(receipt.profile, receipt.sample);
  }

  report({ id, key, totalKey, at, tokens, output, modern }, revision) {
    if (!validTime(at)) return;
    const last = this.receipt;
    const newItems = Boolean(this.timed.size || this.wireIds.size || this.unnamedWire || this.badTiming);
    // A legacy mirror can arrive after tool execution and the start of the next waiting period.
    if (!modern && last?.modern && last.key === key && (!newItems || (totalKey && totalKey === last.totalKey))) return;
    if (last && ((id && id === last.id) || (modern && !last.modern && !newItems &&
        last.key === key && (revision || at === last.at)))) {
      last.id = id || last.id;
      last.modern = modern || last.modern;
      last.key = key;
      last.totalKey = totalKey;
      this.setSample(last, tokens, output);
      return;
    }
    if (this.boundary && at < this.boundary) return;
    const receipt = { id, key, totalKey, at, modern, profile: this.profile, ms: this.duration(id, at),
      previous: this.history.get(this.profile) ?? null, sample: null };
    this.setSample(receipt, tokens, output);
    this.receipt = receipt;
    // A tool result can precede its originating response's billing event.
    const alreadyWaitingAgain = this.hadCall && !this.inTool && this.waitSince !== null;
    if (!alreadyWaitingAgain) this.waitSince = null;
    this.settled = !alreadyWaitingAgain;
    this.boundary = at;
    // With interleaved requests and late billing, neither adjacent receipt has a complete set of timings.
    const uncertainNext = this.crossedRequest;
    this.resetTiming();
    this.badTiming = uncertainNext;
  }

  snapshot(active) {
    const current = this.settled && this.receipt?.profile === this.profile && this.receipt?.sample;
    const sample = current || this.history.get(this.profile);
    return {
      waitStartedAt: active === true ? this.waitSince : null,
      waitingForTool: active === true && this.inTool,
      reasoning: sample ? { ...sample, scope: current ? 'response' : 'previous' } : null
    };
  }
}
