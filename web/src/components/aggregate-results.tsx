import { useEffect, useMemo, useRef, useState } from 'react'
import type uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'
import { ExportMenu } from '@/components/export-menu'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import type { AggregateQueryResult, ResultColumn } from '@/lib/api'
import { aggregateExportOptions, saveAggregate } from '@/lib/export'
import { resolveColor } from '@/lib/panels'
import { formatValue, isolatedPoints, maxSeries, toTimeSeries, type TimeSeries } from '@/lib/time-series'

type View = 'chart' | 'table'

/** An aggregate query's result as a time-series chart (when it groups by time) or a table. */
export function AggregateResults({ result }: { result: AggregateQueryResult }) {
  const series = useMemo(() => toTimeSeries(result), [result])
  const [chosen, setChosen] = useState<View>('chart')
  const view = series ? chosen : 'table'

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
      {view === 'chart' && series ? <TimeSeriesChart data={series} /> : <ResultTable result={result} />}
    </div>
  )
}

/**
 * uPlot line chart; colors come from the `--series-n` CSS variables (or `colors`, CSS colours by series, which may
 * name them), the hover legend shows each value. Points show when sparse (uPlot's default) and always for isolated
 * values, so a series with a single value is visible. `height` is the plot area's, without the legend.
 */
export function TimeSeriesChart({
  data,
  height = 320,
  label = 'Time-series chart of the query result',
  colors,
}: {
  data: TimeSeries
  height?: number
  label?: string
  colors?: string[]
}) {
  const ref = useRef<HTMLDivElement>(null)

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
      plot = new UPlot(options, values, element)
      if (typeof ResizeObserver === 'undefined') return
      resize = new ResizeObserver(() => plot?.setSize({ width: element.clientWidth, height }))
      resize.observe(element)
    })
    return () => {
      disposed = true
      resize?.disconnect()
      plot?.destroy()
    }
  }, [data, height, colors])

  return <div ref={ref} role="img" aria-label={label} className="w-full text-xs text-muted-foreground" />
}

export function ResultTable({ result, label = 'Query result' }: { result: AggregateQueryResult; label?: string }) {
  if (result.rows.length === 0) return <p className="text-sm text-muted-foreground">No groups matched.</p>
  return (
    <div className="min-h-0 flex-1 overflow-auto rounded-md border">
      <Table aria-label={label}>
        <TableHeader>
          <TableRow>
            {result.columns.map((c) => (
              <TableHead key={c.name} className={`font-mono text-xs ${c.type === 'number' ? 'text-right' : ''}`}>
                {c.name}
              </TableHead>
            ))}
          </TableRow>
        </TableHeader>
        <TableBody>
          {result.rows.map((row, r) => (
            <TableRow key={r}>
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
