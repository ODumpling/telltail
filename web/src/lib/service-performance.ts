import { performanceSorts, type LatencyBucket, type PerformanceSort, type RequestStats, type ServiceSeries } from '@/lib/api'
import { appendFilter, literal, propertyFilter } from '@/lib/property-filter'
import { rangePresets } from '@/lib/time-range'
import { formatDuration } from '@/lib/trace'

// formatRate and formatPercent match the service map's (#166); whichever merges second can share one copy.

/** `12.3/s`, `0.05/s`, `<0.01/s`. */
export function formatRate(perSecond: number): string {
  if (perSecond === 0) return '0/s'
  if (perSecond < 0.01) return '<0.01/s'
  return `${perSecond >= 100 ? perSecond.toFixed(0) : perSecond >= 10 ? perSecond.toFixed(1) : perSecond.toFixed(2)}/s`
}

/** `0%`, `<0.1%`, `0.4%`, `12%`. */
export function formatPercent(fraction: number): string {
  const percent = fraction * 100
  if (percent === 0) return '0%'
  if (percent < 0.1) return '<0.1%'
  return `${percent < 10 ? percent.toFixed(1) : percent.toFixed(0)}%`
}

/** A percentile duration, or a dash without requests. */
export const formatLatency = (ns: number | null) => (ns === null ? '–' : formatDuration(ns))

/** Which way a number moving is bad: up (errors, latency), down, or neither (traffic). */
export type Worse = 'up' | 'down' | null

/**
 * How a number moved since the previous period: `new` when there was nothing to compare with, `gone` when it has no
 * value now, else the relative change (`flat` within half a percent).
 */
export type Change =
  | { kind: 'none' }
  | { kind: 'new' }
  | { kind: 'gone' }
  | { kind: 'flat' }
  | { kind: 'up' | 'down'; ratio: number }

export function change(current: number | null, previous: number | null): Change {
  if (current === null) return previous === null ? { kind: 'none' } : { kind: 'gone' }
  if (previous === null || previous === 0) return current === 0 && previous === 0 ? { kind: 'flat' } : { kind: 'new' }
  const ratio = (current - previous) / previous
  if (Math.abs(ratio) < 0.005) return { kind: 'flat' }
  return { kind: ratio > 0 ? 'up' : 'down', ratio: Math.abs(ratio) }
}

/** `+12%`, `−3.4%`, `new`, ... and whether the move is for the worse. */
export function describeChange(moved: Change, worse: Worse): { text: string; bad: boolean | null } {
  switch (moved.kind) {
    case 'none':
      return { text: '', bad: null }
    case 'new':
      return { text: 'new', bad: null }
    case 'gone':
      return { text: 'none now', bad: null }
    case 'flat':
      return { text: '±0%', bad: null }
    default: {
      // Past eleven times as much, as a multiple.
      const text =
        moved.kind === 'up' && moved.ratio >= 10
          ? `×${(moved.ratio + 1).toFixed(0)}`
          : `${moved.kind === 'up' ? '+' : '−'}${formatPercent(moved.ratio)}`
      return { text, bad: worse === null ? null : moved.kind === worse }
    }
  }
}

/** `<1 µs`, `1 ms – 2 ms`, `≥1000 s`. */
export function bucketLabel(bucket: Pick<LatencyBucket, 'minNs' | 'maxNs'>): string {
  if (bucket.maxNs === null) return `≥${formatBound(bucket.minNs)}`
  if (bucket.minNs === 0) return `<${formatBound(bucket.maxNs)}`
  return `${formatBound(bucket.minNs)} – ${formatBound(bucket.maxNs)}`
}

/** A bucket bound: `500 µs`, `2 ms`, `1000 s` (bounds are 1, 2 or 5 of a unit: no decimals). */
export function formatBound(ns: number): string {
  if (ns < 1_000) return `${ns} ns`
  if (ns < 1_000_000) return `${ns / 1_000} µs`
  if (ns < 1_000_000_000) return `${ns / 1_000_000} ms`
  return `${ns / 1_000_000_000} s`
}

/** Spans of the service (and of the operation, when given). */
export function requestFilter(service: string, operation?: string): string {
  const inService = propertyFilter({ builtIn: 'Service' }, service, 'include') ?? ''
  const name = operation === undefined ? null : literal(operation)
  return name === null ? inService : appendFilter(inService, `@Name = ${name}`)
}

/**
 * The trace search for a latency bucket: spans of the service (and operation) whose duration (`@Duration`, in
 * milliseconds) is in [min, max). The first bucket has no lower bound, the last no upper one.
 */
export function bucketFilter(service: string, operation: string | undefined, bucket: Pick<LatencyBucket, 'minNs' | 'maxNs'>): string {
  let filter = requestFilter(service, operation)
  if (bucket.minNs > 0) filter = appendFilter(filter, `@Duration >= ${literal(bucket.minNs / 1_000_000)}`)
  if (bucket.maxNs !== null) filter = appendFilter(filter, `@Duration < ${literal(bucket.maxNs / 1_000_000)}`)
  return filter
}

/** One value per step of the series' range (ms since the epoch), `empty` for steps without requests. */
export type FilledSeries = { times: number[]; stats: (RequestStats | null)[] }

/** Every step from the range's start to its end, those without requests null. */
export function fillSeries(series: Pick<ServiceSeries, 'from' | 'to' | 'stepSeconds' | 'points'>): FilledSeries {
  const from = Date.parse(series.from)
  const to = Date.parse(series.to)
  const step = series.stepSeconds * 1000
  const count = Math.max(1, Math.ceil((to - from) / step))
  const byStep = new Map(series.points.map((p) => [Math.round((Date.parse(p.start) - from) / step), p.stats]))
  const times: number[] = []
  const stats: (RequestStats | null)[] = []
  for (let i = 0; i < count; i++) {
    times.push(from + i * step)
    stats.push(byStep.get(i) ?? null)
  }
  return { times, stats }
}

/** A list order from the URL; the default (requests) and unknown values are undefined. */
export const parsePerformanceSort = (sort: unknown): PerformanceSort | undefined =>
  sort !== 'requests' && performanceSorts.includes(sort as PerformanceSort) ? (sort as PerformanceSort) : undefined

/** What the picker says while the server picks the range: its preset's name when it is one. */
export function defaultRangeLabel(data: { from: string; to: string } | undefined) {
  const ms = data ? Date.parse(data.to) - Date.parse(data.from) : undefined
  return rangePresets.find((p) => p.ms === ms)?.label ?? 'Default range'
}
