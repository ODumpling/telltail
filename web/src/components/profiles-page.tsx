import { memo, useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type MouseEvent } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { useNavigate, useSearch } from '@tanstack/react-router'
import { RefreshCw, X } from 'lucide-react'
import type uPlot from 'uplot'
import 'uplot/dist/uPlot.min.css'
import { selectClass } from '@/components/alert-channels'
import { TimeRangePicker } from '@/components/time-range-picker'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import {
  flameGraphQuery,
  profileSeriesQuery,
  profileTypesQuery,
  queryErrorMessage,
  type FlameGraph,
  type ProfileFilter,
  type ProfileSeries,
} from '@/lib/api'
import { zoomRange } from '@/lib/histogram'
import {
  defaultProfileType,
  flameColor,
  formatProfileValue,
  hiddenValues,
  layoutFlameGraph,
  matchedTotal,
  matchesSearch,
  moveInFlameGraph,
  parseProfileType,
  percentOf,
  profileTypeKey,
  type FlameRect,
  type FlameSearch,
} from '@/lib/profiles'
import type { TimeRange } from '@/lib/time-range'

/** How far before a fixed range's start types are looked up: a profile that started earlier may still overlap it. */
const typeLookbackMs = 5 * 60_000

/**
 * Continuous profiling: the profiles of a service and type in the range merged into a flame graph (click a frame to
 * zoom, search to highlight, hover for its values), the functions with the most self value, and the values over time
 * (drag across to narrow the range). From a span, only the samples linked to it, else its service's while it ran.
 */
