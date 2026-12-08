import { useEffect, useMemo, useRef, useState, type MouseEvent } from 'react'
import { Link } from '@tanstack/react-router'
import { ArrowUpRight } from 'lucide-react'
import type uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'
import { dragged, pickPoint, useOpenDrill, type Drill } from '@/components/drilldown'
import { ExportMenu } from '@/components/export-menu'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import type { AggregateQueryResult, ResultColumn } from '@/lib/api'
import { aggregateExportOptions, saveAggregate } from '@/lib/export'
import { resolveColor } from '@/lib/panels'
import { formatValue, isolatedPoints, maxSeries, toTimeSeries, type TimeSeries } from '@/lib/time-series'

type View = 'chart' | 'table'

/**
 * An aggregate query's result as a time-series chart (when it groups by time) or a table. With `drill`, a click on a
 * chart's point or a table's row opens that group's events.
 */
export function AggregateResults({ result, drill }: { result: AggregateQueryResult; drill?: Drill }) {
  const series = useMemo(() => toTimeSeries(result), [result])
  const [chosen, setChosen] = useState<View>('chart')
  const view = series ? chosen : 'table'
  const open = useOpenDrill()
  const pick = useMemo(() => (series && drill ? pickPoint(result, series, drill) : undefined), [result, series, drill])

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-3">
      <div className="flex items-center justify-between gap-4">
        <p className="text-sm text-muted-foreground tabular-nums">
          {result.rows.length.toLocaleString()} {result.rows.length === 1 ? 'row' : 'rows'}
          {result.truncated && ' (more matched; narrow the time range or use wider time buckets)'}
          {view === 'chart' && series && series.hidden > 0 && `. Chart shows the ${maxSeries} largest series; the table has all.`}
        </p>
        <div className="flex shrink-0 gap-2">
          {series && (
            <div role="group" aria-label="View" className="flex gap-1">
              {(['chart', 'table'] as const).map((v) => (
                <Button key={v} variant={view === v ? 'secondary' : 'ghost'} size="sm" aria-pressed={view === v} onClick={() => setChosen(v)}>
                  {v === 'chart' ? 'Chart' : 'Table'}
                </Button>
              ))}
            </div>
          )}
          <ExportMenu
            options={aggregateExportOptions}
            onExport={(format) => saveAggregate(result, format, 'telltail-query')}
            note="The result table, every row."
            disabled={result.rows.length === 0}
          />
        </div>
      </div>
      {view === 'chart' && series ? (
        <TimeSeriesChart
          data={series}
          onPick={pick && ((index, line, event) => {
            const link = pick(index, line)
            if (link) open(link, event)
          })}
        />
      ) : (
        <ResultTable result={result} drill={drill} />
      )}
    </div>
  )
}

/** Within this many px of a line's point, a click picks that line. */
const pickDistance = 24

/**
 * uPlot line chart; colors come from the `--series-n` CSS variables (or `colors`, CSS colours by series, which may
 * name them), the hover legend shows each value. Points show when sparse (uPlot's default) and always for isolated
 * values, so a series with a single value is visible. `height` is the plot area's, without the legend. With `onPick`,
 * a click on the plot picks the bucket under the pointer (its index) and the line nearest to it, if one is close
 * (null otherwise, unless there is only one); the click is then handled (`preventDefault`).
 */
export function TimeSeriesChart({
  data,
  height = 320,
  label = 'Time-series chart of the query result',
  colors,
  onPick,
}: {
  data: TimeSeries
  height?: number
  label?: string
  colors?: string[]
  onPick?: (index: number, line: number | null, event: globalThis.MouseEvent) => void
}) {
  const ref = useRef<HTMLDivElement>(null)
  // The latest handler, read at click time: a new one doesn't redraw the chart.
  const picked = useRef(onPick)
  useEffect(() => {
    picked.current = onPick
  }, [onPick])
  const pickable = Boolean(onPick)

  useEffect(() => {
    const element = ref.current
    if (!element) return
    const style = getComputedStyle(element)
    const ink = style.color
    const grid = style.getPropertyValue('--border') || 'rgba(128,128,128,0.2)'
    const axis: uPlot.Axis = { stroke: ink, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 } }
    const options: uPlot.Options = {
      width: element.clientWidth,
      height,
      scales: { x: { time: true } },
      axes: [axis, { ...axis, size: 60 }],
      cursor: { points: { size: 8 } },
      series: [
        {},
        ...data.series.map((s, i) => ({
          label: s.label,
          stroke: resolveColor(colors?.[i] ?? `var(--series-${i + 1})`, style, ink),
          width: 2,
          // uPlot hides markers on dense charts; still mark values a line can't show.
          points: { filter: (u: uPlot, si: number, show: boolean) => (show ? null : isolatedPoints(u.data[si])) },
        })),
      ],
    }
    const values: uPlot.AlignedData = [data.times.map((t) => t / 1000), ...data.series.map((s) => s.values)]

    // Loaded on demand: only aggregate results need the chart library.
    let plot: uPlot | undefined
    let resize: ResizeObserver | undefined
    let disposed = false
    void import('uplot').then(({ default: UPlot }) => {
      if (disposed) return
      const chart = new UPlot(options, values, element)
      plot = chart
      // The plot area (uPlot's overlay): its listeners go with it when the chart is destroyed.
      const over = chart.over as HTMLElement | undefined
      if (pickable && over) {
        over.style.cursor = 'pointer'
        let down: { x: number; y: number } | null = null
        over.addEventListener('mousedown', (event) => (down = { x: event.clientX, y: event.clientY }))
        over.addEventListener('click', (event) => {
          const index = chart.cursor.idx
          if (!picked.current || index == null || dragged(down, event)) return
          event.preventDefault()
          picked.current(index, nearestLine(chart, index), event)
        })
      }
      if (typeof ResizeObserver === 'undefined') return
      resize = new ResizeObserver(() => plot?.setSize({ width: element.clientWidth, height }))
      resize.observe(element)
    })
    return () => {
      disposed = true
      resize?.disconnect()
      plot?.destroy()
    }
  }, [data, height, colors, pickable])

  return (
    <div
      ref={ref}
      role="img"
      aria-label={label}
      title={pickable ? 'Click a point to view its events' : undefined}
      className="w-full text-xs text-muted-foreground"
    />
  )
}

