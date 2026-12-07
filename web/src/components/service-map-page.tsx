import { useEffect, useLayoutEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate, useSearch } from '@tanstack/react-router'
import { RefreshCw, X } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { TimeRangePicker } from '@/components/time-range-picker'
import { queryErrorMessage, serviceMapQuery, type ServiceMap, type ServiceMapNode, type ServiceMapStats } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import {
  edgeFilter,
  edgePath,
  errorRate,
  failedOnly,
  formatPercent,
  formatRate,
  kindLabels,
  layoutServiceMap,
  nodeFilter,
  nodeHeight,
  nodeLabel,
  nodeWidth,
  ratePerSecond,
  type LaidOutEdge,
  type LaidOutNode,
} from '@/lib/service-map'
import { rangePresets, type TimeRange } from '@/lib/time-range'
import { formatDuration } from '@/lib/trace'

type Selection = { type: 'node' | 'edge'; key: string } | null

/**
 * Services and the calls between them in the time range, from trace spans; a node or call opens its numbers and traces.
 * Without a range in the URL, the server picks it (the last hour, or less when its maximum range is shorter), and the
 * page shows the range it mapped.
 */
export function ServiceMapPage() {
  const { range: preset, from, to } = useSearch({ from: '/service-map' })
  const range = useMemo<TimeRange>(
    () => ({ ...(preset && { range: preset }), ...(from && { from }), ...(to && { to }) }),
    [preset, from, to],
  )
  const navigate = useNavigate({ from: '/service-map' })
  const queryClient = useQueryClient()
  const query = serviceMapQuery(range)
  const { data, error, isPending, isFetching } = useQuery(query)
  const [selected, setSelected] = useState<Selection>(null)
  const [hovered, setHovered] = useState<Selection>(null)
  const layout = useMemo(() => (data ? layoutServiceMap(data) : null), [data])
  const page = useRef<HTMLDivElement>(null)
  const isDefault = !range.range && !range.from && !range.to
  // Traces links cover the range mapped: the server's own when it picked it.
  const linkRange = useMemo<TimeRange>(() => (isDefault && data ? { from: data.from, to: data.to } : range), [isDefault, data, range])

  // A refresh that fails keeps the map shown (with the error above it), as a refetch on focus does.
  const reload = () => void queryClient.refetchQueries({ queryKey: query.queryKey, exact: true })
  const applyRange = (next: TimeRange) => {
    setSelected(null)
    void navigate({ search: { range: next.range, from: next.from, to: next.to } })
  }
  // The details return focus in them to the map as they close (DetailsPanel).
  const closeDetails = () => setSelected(null)
  // A refetch that drops the node or call shown closes its details (rather than hiding them until it comes back).
  const [selectedIn, setSelectedIn] = useState(layout)
  if (layout !== selectedIn) {
    setSelectedIn(layout)
    if (selected && layout && !(selected.type === 'node' ? layout.nodes : layout.edges).some((item) => item.key === selected.key)) {
      setSelected(null)
    }
  }
  // Escape closes the details.
  const keyDown = (e: KeyboardEvent) => {
    // Only from the page itself, not from a popover it opened (in a portal).
    if (e.key !== 'Escape' || !selected || e.defaultPrevented || !page.current?.contains(e.target as Node)) return
    closeDetails()
  }

  return (
    <div ref={page} className="flex h-svh flex-col gap-4 p-6" onKeyDown={keyDown}>
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Service map</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            Services and the calls between them, from trace spans. Click a service or call for its numbers and traces; move
            between services with the arrow keys.
            {data?.truncated && <span> Showing the busiest services and calls only.</span>}
          </p>
          {data && (
            <p className="mt-1 text-xs text-muted-foreground tabular-nums">
              Spans starting {formatDateTime(data.from)} to {formatDateTime(data.to)}
            </p>
          )}
        </div>
        <div className="flex shrink-0 gap-2">
          <TimeRangePicker value={range} onChange={applyRange} allTime={false} emptyLabel={defaultRangeLabel(data)} />
          <Button variant="outline" size="sm" onClick={reload} disabled={isFetching}>
            <RefreshCw className={isFetching ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
        </div>
      </div>
      <div className="flex min-h-0 flex-1 gap-4">
        <div className="min-w-0 flex-1 overflow-auto rounded-md border">
          {/* A refetch that fails keeps the map loaded before (and the details open on it), saying why. */}
          {data && error && (
            <p role="alert" className="border-b p-4 text-sm text-destructive">
              {queryErrorMessage(error, 'Couldn’t refresh the service map. Check that the server is running, then refresh.')} Showing
              the map loaded before.
            </p>
          )}
          {isPending ? (
            <p className="p-4 text-sm text-muted-foreground">Loading the service map…</p>
          ) : !data ? (
            <p role="alert" className="p-4 text-sm text-destructive">
              {queryErrorMessage(error, 'Couldn’t load the service map. Check that the server is running, then refresh.')}
            </p>
          ) : data.nodes.length === 0 ? (
            <p className="p-4 text-sm text-muted-foreground">
              No spans in this time range. Send traces over OTLP to <code className="font-mono">POST /v1/traces</code>, or pick another range.
            </p>
          ) : (
            <MapCanvas
              map={data}
              nodes={layout!.nodes}
              edges={layout!.edges}
              width={layout!.width}
              height={layout!.height}
              selected={selected}
              hovered={hovered}
              onSelect={setSelected}
              onHover={setHovered}
            />
          )}
        </div>
        {data && selected && (
          <DetailsPanel
            map={data}
            edges={layout!.edges}
            nodes={layout!.nodes}
            selection={selected}
            range={linkRange}
            onSelect={setSelected}
            onClose={closeDetails}
          />
        )}
      </div>
    </div>
  )
}

/** The picker's label for the range the server picked: its preset, once it has answered with one that long. */
function defaultRangeLabel(map: ServiceMap | undefined) {
  const ms = map ? Date.parse(map.to) - Date.parse(map.from) : undefined
  return rangePresets.find((p) => p.ms === ms)?.label ?? 'Default range'
}

/** A node's numbers in a few words, for its accessible name. */
function nodeSummary(node: ServiceMapNode) {
  const { stats } = node
  if (stats) return `${stats.requests.toLocaleString()} requests, ${formatPercent(errorRate(stats))} errors, p95 ${formatDuration(stats.p95Ns)}`
  if (node.truncated) return 'not among the busiest'
  return node.kind === 'service' ? 'calls out only' : 'no calls in the range'
}

function MapCanvas({
  map,
  nodes,
  edges,
  width,
  height,
  selected,
  hovered,
  onSelect,
  onHover,
}: {
  map: ServiceMap
  nodes: LaidOutNode[]
  edges: LaidOutEdge[]
  width: number
  height: number
  selected: Selection
  hovered: Selection
  onSelect: (selection: Selection) => void
  onHover: (selection: Selection) => void
}) {
  // The hovered (else selected) item and what it touches stay bright; the rest fades.
  const focus = hovered ?? selected
  const lit = useMemo(() => {
    if (!focus) return null
    const keys = new Set([focus.key])
    for (const { key, from, to } of edges) {
      if (focus.type === 'node' && (from.key === focus.key || to.key === focus.key)) keys.add(key).add(from.key).add(to.key)
      if (focus.type === 'edge' && key === focus.key) keys.add(from.key).add(to.key)
    }
    return keys
  }, [focus, edges])
  const dim = (key: string) => (lit && !lit.has(key) ? 'opacity-25' : undefined)
  const busiest = Math.max(1, ...edges.map((e) => e.edge.stats.requests))

  // One tab stop for the map: the nodes in reading order (columns left to right, each top to bottom), moved through
  // with the arrow keys, Home and End. Calls are reached from a node's details.
  const order = useMemo(() => [...nodes].sort((a, b) => a.x - b.x || a.y - b.y).map((n) => n.key), [nodes])
  const [active, setActive] = useState<string | null>(null)
  const current = active !== null && order.includes(active) ? active : order[0]
  const elements = useRef(new Map<string, SVGGElement>())
  // The node with focus; kept when it leaves the page on a refetch that drops it, so focus moves to the first node.
  const focused = useRef<string | null>(null)
  useEffect(() => {
    if (focused.current === null || order.includes(focused.current)) return
    focused.current = null
    if (!document.activeElement || document.activeElement === document.body) elements.current.get(order[0])?.focus()
  }, [order])
  const keyDown = (key: string) => (e: KeyboardEvent) => {
    if (e.key === 'Enter' || e.key === ' ') {
      e.preventDefault()
      onSelect({ type: 'node', key })
      return
    }
    const at = order.indexOf(key)
    const next = {
      ArrowRight: at + 1,
      ArrowDown: at + 1,
      ArrowLeft: at - 1,
      ArrowUp: at - 1,
      Home: 0,
      End: order.length - 1,
    }[e.key]
    if (next === undefined) return
    e.preventDefault()
    const target = order[Math.min(Math.max(next, 0), order.length - 1)]
    setActive(target)
    elements.current.get(target)?.focus()
  }

  return (
    <svg
      role="group"
      aria-label="Service map"
      width={width}
      height={height + 48}
      viewBox={`0 0 ${width} ${height + 48}`}
      className="min-w-full"
      onClick={(e) => e.target === e.currentTarget && onSelect(null)}
    >
      <defs>
        <marker id="service-map-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
          <path d="M 0 0 L 10 5 L 0 10 z" className="fill-muted-foreground" />
        </marker>
      </defs>
      {edges.map(({ key, edge, from, to }) => {
        const selection = { type: 'edge' as const, key }
        const failing = errorRate(edge.stats) > 0
        const d = edgePath(from, to)
        const label = `Calls from ${nodeLabel(edge.source)} to ${nodeLabel(edge.target)}`
        return (
          <g
            key={key}
            role="button"
            tabIndex={-1}
            aria-label={label}
            aria-pressed={selected?.type === 'edge' && selected.key === key}
            className={`group cursor-pointer outline-none ${dim(key) ?? ''}`}
            onClick={() => onSelect(selection)}
            onMouseEnter={() => onHover(selection)}
            onMouseLeave={() => onHover(null)}
            onFocus={() => onHover(selection)}
            onBlur={() => onHover(null)}
          >
            <title>{`${label}: ${formatRate(ratePerSecond(edge.stats, map))}, ${formatPercent(errorRate(edge.stats))} errors`}</title>
            <path d={d} fill="none" stroke="transparent" strokeWidth={14} />
            <path
              d={d}
              fill="none"
              markerEnd="url(#service-map-arrow)"
              strokeWidth={1.5 + 3 * Math.sqrt(edge.stats.requests / busiest)}
              className={`${failing ? 'stroke-destructive/70' : 'stroke-muted-foreground/60'} group-focus-visible:stroke-ring`}
            />
          </g>
        )
      })}
      {nodes.map(({ key, node, x, y }) => {
        const selection = { type: 'node' as const, key }
        const isSelected = selected?.type === 'node' && selected.key === key
        const stats = node.stats
        const failing = stats && errorRate(stats) > 0
        const name = nodeLabel(node.name)
        return (
          <g
            key={key}
            ref={(element) => {
              if (element) elements.current.set(key, element)
              else elements.current.delete(key)
            }}
            role="button"
            tabIndex={key === current ? 0 : -1}
            aria-label={`${name} (${kindLabels[node.kind]}): ${nodeSummary(node)}`}
            aria-pressed={isSelected}
            transform={`translate(${x} ${y})`}
            className={`group cursor-pointer outline-none ${dim(key) ?? ''}`}
            onClick={() => {
              setActive(key)
              onSelect(selection)
            }}
            onKeyDown={keyDown(key)}
            onMouseEnter={() => onHover(selection)}
            onMouseLeave={() => onHover(null)}
            onFocus={() => {
              focused.current = key
              setActive(key)
              onHover(selection)
            }}
            onBlur={(e) => {
              // Not when it was removed (the refetch case above).
              if (e.currentTarget.isConnected) focused.current = null
              onHover(null)
            }}
          >
            <title>{name}</title>
            {/* The keyboard focus ring, just outside the box. */}
            <rect
              x={-4}
              y={-4}
              width={nodeWidth + 8}
              height={nodeHeight + 8}
              rx={11}
              fill="none"
              strokeWidth={2}
              className="hidden stroke-ring group-focus-visible:block"
            />
            <rect
              width={nodeWidth}
              height={nodeHeight}
              rx={8}
              strokeWidth={isSelected ? 2.5 : 1.5}
              strokeDasharray={node.kind === 'service' ? undefined : '5 3'}
              className={`fill-card ${isSelected ? 'stroke-primary' : failing ? 'stroke-destructive' : 'stroke-border'}`}
            />
            <text x={12} y={24} className={`fill-foreground text-sm font-medium ${node.name === null ? 'italic' : ''}`}>
              {name.length > 22 ? `${name.slice(0, 21)}…` : name}
            </text>
            <text x={12} y={44} className="fill-muted-foreground text-xs tabular-nums">
              {stats
                ? `${formatRate(ratePerSecond(stats, map))} · ${formatPercent(errorRate(stats))} err · p95 ${formatDuration(stats.p95Ns)}`
                : node.truncated
                  ? 'Not among the busiest'
                  : node.kind === 'service'
                    ? 'Calls out only'
                    : kindLabels[node.kind]}
            </text>
          </g>
        )
      })}
    </svg>
  )
}

function DetailsPanel({
  map,
  nodes,
  edges,
  selection,
  range,
  onSelect,
  onClose,
}: {
  map: ServiceMap
  nodes: LaidOutNode[]
  edges: LaidOutEdge[]
  selection: NonNullable<Selection>
  range: TimeRange
  onSelect: (selection: Selection) => void
  onClose: () => void
}) {
  // A call picked in the details replaces the button that had focus: focus moves to the heading of what they now show,
  // so it stays in the page (and Escape still closes them). Focus left on the map stays there.
  const heading = useRef<HTMLHeadingElement>(null)
  const shown = `${selection.type}:${selection.key}`
  useEffect(() => {
    if (!document.activeElement || document.activeElement === document.body) heading.current?.focus()
  }, [shown])
  // However they close (Escape, Close details, a new range, a refetch dropping what they show), focus in them moves to
  // the map's tab stop rather than to the page as they go: a layout effect's cleanup runs while they are on the page
  // still, and focuses the tab stop once the map has updated too (a refetch may drop the node that was it), if they have
  // left the page by then (StrictMode's replay of the effect in development keeps them on it).
  const panel = useRef<HTMLElement>(null)
  useLayoutEffect(() => {
    const aside = panel.current
    return () => {
      if (!aside?.contains(document.activeElement)) return
      const around = aside.parentElement
      queueMicrotask(() => {
        if (!aside.isConnected) around?.querySelector<SVGGElement>('svg [tabindex="0"]')?.focus()
      })
    }
  }, [])

  const node = selection.type === 'node' ? nodes.find((n) => n.key === selection.key) : undefined
  const edge = selection.type === 'edge' ? edges.find((e) => e.key === selection.key) : undefined
  if (!node && !edge) return null

  const title = node ? nodeLabel(node.node.name) : `${nodeLabel(edge!.edge.source)} → ${nodeLabel(edge!.edge.target)}`
  const subtitle = node ? kindLabels[node.node.kind] : `Calls to ${kindLabels[edge!.edge.targetKind].toLowerCase()}`
  const stats = node ? node.node.stats : edge!.edge.stats
  const truncated = node?.node.truncated ?? false
  const filter = node ? nodeFilter(node.node) : edgeFilter(edge!.edge)
  const outgoing = node ? edges.filter((e) => e.from.key === node.key) : []
  const incoming = node ? edges.filter((e) => e.to.key === node.key) : []

  return (
    <aside ref={panel} aria-label="Details" className="flex w-80 shrink-0 flex-col gap-4 overflow-auto rounded-md border p-4">
      <div className="flex items-start justify-between gap-2">
        <div className="min-w-0">
          <h2 ref={heading} tabIndex={-1} className="truncate font-semibold outline-none" title={title}>
            {title}
          </h2>
          <p className="text-sm text-muted-foreground">{subtitle}</p>
        </div>
        <Button variant="ghost" size="sm" aria-label="Close details" onClick={onClose}>
          <X aria-hidden />
        </Button>
      </div>
      {stats ? (
        <StatsList stats={stats} map={map} />
      ) : (
        <p className="text-sm text-muted-foreground">
          {truncated ? 'Not among the busiest nodes; stats omitted.' : 'No calls to it in this range; it only calls others.'}
        </p>
      )}
      {filter && (
        <div className="flex flex-col gap-1 text-sm">
          <Link to="/traces" search={{ filter, range: range.range, from: range.from, to: range.to }} className="text-primary hover:underline">
            View traces
          </Link>
          {stats && stats.errors > 0 && (
            <Link
              to="/traces"
              search={{ filter: failedOnly(filter), range: range.range, from: range.from, to: range.to }}
              className="text-primary hover:underline"
            >
              View failed traces
            </Link>
          )}
        </div>
      )}
      {node && <CallList title="Calls" edges={outgoing} end={(e) => e.edge.target} onSelect={onSelect} map={map} />}
      {node && <CallList title="Called by" edges={incoming} end={(e) => e.edge.source} onSelect={onSelect} map={map} />}
    </aside>
  )
}

function StatsList({ stats, map }: { stats: ServiceMapStats; map: ServiceMap }) {
  const rows: [string, string][] = [
    ['Requests', stats.requests.toLocaleString()],
    ['Rate', formatRate(ratePerSecond(stats, map))],
    ['Errors', stats.errors.toLocaleString()],
    ['Error rate', formatPercent(errorRate(stats))],
    ['Latency p50', formatDuration(stats.p50Ns)],
    ['Latency p95', formatDuration(stats.p95Ns)],
    ['Latency p99', formatDuration(stats.p99Ns)],
  ]
  return (
    <dl className="grid grid-cols-2 gap-x-4 gap-y-1 text-sm">
      {rows.map(([label, value]) => (
        <div key={label} className="contents">
          <dt className="text-muted-foreground">{label}</dt>
          <dd className="text-right tabular-nums">{value}</dd>
        </div>
      ))}
    </dl>
  )
}

function CallList({
  title,
  edges,
  end,
  onSelect,
  map,
}: {
  title: string
  edges: LaidOutEdge[]
  end: (edge: LaidOutEdge) => string | null
  onSelect: (selection: Selection) => void
  map: ServiceMap
}) {
  if (edges.length === 0) return null
  return (
    <div className="flex flex-col gap-1">
      <h3 className="text-sm font-medium">{title}</h3>
      <ul className="flex flex-col gap-0.5 text-sm">
        {edges.map((e) => (
          <li key={e.key}>
            <button
              type="button"
              className="flex w-full justify-between gap-2 rounded px-1 text-left hover:bg-accent"
              onClick={() => onSelect({ type: 'edge', key: e.key })}
            >
              <span className="truncate">{nodeLabel(end(e))}</span>
              <span className="shrink-0 text-muted-foreground tabular-nums">{formatRate(ratePerSecond(e.edge.stats, map))}</span>
            </button>
          </li>
        ))}
      </ul>
    </div>
  )
}
