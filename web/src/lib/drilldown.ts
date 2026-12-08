import { unquoted, type AggregateQueryResult, type Drilldown } from '@/lib/api'
import { isRawJson } from '@/lib/json'
import { literal } from '@/lib/property-filter'
import { compareInstants, earlierInstant, laterInstant } from '@/lib/time-range'

/** Longest query the server takes (`TqlParser.MaxLength`): a longer drilldown couldn't be opened. */
export const maxQueryLength = 4096

/**
 * What a clicked group opens: for an event query, the Events filter (`query`, undefined for none); for a metric
 * query, the metrics explorer's query. `from`/`to` (ISO) are the clicked time bucket's bounds, inside the range the
 * result ran over; without them the result's own range applies. `dropped`: the group keys the filter leaves out, as
 * the result names them (a key no comparison stands for, or a value no TQL literal holds), so it is wider than the group.
 * `approximate`: the keys whose value is an integer too large to tell from its neighbours (see {@link isApproximate}),
 * so the filter may take in adjacent values' groups too. `readsNow` (left out when none): the group keys left out because
 * they use a computed field defined with now(), which would be read again when opened, so it is wider than the group too.
 * `uncounted` (left out when none): an event query's `count(P)` columns (the shown one's, see {@link drillDown}). The drilldown lists the group's events, its
 * members, so those without a value for P too, which the count leaves out (as `count(distinct P)` and the other
 * aggregates of a property skip them; decision 51).
 */
export type DrillDown = {
  kind: 'events' | 'metrics'
  query: string | undefined
  from?: string
  to?: string
  dropped: string[]
  approximate: string[]
  readsNow?: string[]
  uncounted?: string[]
}

/** 2^53, 2^63 and 2^64: where doubles stop holding every integer, and the bounds of the integers stores keep exact. */
const twoTo53 = 2 ** 53
const twoTo63 = 2 ** 63
const twoTo64 = 2 ** 64

/**
 * Whether `key = value` may match other values than the group's, for a value of a property (not a number expression,
 * whose groups are doubles, compared as doubles). A whole number of 2^53 or more in size that isn't kept as its digits
 * (rounded where the browser can't keep them, or stored as a double) is compared as a double, which every integer it
 * rounds from equals. An integer kept exactly compares exactly with stored integers from -2^63 to 2^64 - 1, but as a
 * double with stored numbers outside that range: one whose double is at or past either end (2^64 - 1 is 2^64) equals
 * those that round to the same double.
 */
export function isApproximate(value: unknown): boolean {
  if (typeof value === 'number') return Number.isInteger(value) && Math.abs(value) >= twoTo53
  if (isRawJson(value)) {
    const double = Number(value.rawJSON)
    return double <= -twoTo63 || double >= twoTo64
  }
  return false
}

/**
 * The drilldown of one group of a result, from the server's `drilldown` (see `Drilldown` on the server): its `where`
 * and `key = value` for each group key given a value. `values` are in column order, like a row: `undefined` leaves a
 * column out (a chart click with no series picked, a time bucket not clicked), `null` is the group of no value
 * (`key = null`, or the server's `nulls` filter for it: a number expression's also holds its overflows). A time value
 * (ISO or ms) narrows an event query to its bucket, which ends by the end the result ran over ({@link ranAt}: the
 * instant the query ran when its range has no end). `shown`: the aggregate column the clicked mark draws (a chart's
 * line, a single value, a bar), so that only its `count(P)` is `uncounted`; undefined for a whole row (a table's), whose
 * every `count(P)` is. Null when the result has no drilldown (a `where` that can't be written out) or the filter would
 * be longer than a query can be.
 */
export function drillDown(
  result: Pick<AggregateQueryResult, 'columns' | 'drilldown' | 'from' | 'to'>,
  values: readonly unknown[],
  shown?: number,
): DrillDown | null {
  const spec = result.drilldown
  if (!spec) return null
  const metric = spec.metric != null
  const conditions = spec.where ? [spec.where] : []
  const dropped: string[] = []
  const approximate: string[] = []
  const readsNow: string[] = []
  let bucket: { from: string; to: string } | undefined
  result.columns.forEach((column, i) => {
    const value = values[i]
    if (column.kind !== 'group' || value === undefined) return
    if (column.type === 'time') {
      // A metric's series opens over the panel's range, to be seen over time.
      if (!metric) bucket = bucketBounds(value, spec.bucket, ranAt(result))
      return
    }
    const key = spec.keys[i]
    const nulls = value === null ? spec.nulls?.[i] : null
    const text = key == null ? null : literal(value)
    if (key == null && spec.readsNow?.[i]) readsNow.push(column.name)
    else if (key == null || text === null) dropped.push(column.name)
    else if (nulls) conditions.push(nulls)
    else {
      conditions.push(`${key} = ${text}`)
      if (column.type !== 'number' && isApproximate(value)) approximate.push(column.name)
    }
  })
  // A count of a property's values (not count(*) or count(distinct ...)): its events without one are listed, not counted.
  const uncounted = metric
    ? []
    : result.columns
        .filter((c, i) => (shown === undefined || i === shown) && c.kind === 'aggregate' && /^count\((?!\*\)|distinct )/i.test(c.name))
        .map((c) => c.name)
  const filter = conditions.join(' and ')
  const query = metric ? `${spec.metric}${filter ? ` where ${filter}` : ''}${spec.groupBy ? ` group by ${spec.groupBy}` : ''}` : filter || undefined
  if (query && query.length > maxQueryLength) return null
  return { kind: metric ? 'metrics' : 'events', query, ...bucket, dropped, approximate, ...(readsNow.length > 0 && { readsNow }), ...(uncounted.length > 0 && { uncounted }) }
}