/** The shown line whose point at `index` is nearest the pointer, within {@link pickDistance}; the only one if there is one. */
function nearestLine(u: uPlot, index: number): number | null {
  if (u.series.length === 2) return 0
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

/**
 * The result's rows. With `drill`, each row starts with a link to its group's events (the keyboard route), and a click
 * anywhere on the row follows it too.
 */
export function ResultTable({ result, label = 'Query result', drill }: { result: AggregateQueryResult; label?: string; drill?: Drill }) {
  const open = useOpenDrill()
  if (result.rows.length === 0) return <p className="text-sm text-muted-foreground">No groups matched.</p>
  const groups = result.columns.flatMap((c, i) => (c.kind === 'group' ? [i] : []))
  const links = drill && result.rows.map((row) => drill(row, groups.length > 0 ? groups.map((i) => formatValue(row[i])).join(' · ') : undefined))

  // A row's link, from a click elsewhere on it: not when selecting text to copy, or on a link of its own.
  function openRow(event: MouseEvent, r: number) {
    const link = links?.[r]
    if (!link || window.getSelection()?.type === 'Range' || (event.target as Element).closest('a, button')) return
    event.preventDefault()
    open(link, event)
  }

  return (
    <div className="min-h-0 flex-1 overflow-auto rounded-md border">
      <Table aria-label={label}>
        <TableHeader>
          <TableRow>
            {links && (
              <TableHead className="w-8">
                <span className="sr-only">Events</span>
              </TableHead>
            )}
            {result.columns.map((c) => (
              <TableHead key={c.name} className={`font-mono text-xs ${c.type === 'number' ? 'text-right' : ''}`}>
                {c.name}
              </TableHead>
            ))}
          </TableRow>
        </TableHeader>
        <TableBody>
          {result.rows.map((row, r) => (
            <TableRow key={r} className={links?.[r] ? 'cursor-pointer' : undefined} onClick={links ? (event) => openRow(event, r) : undefined}>
              {links && (
                <TableCell className="py-0">
                  {links[r] ? (
                    <Link
                      to={links[r].to}
                      search={links[r].search}
                      title={links[r].title}
                      aria-label={links[r].title}
                      className="inline-flex rounded-sm p-1 text-muted-foreground outline-none hover:text-foreground focus-visible:ring-[3px] focus-visible:ring-ring/50"
                    >
                      <ArrowUpRight aria-hidden className="size-3.5" />
                    </Link>
                  ) : (
                    <span className="sr-only">Can’t be opened</span>
                  )}
                </TableCell>
              )}
              {result.columns.map((c, i) => (
                <TableCell key={c.name} className={c.type === 'number' ? 'text-right tabular-nums' : c.type === 'time' ? 'font-mono text-xs tabular-nums' : ''}>
                  <Cell column={c} value={row[i]} />
                </TableCell>
              ))}
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  )
}

function Cell({ column, value }: { column: ResultColumn; value: unknown }) {
  if (value === null || value === undefined) return <span className="text-muted-foreground">{formatValue(value)}</span>
  if (column.type === 'time') {
    const iso = String(value)
    return (
      <time dateTime={iso} title={iso}>
        {formatTime(iso)}
      </time>
    )
  }
  if (column.type === 'number' && typeof value === 'number') return value.toLocaleString(undefined, { maximumFractionDigits: 3 })
  return formatValue(value)
}

const pad = (n: number) => String(n).padStart(2, '0')

/** Local time as `YYYY-MM-DD HH:mm:ss`. */
function formatTime(iso: string) {
  const d = new Date(iso)
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`
}
