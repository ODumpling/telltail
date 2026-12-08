import type { AggregateQueryResult } from '@/lib/api'
import { literal } from '@/lib/property-filter'

/** Longest query the server takes (`TqlParser.MaxLength`): a longer drilldown couldn't be opened. */
export const maxQueryLength = 4096

/**
 * What a clicked group opens: for an event query, the Events filter (`query`, undefined for none); for a metric
 * query, the metrics explorer's query. `from`/`to` (ISO) are the clicked time bucket's bounds, inside the range the
 * result ran over; without them the panel's own range applies. `dropped`: the group keys the filter leaves out, as
 * the result names them (a key no comparison stands for, or a value no TQL literal holds), so it is wider than the group.
 */
export type DrillDown = {
  kind: 'events' | 'metrics'
  query: string | undefined
  from?: string
  to?: string
  dropped: string[]
}

/**
 * The drilldown of one group of a result, from the server's `drilldown` (see `Drilldown` on the server): its `where`
 * and `key = value` for each group key given a value. `values` are in column order, like a row: `undefined` leaves a
 * column out (a chart click with no series picked, a time bucket not clicked), `null` is the group of no value
 * (`key = null`). A time value (ISO or ms) narrows an event query to its bucket. Null when the result has no drilldown
 * (a `where` that can't be written out) or the filter would be longer than a query can be.
 */
export function drillDown(result: Pick<AggregateQueryResult, 'columns' | 'drilldown' | 'from' | 'to'>, values: readonly unknown[]): DrillDown | null {
  const spec = result.drilldown
  if (!spec) return null
  const metric = spec.metric != null
  const conditions = spec.where ? [spec.where] : []
  const dropped: string[] = []
  let bucket: { from: string; to: string } | undefined
  result.columns.forEach((column, i) => {
    const value = values[i]
    if (column.kind !== 'group' || value === undefined) return
    if (column.type === 'time') {
      // A metric's series opens over the panel's range, to be seen over time.
      if (!metric) bucket = bucketBounds(value, spec.bucket, result)
      return
    }
    const key = spec.keys[i]
    const text = key == null ? null : literal(value)
    if (key == null || text === null) dropped.push(column.name)
    else conditions.push(`${key} = ${text}`)
  })
  const filter = conditions.join(' and ')
  const query = metric ? `${spec.metric}${filter ? ` where ${filter}` : ''}${spec.groupBy ? ` group by ${spec.groupBy}` : ''}` : filter || undefined
  if (query && query.length > maxQueryLength) return null
  return { kind: metric ? 'metrics' : 'events', query, ...bucket, dropped }
}

/** A bucket from its start for `width` ms, within the bounds the result ran over (the first and last buckets can stick out). */
function bucketBounds(start: unknown, width: number | null | undefined, { from, to }: { from?: string; to?: string }) {
  const begin = typeof start === 'number' ? start : Date.parse(String(start))
  if (!width || !Number.isFinite(begin)) return undefined
  const low = from ? Math.max(begin, Date.parse(from)) : begin
  const high = to ? Math.min(begin + width, Date.parse(to)) : begin + width
  return { from: new Date(low).toISOString(), to: new Date(high).toISOString() }
}

/** What a drilldown's tooltip says: where it goes, and the keys it can't narrow by. */
export function drillTitle(drill: DrillDown, what?: string): string {
  const target = drill.kind === 'metrics' ? 'View in Metrics' : 'View events'
  const head = what ? `${what}: ${target}` : target
  if (drill.dropped.length === 0) return head
  return `${head} (not narrowed by ${drill.dropped.join(', ')}: ${drill.dropped.length === 1 ? 'it' : 'they'} can’t be written as a filter)`
}
