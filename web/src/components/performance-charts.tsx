import { useEffect, useRef } from 'react'
import { Link } from '@tanstack/react-router'
import type uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'
import type { LatencyBucket } from '@/lib/api'
import { bucketFilter, bucketLabel, formatBound, type FilledSeries } from '@/lib/service-performance'
import type { TimeRange } from '@/lib/time-range'

/** A line of a chart: its values per step (null where there is none) and the CSS variable it is drawn in. */
export type ChartLine = { label: string; values: (number | null)[]; color: string }

const height = 140

/**
 * Lines over the series' steps (uPlot, loaded on first use); `format` writes an axis or legend value. Steps without
 * requests are gaps in a line of latencies and zero in a line of counts (the caller's values say which).
 */
export function SeriesChart({
  title,
  series,
  lines,
  format,
  summary,
}: {
  title: string
  series: FilledSeries
  lines: ChartLine[]
  format: (value: number) => string
  summary: string
}) {
  const ref = useRef<HTMLDivElement>(null)
  const formatter = useRef(format)
  useEffect(() => {
    formatter.current = format
  }, [format])

  useEffect(() => {
    const element = ref.current
    if (!element) return
    const style = getComputedStyle(element)
    const ink = style.color
    const grid = style.getPropertyValue('--border') || 'rgba(128,128,128,0.2)'
    const color = (name: string) => style.getPropertyValue(name).trim() || ink
    const axis: uPlot.Axis = { stroke: ink, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 } }
    const times = series.times.map((t) => t / 1000)

    let plot: uPlot | undefined
    let resize: ResizeObserver | undefined
    let disposed = false
    void import('uplot').then(({ default: UPlot }) => {
      if (disposed) return
      const options: uPlot.Options = {
        width: element.clientWidth,
        height,
        scales: { x: { time: true }, y: { range: (_u, _min, max) => [0, max > 0 ? max * 1.1 : 1] } },
        axes: [axis, { ...axis, size: 64, values: (_u, ticks) => ticks.map((v) => formatter.current(v)) }],
        legend: { show: true },
        cursor: { points: { show: false } },
        series: [
          {},
          ...lines.map((line) => ({
            label: line.label,
            stroke: color(line.color),
            width: 1.5,
            spanGaps: false,
            points: { show: false },
            value: (_u: uPlot, v: number | null) => (v == null ? '–' : formatter.current(v)),
          })),
        ],
      }
      plot = new UPlot(options, [times, ...lines.map((l) => l.values)] as uPlot.AlignedData, element)
      if (typeof ResizeObserver === 'undefined') return
      resize = new ResizeObserver(() => plot?.setSize({ width: element.clientWidth, height }))
      resize.observe(element)
    })
    return () => {
      disposed = true
      resize?.disconnect()
      plot?.destroy()
    }
  }, [series, lines])

  return (
    <section aria-label={title} className="flex min-w-0 flex-col gap-1">
      <h2 className="text-sm font-medium">{title}</h2>
      <div ref={ref} role="img" aria-label={`${title}: ${summary}`} className="w-full text-xs text-muted-foreground" />
    </section>
  )
}

/**
 * Requests per latency bucket (log scale, 1-2-5 per decade), this period's as bars and the previous period's as a mark
 * on each; a bar opens the traces with a span of the service (and operation) in that bucket, over the range shown.
 */
export function LatencyHistogram({
  buckets,
  service,
  operation,
  range,
}: {
  buckets: LatencyBucket[]
  service: string
  operation: string | undefined
  range: TimeRange
}) {
  // Bars are scaled to the period's share of its requests, so a busier period doesn't dwarf the other.
  const totals = buckets.reduce((sum, b) => ({ current: sum.current + b.current, previous: sum.previous + b.previous }), { current: 0, previous: 0 })
  const share = (count: number, total: number) => (total > 0 ? count / total : 0)
  const max = Math.max(...buckets.map((b) => Math.max(share(b.current, totals.current), share(b.previous, totals.previous))), 0.0001)

  return (
    <section aria-label="Latency histogram" className="flex flex-col gap-2">
      <div className="flex items-baseline justify-between gap-4">
        <h2 className="text-sm font-medium">Latency</h2>
        <p className="text-xs text-muted-foreground">
          Share of requests per duration; <span className="inline-block h-0.5 w-3 bg-foreground align-middle" aria-hidden /> the previous
          period. Click a bar for its traces.
        </p>
      </div>
      <ol className="flex h-40 items-end gap-1">
        {buckets.map((bucket) => {
          const label = bucketLabel(bucket)
          const current = share(bucket.current, totals.current)
          const previous = share(bucket.previous, totals.previous)
          return (
            <li key={bucket.minNs} className="flex h-full min-w-0 flex-1 flex-col justify-end">
              <Link
                to="/traces"
                search={{
                  filter: bucketFilter(service, operation, bucket),
                  sort: 'duration',
                  range: range.range,
                  from: range.from,
                  to: range.to,
                }}
                aria-label={`${label}: ${bucket.current.toLocaleString()} requests, ${bucket.previous.toLocaleString()} in the previous period. Show traces`}
                title={`${label}: ${bucket.current.toLocaleString()} (previous ${bucket.previous.toLocaleString()})`}
                className="group relative flex h-full items-end rounded-sm hover:bg-muted focus-visible:outline-2 focus-visible:outline-ring"
              >
                <span className="w-full rounded-t-sm bg-primary/70 group-hover:bg-primary" style={{ height: `${(current / max) * 100}%` }} />
                {bucket.previous > 0 && (
                  <span className="absolute inset-x-0 h-0.5 bg-foreground" style={{ bottom: `${(previous / max) * 100}%` }} aria-hidden />
                )}
              </Link>
            </li>
          )
        })}
      </ol>
      <div className="flex gap-1 text-[10px] text-muted-foreground" aria-hidden>
        {buckets.map((bucket) => (
          <span key={bucket.minNs} className="min-w-0 flex-1 truncate text-center">
            {formatBound(bucket.minNs)}
          </span>
        ))}
      </div>
    </section>
  )
}
