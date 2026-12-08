import type { RawJson } from '@/lib/json'
import { propertyFilter, type FilterBuiltIn, type FilterTarget } from '@/lib/property-filter'
import { compareInstants, instantSpan, shiftInstant } from '@/lib/time-range'

/** A time window: `from` inclusive, `to` exclusive (ISO timestamps). */
export type TimeWindow = { from: string; to: string }

/** A property compared by `GET /api/events/rate-change`: its TQL `name` and one of `builtIn`, `path` or `resource`. */
export type RateChangeProperty = { name: string; builtIn: string | null; path: string[] | null; resource: string | null }

/** A property value whose share of the matching events changed between the windows. */
export type RateChange = {
  property: RateChangeProperty
  /** Text for a text built-in or resource key, a number for `@EventType`, the JSON value for an attribute. */
  value: string | number | boolean | RawJson
  /** An `@EventType`'s message template. */
  label: string | null
  events: number
  baselineEvents: number
  share: number
  baselineShare: number
  /** `share - baselineShare`. */
  change: number
  /** `share / baselineShare`; null with no baseline events. */
  ratio: number | null
  /**
   * The change's two-proportion z-score; when the windows overlap, of each window's events outside the other. Null when
   * a window had no events, or, overlapping, had none outside the other (then nothing is significant).
   */
  zScore: number | null
  /**
   * Whether the change is too large to be chance, as the server judges it: one of its two event counts is at least 5,
   * and its z-score is past 1.96 either way, more the more values were compared (or, with few events expected in a
   * window, Fisher's exact test agrees; or null: a window had no events). Overlapping windows are judged on each one's
   * time outside the other, and the change must go the way the listed shares do. Not when the value is one of many that
   * come and go in both windows (a session among sessions): that may be chance however large the change.
   */
  significant: boolean
}

export type RateChangeResult = {
  from: string
  to: string
  baselineFrom: string
  baselineTo: string
  events: number
  baselineEvents: number
  properties: number
  changes: RateChange[]
  truncated: boolean
}

/** Which window the spike is compared with. */
export type BaselineOption = 'previous' | 'day' | 'week' | 'range'

export const baselineOptions: { value: BaselineOption; label: string }[] = [
  { value: 'previous', label: 'The period just before' },
  { value: 'day', label: 'The same time a day earlier' },
  { value: 'week', label: 'The same time a week earlier' },
  { value: 'range', label: 'The whole range shown' },
]

const noSpan = { ms: 0, ticks: 0 }

// The window just before `window`, as long as it: it ends where `window` starts. Windows move exactly, to the server's
// 100 ns: a spike can start or end finer than a millisecond (a bound kept as given), and one within a millisecond
// would otherwise get a baseline of no length.
const previous = ({ from, to }: TimeWindow): TimeWindow => ({ from: shiftInstant(from, instantSpan(from, to), -1), to: shiftInstant(from, noSpan) })

// The window from the same local time `days` calendar days earlier (across a daylight saving change that is 23 or 25
// hours a day), as long as `window`. Only the start moves by calendar days: a local time the change skipped (02:50 on
// the day clocks go forward) becomes an hour later, which could put a moved end before it.
const shiftDays = ({ from, to }: TimeWindow, days: number): TimeWindow => {
  const start = new Date(from)
  start.setDate(start.getDate() - days)
  // The start's millisecond moved, and its ticks past it as they were.
  const begin = shiftInstant(from, { ms: start.getTime() - Date.parse(from), ticks: 0 })
  return { from: begin, to: shiftInstant(begin, instantSpan(from, to)) }
}

/**
 * The baseline window for `spike`; `range` is the whole span the histogram shows. `day` and `week` start at the same
 * local time a day or a week earlier, so a daylight saving change between them doesn't move it by an hour, and are as
 * long as the spike.
 */
export function baselineWindow(option: BaselineOption, spike: TimeWindow, range: TimeWindow): TimeWindow {
  switch (option) {
    case 'previous':
      return previous(spike)
    case 'day':
      return shiftDays(spike, 1)
    case 'week':
      return shiftDays(spike, 7)
    case 'range':
      return range
  }
}

const builtIns: readonly string[] = ['Level', 'Service', 'Environment', 'TraceId', 'SpanId', 'EventType', 'MessageTemplate'] satisfies FilterBuiltIn[]

/** What a change's property is as a click-to-filter target, or null if the filter helpers can't name it. */
export function changeTarget(property: RateChangeProperty): FilterTarget | null {
  if (property.builtIn !== null) return builtIns.includes(property.builtIn) ? { builtIn: property.builtIn as FilterBuiltIn } : null
  if (property.path !== null) return { path: property.path }
  if (property.resource !== null) return { resource: property.resource }
  return null
}

/** `Name = value` for a change, or null when the filter box can't hold it (e.g. text with a line break). */
export function changeClause(change: RateChange): string | null {
  const target = changeTarget(change.property)
  return target && propertyFilter(target, change.value, 'include')
}

/** A share (0 to 1) as a percentage: one decimal under 10%, none above. */
export function formatShare(share: number): string {
  const percent = share * 100
  if (percent === 0) return '0%'
  if (percent < 0.1) return '<0.1%'
  return `${percent < 10 ? percent.toFixed(1) : Math.round(percent)}%`
}

/** A change in share in percentage points, signed: `+12.5 pp`, `−3 pp`, `+<0.1 pp` (a change too small to show, which a significant change judged outside an overlap can be). */
export function formatChange(change: number): string {
  const points = Math.abs(change * 100)
  const text = points < 10 ? points.toFixed(1) : String(Math.round(points))
  if (change === 0) return '0 pp'
  if (text === '0.0') return `${change > 0 ? '+' : '−'}<0.1 pp`
  return `${change > 0 ? '+' : '−'}${text} pp`
}

/** How many times the baseline share the spike share is: `×3.2`, or `new` with no baseline events. */
export function formatRatio(change: RateChange): string {
  if (change.ratio === null) return change.events > 0 ? 'new' : '–'
  if (change.ratio === 0) return 'gone'
  return `×${change.ratio < 10 ? change.ratio.toFixed(1) : Math.round(change.ratio).toLocaleString()}`
}

/** A change's value as text: a template for `@EventType`, a string as itself, anything else as JSON. */
export function displayValue(change: RateChange): string {
  if (change.label) return change.label
  const { value } = change
  if (typeof value === 'string') return value
  if (typeof value === 'object') return value.rawJSON
  return String(value)
}

/**
 * What the panel says when the windows overlap, as the server judges them: a baseline holding the spike (the whole range)
 * is judged on its time outside the spike, a spike holding the baseline on its time outside it, and windows overlapping
 * in part each on its time outside the other. Null when they don't overlap.
 */
export function overlapNote(spike: TimeWindow, baseline: TimeWindow): string | null {
  // Compared exactly: windows within a millisecond of each other can still overlap, or not.
  const before = (a: string, b: string) => compareInstants(a, b) < 0
  const atOrBefore = (a: string, b: string) => compareInstants(a, b) <= 0
  if (!(before(baseline.from, spike.to) && before(spike.from, baseline.to))) return null
  if (atOrBefore(baseline.from, spike.from) && atOrBefore(spike.to, baseline.to))
    return 'The baseline holds the spike: each change is judged on the baseline’s time outside the spike.'
  if (atOrBefore(spike.from, baseline.from) && atOrBefore(baseline.to, spike.to))
    return 'The spike holds the baseline: each change is judged on the spike’s time outside the baseline.'
  return 'The windows overlap: each change is judged on each window’s time outside the other.'
}
