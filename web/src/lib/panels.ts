import { columnText, type AggregateQueryResult, type PanelOptions, type PanelThreshold, type PanelVisualization } from '@/lib/api'
import { bucketTimes, formatValue, groupValues } from '@/lib/time-series'
import { isRawJson } from '@/lib/json'

/** Each visualization's name in the UI. */
export const visualizationLabels: Record<PanelVisualization, string> = {
  chart: 'Chart',
  table: 'Table',
  value: 'Single value',
  pie: 'Pie',
  bar: 'Bar',
  heatmap: 'Heatmap',
  gauge: 'Gauge',
  map: 'Map',
}

/** Palette names → the theme's colour (each has light and dark variants). */
const namedColors: Record<string, string> = {
  blue: 'var(--series-1)',
  orange: 'var(--series-2)',
  teal: 'var(--series-3)',
  yellow: 'var(--series-4)',
  pink: 'var(--series-5)',
  green: 'var(--series-6)',
  purple: 'var(--series-7)',
  red: 'var(--series-8)',
  gray: 'var(--muted-foreground)',
}

/** A panel colour (palette name or `#rrggbb`) as CSS; unknown ones fall back to `fallback`. */
export function cssColor(color: string | null | undefined, fallback = 'var(--series-1)'): string {
  if (!color) return fallback
  const lower = color.toLowerCase()
  return namedColors[lower] ?? (/^#[0-9a-f]{6}$/.test(lower) ? lower : fallback)
}

/** The palette, in its fixed order: series n's colour when none is chosen. */
const palette = Array.from({ length: 8 }, (_, i) => `var(--series-${i + 1})`)

/**
 * The CSS colour of series `index`: the panel's chosen colour, else the palette's (in its fixed order). A series whose
 * palette colour is one chosen for another series takes instead one the chosen series left free (the first one with
 * the first repeat, and so on), so no two of the first 8 share a colour.
 */
export function seriesColor(options: PanelOptions | null | undefined, index: number): string {
  const chosen = options?.colors ?? []
  const own = palette[index % palette.length]
  if (index < chosen.length) return cssColor(chosen[index], own)
  const taken = chosen.map((c) => cssColor(c, ''))
  if (!taken.includes(own)) return own
  const free = palette.slice(0, chosen.length).filter((c) => !taken.includes(c))
  const repeats = palette.filter((c, i) => i >= chosen.length && taken.includes(c))
  return free[repeats.indexOf(own)] ?? own
}

/** A CSS colour resolved to a value a canvas can draw with (`var(--x)` looked up on `style`). */
export function resolveColor(css: string, style: CSSStyleDeclaration, fallback: string): string {
  const variable = /^var\((--[\w-]+)\)$/.exec(css)
  return (variable ? style.getPropertyValue(variable[1]).trim() : css) || fallback
}

/** The highest threshold at or below `value` (thresholds are ascending), or undefined. */
export function thresholdFor(value: number, thresholds: PanelThreshold[] | null | undefined): PanelThreshold | undefined {
  let found: PanelThreshold | undefined
  for (const t of thresholds ?? []) if (value >= t.value) found = t
  return found
}

/** A number for display: up to 3 decimals, grouped, with the unit after it. */
export function formatNumber(value: number, unit?: string | null): string {
  const text = value.toLocaleString(undefined, { maximumFractionDigits: 3 })
  return unit ? `${text} ${unit}` : text
}

/** Index of the first number aggregate column, or -1. */
export const numberAggregate = (result: AggregateQueryResult) =>
  result.columns.findIndex((c) => c.kind === 'aggregate' && c.type === 'number')

/** The aggregate value of a query without `group by` (its first row), with the aggregate's name. */
export function singleNumber(result: AggregateQueryResult): { value: number | null; name: string } | null {
  const index = numberAggregate(result)
  if (index < 0) return null
  const value = result.rows[0]?.[index]
  return { value: typeof value === 'number' && Number.isFinite(value) ? value : null, name: result.columns[index].name }
}

/** A bar or slice; `group`: its group keys' values in column order (see `groupValues`), none for "Other" or without keys. */
export type Category = { label: string; value: number; other?: boolean; group?: unknown[] }

/** Categories of a result: the largest `limit` groups (or the first, when ordered), with the rest as "Other" if adding up means something. */
export type Categories = { items: Category[]; aggregate: string; hidden: number }

/** Default number of categories pies and bars show. */
export const defaultLimit = { pie: 6, bar: 10 } as const

/** The most categories a pie or bar may show (the server's limit). */
export const maxLimit = 50

/**
 * One category per group of a result without `time()`: its group keys as the label and its first number aggregate.
 * Null when there's no number aggregate or there's a time key. Beyond `limit` (largest first, or in the query's
 * order with `order by`), counts and sums are added up as "Other"; other aggregates are left out (`hidden`).
 */
export function toCategories(result: AggregateQueryResult, limit: number): Categories | null {
  const aggregate = numberAggregate(result)
  if (aggregate < 0 || result.columns.some((c) => c.type === 'time')) return null
  const groups = result.columns.flatMap((c, i) => (c.kind === 'group' ? [i] : []))
  const all = result.rows
    .map((row, order) => ({
      label: groups.length === 0 ? result.columns[aggregate].name : groups.map((i) => formatValue(row[i])).join(' · '),
      value: row[aggregate],
      group: groupValues(result, groups, row),
      order,
    }))
    .filter((c): c is { label: string; value: number; group: unknown[] | undefined; order: number } => typeof c.value === 'number' && Number.isFinite(c.value))
  if (!result.ordered) all.sort((a, b) => b.value - a.value || a.order - b.order)
  const shown: Category[] = all.slice(0, limit).map(({ label, value, group }) => ({ label, value, ...(group && { group }) }))
  const rest = all.slice(limit)
  const name = result.columns[aggregate].name
  const additive = isAdditive(columnText(result.columns[aggregate]))
  if (rest.length > 0 && additive) shown.push({ label: 'Other', value: rest.reduce((sum, c) => sum + c.value, 0), other: true })
  return { items: shown, aggregate: name, hidden: additive ? 0 : rest.length }
}

/**
 * Whether groups of an aggregate add up to the aggregate over their union: `count(…)` and `sum(…)`, but not
 * `count(distinct …)` (a value in two groups is still one value). Takes the aggregate's canonical TQL text (a result
 * column's {@link columnText}, also when `as` named it otherwise).
 */
export const isAdditive = (aggregate: string) => /^(count\((?!distinct\s)|sum\()/i.test(aggregate)

/** A heatmap row: its key as JSON (`key`), as text, as a number (null for text), and the value itself. */
export type HeatmapBucket = { key: string; label: string; number: number | null; value: unknown }

/** Time × bucket counts: `cells[bucket][time]`, null where no group matched. */
export type Heatmap = { times: number[]; buckets: HeatmapBucket[]; cells: (number | null)[][]; max: number; aggregate: string; bucket: string }

/** The faintest a heatmap cell or map country with a value is drawn, so it still stands out from an empty one. */
export const minShade = 0.25

/** Cells beyond this many make a heatmap unreadable (and slow): the panel shows a table instead. */
export const maxHeatmapCells = 20_000

/**
 * A result grouped by `time()` and one other key (a number bucket such as `Elapsed - Elapsed % 100`, or text) as a
 * heatmap: columns are time buckets (gap-filled like charts), rows the other key's values (numbers ascending, then
 * text, then none). Null without exactly that shape, with two rows for one cell, or when truncated; `'too-large'` past
 * {@link maxHeatmapCells}.
 */
export function toHeatmap(result: AggregateQueryResult): Heatmap | 'too-large' | null {
  const timeIndex = result.columns.findIndex((c) => c.type === 'time')
  const groups = result.columns.flatMap((c, i) => (c.kind === 'group' && i !== timeIndex ? [i] : []))
  const aggregate = numberAggregate(result)
  if (timeIndex < 0 || groups.length !== 1 || aggregate < 0 || result.truncated || result.rows.length === 0) return null
  const keyIndex = groups[0]

  const buckets = new Map<string, HeatmapBucket>()
  const values = new Map<string, Map<number, number | null>>()
  for (const row of result.rows) {
    const raw = row[keyIndex] ?? null
    const key = JSON.stringify(raw)
    // An integer kept as its digits (RawJson) sorts as the number it is.
    const number = typeof raw === 'number' ? raw : isRawJson(raw) ? Number(raw.rawJSON) : null
    if (!buckets.has(key)) buckets.set(key, { key, label: formatValue(raw), number, value: raw })
    const value = row[aggregate]
    const time = Date.parse(String(row[timeIndex]))
    const cells = values.get(key) ?? new Map<number, number | null>()
    // Two rows for one cell (a piped query whose fields dropped a key), of no value too (Sol r4): not a heatmap.
    if (cells.has(time)) return null
    cells.set(time, typeof value === 'number' && Number.isFinite(value) ? value : null)
    values.set(key, cells)
  }

  const times = bucketTimes(result, timeIndex, result.rows.map((row) => Date.parse(String(row[timeIndex]))))
  const sorted = [...buckets.values()].sort((a, b) => {
    if (a.number !== null && b.number !== null) return a.number - b.number || exactOrder(a.value, b.value)
    if (a.number !== null || b.number !== null) return a.number !== null ? -1 : 1
    if (a.key === 'null' || b.key === 'null') return a.key === 'null' ? 1 : -1
    return a.label.localeCompare(b.label)
  })
  if (times.length * sorted.length > maxHeatmapCells) return 'too-large'
  const empty = !result.partial && columnText(result.columns[aggregate]).startsWith('count(') ? 0 : null
  const cells = sorted.map((b) => times.map((t) => values.get(b.key)?.get(t) ?? empty))
  const max = Math.max(0, ...cells.flat().map((v) => v ?? 0))
  return { times, buckets: sorted, cells, max, aggregate: result.columns[aggregate].name, bucket: result.columns[keyIndex].name }
}

// An integer exactly, kept as its digits or a double that is one; null otherwise.
const exactInteger = (value: unknown) =>
  isRawJson(value) ? BigInt(value.rawJSON) : typeof value === 'number' && Number.isInteger(value) ? BigInt(value) : null

/**
 * Two heatmap keys whose doubles are equal (2^64 - 1 kept as its digits, and 2^64), ordered by their exact values
 * where both are integers (Opus r5), so their rows don't swap with the order the result gave them in; else a tie.
 */
function exactOrder(a: unknown, b: unknown) {
  const x = exactInteger(a)
  const y = exactInteger(b)
  return x === null || y === null || x === y ? 0 : x < y ? -1 : 1
}

export type MapPoint = { lat: number; lon: number; value: number }
/** `unmatched`: the total of the groups the map can't place (no country, or a location missing or off the map). */
export type MapData =
  | { kind: 'countries'; values: Map<string, number>; unmatched: number; aggregate: string; max: number }
  | { kind: 'points'; points: MapPoint[]; unmatched: number; aggregate: string; max: number }

/** The latitudes the world map shows (Antarctica and the far north left out): points beyond are not on the map. */
export const mapLatitudes = { north: 86, south: -58 } as const

/** A coordinate: a number, or a non-blank numeric string (as text properties hold them); NaN otherwise. */
const coordinate = (value: unknown) =>
  typeof value === 'number' ? value : typeof value === 'string' && value.trim() !== '' ? Number(value) : Number.NaN

const isLatitude = (name: string) => /(^|[._@])lat(itude)?$/i.test(name)
const isLongitude = (name: string) => /(^|[._@])(lon|lng|longitude)$/i.test(name)

/**
 * A result grouped by location: by latitude and longitude keys (names ending in `latitude`/`lat` and
 * `longitude`/`lon`/`lng`, as `geoip` stores them) it is points; by one text key it is countries, the key being an
 * ISO 3166-1 alpha-2 code (`country_code`) or an English name, matched upper-cased. Null otherwise.
 * `countryKey` turns a value into the key it is matched by.
 */
export function toMapData(result: AggregateQueryResult): MapData | null {
  const aggregate = numberAggregate(result)
  if (aggregate < 0 || result.columns.some((c) => c.type === 'time')) return null
  const groups = result.columns.flatMap((c, i) => (c.kind === 'group' ? [i] : []))
  const name = result.columns[aggregate].name
  const lat = groups.find((i) => isLatitude(result.columns[i].name))
  const lon = groups.find((i) => isLongitude(result.columns[i].name))
  if (lat !== undefined && lon !== undefined) {
    const points: MapPoint[] = []
    let unmatched = 0
    for (const row of result.rows) {
      const [y, x, value] = [coordinate(row[lat]), coordinate(row[lon]), row[aggregate]]
      if (typeof value !== 'number' || !Number.isFinite(value) || value <= 0) continue
      const onMap = Number.isFinite(y) && Number.isFinite(x) && y >= mapLatitudes.south && y <= mapLatitudes.north && Math.abs(x) <= 180
      if (onMap) points.push({ lat: y, lon: x, value })
      else unmatched += value
    }
    return { kind: 'points', points, unmatched, aggregate: name, max: Math.max(0, ...points.map((p) => p.value)) }
  }
  if (groups.length !== 1) return null
  const values = new Map<string, number>()
  let unmatched = 0
  for (const row of result.rows) {
    const key = row[groups[0]]
    const value = row[aggregate]
    if (typeof value !== 'number' || !Number.isFinite(value)) continue
    if (typeof key !== 'string' || !key.trim()) {
      unmatched += value
      continue
    }
    const k = countryKey(key)
    values.set(k, (values.get(k) ?? 0) + value)
  }
  return { kind: 'countries', values, unmatched, aggregate: name, max: Math.max(0, ...values.values()) }
}

export const countryKey = (value: string) => value.trim().toUpperCase()

/**
 * The rows of a map's result behind a place: a country's (whose key, by `countryKey`, is one of `keys`) or a point's
 * (at `lat`, `lon`), as `toMapData` reads them: not the rows it leaves off the map (a value that isn't a finite
 * number, or for a point, not above 0). For many places, {@link mapRowIndex}.
 */
export function mapRows(result: AggregateQueryResult, place: MapPlaceKey): unknown[][] {
  return mapRowIndex(result)(place)
}

type MapPlaceKey = { keys: string[] } | { lat: number; lon: number }

/**
 * {@link mapRows} for every place of a result: the rows are read once, into maps by country key and by point, so a
 * map of 10,000 points doesn't read 10,000 rows for each (Opus r5: 7 s on the main thread). Each place's rows are in
 * the result's order.
 */
export function mapRowIndex(result: AggregateQueryResult): (place: MapPlaceKey) => unknown[][] {
  const groups = result.columns.flatMap((c, i) => (c.kind === 'group' ? [i] : []))
  const aggregate = numberAggregate(result)
  const counted = (row: unknown[], positive: boolean) => {
    const value = row[aggregate]
    return typeof value === 'number' && Number.isFinite(value) && (!positive || value > 0)
  }
  const lat = groups.find((i) => isLatitude(result.columns[i].name))
  const lon = groups.find((i) => isLongitude(result.columns[i].name))
  // Row indexes, so a place of several keys lists its rows in the result's order.
  const byCountry = new Map<string, number[]>()
  const byPoint = new Map<string, number[]>()
  const add = (index: Map<string, number[]>, key: string, i: number) => {
    const rows = index.get(key)
    if (rows) rows.push(i)
    else index.set(key, [i])
  }
  // A point's key: equal for coordinates that are === (0 and -0 alike), as the filter compared them; none for NaN.
  const pointKey = (a: number, b: number) => (Number.isNaN(a) || Number.isNaN(b) ? null : `${a},${b}`)
  result.rows.forEach((row, i) => {
    const country = row[groups[0]]
    if (typeof country === 'string' && counted(row, false)) add(byCountry, countryKey(country), i)
    if (lat === undefined || lon === undefined || !counted(row, true)) return
    const key = pointKey(coordinate(row[lat]), coordinate(row[lon]))
    if (key !== null) add(byPoint, key, i)
  })
  return (place) => {
    if (!('keys' in place)) {
      const key = pointKey(place.lat, place.lon)
      return (key === null ? [] : (byPoint.get(key) ?? [])).map((i) => result.rows[i])
    }
    const indexes = [...new Set(place.keys)].flatMap((key) => byCountry.get(key) ?? [])
    return indexes.sort((a, b) => a - b).map((i) => result.rows[i])
  }
}

/** Which settings each visualization reads. `colors`: several (one per series), or `color`: only the first. */
export const panelSettings: Record<PanelVisualization, readonly string[]> = {
  chart: ['colors'],
  table: [],
  value: ['unit', 'thresholds'],
  pie: ['donut', 'limit', 'colors'],
  bar: ['orientation', 'limit', 'color', 'thresholds'],
  heatmap: ['color'],
  gauge: ['min', 'max', 'unit', 'color', 'thresholds'],
  map: ['color'],
}

/**
 * The editor holds NaN where a number is half typed (`-`, `1e`) or a required one (a threshold's value) is empty.
 * Errors for those, and for a number of categories that isn't a whole number from 1 to 50, the visualization shows,
 * keyed like the server's below `options.`; the others are dropped (`options`, cleaned), as they can't be fixed where
 * they aren't shown.
 */
export function checkNumbers(
  visualization: PanelVisualization,
  options: PanelOptions | null | undefined,
): { errors: Record<string, string>; options: PanelOptions | null | undefined } {
  if (!options) return { errors: {}, options }
  const uses = panelSettings[visualization]
  const errors: Record<string, string> = {}
  const cleaned: PanelOptions = { ...options }
  for (const field of ['limit', 'min', 'max'] as const) {
    const value = options[field]
    if (value == null || Number.isFinite(value)) continue
    if (uses.includes(field)) errors[field] = 'Enter a number.'
    else cleaned[field] = null
  }
  // The server takes a whole number of categories: a fractional or huge one is refused where it's shown, dropped where not.
  const limit = cleaned.limit
  if (limit != null && !(Number.isInteger(limit) && limit >= 1 && limit <= maxLimit)) {
    if (uses.includes('limit')) errors.limit ??= `Enter a whole number from 1 to ${maxLimit}.`
    else cleaned.limit = null
  }
  if (options.thresholds?.some((t) => !Number.isFinite(t.value))) {
    if (uses.includes('thresholds'))
      options.thresholds.forEach((t, i) => {
        if (!Number.isFinite(t.value)) errors[`thresholds[${i}].value`] = 'Enter a number.'
      })
    else cleaned.thresholds = options.thresholds.filter((t) => Number.isFinite(t.value))
  }
  return { errors, options: cleaned }
}

/** Options without the unset ones; null when none is set (the server saves that as none). */
export function compactOptions(options: PanelOptions | null | undefined): PanelOptions | null {
  if (!options) return null
  const result: PanelOptions = {}
  if (options.donut) result.donut = true
  if (options.orientation) result.orientation = options.orientation
  if (options.limit != null) result.limit = options.limit
  if (options.min != null) result.min = options.min
  if (options.max != null) result.max = options.max
  if (options.unit) result.unit = options.unit
  if (options.colors?.length) result.colors = options.colors
  if (options.thresholds?.length) result.thresholds = options.thresholds
  return Object.keys(result).length > 0 ? result : null
}

/** A round number at or above `value` (1, 2, 2.5 or 5 × a power of ten). */
export function niceCeiling(value: number): number {
  if (value <= 0) return 1
  const power = 10 ** Math.floor(Math.log10(value))
  return ([1, 2, 2.5, 5, 10].find((step) => step * power >= value) ?? 10) * power
}

/** A gauge's scale: `min` (default 0) to `max` (default: a round number above the value and 1.2 × the highest threshold). */
export function gaugeScale(value: number | null, options?: PanelOptions | null): { min: number; max: number } {
  const min = options?.min ?? 0
  if (options?.max != null && options.max > min) return { min, max: options.max }
  const top = Math.max(value ?? 0, (options?.thresholds?.at(-1)?.value ?? 0) * 1.2)
  return { min, max: min + niceCeiling(top - min) }
}
