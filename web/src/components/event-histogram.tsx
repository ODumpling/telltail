import { useEffect, useRef } from 'react'
import { useQuery } from '@tanstack/react-query'
import type uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'
import { dragged } from '@/components/drilldown'
import { eventHistogramQuery, queryErrorMessage, type SelectedSignals } from '@/lib/api'
import { levelOrder, stack, zoomRange, type Histogram } from '@/lib/histogram'

/**
 * Event counts over time, stacked by level, for the list's filter and the exact bounds its first page used (so the
 * bars add up to the events the list pages through). Dragging across it zooms to that span; a click on a bar narrows to
 * its bucket (`onPick`), and to the level of the part of the stack clicked (null for events without one).
 */
export function EventHistogram({
  filter,
  signals,
  from,
  to,
  onZoom,
  onPick,
}: {
  filter: string
  signals?: SelectedSignals
  from?: string
  to?: string
  onZoom: (range: { from: string; to: string }) => void
  onPick?: (pick: HistogramPick) => void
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
  return (
    <section aria-label="Event histogram" className="flex shrink-0 flex-col gap-1">
      <p className="text-sm text-muted-foreground tabular-nums">
        {data.total.toLocaleString()} {data.total === 1 ? 'event' : 'events'}, {data.bucket} per bar.
        {onPick ? ' Click a bar to see its events (a level’s part: that level’s), or drag across the chart to zoom in.' : ' Drag across the chart to zoom in.'}
      </p>
      <HistogramChart data={data} bounds={{ from, to }} onZoom={onZoom} onPick={onPick} />
    </section>
  )
}

const height = 150

/** A clicked bar: its bucket's bounds (within the list's), and the level clicked (null: none), if a level's part was. */
export type HistogramPick = { from: string; to: string; level?: string | null }

function HistogramChart({
  data,
  bounds,
  onZoom,
  onPick,
}: {
  data: Histogram
  bounds: { from?: string; to?: string }
  onZoom: (range: { from: string; to: string }) => void
  onPick?: (pick: HistogramPick) => void
}) {
  const ref = useRef<HTMLDivElement>(null)
  const zoom = useRef({ onZoom, onPick, bounds })
  useEffect(() => {
    zoom.current = { onZoom, onPick, bounds }
  }, [onZoom, onPick, bounds])

  useEffect(() => {
    const element = ref.current
    if (!element) return
    const style = getComputedStyle(element)
    const ink = style.color
    const grid = style.getPropertyValue('--border') || 'rgba(128,128,128,0.2)'
    const color = (level: string) =>
      style.getPropertyValue(levelOrder.includes(level) ? `--level-${level.toLowerCase()}` : '--level-other').trim() || ink
    const axis: uPlot.Axis = { stroke: ink, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 } }
    // uPlot draws series in order: the tallest stack (top level) first, each lower level over it.
    const sums = stack(data.levels)
    const order = data.levels.map((_, i) => data.levels.length - 1 - i)
    const start = data.times[0] / 1000
    const end = (data.times[data.times.length - 1] + data.width) / 1000

    let plot: uPlot | undefined
    let resize: ResizeObserver | undefined
    let disposed = false
    void import('uplot').then(({ default: UPlot }) => {
      if (disposed) return
      const bars = UPlot.paths.bars?.({ size: [0.9, Infinity], align: 1 })
      const options: uPlot.Options = {
        width: element.clientWidth,
        height,
        scales: { x: { time: true, range: [start, end] }, y: { range: (_u, _min, max) => [0, Math.max(max, 1)] } },
        axes: [axis, { ...axis, size: 50, incrs: [1, 2, 5, 10, 20, 50, 100, 200, 500, 1_000, 2_000, 5_000, 10_000, 20_000, 50_000, 100_000, 200_000, 500_000, 1e6, 2e6, 5e6, 1e7, 2e7, 5e7, 1e8] }],
        legend: { show: true },
        cursor: { drag: { x: true, y: false, setScale: false, dist: 5 }, points: { show: false } },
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
          setSelect: [
            (u) => {
              if (u.select.width <= 0) return
              const a = u.posToVal(u.select.left, 'x')
              const b = u.posToVal(u.select.left + u.select.width, 'x')
              u.setSelect({ left: 0, top: 0, width: 0, height: 0 }, false)
              const range = zoomRange(a * 1000, b * 1000, zoom.current.bounds)
              if (range) zoom.current.onZoom(range)
            },
          ],
        },
      }
      const chart = new UPlot(options, [data.times.map((t) => t / 1000), ...order.map((i) => sums[i])], element)
      plot = chart
      // A click (not the end of a drag, which zooms) on a bar: its bucket, and the level under the pointer.
      const over = chart.over as HTMLElement | undefined
      let down: { x: number; y: number } | null = null
      over?.addEventListener('mousedown', (event) => (down = { x: event.clientX, y: event.clientY }))
      over?.addEventListener('click', (event) => {
        const index = chart.cursor.idx
        const pick = zoom.current.onPick
        if (!pick || index == null || dragged(down, event) || !sums.at(-1)?.[index]) return
        const range = zoomRange(data.times[index], data.times[index] + data.width, zoom.current.bounds)
        if (!range) return
        const top = chart.cursor.top
        const value = top == null ? NaN : chart.posToVal(top, 'y')
        const at = data.levels.findIndex(
          ({ counts }, i) => counts[index] > 0 && value >= (i > 0 ? sums[i - 1][index] : 0) && value <= sums[i][index],
        )
        pick(at < 0 ? range : { ...range, level: data.levels[at].level === '(none)' ? null : data.levels[at].level })
      })
      if (typeof ResizeObserver === 'undefined') return
      resize = new ResizeObserver(() => plot?.setSize({ width: element.clientWidth, height }))
      resize.observe(element)
    })
    return () => {
      disposed = true
      resize?.disconnect()
      plot?.destroy()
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
