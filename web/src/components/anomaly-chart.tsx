import { useEffect, useRef, useState } from 'react'
import type uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'
import { selectClass } from '@/components/alert-channels'
import type { AnomalyChart } from '@/lib/api'
import { formatSpan } from '@/lib/format'

const height = 180

/** The band's fill: a neutral tint that reads on light and dark backgrounds. */
const bandFill = 'rgba(128, 128, 128, 0.22)'

/**
 * Counts changes of the page's theme (the root element's `class` or `data-theme`), so a chart that reads its colours from CSS
 * draws again in the new ones.
 */
function useThemeVersion(): number {
  const [version, setVersion] = useState(0)
  useEffect(() => {
    if (typeof MutationObserver === 'undefined') return
    const observer = new MutationObserver(() => setVersion((v) => v + 1))
    observer.observe(document.documentElement, { attributes: true, attributeFilter: ['class', 'data-theme'] })
    return () => observer.disconnect()
  }, [])
  return version
}

const formatNumber = (value: number) => value.toLocaleString(undefined, { maximumFractionDigits: 3 })

/** What a series whose oldest history was left out was learned from, in words. */
function shortenedTo(chart: AnomalyChart): string {
  const span = formatSpan(chart.learnedFrom, chart.learnedAt)
  return span ? `learned from the last ${span} only` : 'the oldest was left out'
}

/** The chart's days to choose from. */
const anomalyDays = [1, 3, 7] as const

/** What the chart says about its baseline, in words. */
function anomalySummary(chart: AnomalyChart): string {
  const points = chart.points
  if (!points) return chart.message ?? 'No data.'
  const anomalies = points.anomalies.filter(Boolean).length
  const span = points.times.length > 0 ? `${new Date(points.times[0]).toLocaleString()} to ${new Date(points.times[points.times.length - 1]).toLocaleString()}` : ''
  return `${points.times.length} windows of ${chart.window} from ${span}; ${anomalies === 0 ? 'none deviates' : anomalies === 1 ? '1 deviates' : `${anomalies} deviate`} from the band of ${formatNumber(chart.sensitivity)} spreads around the expected value.`
}

/**
 * A series with its learned baseline: the value, the expected value, the band it may move in without firing (expected
 * ± N spreads) and a marker on each window that deviates. uPlot, loaded on first use.
 */
export function AnomalyChartView({
  chart,
  title,
  days,
  onDays,
  onGroup,
}: {
  chart: AnomalyChart
  title: string
  days: number
  onDays: (days: number) => void
  onGroup: (group: string) => void
}) {
  const ref = useRef<HTMLDivElement>(null)
  const points = chart.points
  const theme = useThemeVersion()

  useEffect(() => {
    const element = ref.current
    if (!element || !points) return
    const style = getComputedStyle(element)
    const ink = style.color
    const grid = style.getPropertyValue('--border') || 'rgba(128,128,128,0.2)'
    const color = (name: string) => style.getPropertyValue(name).trim() || ink
    const axis: uPlot.Axis = { stroke: ink, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 } }
    const value = (_u: uPlot, v: number | null) => (v == null ? '–' : formatNumber(v))
    const marked = points.values.map((v, i) => (points.anomalies[i] ? v : null))
    const anomaly = color('--level-error')

    let plot: uPlot | undefined
    let resize: ResizeObserver | undefined
    let disposed = false
    void import('uplot').then(({ default: UPlot }) => {
      if (disposed) return
      const options: uPlot.Options = {
        width: element.clientWidth,
        height,
        scales: {
          x: { time: true },
          y: { range: (_u, min, max) => [Math.min(0, min), max > 0 ? max * 1.1 : 1] },
        },
        axes: [axis, { ...axis, size: 64, values: (_u, ticks) => ticks.map((v) => formatNumber(v)) }],
        legend: { show: true },
        cursor: { points: { show: false } },
        // Filled between the band's upper (3) and lower (4) edges.
        bands: [{ series: [3, 4], fill: bandFill }],
        series: [
          {},
          { label: 'Value', stroke: color('--chart-2'), width: 1.5, spanGaps: false, points: { show: false }, value },
          { label: 'Expected', stroke: ink, width: 1, dash: [4, 4], spanGaps: false, points: { show: false }, value },
          { label: 'Upper', stroke: grid, width: 0, spanGaps: false, points: { show: false }, value },
          { label: 'Lower', stroke: grid, width: 0, spanGaps: false, points: { show: false }, value },
          { label: 'Anomaly', stroke: anomaly, width: 0, paths: () => null, points: { show: true, size: 8, fill: anomaly, stroke: anomaly }, value },
        ],
      }
      const data = [points.times.map((t) => t / 1000), points.values, points.expected, points.upper, points.lower, marked]
      plot = new UPlot(options, data as uPlot.AlignedData, element)
      if (typeof ResizeObserver === 'undefined') return
      resize = new ResizeObserver(() => plot?.setSize({ width: element.clientWidth, height }))
      resize.observe(element)
    })
    return () => {
      disposed = true
      resize?.disconnect()
      plot?.destroy()
    }
  }, [points, theme])

  const groups = chart.groups.filter((g) => g.id !== '')
  return (
    <section aria-label={title} className="flex min-w-0 flex-col gap-2">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h3 className="text-sm font-semibold">{title}</h3>
        <div className="flex flex-wrap items-center gap-2">
          {groups.length > 0 && (
            <select
              aria-label="Show baseline of"
              value={chart.group ?? ''}
              onChange={(e) => onGroup(e.target.value)}
              className={`${selectClass} w-64`}
            >
              {groups.map((g) => (
                <option key={g.id} value={g.id}>
                  {g.name ?? g.id}
                </option>
              ))}
            </select>
          )}
          <select aria-label="Days shown" value={days} onChange={(e) => onDays(Number(e.target.value))} className={`${selectClass} w-28`}>
            {anomalyDays.map((d) => (
              <option key={d} value={d}>
                {d === 1 ? 'Last day' : `Last ${d} days`}
              </option>
            ))}
          </select>
        </div>
      </div>
      {chart.message && (
        <p role="status" className={`text-sm ${chart.status === 'error' ? 'text-destructive' : 'text-muted-foreground'}`}>
          {chart.message}
        </p>
      )}
      {(chart.shortened || chart.capped) && (
        <p className="text-sm text-muted-foreground">
          {chart.shortened && `The series’ history was longer than one refresh reads: ${shortenedTo(chart)}. `}
          {chart.capped && 'The query has more groups than are learned: only those with the most history are.'}
        </p>
      )}
      {points && (
        <>
          <div ref={ref} role="img" aria-label={`${title}: ${anomalySummary(chart)}`} className="w-full text-xs text-muted-foreground" />
          <p className="text-xs text-muted-foreground">
            The shaded band is the usual range: expected ± {formatNumber(chart.sensitivity)} spreads
            {chart.direction === 'both' ? '' : `; only values ${chart.direction} it fire`}
            {chart.minDeviation > 0 ? `, by at least ${formatNumber(chart.minDeviation)}` : ''}. Hours are UTC.
          </p>
        </>
      )}
    </section>
  )
}
