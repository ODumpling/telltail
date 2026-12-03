import type { LogEvent, Span } from '@/lib/api'
import { propertyFilter } from '@/lib/property-filter'

/** One waterfall row: a span, its depth in the tree and its position on the trace's timeline (microseconds). */
export type WaterfallRow = { span: Span; depth: number; offsetUs: number; durationUs: number }

export type Waterfall = {
  rows: WaterfallRow[]
  /** Epoch microseconds of the first span's start. */
  startUs: number
  /** Microseconds from the first span's start to the last span's end (at least 1). */
  totalUs: number
  /** Services in order of first appearance. */
  services: string[]
}

/** Epoch microseconds from an ISO time; keeps sub-millisecond digits that `Date` drops. */
export function epochMicros(iso: string): number {
  const fraction = /\.(\d+)/.exec(iso)
  const seconds = Date.parse(fraction ? iso.replace(fraction[0], '') : iso)
  return seconds * 1000 + Number(((fraction?.[1] ?? '') + '000000').slice(0, 6))
}

/**
 * Orders spans depth-first (children by start time), so each span follows its parent. A span whose parent
 * isn't in the trace (not received, or still in flight) is shown as a root.
 */
export function buildWaterfall(spans: Span[]): Waterfall {
  const byId = new Map(spans.map((span) => [span.spanId, span]))
  const children = new Map<string | null, Span[]>()
  for (const span of spans) {
    const parent = span.parentSpanId && byId.has(span.parentSpanId) && span.parentSpanId !== span.spanId ? span.parentSpanId : null
    children.set(parent, [...(children.get(parent) ?? []), span])
  }

  const starts = new Map(spans.map((span) => [span.spanId, epochMicros(span.start)]))
  const byStart = (a: Span, b: Span) => starts.get(a.spanId)! - starts.get(b.spanId)! || a.spanId.localeCompare(b.spanId)
  const traceStart = Math.min(...starts.values())
  const traceEnd = Math.max(...spans.map((span) => starts.get(span.spanId)! + span.durationNs / 1000))

  const rows: WaterfallRow[] = []
  const visited = new Set<string>()
  // Iterative: a deep chain of spans must not overflow the call stack.
  const visit = (top: Span) => {
    const stack: [Span, number][] = [[top, 0]]
    while (stack.length) {
      const [span, depth] = stack.pop()!
      if (visited.has(span.spanId)) continue
      visited.add(span.spanId)
      rows.push({ span, depth, offsetUs: starts.get(span.spanId)! - traceStart, durationUs: span.durationNs / 1000 })
      const next = (children.get(span.spanId) ?? []).sort(byStart)
      for (let i = next.length - 1; i >= 0; i--) stack.push([next[i], depth + 1])
    }
  }
  for (const root of (children.get(null) ?? []).sort(byStart)) visit(root)
  // Parent cycles have no root; still show every span.
  for (const span of [...spans].sort(byStart)) visit(span)

  const services = [...new Set(rows.map((row) => row.span.service ?? 'unknown'))]
  return { rows, startUs: traceStart, totalUs: spans.length ? Math.max(1, traceEnd - traceStart) : 1, services }
}

/** Logs are searched this long before the trace starts and after it ends: clocks of different hosts drift. */
export const logsMarginMs = 5 * 60_000

/** ISO bounds for a trace's logs: the trace's span, widened by {@link logsMarginMs} each side. */
export function logsWindow({ startUs, totalUs }: Pick<Waterfall, 'startUs' | 'totalUs'>): { from: string; to: string } {
  return {
    from: new Date(Math.floor(startUs / 1000) - logsMarginMs).toISOString(),
    to: new Date(Math.ceil((startUs + totalUs) / 1000) + logsMarginMs).toISOString(),
  }
}

/** TQL for a trace's logs, or one span's when `spanId` is given. */
export function logsFilter(traceId: string, spanId?: string): string {
  const trace = propertyFilter({ builtIn: 'TraceId' }, traceId, 'include')!
  return spanId ? `${trace} and ${propertyFilter({ builtIn: 'SpanId' }, spanId, 'include')!}` : trace
}

/** Newest-first logs grouped by span id, each group oldest first; logs without a span id are left out. */
export function logsBySpan(events: readonly LogEvent[]): Map<string, LogEvent[]> {
  const bySpan = new Map<string, LogEvent[]>()
  for (let i = events.length - 1; i >= 0; i--) {
    const { spanId } = events[i]
    if (!spanId) continue
    const group = bySpan.get(spanId)
    if (group) group.push(events[i])
    else bySpan.set(spanId, [events[i]])
  }
  return bySpan
}

/** Compact duration, e.g. `850 ns`, `12.3 µs`, `250 ms`, `1.25 s`. */
export function formatDuration(ns: number): string {
  if (ns < 1_000) return `${Math.round(ns)} ns`
  if (ns < 1_000_000) return `${trim(ns / 1_000)} µs`
  if (ns < 1_000_000_000) return `${trim(ns / 1_000_000)} ms`
  return `${trim(ns / 1_000_000_000)} s`
}

const trim = (value: number) => (value < 10 ? value.toFixed(2) : value < 100 ? value.toFixed(1) : value.toFixed(0))

const pad = (n: number, width = 2) => String(n).padStart(width, '0')

/** Local time as `YYYY-MM-DD HH:mm:ss.SSS`. */
export function formatTime(iso: string) {
  const d = new Date(epochMicros(iso) / 1000)
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`
}
