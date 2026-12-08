import { useMemo, type MouseEvent } from 'react'
import { Link } from '@tanstack/react-router'
import type { PanelOptions } from '@/lib/api'
// Bundled, not fetched: works offline. Natural Earth 1:110m countries (public domain); see countries-110m.mjs.
import countries from '@/lib/geo/countries-110m.json'
import { consume, markTitle, useOpenDrill, type DrillLink } from '@/components/drilldown'
import { Summary } from '@/components/panel-visualizations'
import { countryKey, formatNumber, mapLatitudes, minShade, seriesColor, type MapData } from '@/lib/panels'

type Country = { c: string; n: string; d: string }

const world = countries as Country[]

/** A country by its code or English name, upper-cased (both as `countryKey` makes them). */
const byKey = new Map<string, Country>(world.flatMap((c) => [...(c.c ? [[c.c, c] as const] : []), [countryKey(c.n), c] as const]))
// The common English name where Natural Earth's short one differs.
byKey.set('UNITED STATES', byKey.get('US')!)

/** How many places the caption names. */
const topCount = 5

/** A place on the map: a country (by the keys of the values it was matched by) or a point. */
export type MapPlace = { keys: string[] } | { lat: number; lon: number }

/** What a place opens: its link, `'several'` (many groups: nothing), or null (no drilldown). */
type PlaceLink = DrillLink | 'several' | null

/**
 * World map (equirectangular, Antarctica left out) of counts by country, shaded light to dark in the panel's first
 * colour, or by latitude and longitude, as circles sized by value. Places have tooltips; the largest are also
 * listed as text. Loaded on demand: the outline is ~110 kB. With `drill`, a click on a place, or its name in the list
 * of the largest (a link, the keyboard route), opens its events; a place of `'several'` groups (a country matched by
 * more than one row) doesn't, and its click (on the map or in the list) does nothing. Its summary says so when one of
 * the largest is a link, naming what they open (`metric`: series in Metrics).
 */
