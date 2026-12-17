import { columnText, type AggregateQueryResult } from '@/lib/api'

const unitMs = { s: 1_000, m: 60_000, h: 3_600_000, d: 86_400_000 } as const

/** Bucket width in ms from a `time(5m)` column name; undefined if it isn't one. */
export function bucketWidth(name: string): number | undefined {
  const match = /^time\((\d+)([smhd])\)$/.exec(name)
  return match ? Number(match[1]) * unitMs[match[2] as keyof typeof unitMs] : undefined
}

/**
 * A line: its label and value per bucket; `group`, when the result has group keys besides time, is its keys' values in
 * column order (undefined in the other columns), to open its events; `filled`, when some are, true for the buckets
 * without a row whose count is drawn as 0 (no events of the line there); `aggregate`, the index of the column it plots.
 */
export type Series = { label: string; values: (number | null)[]; group?: unknown[]; filled?: boolean[]; aggregate?: number }

/** Chart data: bucket starts (ms) and one value per bucket per series; `hidden` series didn't fit. */
export type TimeSeries = { times: number[]; series: Series[]; hidden: number }

/** Series beyond this many (smallest totals first) are left to the table. */
export const maxSeries = 8

/** Gap-filling stops past this many buckets; the chart then plots buckets with data and their empty neighbours. */
const maxPoints = 10_000

/** A group key value as text: null is "(none)", strings as is, other JSON as JSON. */
export const formatValue = (value: unknown) =>
  value === null || value === undefined ? '(none)' : typeof value === 'string' ? value : JSON.stringify(value)

/**
 * The result's time column; -1 when it has none, or more than one (a piped query's `fields t, t as tt`), whose rows
 * neither a chart nor a heatmap can place (Sol r5): the table shows them.
 */
export function timeColumn(result: AggregateQueryResult) {
  const times = result.columns.flatMap((c, i) => (c.type === 'time' ? [i] : []))
  return times.length === 1 ? times[0] : -1
}

/**
 * One series per combination of the non-time group keys and number aggregate, over every bucket in the query's range
 * (empty buckets count 0 for count aggregates and are gaps otherwise, or in a `partial` result, whose `having` or
 * `limit` may have dropped them). Null when there's no time column (or more than one) or number
 * aggregate to plot, the result was truncated (missing rows would read as empty buckets), or two rows share a bucket and
 * group keys (a piped query's `fields` left a key out). Series beyond
 * `maxSeries` are dropped: the smallest totals, or for an `ordered` result (the query has `order by`), the last to appear.
 */
export function toTimeSeries(result: AggregateQueryResult): TimeSeries | null {
  const timeIndex = timeColumn(result)
  if (timeIndex < 0 || result.rows.length === 0 || result.truncated) return null
  const groups = result.columns.flatMap((c, i) => (c.kind === 'group' && i !== timeIndex ? [i] : []))
  // first() and last() can hold text: only number columns plot.
  const aggregates = result.columns.flatMap((c, i) => (c.kind === 'aggregate' && c.type === 'number' ? [i] : []))
  if (aggregates.length === 0) return null

  const found = new Map<string, { label: string; aggregate: number; group?: unknown[]; points: Map<number, number | null> }>()
  for (const row of result.rows) {
    const time = Date.parse(String(row[timeIndex]))
    const groupLabel = groups.map((i) => formatValue(row[i])).join(' · ')
    // Keyed by the typed values: 200 and "200" are different groups even though they print alike.
    const groupKey = JSON.stringify(groups.map((i) => row[i] ?? null))
    for (const a of aggregates) {
      const name = result.columns[a].name
      const label = !groupLabel ? name : aggregates.length > 1 ? `${groupLabel} · ${name}` : groupLabel
      const key = `${groupKey}|${a}`
      const series = found.get(key) ?? { label, aggregate: a, group: groupValues(result, groups, row), points: new Map() }
      // Two rows of one bucket and keys (a piped query whose fields left a key out) aren't one line: the table shows them.
      if (series.points.has(time)) return null
      series.points.set(time, typeof row[a] === 'number' ? row[a] : null)
      found.set(key, series)
    }
  }

  const times = bucketTimes(result, timeIndex, [...found.values()].flatMap((s) => [...s.points.keys()]))
  const ranked = [...found.values()]
    .map((s, order) => ({ ...s, order, total: [...s.points.values()].reduce<number>((sum, v) => sum + Math.abs(v ?? 0), 0) }))
    .sort((a, b) => (result.ordered ? 0 : b.total - a.total) || a.order - b.order)
  const shown = ranked.slice(0, maxSeries).sort((a, b) => a.order - b.order)
  return {
    times,
    hidden: ranked.length - shown.length,
    series: shown.map(({ label, aggregate, group, points }) => {
      const empty = !result.partial && columnText(result.columns[aggregate]).startsWith('count(') ? 0 : null
      const filled = empty === null ? [] : times.map((t) => !points.has(t))
      return {
        label,
        aggregate,
        values: times.map((t) => (points.has(t) ? points.get(t)! : empty)),
        ...(group && { group }),
        ...(filled.includes(true) && { filled }),
      }
    }),
  }
}

/** Every bucket start from the one holding `from` to the last before `to` (or the data's own extent). */
export function bucketTimes(result: AggregateQueryResult, timeIndex: number, dataTimes: number[]) {
  const unique = [...new Set(dataTimes)].sort((a, b) => a - b)
  const width = bucketWidth(columnText(result.columns[timeIndex]))
  if (!width) return unique
  const first = unique[0]
  const last = unique[unique.length - 1]
  const from = result.from ? Date.parse(result.from) : NaN
  const to = result.to ? Date.parse(result.to) : NaN
  const start = from < first ? first - Math.ceil((first - from) / width) * width : first
  const end = to > last ? last + Math.floor((to - 1 - last) / width) * width : last
  const count = (end - start) / width + 1
  if (count <= maxPoints) return Array.from({ length: count }, (_, i) => start + i * width)
  // Too many to fill: keep the empty buckets next to data, so lines drop to 0 (or break) instead of bridging gaps.
  const withNeighbours = new Set(unique.flatMap((t) => [t - width, t, t + width].filter((n) => n >= start && n <= end)))
  return [...withNeighbours].sort((a, b) => a - b)
}

/** Indexes of values with no value on either side: a line can't show them, so they need a marker. */
export function isolatedPoints(values: ArrayLike<number | null | undefined>): number[] | null {
  const isolated = Array.from(values).flatMap((v, i) => (v != null && values[i - 1] == null && values[i + 1] == null ? [i] : []))
  return isolated.length > 0 ? isolated : null
}

/** A row's values in the `groups` columns (null for none), undefined in the others; undefined without groups. */
export function groupValues(result: AggregateQueryResult, groups: number[], row: readonly unknown[]): unknown[] | undefined {
  if (groups.length === 0) return undefined
  return result.columns.map((_, i) => (groups.includes(i) ? (row[i] ?? null) : undefined))
}
