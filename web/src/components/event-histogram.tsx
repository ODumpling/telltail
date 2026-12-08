import { useEffect, useRef } from 'react'
import { useQuery } from '@tanstack/react-query'
import type uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'
import { dragged } from '@/components/drilldown'
import { Button } from '@/components/ui/button'
import { eventHistogramQuery, queryErrorMessage, type SelectedSignals } from '@/lib/api'
import { barFilter } from '@/lib/drilldown'
import { barAt, barWidth, levelOrder, stack, zoomRange, type BarSpan, type Histogram } from '@/lib/histogram'
import type { TimeWindow } from '@/lib/rate-change'

/** A span picked to compare (`spike`) and the whole span the histogram shows (`shown`). */
export type CompareSelection = { spike: TimeWindow; shown: TimeWindow }

/**
 * Event counts over time, stacked by level, for the list's filter and the exact bounds its first page used (so the
 * bars add up to the events the list pages through). Dragging across it zooms to that span; a click on a bar narrows to
 * its bucket (`onPick`), and to the level of the part of the stack clicked (null for events without one), with the
 * filter as the bars counted it (see `barFilter`; no click when that can't be told). While
 * `comparing`, a drag picks the span to compare with a baseline instead (`onCompare`), a click does nothing, and
 * `spike` stays marked on the chart.
 */
export function EventHistogram({
  filter,
  signals,
  from,
  to,
  onZoom,
  onPick,
  comparing = false,
  spike = null,
  onComparingChange,
  onCompare,
}: {
  filter: string
  signals?: SelectedSignals
  from?: string
  to?: string
  onZoom: (range: { from: string; to: string }) => void
  onPick?: (pick: HistogramPick) => void
  comparing?: boolean
  spike?: TimeWindow | null
  onComparingChange?: (comparing: boolean) => void
  onCompare?: (selection: CompareSelection) => void
}) {
  const { data, error, isPending } = useQuery(eventHistogramQuery({ filter, signals, from, to }))

  if (isPending) return <div className="h-52 shrink-0" aria-hidden />
  if (error)
    return (
      <p className="shrink-0 text-sm text-destructive">
        {queryErrorMessage(error, 'Couldn’t load the event histogram. The list below is unaffected.')}
      </p>
    )
  // Rows past the server's row limit (`Query:MaxRows`) are missing: a total or bars would be wrong.
  if (data.truncated)
    return <p className="shrink-0 text-sm text-muted-foreground">The histogram needs more rows than the server’s row limit (Query:MaxRows) allows.</p>
  if (data.total === 0) return null
  // The bars reach past the bounds at either end (whole buckets): what they show is clamped to them.
  const shown = zoomRange(data.times[0], data.times[data.times.length - 1] + data.width, { from, to })
  const compare = onCompare && onComparingChange && shown ? { shown, onCompare, onComparingChange } : null
  // A bar opens with the filter as the bars counted it: a filter that reads now() again would hold other events.
  const ran = barFilter(filter, data.drilldown, Boolean(signals?.ids.length))
  const pick = onPick && ran ? (bar: BarPick) => onPick({ ...bar, ...ran }) : undefined
  return (
    <section aria-label="Event histogram" className="flex shrink-0 flex-col gap-1">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-sm text-muted-foreground tabular-nums">
          {data.total.toLocaleString()} {data.total === 1 ? 'event' : 'events'}, {data.bucket} per bar.{' '}
          {compare && comparing
            ? 'Drag across a spike to see which property values changed.'
            : pick
              ? 'Click a bar to see its events (a level’s part: that level’s), or drag across the chart to zoom in.'
              : 'Drag across the chart to zoom in.'}
        </p>
        {compare && (
          <div className="flex gap-2">
            {comparing && (
              <Button variant="outline" size="sm" onClick={() => compare.onCompare({ spike: compare.shown, shown: compare.shown })}>
                Compare the whole range
              </Button>
            )}
            <Button
              variant={comparing ? 'secondary' : 'outline'}
              size="sm"
              aria-pressed={comparing}
              title="Drag across a spike to rank the property values whose share changed most"
              onClick={() => compare.onComparingChange(!comparing)}
            >
              Compare
            </Button>
          </div>
        )}
      </div>
      <HistogramChart
        data={data}
        bounds={{ from, to }}
        onZoom={onZoom}
        onPick={pick}
        compare={compare && comparing ? { spike, onSelect: (range) => compare.onCompare({ spike: range, shown: compare.shown }) } : null}
      />
    </section>
  )
}

