/** Relative presets, keyed by their `?range=` value. */
export const rangePresets = [
  { key: '5m', label: 'Last 5 minutes', ms: 5 * 60_000 },
  { key: '15m', label: 'Last 15 minutes', ms: 15 * 60_000 },
  { key: '1h', label: 'Last hour', ms: 60 * 60_000 },
  { key: '4h', label: 'Last 4 hours', ms: 4 * 60 * 60_000 },
  { key: '24h', label: 'Last 24 hours', ms: 24 * 60 * 60_000 },
  { key: '7d', label: 'Last 7 days', ms: 7 * 24 * 60 * 60_000 },
  { key: '30d', label: 'Last 30 days', ms: 30 * 24 * 60 * 60_000 },
] as const

export type RangePreset = (typeof rangePresets)[number]['key']

/**
 * The Events time range as kept in the URL: `?range=1h` (relative to when the search runs), or
 * absolute `?from=`/`?to=` ISO instants (either may be open). Neither means all time.
 */
export type TimeRange = { range?: RangePreset; from?: string; to?: string }

export const isRangePreset = (value: unknown): value is RangePreset =>
  rangePresets.some((p) => p.key === value)

const isInstant = (value: unknown): value is string =>
  typeof value === 'string' && value.trim() !== '' && !Number.isNaN(Date.parse(value))

/** Reads the range from raw search params; absolute bounds win over a preset, bad values are dropped. */
export function parseTimeRange({ range, from, to }: Record<string, unknown>): TimeRange {
  if (isInstant(from) || isInstant(to)) {
    return { ...(isInstant(from) && { from }), ...(isInstant(to) && { to }) }
  }
  return isRangePreset(range) ? { range } : {}
}

/** Concrete ISO bounds for a search starting at `now`. */
export function resolveTimeRange(range: TimeRange, now = Date.now()): { from?: string; to?: string } {
  const preset = rangePresets.find((p) => p.key === range.range)
  if (preset) return { from: new Date(now - preset.ms).toISOString(), to: new Date(now).toISOString() }
  return {
    ...(range.from && { from: exactInstant(range.from) }),
    ...(range.to && { to: exactInstant(range.to) }),
  }
}

// ISO 8601 with a fraction finer than a millisecond (up to the server's 100 ns), that isn't zeros past it.
const finerThanMs = /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}0*[1-9]\d*(?:Z|[+-]\d{2}:\d{2})$/
const maxDigits = /\.\d{4,7}(?:Z|[+-])/

/**
 * An instant as ISO in UTC, or as given when it is finer than a millisecond (a range the server returned, from an API
 * caller's bounds), which a `Date` would cut to its millisecond: a bound replayed keeps the events it held.
 */
export const exactInstant = (iso: string) => (finerThanMs.test(iso) && maxDigits.test(iso) ? iso : new Date(iso).toISOString())

/**
 * The later of `ms` and the bound `iso`, as ISO: the bound (as {@link exactInstant} keeps it) when it is the later,
 * so a bound finer than a millisecond isn't cut to it. `Date.parse` cuts it down, so a bound parsed at `ms` or
 * later is at least `ms`.
 */
export const laterInstant = (ms: number, iso?: string) => (iso !== undefined && Date.parse(iso) >= ms ? exactInstant(iso) : new Date(ms).toISOString())

/** The earlier of `ms` and the bound `iso`, as ISO, as {@link laterInstant}: a bound parsed before `ms` is before it. */
export const earlierInstant = (ms: number, iso?: string) => (iso !== undefined && Date.parse(iso) < ms ? exactInstant(iso) : new Date(ms).toISOString())

// The 100 ns ticks past an instant's millisecond (its 4th to 7th fraction digits), which `Date.parse` drops.
const subMs = (iso: string) => Number(/T\d{2}:\d{2}:\d{2}\.\d{3}(\d{1,4})/.exec(iso)?.[1].padEnd(4, '0') ?? 0)