/**
 * The range a result ran over, as the server ran it (`drilldown.from`/`to`): a range without an end (all time, or
 * only a start) ran up to the instant it ran (its `to`), so a group opened later doesn't take in events newer than it
 * counted, nor events stamped after that instant, which it didn't count either. Without a `to` there (a range left
 * open, `openEnd`, which counted those too), the request's: none, for a range left open.
 */
export function ranAt(result: Pick<AggregateQueryResult, 'drilldown' | 'from' | 'to'>): { from?: string; to?: string } {
  const spec = result.drilldown
  return { from: spec?.from ?? result.from, to: spec?.to ?? result.to }
}

/**
 * A bucket from its start for `width` ms, within the bounds the result ran over (the first and last buckets can stick
 * out: there, the bound as given, which may be finer than a millisecond); never ending before it starts.
 */
function bucketBounds(start: unknown, width: number | null | undefined, { from, to }: { from?: string; to?: string }) {
  const begin = typeof start === 'number' ? start : Date.parse(String(start))
  if (!width || !Number.isFinite(begin)) return undefined
  const low = laterInstant(begin, from)
  const high = earlierInstant(begin + width, to)
  // Compared exactly: a start finer than a millisecond past the bucket's end is after it, not equal.
  return { from: low, to: compareInstants(high, low) < 0 ? low : high }
}

/**
 * What a drilldown's events are wider than its group by, for a tooltip: the keys it can't narrow by, and those it
 * narrows only roughly; and wider than what a `count(P)` counted (its events without P); undefined when it is exactly
 * the group, and only that.
 */
export function drillNote(drill: DrillDown): string | undefined {
  const notes = [
    ...(drill.dropped.length > 0
      ? [`not narrowed by ${drill.dropped.join(', ')}: ${drill.dropped.length === 1 ? 'it' : 'they'} can’t be written as a filter`]
      : []),
    ...(drill.readsNow?.length
      ? [`not narrowed by ${drill.readsNow.join(', ')}: ${drill.readsNow.length === 1 ? 'it uses' : 'they use'} now(), which would be read again, not as the query ran`]
      : []),
    ...(drill.approximate.length > 0 ? [`${drill.approximate.join(', ')} may include adjacent values: integers this large can’t be told apart`] : []),
    ...(drill.uncounted?.length
      ? [`lists the group’s events without a value too, which ${drill.uncounted.join(', ')} ${drill.uncounted.length === 1 ? 'doesn’t' : 'don’t'} count`]
      : []),
  ]
  return notes.length === 0 ? undefined : notes.join('; ')
}

/**
 * Whether a filter calls now() (outside strings and quoted names): it means other events each time it is read. Between
 * `now` and `(`, the whitespace the server's lexer skips (.NET `char.IsWhiteSpace`: tab to carriage return, U+0085 and
 * the Unicode space, line and paragraph separators), not JS `\s`, which leaves out U+0085 and takes in U+FEFF.
 */
export const callsNow = (filter: string) => /(?<![\p{L}\p{N}_.@$])now[\t-\r\u0085\p{Zs}\p{Zl}\p{Zp}]*\(/iu.test(unquoted(filter))

/**
 * The filter a bar of the Events histogram opens with, from the histogram result's `drilldown` (`spec`): the list's
 * own as typed (and its signals) unless it or a selected signal calls now(), which would be read again when opened and
 * so no longer hold what the bar counted; then the server's `where` as the bars ran (now() written as the instant
 * they ran), with the signals written in when one of them calls it (`signalsInWhere`: opened without them), as a
 * group's drilldown does (decision 28).
 *
 * Without a `spec` (the server couldn't write the filter as it ran: a computed field defined with now(), or a filter
 * that is too long or doesn't parse back once printed), the list's filter as typed when it is sure to hold the same
 * events when read again: no selected signals (one may call now()), no computed field (`$name`, which may) and no
 * now(). Otherwise null: the bars can't be opened.
 */
export function barFilter(
  filter: string,
  spec: Pick<Drilldown, 'where' | 'signalsInWhere'> | null | undefined,
  hasSignals: boolean,
): { filter: string; signalsInWhere: boolean } | null {
  if (!spec) return hasSignals || unquoted(filter).includes('$') || callsNow(filter) ? null : { filter: filter.trim(), signalsInWhere: false }
  const signalsInWhere = Boolean(spec.signalsInWhere)
  return { filter: signalsInWhere || callsNow(filter) ? (spec.where ?? '') : filter.trim(), signalsInWhere }
}

/** What a drilldown's tooltip says: where it goes, and {@link drillNote}. */
export function drillTitle(drill: DrillDown, what?: string): string {
  const target = drill.kind === 'metrics' ? 'View in Metrics' : 'View events'
  const head = what ? `${what}: ${target}` : target
  const note = drillNote(drill)
  return note ? `${head} (${note})` : head
}
