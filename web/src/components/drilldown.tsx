import { useCallback, type MouseEvent } from 'react'
import type uPlot from 'uplot'
import { useNavigate, useRouter } from '@tanstack/react-router'
import type { AggregateQueryResult } from '@/lib/api'
import { drillDown, drillTitle } from '@/lib/drilldown'
import type { TimeRange } from '@/lib/time-range'
import type { TimeSeries } from '@/lib/time-series'

/** Where a clicked group goes, as router link options, and its tooltip (`title`). */
export type DrillLink = (
  | { to: '/events'; search: { filter?: string; signals?: string } & TimeRange }
  | { to: '/metrics'; search: { query?: string } & TimeRange }
) & { title: string }

/**
 * A group's drilldown link: `values` in column order like a row (`undefined` leaves a column out, see `drillDown`);
 * `what` names the group in the tooltip. Null when it can't be opened.
 */
export type Drill = (values: readonly unknown[], what?: string) => DrillLink | null

/**
 * The drilldown of a result's groups: Events (with the `signals`) or the metrics explorer, over the clicked bucket or
 * else the bounds the result ran over (`from`/`to`, not a preset such as the last hour, which would be read again
 * when the link opens and no longer be what the result counted). Undefined when the result has none (its rows don't
 * open anything).
 */
export function drillFor(result: AggregateQueryResult, signals?: string): Drill | undefined {
  if (!result.drilldown) return undefined
  return (values, what) => {
    const drill = drillDown(result, values)
    if (!drill) return null
    const bounds: TimeRange = drill.from ? { from: drill.from, to: drill.to } : { from: result.from, to: result.to }
    const title = drillTitle(drill, what)
    return drill.kind === 'metrics'
      ? { to: '/metrics', search: { query: drill.query, ...bounds }, title }
      : { to: '/events', search: { filter: drill.query, signals, ...bounds }, title }
  }
}

/** Opens a drilldown link from a click on a drawing (a chart, slice or cell): a new tab with Ctrl, ⌘ or Shift, as a link would. */
export function useOpenDrill() {
  const navigate = useNavigate()
  const router = useRouter()
  return useCallback(
    (link: DrillLink, event?: Pick<MouseEvent, 'metaKey' | 'ctrlKey' | 'shiftKey'>) => {
      const { title: _title, ...options } = link
      if (event && (event.metaKey || event.ctrlKey || event.shiftKey)) window.open(router.buildLocation(options).href, '_blank', 'noopener')
      else void navigate(options)
    },
    [navigate, router],
  )
}

/** Whether the pointer moved since it went down (`down`): a drag (zooming a chart) ends in a click that isn't one. */
export const dragged = (down: { x: number; y: number } | null, event: Pick<globalThis.MouseEvent, 'clientX' | 'clientY'>) =>
  down !== null && Math.hypot(event.clientX - down.x, event.clientY - down.y) > 4

/**
 * The drilldown of a chart's point: its bucket (by `index`), and the group of its line when one was picked (else, or
 * when the line's can't be opened, every line's: the bucket's events). Null when it can't be opened.
 */
export function pickPoint(result: AggregateQueryResult, series: TimeSeries, drill: Drill) {
  const timeIndex = result.columns.findIndex((c) => c.type === 'time')
  const bucket = (index: number) => {
    const values: unknown[] = []
    values[timeIndex] = series.times[index]
    return drill(values)
  }
  return (index: number, line: number | null) => {
    const group = line !== null ? series.series[line]?.group : undefined
    if (!group) return bucket(index)
    const values = [...group]
    values[timeIndex] = series.times[index]
    return drill(values, series.series[line!]?.label) ?? bucket(index)
  }
}

/** Within this many px of a line's point, a click picks that line. */
const pickDistance = 24

/** The shown line with a point at `index` nearest the pointer, within {@link pickDistance}; null for none. */
export function nearestLine(u: Pick<uPlot, 'cursor' | 'series' | 'data' | 'valToPos'>, index: number): number | null {
  const top = u.cursor.top
  if (top == null) return null
  let best: number | null = null
  let distance = pickDistance
  for (let s = 1; s < u.series.length; s++) {
    const value = u.data[s][index]
    if (!u.series[s].show || value == null) continue
    const d = Math.abs(u.valToPos(value, 'y') - top)
    if (d <= distance) {
      distance = d
      best = s - 1
    }
  }
  return best
}

/** A click on a mark that can't be opened (many groups): handled, so it doesn't open the panel's query either. */
export const consume = (event: Pick<MouseEvent, 'preventDefault'>) => event.preventDefault()
