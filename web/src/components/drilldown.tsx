import { useCallback, type MouseEvent } from 'react'
import type uPlot from 'uplot'
import { useNavigate, useRouter } from '@tanstack/react-router'
import type { AggregateQueryResult } from '@/lib/api'
import { drillDown, drillNote, drillTitle, ranAt } from '@/lib/drilldown'
import type { TimeRange } from '@/lib/time-range'
import type { TimeSeries } from '@/lib/time-series'

/**
 * Where a clicked group goes, as router link options, and its tooltip (`title`); `note`, when its events are wider
 * than the group (keys it can't narrow by, values that may include adjacent ones), for a mark's own tooltip.
 */
export type DrillLink = (
  | { to: '/events'; search: { filter?: string; signals?: string; signalsInFilter?: true } & TimeRange }
  | { to: '/metrics'; search: { query?: string } & TimeRange }
) & { title: string; note?: string }

/**
 * A group's drilldown link: `values` in column order like a row (`undefined` leaves a column out, see `drillDown`);
 * `what` names the group in the tooltip; `shown`, the aggregate column the clicked mark draws (see `drillDown`; by
 * default the one {@link drillFor} was given). Null when it can't be opened.
 */
export type Drill = (values: readonly unknown[], what?: string, shown?: number) => DrillLink | null

/**
 * The drilldown of a result's groups: Events (with the `signals`, unless the server wrote them into the where as they
 * ran: they use now()) or the metrics explorer, over the clicked bucket or else the bounds the result ran over
 * (`from`/`to`, not a preset such as the last hour, which would be read again when the link opens and no longer be
 * what the result counted; without an end, the instant it ran). Undefined when the result has none (its rows don't
 * open anything). `shown`: the aggregate column every mark draws (a single value, a pie's slices), if one does.
 */
export function drillFor(result: AggregateQueryResult, signals?: string, shown?: number): Drill | undefined {
  if (!result.drilldown) return undefined
  const opened = result.drilldown.signalsInWhere ? undefined : signals
  const range = ranAt(result)
  return (values, what, column = shown) => {
    const drill = drillDown(result, values, column)
    if (!drill) return null
    const bounds: TimeRange = drill.from ? { from: drill.from, to: drill.to } : range
    const title = drillTitle(drill, what)
    const note = drillNote(drill)
    return drill.kind === 'metrics'
      ? { to: '/metrics', search: { query: drill.query, ...bounds }, title, ...(note && { note }) }
      : {
          to: '/events',
          search: { filter: drill.query, signals: opened, ...(result.drilldown?.signalsInWhere && { signalsInFilter: true as const }), ...bounds },
          title,
          ...(note && { note }),
        }
  }
}

/** Opens a drilldown link from a click on a drawing (a chart, slice or cell): a new tab with Ctrl, ⌘ or Shift, as a link would. */
export function useOpenDrill() {
  const navigate = useNavigate()
  const router = useRouter()
  return useCallback(
    (link: DrillLink, event?: Pick<MouseEvent, 'metaKey' | 'ctrlKey' | 'shiftKey'>) => {
      const { title: _title, note: _note, ...options } = link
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
 * The drilldown of a chart's point: its bucket (by `index`), and the group of its line when one was picked (else, when
 * the line has no row there (a count filled in as 0), or when the line's can't be opened, every line's: the bucket's
 * events). Null when it can't be opened.
 */
export function pickPoint(result: AggregateQueryResult, series: TimeSeries, drill: Drill) {
  const timeIndex = result.columns.findIndex((c) => c.type === 'time')
  // A picked line's count(P) is the one its point counted; the whole bucket (no line picked) is every column's.
  const bucket = (index: number, shown?: number) => {
    const values: unknown[] = []
    values[timeIndex] = series.times[index]
    return drill(values, undefined, shown)
  }
  return (index: number, line: number | null) => {
    const picked = line !== null ? series.series[line] : undefined
    const group = picked?.filled?.[index] ? undefined : picked?.group
    if (!group) return bucket(index, picked?.aggregate)
    const values = [...group]
    values[timeIndex] = series.times[index]
    return drill(values, picked?.label, picked?.aggregate) ?? bucket(index, picked?.aggregate)
  }
}

/** Within this many px of a line's point, a click picks that line. */
const pickDistance = 24

/**
 * The shown line with a point at `index` nearest the pointer, within {@link pickDistance} in the plot (across and
 * up), that has a row there (`hasRow`: not a count filled in as 0); null for none.
 */
export function nearestLine(
  u: Pick<uPlot, 'cursor' | 'series' | 'data' | 'valToPos'>,
  index: number,
  hasRow: (line: number, index: number) => boolean = () => true,
): number | null {
  const { left, top } = u.cursor
  const time = u.data[0][index]
  if (left == null || top == null || time == null) return null
  const across = u.valToPos(time, 'x') - left
  let best: number | null = null
  let distance = pickDistance
  for (let s = 1; s < u.series.length; s++) {
    const value = u.data[s][index]
    if (!u.series[s].show || value == null || !hasRow(s - 1, index)) continue
    const d = Math.hypot(across, u.valToPos(value, 'y') - top)
    if (d <= distance) {
      distance = d
      best = s - 1
    }
  }
  return best
}

/** What a mark of many groups ("Other", a map place of several) adds to its tooltip where the rest open their events (or series). */
export const otherNote = 'many groups, so it doesn’t link to them'

/** A drawn mark's tooltip: what it shows, then what a click opens (and how that is wider than the group), or why it doesn't. */
export const markTitle = (text: string, link: DrillLink | null, several: boolean) =>
  link ? `${text} · ${link.title}` : several ? `${text} · ${otherNote}` : text

/** A click on a mark that can't be opened (many groups): handled, so it doesn't open the panel's query either. */
export const consume = (event: Pick<MouseEvent, 'preventDefault'>) => event.preventDefault()
