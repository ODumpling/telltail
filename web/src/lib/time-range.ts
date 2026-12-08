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
    ...(range.from && { from: new Date(range.from).toISOString() }),
    ...(range.to && { to: new Date(range.to).toISOString() }),
  }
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