export function ProfilesPage() {
  const { service, type, traceId, spanId, range: preset, from, to } = useSearch({ from: '/profiles' })
  const range = useMemo<TimeRange>(
    () => ({ ...(preset && { range: preset }), ...(from && { from }), ...(to && { to }) }),
    [preset, from, to],
  )
  const typesRange = useMemo<TimeRange>(
    () => (range.from ? { ...range, from: new Date(Date.parse(range.from) - typeLookbackMs).toISOString() } : range),
    [range],
  )
  const navigate = useNavigate({ from: '/profiles' })
  const queryClient = useQueryClient()
  const types = useQuery(profileTypesQuery(typesRange))
  const [search, setSearch] = useState<FlameSearch>({ text: '', exact: false })

  const all = types.data?.types ?? []
  const services = [...new Set([...all.flatMap((t) => (t.service === null ? [] : [t.service])), ...(service ? [service] : [])])].sort()
  const typeKeys = [...new Set(all.filter((t) => service === undefined || t.service === service).map(profileTypeKey))].sort()
  const selectedType = type ?? (types.data ? defaultProfileType(all, service) : undefined)
  if (selectedType && !typeKeys.includes(selectedType)) typeKeys.unshift(selectedType)

  const linked = traceId !== undefined || spanId !== undefined
  const base = selectedType ? { type: selectedType, service, range } : undefined
  const linkedGraph = useQuery({ ...flameGraphQuery({ ...base!, traceId, spanId }), enabled: !!base && linked })
  const unlinked = linked && linkedGraph.data?.total === 0
  const filter: ProfileFilter | undefined = base && (linked && !unlinked ? { ...base, traceId, spanId } : base)
  const ready = !!filter && (!linked || linkedGraph.isSuccess)
  const graph = useQuery({ ...flameGraphQuery(filter!), enabled: ready })
  // A series counts profiles by when they started, mostly before a span: for the samples linked to one it is left out.
  const spanLinked = linked && !unlinked
  const series = useQuery({ ...profileSeriesQuery(filter!), enabled: ready && !spanLinked })
  const unit = selectedType ? parseProfileType(selectedType).unit : ''

  const setSearchParams = (change: { service?: string; type?: string; traceId?: undefined; spanId?: undefined }) =>
    void navigate({ search: (prev) => ({ ...prev, ...change }) })
  const applyRange = (next: TimeRange) => void navigate({ search: (prev) => ({ ...prev, range: next.range, from: next.from, to: next.to }) })
  const reload = () => void queryClient.resetQueries({ queryKey: ['profiles'] })
  const fetching = types.isFetching || graph.isFetching

  return (
    <div className="flex min-h-svh flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Profiles</h1>
          <p className="mt-1 text-sm text-muted-foreground">Where services spend their time and memory, from the profiles they send.</p>
        </div>
        <div className="flex shrink-0 gap-2">
          <TimeRangePicker value={range} onChange={applyRange} />
          <Button variant="outline" size="sm" onClick={reload} disabled={fetching}>
            <RefreshCw className={fetching ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
        </div>
      </div>

      {types.error ? (
        <p role="alert" className="text-sm text-destructive">
          {queryErrorMessage(types.error, 'Couldn’t load profile types. Check that the server is running, then refresh.')}
        </p>
      ) : types.isPending ? (
        <p className="text-sm text-muted-foreground">Loading profiles…</p>
      ) : all.length === 0 && !type ? (
        <p className="text-sm text-muted-foreground">
          No profiles in this time range. Send pprof profiles to <code className="font-mono">POST /ingest/pprof</code> or OpenTelemetry
          profiles to <code className="font-mono">POST /v1development/profiles</code>.
        </p>
      ) : (
        <>
          <div className="flex flex-wrap items-end gap-3">
            <label className="flex flex-col gap-1 text-sm">
              Service
              <select
                className={selectClass}
                value={service ?? ''}
                onChange={(e) => setSearchParams({ service: e.target.value || undefined, type: undefined, traceId: undefined, spanId: undefined })}
              >
                <option value="">All services</option>
                {services.map((s) => (
                  <option key={s} value={s}>
                    {s}
                  </option>
                ))}
              </select>
            </label>
            <label className="flex flex-col gap-1 text-sm">
              Profile type
              <select className={selectClass} value={selectedType ?? ''} onChange={(e) => setSearchParams({ type: e.target.value })}>
                {typeKeys.map((key) => {
                  const { type: sampleType, unit: sampleUnit } = parseProfileType(key)
                  return (
                    <option key={key} value={key}>
                      {sampleType} ({sampleUnit})
                    </option>
                  )
                })}
              </select>
            </label>
            <label className="flex min-w-56 flex-1 flex-col gap-1 text-sm">
              Highlight functions
              <Input
                type="search"
                placeholder="Function name contains…"
                value={search.text}
                onChange={(e) => setSearch({ text: e.target.value, exact: false })}
              />
            </label>
          </div>
          {linked && linkedGraph.isSuccess && (
            <div role="status" className="flex items-center justify-between gap-3 rounded-md border px-3 py-2 text-sm">
              <span>
                {unlinked ? (
                  <>
                    No samples are linked to {spanId ? 'span' : 'trace'} <span className="font-mono">{spanId ?? traceId}</span>; showing{' '}
                    {service ? `${service}’s` : 'all'} profiles while it ran.
                  </>
                ) : (
                  <>
                    Showing only samples linked to {spanId ? 'span' : 'trace'} <span className="font-mono">{spanId ?? traceId}</span>. The
                    chart over time is hidden: it places a profile at its start, usually before the {spanId ? 'span' : 'trace'}.
                  </>
                )}
              </span>
              <Button variant="ghost" size="sm" onClick={() => setSearchParams({ traceId: undefined, spanId: undefined })}>
                <X aria-hidden />
                Clear
              </Button>
            </div>
          )}
          {!spanLinked && series.data && series.data.points.length > 0 && (
            <ProfileSeriesChart
              series={series.data}
              unit={unit}
              bounds={{ from, to }}
              onZoom={(zoomed) => void navigate({ search: (prev) => ({ ...prev, range: undefined, ...zoomed }) })}
            />
          )}
          {graph.error || linkedGraph.error ? (
            <p role="alert" className="text-sm text-destructive">
              {queryErrorMessage((graph.error ?? linkedGraph.error)!, 'Couldn’t load the flame graph. Check that the server is running, then refresh.')}
            </p>
          ) : !graph.data ? (
            <p className="text-sm text-muted-foreground">Loading the flame graph…</p>
          ) : graph.data.total === 0 ? (
            <p className="text-sm text-muted-foreground">No samples of this type in this time range.</p>
          ) : (
            <ProfileView key={JSON.stringify(filter)} graph={graph.data} unit={unit} search={search} onSearch={setSearch} />
          )}
        </>
      )}
      {types.data?.truncated && (
        <p className="text-xs text-muted-foreground">Only the first {all.length} service and type pairs are listed. Narrow the time range to see others.</p>
      )}
    </div>
  )
}

function ProfileView({ graph, unit, search, onSearch }: { graph: FlameGraph; unit: string; search: FlameSearch; onSearch: (search: FlameSearch) => void }) {
  const matched = matchedTotal(graph, search)
  return (
    <>
      <section aria-label="Flame graph" className="flex flex-col gap-2">
        <p className="text-sm text-muted-foreground tabular-nums">
          {formatProfileValue(graph.total, unit)} in all.
          {search.text.trim() && ` Highlighted: ${formatProfileValue(matched, unit)} (${percentOf(matched, graph.total)}).`}
          {graph.truncated && ' Small call paths are left out: they show as unlabelled space under their callers (hover a frame to see how much).'} Click
          a frame to zoom in; with the keyboard, arrow keys move between frames and Enter zooms.
        </p>
        <FlameGraphChart graph={graph} unit={unit} search={search} />
      </section>
      <FunctionTable graph={graph} unit={unit} onPick={(name) => onSearch({ text: name, exact: true })} />
    </>
  )
}

const rowHeight = 18
const charWidth = 6.6

/** The node of the frame an event happened on (its `data-node`), or undefined off any frame. */
const eventNode = (target: EventTarget) => {
  const node = (target as Element).closest?.('[data-node]')?.getAttribute('data-node')
  return node == null ? undefined : Number(node)
}

function FlameGraphChart({ graph, unit, search }: { graph: FlameGraph; unit: string; search: FlameSearch }) {
  const ref = useRef<HTMLDivElement>(null)
  const svg = useRef<SVGSVGElement>(null)
  const [measured, setMeasured] = useState(0)
  const [focus, setFocus] = useState(0)
  const [active, setActive] = useState(0)
  const [hover, setHover] = useState<{ node: number; x: number; y: number } | null>(null)
  const moved = useRef(false)
  useEffect(() => {
    const element = ref.current
    if (!element) return
    setMeasured(element.clientWidth)
    if (typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(() => setMeasured(element.clientWidth))
    observer.observe(element)
    return () => observer.disconnect()
  }, [])

  // jsdom (and a hidden element) measures 0: draw at a fixed width then.
  const width = measured || 1000
  const layout = useMemo(() => layoutFlameGraph(graph, focus), [graph, focus])
  const drawn = useMemo(() => layout.rects.filter((r) => r.width * width >= 1), [layout, width])
  const hidden = useMemo(() => hiddenValues(graph), [graph])
  // The frame keyboard focus is on (the one in the tab order): the zoomed frame when the last one isn't drawn.
  const current = drawn.some((r) => r.node === active) ? active : focus
  useEffect(() => {
    if (!moved.current) return
    moved.current = false
    svg.current?.querySelector<SVGGElement>(`[data-node="${current}"]`)?.focus()
  }, [current, focus])

  const describe = useCallback(
    (node: number) => {
      const { total, self } = graph.nodes[node]
      const left = hidden[node] > 0 ? `, ${formatProfileValue(hidden[node], unit)} in calls left out` : ''
      return `${graph.names[graph.nodes[node].name]}: ${formatProfileValue(total, unit)} total (${percentOf(total, graph.total)}), ${formatProfileValue(self, unit)} self${left}`
    },
    [graph, unit, hidden],
  )

  const zoom = (node: number) => {
    setFocus(node)
    setActive(node)
  }
  const onKeyDown = (e: KeyboardEvent<SVGSVGElement>) => {
    const node = eventNode(e.target)
    if (node === undefined) return
    // Focus follows only a change the effect sees: one that changes nothing mustn't leave `moved` set for a later click.
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault()
      moved.current = node !== focus || node !== current
      zoom(node)
    } else if (e.key.startsWith('Arrow')) {
      e.preventDefault()
      const next = moveInFlameGraph(graph, drawn, node, e.key)
      moved.current = next !== current
      setActive(next)
    }
  }
  const onMouseMove = (e: MouseEvent<SVGSVGElement>) => {
    const node = eventNode(e.target)
    if (node === undefined) return setHover(null)
    const box = ref.current?.getBoundingClientRect()
    setHover({ node, x: e.clientX - (box?.left ?? 0), y: e.clientY - (box?.top ?? 0) })
  }

  return (
    <div ref={ref} className="relative w-full overflow-x-hidden" onMouseLeave={() => setHover(null)}>
      {focus !== 0 && (
        <Button variant="outline" size="sm" className="mb-2" onClick={() => {
            moved.current = false
            zoom(0)
          }}>
          Reset zoom
        </Button>
      )}
      <svg
        ref={svg}
        width={width}
        height={layout.depth * rowHeight}
        className="block font-mono text-[11px]"
        role="group"
        aria-label="Call tree"
        onClick={(e) => {
          moved.current = false
          const node = eventNode(e.target)
          if (node !== undefined) zoom(node)
        }}
        onMouseMove={onMouseMove}
        onKeyDown={onKeyDown}
      >
        <FlameFrames graph={graph} rects={drawn} width={width} search={search} focus={focus} active={current} describe={describe} />
      </svg>
      {hover && (
        <div
          role="tooltip"
          className="pointer-events-none absolute z-10 max-w-md rounded-md border bg-popover px-2 py-1 text-xs text-popover-foreground shadow-md"
          style={{ left: Math.min(hover.x + 12, Math.max(width - 320, 0)), top: hover.y + 14 }}
        >
          <p className="font-mono break-all">{graph.names[graph.nodes[hover.node].name]}</p>
          <p className="tabular-nums">
            Total {formatProfileValue(graph.nodes[hover.node].total, unit)} ({percentOf(graph.nodes[hover.node].total, graph.total)})
          </p>
          <p className="tabular-nums">
            Self {formatProfileValue(graph.nodes[hover.node].self, unit)} ({percentOf(graph.nodes[hover.node].self, graph.total)})
          </p>
          {hidden[hover.node] > 0 && (
            <p className="tabular-nums text-muted-foreground">
              Calls left out {formatProfileValue(hidden[hover.node], unit)} ({percentOf(hidden[hover.node], graph.total)})
            </p>
          )}
        </div>
      )}
    </div>
  )
}

/**
 * The frames, drawn apart from the chart so moving the mouse (which only changes the tooltip) doesn't draw them again.
 * One frame is in the tab order at a time (roving tabindex): the one the arrow keys last moved to.
 */
const FlameFrames = memo(function FlameFrames({
  graph,
  rects,
  width,
  search,
  focus,
  active,
  describe,
}: {
  graph: FlameGraph
  rects: FlameRect[]
  width: number
  search: FlameSearch
  focus: number
  active: number
  describe: (node: number) => string
}) {
  const highlighting = search.text.trim() !== ''
  return rects.map((r) => {
    const px = r.width * width
    const label = graph.names[graph.nodes[r.node].name]
    const dimmed = highlighting && !matchesSearch(label, search)
    const chars = Math.floor((px - 6) / charWidth)
    return (
      <g
        key={r.node}
        data-node={r.node}
        role="button"
        tabIndex={r.node === active ? 0 : -1}
        aria-label={describe(r.node)}
        aria-current={r.node === focus ? 'true' : undefined}
        transform={`translate(${r.x * width},${r.depth * rowHeight})`}
        className="cursor-pointer outline-none focus-visible:[&>rect]:stroke-ring focus-visible:[&>rect]:stroke-2"
      >
        <rect
          width={Math.max(px - 1, 0.5)}
          height={rowHeight - 1}
          rx={2}
          fill={dimmed ? undefined : flameColor(label)}
          className={dimmed ? 'fill-muted' : highlighting ? 'stroke-foreground' : undefined}
        />
        {chars >= 3 && (
          <text x={3} y={rowHeight - 5} className={`pointer-events-none ${dimmed ? 'fill-muted-foreground' : 'fill-black'}`}>
            {label.length <= chars ? label : `${label.slice(0, chars - 1)}…`}
          </text>
        )}
      </g>
    )
  })
})

function FunctionTable({ graph, unit, onPick }: { graph: FlameGraph; unit: string; onPick: (name: string) => void }) {
  if (graph.functions.length === 0) return null
  return (
    <section aria-label="Top functions" className="flex flex-col gap-2">
      <h2 className="text-base font-semibold tracking-tight">Top functions</h2>
      <Table aria-label="Functions by self value">
        <TableHeader>
          <TableRow>
            <TableHead>Function</TableHead>
            <TableHead className="text-right">Self</TableHead>
            <TableHead className="text-right">Total</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {graph.functions.map((f) => {
            const name = graph.names[f.name]
            return (
              <TableRow key={f.name}>
                <TableCell className="max-w-xl truncate font-mono text-xs">
                  <button type="button" className="hover:underline" title={`Highlight ${name}`} onClick={() => onPick(name)}>
                    {name}
                  </button>
                </TableCell>
                <TableCell className="text-right tabular-nums">
                  {formatProfileValue(f.self, unit)} <span className="text-muted-foreground">{percentOf(f.self, graph.total)}</span>
                </TableCell>
                <TableCell className="text-right tabular-nums">
                  {formatProfileValue(f.total, unit)} <span className="text-muted-foreground">{percentOf(f.total, graph.total)}</span>
                </TableCell>
              </TableRow>
            )
          })}
        </TableBody>
      </Table>
    </section>
  )
}

const seriesHeight = 120

/** The values per bucket over time, as bars; dragging across narrows the range. */
function ProfileSeriesChart({
  series,
  unit,
  bounds,
  onZoom,
}: {
  series: ProfileSeries
  unit: string
  bounds: { from?: string; to?: string }
  onZoom: (range: { from: string; to: string }) => void
}) {
  const ref = useRef<HTMLDivElement>(null)
  const zoom = useRef({ onZoom, bounds })
  useEffect(() => {
    zoom.current = { onZoom, bounds }
  }, [onZoom, bounds])

  useEffect(() => {
    const element = ref.current
    if (!element) return
    const style = getComputedStyle(element)
    const ink = style.color
    const grid = style.getPropertyValue('--border') || 'rgba(128,128,128,0.2)'
    const fill = flameColor('series')
    const axis: uPlot.Axis = { stroke: ink, grid: { stroke: grid, width: 1 }, ticks: { stroke: grid, width: 1 } }
    const times = series.points.map((p) => Date.parse(p.time) / 1000)
    const values = series.points.map((p) => p.value)

    let plot: uPlot | undefined
    let resize: ResizeObserver | undefined
    let disposed = false
    void import('uplot').then(({ default: UPlot }) => {
      if (disposed) return
      const bars = UPlot.paths.bars?.({ size: [0.9, Infinity], align: 1 })
      const options: uPlot.Options = {
        width: element.clientWidth,
        height: seriesHeight,
        scales: { x: { time: true, range: [times[0], times[times.length - 1] + series.step] }, y: { range: (_u, _min, max) => [0, Math.max(max, 1)] } },
        axes: [axis, { ...axis, size: 70, values: (_u, splits) => splits.map((v) => formatProfileValue(v, unit)) }],
        legend: { show: false },
        cursor: { drag: { x: true, y: false, setScale: false, dist: 5 }, points: { show: false } },
        series: [{}, { label: 'Value', fill, stroke: fill, width: 0, paths: bars, points: { show: false } }],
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
      plot = new UPlot(options, [times, values], element)
      if (typeof ResizeObserver === 'undefined') return
      resize = new ResizeObserver(() => plot?.setSize({ width: element.clientWidth, height: seriesHeight }))
      resize.observe(element)
    })
    return () => {
      disposed = true
      resize?.disconnect()
      plot?.destroy()
    }
  }, [series, unit])

  return (
    <section aria-label="Profile values over time" className="flex flex-col gap-1">
      <p className="text-sm text-muted-foreground">Values by when each profile started. Drag across the chart to narrow the range.</p>
      <div ref={ref} role="img" aria-label="Profile values over time" className="w-full cursor-crosshair text-xs text-muted-foreground" />
    </section>
  )
}