export default function GeoMap({
  data,
  options,
  label,
  id,
  drill,
  metric = false,
}: {
  data: MapData
  options?: PanelOptions | null
  label: string
  id?: string
  drill?: (place: MapPlace) => DrillLink | 'several' | null
  /** A metric panel's map: its places open series in Metrics, not events. */
  metric?: boolean
}) {
  const open = useOpenDrill()
  // Handled, so the panel doesn't open its query too (nor for a place of several groups, which opens nothing).
  const pick = (link: PlaceLink) => (event: MouseEvent) => {
    if (link === 'several') consume(event)
    if (!link || link === 'several') return
    event.preventDefault()
    open(link, event)
  }
  const color = seriesColor(options, 0)
  const shade = (value: number) => minShade + (1 - minShade) * (data.max > 0 ? value / data.max : 0)

  const { matched, keys, unmatched } = useMemo(() => {
    const keysOf = new Map<Country, string[]>()
    if (data.kind !== 'countries') return { matched: new Map<Country, number>(), keys: keysOf, unmatched: data.unmatched }
    const found = new Map<Country, number>()
    let missing = data.unmatched
    for (const [key, value] of data.values) {
      const country = byKey.get(key)
      if (country) {
        found.set(country, (found.get(country) ?? 0) + value)
        keysOf.set(country, [...(keysOf.get(country) ?? []), key])
      } else missing += value
    }
    return { matched: found, keys: keysOf, unmatched: missing }
  }, [data])

  // Each place's link, worked out once: for its shape's pointer, tooltip and click, and the list of the largest.
  const countryLinks = useMemo(
    () => new Map<Country, PlaceLink>([...matched.keys()].map((c) => [c, drill?.({ keys: keys.get(c) ?? [] }) ?? null])),
    [drill, matched, keys],
  )
  const points = useMemo(
    () =>
      data.kind === 'points'
        ? [...data.points].sort((a, b) => b.value - a.value).map((p) => ({ ...p, link: drill?.({ lat: p.lat, lon: p.lon }) ?? null }))
        : [],
    [data, drill],
  )

  const largest: { text: string; link: PlaceLink }[] =
    data.kind === 'countries'
      ? [...matched].sort((a, b) => b[1] - a[1]).map(([c, v]) => ({ text: `${c.n} ${formatNumber(v)}`, link: countryLinks.get(c) ?? null }))
      : points.map((p) => ({ text: `${p.lat.toFixed(1)}, ${p.lon.toFixed(1)}: ${formatNumber(p.value)}`, link: p.link }))
  const top = largest.map((p) => p.text)
  const places = data.kind === 'countries' ? matched.size : data.points.length
  const summary = `${label}: ${data.aggregate} ${data.kind === 'countries' ? 'by country' : 'by location'}, ${places.toLocaleString()} ${places === 1 ? 'place' : 'places'}${top.length > 0 ? `; most: ${top.slice(0, 10).join(', ')}` : ''}`
  // The largest places, listed under the map, with their links.
  const listed = largest.slice(0, topCount)
  const linked = listed.some((p) => p.link && p.link !== 'several')

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-1">
      <Summary id={id} text={linked ? `${summary}. Its largest places link to their ${metric ? 'series in Metrics' : 'events'}.` : summary} />
      <svg
        viewBox={`0 ${90 - mapLatitudes.north} 360 ${mapLatitudes.north - mapLatitudes.south}`}
        role="img"
        aria-label={summary}
        className="min-h-0 w-full flex-1"
      >
        {world.map((country, i) => {
          const value = matched.get(country)
          const link = countryLinks.get(country) ?? null
          const text = value === undefined ? country.n : `${country.n}: ${formatNumber(value)}`
          return (
            <path
              key={i}
              d={country.d}
              fill={value === undefined ? 'var(--muted)' : color}
              fillOpacity={value === undefined ? 1 : shade(value)}
              stroke="var(--background)"
              strokeWidth={0.25}
              data-country={country.c || undefined}
              className={link && link !== 'several' ? 'cursor-pointer' : undefined}
              onClick={link ? pick(link) : undefined}
            >
              <title>{markTitle(text, link === 'several' ? null : link, link === 'several')}</title>
            </path>
          )
        })}
        {data.kind === 'points' &&
          points.map((p, i) => (
            <circle
              key={i}
              cx={p.lon + 180}
              cy={90 - p.lat}
              r={0.8 + 4 * Math.sqrt(data.max > 0 ? p.value / data.max : 0)}
              fill={color}
              fillOpacity={0.6}
              stroke="var(--background)"
              strokeWidth={0.3}
              className={p.link && p.link !== 'several' ? 'cursor-pointer' : undefined}
              onClick={p.link ? pick(p.link) : undefined}
            >
              <title>{markTitle(`${p.lat.toFixed(2)}, ${p.lon.toFixed(2)}: ${formatNumber(p.value)}`, p.link === 'several' ? null : p.link, p.link === 'several')}</title>
            </circle>
          ))}
      </svg>
      {top.length === 0 ? (
        <p className="text-[10px] text-muted-foreground">
          No locations matched.{unmatched > 0 && ` ${formatNumber(unmatched)} not on the map.`}
        </p>
      ) : (
        // Wrapping, not cut off: every place listed (and each link) can be seen when it has focus.
        <ul aria-label="Largest places" className="flex flex-wrap gap-x-1 text-[10px] text-muted-foreground">
          {listed.map(({ text, link }, i) => (
            <li key={i}>
              {i > 0 && '· '}
              {link === 'several' ? (
                <span title={markTitle(text, null, true)} onClick={consume}>
                  {text}
                </span>
              ) : link ? (
                <Link
                  to={link.to}
                  search={link.search}
                  title={`${text} · ${link.title}`}
                  className="inline-flex min-h-6 items-center rounded-sm underline-offset-2 outline-none hover:text-foreground hover:underline focus-visible:ring-[3px] focus-visible:ring-ring/50"
                >
                  {text}
                </Link>
              ) : (
                text
              )}
            </li>
          ))}
          {unmatched > 0 && <li>· {formatNumber(unmatched)} not on the map</li>}
        </ul>
      )}
    </div>
  )
}