/**
 * Compares two ISO instants exactly, to the server's 100 ns: negative when `a` is earlier, 0 when they are the same
 * instant, positive when later (NaN if either isn't one). `Date.parse` alone cuts both to their millisecond, so two
 * bounds within one would compare equal. Relies on `Date.parse` flooring a fraction to its millisecond (the ticks past
 * it are then added), which differs from cutting it toward zero only before 1970.
 */
export const compareInstants = (a: string, b: string) => {
  const ms = Date.parse(a) - Date.parse(b)
  return ms !== 0 ? ms : subMs(a) - subMs(b)
}

/** A span or an instant, exact to 100 ns: whole milliseconds (floored), and the 100 ns ticks past them (0 to 9999). */
export type Ticks = { ms: number; ticks: number }

const carry = (ms: number, ticks: number): Ticks =>
  ticks < 0 ? { ms: ms - 1, ticks: ticks + 10_000 } : ticks >= 10_000 ? { ms: ms + 1, ticks: ticks - 10_000 } : { ms, ticks }

/** The span from `from` to `to` (ISO instants), exactly, as {@link compareInstants} reads them (negative when `to` is earlier). */
export const instantSpan = (from: string, to: string): Ticks => carry(Date.parse(to) - Date.parse(from), subMs(to) - subMs(from))

/**
 * The ISO instant `span` after `iso` (before it with `sign` -1), exactly: in UTC, with 4 to 7 fraction digits when it
 * is finer than a millisecond (as {@link exactInstant} keeps it), else as `toISOString` writes it.
 */
export function shiftInstant(iso: string, span: Ticks, sign: 1 | -1 = 1): string {
  const { ms, ticks } = carry(Date.parse(iso) + sign * span.ms, subMs(iso) + sign * span.ticks)
  const text = new Date(ms).toISOString()
  return ticks === 0 ? text : text.replace(/Z$/, `${String(ticks).padStart(4, '0').replace(/0+$/, '')}Z`)
}

const pad = (n: number, width = 2) => String(n).padStart(width, '0')

/** Local `YYYY-MM-DDTHH:mm` (`:ss` too with `seconds`, unless 0, as the input writes it), the `datetime-local` input format. */
export function toLocalInput(iso: string | undefined, { seconds = false } = {}) {
  if (!iso) return ''
  const d = new Date(iso)
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}${seconds && d.getSeconds() ? `:${pad(d.getSeconds())}` : ''}`
}

/** A `datetime-local` value (local time) as an ISO instant; empty stays open. */
export const fromLocalInput = (value: string) => (value ? new Date(value).toISOString() : undefined)

/** Local `YYYY-MM-DD HH:mm`. */
const formatShort = (iso: string) => toLocalInput(iso).replace('T', ' ')

export function describeTimeRange(range: TimeRange) {
  const preset = rangePresets.find((p) => p.key === range.range)
  if (preset) return preset.label
  if (range.from && range.to) return `${formatShort(range.from)} → ${formatShort(range.to)}`
  if (range.from) return `Since ${formatShort(range.from)}`
  if (range.to) return `Before ${formatShort(range.to)}`
  return 'All time'
}

/**
 * The range an event's error group opens on: the default (the last 24 hours) for a recent event, else the day around it,
 * so the group shows this occurrence (to a user whose access policies filter rows, a group has none outside it).
 */
export function errorGroupRange(timestamp: string, now = Date.now()): TimeRange {
  const at = Date.parse(timestamp)
  const halfDay = 12 * 3_600_000
  // An event stamped ahead of this clock opens on the day around it too: the default range ends now.
  if (!Number.isFinite(at) || (at <= now && now - at < 2 * halfDay - 3_600_000)) return {}
  return { from: new Date(at - halfDay).toISOString(), to: new Date(at > now ? at + halfDay : Math.min(at + halfDay, now)).toISOString() }
}
