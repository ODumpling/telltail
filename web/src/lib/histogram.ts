import type { AggregateResult } from '@/lib/api'
import { compareInstants, earlierInstant, laterInstant } from '@/lib/time-range'

const second = 1_000
const minute = 60 * second
const hour = 60 * minute
const day = 24 * hour

/** Bucket widths the histogram picks from, as TQL `time()` durations. */
const steps: { ms: number; tql: string }[] = [
  ...[1, 2, 5, 10, 15, 30].map((n) => ({ ms: n * second, tql: `${n}s` })),
  ...[1, 2, 5, 10, 15, 30].map((n) => ({ ms: n * minute, tql: `${n}m` })),
  ...[1, 2, 3, 6, 12].map((n) => ({ ms: n * hour, tql: `${n}h` })),
  ...[1, 2, 7, 14, 30, 90, 180, 366].map((n) => ({ ms: n * day, tql: `${n}d` })),
]

/** At most this many bars across the range. */
export const maxBuckets = 120

/** How many buckets of `width` ms cover [start, end): the first starts at `start` aligned down. */
export const bucketCount = (width: number, start: number, end: number) => Math.ceil(end / width) - Math.floor(start / width)

/**
 * The narrowest step that covers [`start`, `end`) ms in at most {@link maxBuckets} buckets, counting the partial
 * buckets at either end (bars start at `start` aligned down to the step, as {@link toHistogram} draws them). Data
 * spread over more than 120 years can't fit: the widest step is TQL's widest `time()`, 366 days.
 */
export function bucketFor(start: number, end: number) {
  return steps.find((s) => bucketCount(s.ms, start, end) <= maxBuckets) ?? steps[steps.length - 1]
}

/** One day: the coarse first pass that finds where all-time data lies. */
export const extentBucket = steps.find((s) => s.ms === day)!

/**
 * Counts per bucket and level for exactly the events the list shows: the same filter in `where` (parenthesised, so
 * `or` can't escape it) over the same bounds.
 */
export function histogramQuery(filter: string, bucket: string, byLevel = true) {
  const where = filter.trim() ? ` where (${filter.trim()})` : ''
  return `select count(*)${where} group by time(${bucket})${byLevel ? ', @Level' : ''}`
}

/** Levels bottom to top; others stack above them in the order they appear. */
export const levelOrder = ['Verbose', 'Debug', 'Information', 'Warning', 'Error', 'Fatal']

/** Bars per level over every bucket from `start` (aligned down) to `end`, with each level's counts. */
export type Histogram = {
  /** Bucket starts, ms. */
  times: number[]
  width: number
  /** `level`: its name as shown ('(none)' for events without one); `value`: the stored level (null: none). */
  levels: { level: string; value: string | null; counts: number[] }[]
  total: number
}

/** Rows of `time(...), @Level, count(*)` as per-level counts over every bucket in [start, end). */
/** The span the bars cover: the range, widened to show data outside it (an open end, or all time). */
export function histogramExtent(result: AggregateResult, width: number, start: number, end: number): [low: number, high: number] {
  let low = Math.floor(start / width) * width
  let high = end
  for (const [time] of result.rows) {
    const t = Date.parse(String(time))
    low = Math.min(low, t)
    high = Math.max(high, t + width)
  }
  return [low, high]
}

export function toHistogram(result: AggregateResult, width: number, start: number, end: number): Histogram {
  // By stored level, null for none: a level named "(none)" is another bar.
  const counts = new Map<string | null, Map<number, number>>()
  let total = 0
  for (const [time, level, count] of result.rows) {
    const t = Date.parse(String(time))
    const n = Number(count)
    const value = level == null ? null : String(level)
    const byTime = counts.get(value) ?? new Map<number, number>()
    byTime.set(t, (byTime.get(t) ?? 0) + n)
    counts.set(value, byTime)
    total += n
  }
  const [low, high] = histogramExtent(result, width, start, end)
  const times: number[] = []
  for (let t = low; t < high; t += width) times.push(t)
  const known = levelOrder.filter((l) => counts.has(l))
  const other = [...counts.keys()].filter((l) => l === null || !levelOrder.includes(l))
  return {
    times,
    width,
    total,
    levels: [...known, ...other].map((value) => ({ level: value ?? '(none)', value, counts: times.map((t) => counts.get(value)!.get(t) ?? 0) })),
  }
}

/**
 * How much of its bucket's width a bar is asked to cover, from the bucket's start. The chart may draw it wider: uPlot
 * drops a gap narrower than one device pixel, so narrow bars touch. Where a bar is, is read from how it was drawn
 * ({@link barAt}), not worked out from this.
 */
export const barWidth = 0.9

/** Where a bar was drawn across the plot, in canvas pixels: from `left`, `width` wide. */
export type BarSpan = { left: number; width: number }

/**
 * The bar drawn under `px` (canvas pixels across the plot), by its index in `bars` (as the chart last drew them, one
 * per bucket). Null in a gap between bars, outside them, and before any are drawn.
 */
export function barAt(bars: readonly (BarSpan | undefined)[], px: number): number | null {
  if (!Number.isFinite(px)) return null
  const index = bars.findIndex((bar) => bar != null && px >= bar.left && px < bar.left + bar.width)
  return index < 0 ? null : index
}

/**
 * Cumulative counts, bottom level first: the top of each level's bar. A level not `shown` (hidden from the legend)
 * counts as none, so the levels above it are drawn down where it was.
 */
export function stack(levels: Histogram['levels'], shown?: readonly boolean[]) {
  const sums: number[][] = []
  levels.forEach(({ counts }, i) => sums.push(counts.map((n, j) => (shown?.[i] === false ? 0 : n) + (i > 0 ? sums[i - 1][j] : 0))))
  return sums
}

/**
 * A dragged-over span (ms) as an absolute range, widened to whole seconds but never past the current bounds (edge
 * buckets reach beyond them); null if nothing of it is inside them.
 */
export function zoomRange(fromMs: number, toMs: number, bounds: { from?: string; to?: string } = {}) {
  const start = Math.floor(Math.min(fromMs, toMs) / second) * second
  const end = Math.max(Math.ceil(Math.max(fromMs, toMs) / second) * second, start + second)
  // The list's own bound where it cuts the span, as given (it may be finer than a millisecond), and compared exactly:
  // bounds within one millisecond of each other can still hold events.
  const from = laterInstant(start, bounds.from)
  const to = earlierInstant(end, bounds.to)
  return compareInstants(to, from) > 0 ? { from, to } : null
}
