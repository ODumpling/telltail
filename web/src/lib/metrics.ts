import type { MetricInfo, MetricType } from '@/lib/api'
import { rangePresets, type TimeRange } from '@/lib/time-range'

export type MetricFunction = 'avg' | 'min' | 'max' | 'sum' | 'count' | 'last' | 'rate' | 'increase' | 'percentile'

/** The functions that apply to each type, as the server's `MetricQuery.Supports`; the first is the default. */
export const metricFunctions: Record<MetricType, MetricFunction[]> = {
  gauge: ['avg', 'min', 'max', 'last', 'sum', 'count'],
  sum: ['rate', 'increase', 'last', 'avg', 'min', 'max', 'sum', 'count'],
  histogram: ['percentile', 'rate', 'avg', 'min', 'max', 'sum', 'count', 'increase'],
}

/** Time bucket widths the explorer offers. */
export const metricSteps = ['10s', '30s', '1m', '5m', '15m', '1h', '6h', '1d'] as const

/** The builder's parts of a `metric` query; `by` is one group key besides time (a built-in or attribute), if any. */
export type MetricQueryParts = {
  fn: MetricFunction
  metric: string
  percentile?: number
  where?: string
  step: string
  by?: string
}

// Words the query language reads as keywords or literals: a metric name part that is one is quoted.
const reserved = new Set([
  'and', 'or', 'not', 'in', 'like', 'ci_contains', 'matches', 'search', 'true', 'false', 'null', 'if', 'then', 'else', 'select',
  'where', 'group', 'by', 'having', 'order', 'limit', 'asc', 'desc', 'time', 'distinct', 'metric',
])

/** The metric as written in a query: bare when it is dot-separated plain names, else a quoted string. */
export function metricText(name: string) {
  const plain = name.split('.').every((part) => /^[\p{L}_][\p{L}\p{N}_]*$/u.test(part) && !reserved.has(part.toLowerCase()))
  return plain ? name : `'${name.replaceAll("'", "''")}'`
}

/** `metric rate(http.server.requests) where … group by time(1m), @Service`. */
export function composeMetricQuery({ fn, metric, percentile, where, step, by }: MetricQueryParts) {
  const argument = fn === 'percentile' ? `${metricText(metric)}, ${percentile ?? 95}` : metricText(metric)
  return `metric ${fn}(${argument})${where?.trim() ? ` where ${where.trim()}` : ''} group by time(${step})${by ? `, ${by}` : ''}`
}

const queryPattern =
  /^\s*metric\s+(avg|min|max|sum|count|last|rate|increase|percentile)\s*\(\s*('(?:[^']|'')*'|[\p{L}_][\p{L}\p{N}_]*(?:\.[\p{L}_][\p{L}\p{N}_]*)*)\s*(?:,\s*(\d+(?:\.\d+)?)\s*)?\)(?:\s+where\s+([\s\S]*?))?\s+group\s+by\s+time\((\d+[smhd])\)(?:\s*,\s*([^,]+?))?\s*$/iu

/** The builder's parts of a query it could have written; null for any other (the explorer then only edits its text). */
export function parseMetricQuery(query: string): MetricQueryParts | null {
  const match = queryPattern.exec(query)
  if (!match) return null
  const [, fn, name, percentile, where, step, by] = match
  const metric = name.startsWith("'") ? name.slice(1, -1).replaceAll("''", "'") : name
  return {
    fn: fn.toLowerCase() as MetricFunction,
    metric,
    ...(percentile !== undefined && { percentile: Number(percentile) }),
    ...(where && { where: where.trim() }),
    step,
    ...(by && { by: by.trim() }),
  }
}

const stepMs: Record<string, number> = { s: 1_000, m: 60_000, h: 3_600_000, d: 86_400_000 }
const widthOf = (step: string) => Number(step.slice(0, -1)) * stepMs[step.slice(-1)]

/** A step giving about 60 to 200 points over the range (1h over all time or an open range). */
export function autoStep(range: TimeRange, now = Date.now()): string {
  const preset = rangePresets.find((p) => p.key === range.range)
  const span = preset
    ? preset.ms
    : range.from && range.to
      ? Date.parse(range.to) - Date.parse(range.from)
      : range.from
        ? now - Date.parse(range.from)
        : undefined
  if (span === undefined || !(span > 0)) return '1h'
  return metricSteps.find((step) => span / widthOf(step) <= 200) ?? '1d'
}

/** The query the explorer starts a metric with: its type's default function, per time bucket. */
export const defaultMetricQuery = (metric: Pick<MetricInfo, 'name' | 'type'>, range: TimeRange) =>
  composeMetricQuery({ fn: metricFunctions[metric.type][0], metric: metric.name, step: autoStep(range) })

/** How the explorer names a type and temporality: `sum · cumulative, monotonic`. */
export function describeMetric(metric: MetricInfo) {
  if (metric.type === 'gauge') return 'gauge'
  const details = [metric.temporality.toLowerCase(), ...(metric.type === 'sum' && metric.monotonic ? ['monotonic'] : [])]
  return `${metric.type} · ${details.join(', ')}`
}