const height = 150

/** A clicked bar: its bucket's bounds (within the list's), and the level clicked (null: none), if a level's part was. */
type BarPick = { from: string; to: string; level?: string | null }

/**
 * A clicked bar ({@link BarPick}), with the filter it counted (see `barFilter`): open it with that instead of the list's,
 * and without the selected signals when `signalsInWhere` (they are written into it).
 */
export type HistogramPick = BarPick & { filter: string; signalsInWhere: boolean }

function HistogramChart({
  data,
  bounds,
  onZoom,
  onPick,
  compare,
}: {
  data: Histogram
  bounds: { from?: string; to?: string }
  onZoom: (range: { from: string; to: string }) => void
  onPick?: (pick: BarPick) => void
  /** While set, a drag picks a span (`onSelect`) instead of zooming, and `spike` is marked. */
  compare: { spike: TimeWindow | null; onSelect: (range: TimeWindow) => void } | null
}) {
  const ref = useRef<HTMLDivElement>(null)
  const plotRef = useRef<uPlot | undefined>(undefined)
  const current = useRef({ onZoom, onPick, bounds, compare })
  useEffect(() => {
    current.current = { onZoom, onPick, bounds, compare }
    if (plotRef.current) mark(plotRef.current, compare?.spike ?? null)
  }, [onZoom, onPick, bounds, compare])

  useEffect(() => {
    const element = ref.current
    if (!element) return
    const style = getComputedStyle(element)
    const ink = style.color
    const grid = style.getPropertyValue('--border') || 'rgba(128,128,128,0.2)'
    const color = (level: string) =>
      style.getPropertyValue(levelOrder.includes(level) ? `--level-${level.toLowerCase()}` : '--level-other').trim() || ink
    const axis: uPlot.Axis = { stroke: ink, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 } }
    // uPlot draws series in order: the tallest stack (top level) first, each lower level over it. A level hidden from
    // the legend is taken out of the stack (the levels above it come down), so a click where it was picks what is drawn.
    const shown = data.levels.map(() => true)
    let sums = stack(data.levels, shown)
    const order = data.levels.map((_, i) => data.levels.length - 1 - i)
    const series = (): uPlot.AlignedData => [data.times.map((t) => t / 1000), ...order.map((i) => sums[i])]
    // Where each bar was last drawn (canvas pixels), as uPlot drew it: it drops a gap under a device pixel, so narrow
    // bars touch. A click and the hover legend read these, so they agree with what is under the pointer.
    const drawn: BarSpan[] = []
    const barUnder = (u: uPlot, x: number) => barAt(drawn, u.valToPos(x, 'x', true))
    const start = data.times[0] / 1000
    const end = (data.times[data.times.length - 1] + data.width) / 1000

    let plot: uPlot | undefined
    let resize: ResizeObserver | undefined
    let disposed = false
    void import('uplot').then(({ default: UPlot }) => {
      if (disposed) return
      // Every level's bar i is drawn across the same span: the last one drawn records it.
      const bars = UPlot.paths.bars?.({
        size: [barWidth, Infinity],
        align: 1,
        each: (_u, _series, i, left, _top, width) => (drawn[i] = { left, width }),
      })
      const options: uPlot.Options = {
        width: element.clientWidth,
        height,
        scales: { x: { time: true, range: [start, end] }, y: { range: (_u, _min, max) => [0, Math.max(max, 1)] } },
        axes: [axis, { ...axis, size: 50, incrs: [1, 2, 5, 10, 20, 50, 100, 200, 500, 1_000, 2_000, 5_000, 10_000, 20_000, 50_000, 100_000, 200_000, 500_000, 1e6, 2e6, 5e6, 1e7, 2e7, 5e7, 1e8] }],
        legend: { show: true },
        cursor: {
          drag: { x: true, y: false, setScale: false, dist: 5 },
          points: { show: false },
          // The legend shows the bar under the pointer (none over a gap), the one a click opens, not the bucket whose
          // start is nearest: past the middle of a bar, that is the next one.
          dataIdx: (u, _series, _nearest, x) => barUnder(u, x),
        },
        series: [
          {},
          ...order.map((i) => {
            const { level, counts } = data.levels[i]
            return {
              label: level,
              fill: color(level),
              stroke: color(level),
              width: 0,
              paths: bars,
              points: { show: false },
              // The legend shows each level's own count, not the stacked height.
              value: (_u: uPlot, _v: number | null, _si: number, idx: number | null) => (idx == null ? '' : counts[idx].toLocaleString()),
            }
          }),
        ],
        hooks: {
          // Each redraw records the bars afresh: none while every level is hidden.
          drawClear: [() => (drawn.length = 0)],
          setSeries: [
            (u, _index, change) => {
              if (change.show == null) return
              order.forEach((level, i) => (shown[level] = u.series[i + 1].show !== false))
              sums = stack(data.levels, shown)
              u.setData(series())
            },
          ],
          setSelect: [
            (u) => {
              if (u.select.width <= 0) return
              const a = u.posToVal(u.select.left, 'x')
              const b = u.posToVal(u.select.left + u.select.width, 'x')
              const { bounds, compare, onZoom } = current.current
              u.setSelect({ left: 0, top: 0, width: 0, height: 0 }, false)
              const range = zoomRange(a * 1000, b * 1000, bounds)
              // A drag that picks no time (outside the bounds) leaves the spike as it was.
              if (!range) mark(u, compare?.spike ?? null)
              else if (compare) {
                mark(u, range)
                compare.onSelect(range)
              } else onZoom(range)
            },
          ],
        },
      }
      const chart = new UPlot(options, series(), element)
      plot = chart
      plotRef.current = chart
      // A click (not the end of a drag, which zooms or picks a spike) on a bar: its bucket, and the shown level under
      // the pointer. Worked out from where the click is, as the bars were drawn (a gap between bars is no bar's), not
      // from the cursor's nearest bucket start. While comparing, the pointer picks spans: a click does nothing.
      const over = chart.over as HTMLElement | undefined
      let down: { x: number; y: number } | null = null
      over?.addEventListener('mousedown', (event) => (down = { x: event.clientX, y: event.clientY }))
      over?.addEventListener('click', (event) => {
        const { onPick: pick, compare, bounds } = current.current
        if (!pick || compare || !over || dragged(down, event)) return
        const box = over.getBoundingClientRect()
        const index = barUnder(chart, chart.posToVal(event.clientX - box.left, 'x'))
        if (index == null || !sums.at(-1)?.[index]) return
        const range = zoomRange(data.times[index], data.times[index] + data.width, bounds)
        if (!range) return
        const value = chart.posToVal(event.clientY - box.top, 'y')
        const at = data.levels.findIndex(
          ({ counts }, i) => shown[i] && counts[index] > 0 && value >= (i > 0 ? sums[i - 1][index] : 0) && value <= sums[i][index],
        )
        pick(at < 0 ? range : { ...range, level: data.levels[at].value })
      })
      mark(plot, current.current.compare?.spike ?? null)
      if (typeof ResizeObserver === 'undefined') return
      resize = new ResizeObserver(() => {
        plot?.setSize({ width: element.clientWidth, height })
        if (plot) mark(plot, current.current.compare?.spike ?? null)
      })
      resize.observe(element)
    })
    return () => {
      disposed = true
      resize?.disconnect()
      plot?.destroy()
      plotRef.current = undefined
    }
  }, [data])

  return (
    <div
      ref={ref}
      role="img"
      aria-label={`Events over time by level: ${data.levels.map((l) => `${l.level} ${l.counts.reduce((a, b) => a + b, 0).toLocaleString()}`).join(', ')}`}
      className="w-full cursor-crosshair text-xs text-muted-foreground"
    />
  )
}

/**
 * Shows `spike` as the chart's selection box, the part of it on the plot (cleared when null, off the plot, or before
 * the chart has a plot area to measure), without running the select hook.
 */
function mark(plot: uPlot, spike: TimeWindow | null) {
  const over = plot.over as HTMLElement | undefined
  const plotWidth = over?.clientWidth ?? 0
  const left = spike && over ? Math.max(plot.valToPos(Date.parse(spike.from) / 1000, 'x'), 0) : 0
  const right = spike && over ? Math.min(plot.valToPos(Date.parse(spike.to) / 1000, 'x'), plotWidth) : 0
  if (!spike || !over || !(right > 0 && left < plotWidth)) {
    if (plot.select?.width > 0) plot.setSelect({ left: 0, top: 0, width: 0, height: 0 }, false)
    return
  }
  plot.setSelect({ left, top: 0, width: Math.max(right - left, 1), height: over.clientHeight }, false)
}
