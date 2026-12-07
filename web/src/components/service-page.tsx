import { useMemo, useState, type ReactNode } from 'react'
import { keepPreviousData, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate, useSearch } from '@tanstack/react-router'
import { ListTree, RefreshCw, X } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { TimeRangePicker } from '@/components/time-range-picker'
import { LatencyHistogram, SeriesChart, type ChartLine } from '@/components/performance-charts'
import { PerformanceTable, RangeNote, Trend } from '@/components/performance-table'
import {
  queryErrorMessage,
  serviceLatencyQuery,
  serviceOperationsQuery,
  serviceSeriesQuery,
  type PerformanceRow,
  type PerformanceSort,
  type RequestStats,
  type ServiceSeries,
} from '@/lib/api'
import { defaultRangeLabel, fillSeries, formatLatency, formatPercent, formatRate, requestFilter, type Worse } from '@/lib/service-performance'
import type { TimeRange } from '@/lib/time-range'
import { formatDuration } from '@/lib/trace'

/** Quick orders for the operations list; the column headers sort by the others. */
const views: { sort: PerformanceSort; label: string }[] = [
  { sort: 'requests', label: 'Busiest' },
  { sort: 'p95', label: 'Slowest' },
  { sort: 'errors', label: 'Most errors' },
]

/**
 * One service's requests: its numbers against the previous period, rate, error rate and latency over time, the latency
 * histogram (a bar opens its traces) and its operations. Choosing an operation narrows the numbers, charts and histogram
 * to it. Every panel covers the range the operations list read (the server picks it when the URL has none).
 */
export function ServicePage({ service }: { service: string }) {
  const { operation, sort = 'requests', range: preset, from, to } = useSearch({ from: '/services/$service' })
  const range = useMemo<TimeRange>(
    () => ({ ...(preset && { range: preset }), ...(from && { from }), ...(to && { to }) }),
    [preset, from, to],
  )
  const navigate = useNavigate({ from: '/services/$service' })
  const queryClient = useQueryClient()
  // Refreshes so far: in the keys of the queries that follow the list, so a refresh reads them again (over the list's
  // new range) even when that range is the same.
  const [refreshes, setRefreshes] = useState(0)
  const followList = <T extends { queryKey: readonly unknown[] }>(options: T) => ({ ...options, queryKey: [...options.queryKey, refreshes] as const })
  // A new order keeps the list (and the range the panels show) until the new one arrives; the panels then read the range
  // it did. The operation isn't in the list's key, so choosing one doesn't read the list again before the panels.
  const operationsQuery = serviceOperationsQuery(service, range, sort)
  const operations = useQuery({ ...operationsQuery, placeholderData: keepPreviousData })
  const data = operations.data
  const shown = useMemo<TimeRange | null>(() => (data ? { from: data.from, to: data.to } : null), [data])
  const ready = shown !== null && !operations.isPlaceholderData
  const latency = useQuery({ ...followList(serviceLatencyQuery(service, operation, shown ?? {})), enabled: ready })
  const series = useQuery({ ...followList(serviceSeriesQuery(service, operation, shown ?? {})), enabled: ready })
  // The operation's own numbers: its row when listed, else read on their own (past the limit) alongside the panels.
  const listed = operation === undefined ? undefined : data?.operations.find((o) => o.name === operation)
  const unlisted = useQuery({
    ...followList(serviceOperationsQuery(service, shown ?? {}, sort, operation, 1)),
    enabled: ready && operation !== undefined && listed === undefined,
  })
  const selected = operation === undefined ? data?.total : (listed ?? unlisted.data?.selected)
  const selectedPending = operation !== undefined && listed === undefined && (!ready || unlisted.isPending)

  // The list again; the panels and an unlisted operation's numbers wait for its range (a relative one moves on) under
  // new keys, so they're read again also on a fixed range, and never over the old window (refetching them as they are
  // would).
  const reload = () => {
    setRefreshes((n) => n + 1)
    void queryClient.resetQueries({ queryKey: operationsQuery.queryKey, exact: true })
  }
  const applyRange = (next: TimeRange) =>
    void navigate({ search: (prev) => ({ ...prev, range: next.range, from: next.from, to: next.to }) })
  const applySort = (next: PerformanceSort) =>
    void navigate({ search: (prev) => ({ ...prev, sort: next === 'requests' ? undefined : next }) })
  const chooseOperation = (next: string | undefined) => void navigate({ search: (prev) => ({ ...prev, operation: next }) })
  const tracesSearch = (filter: string) => ({
    filter,
    sort: 'duration' as const,
    range: shown ? undefined : range.range,
    from: shown?.from ?? range.from,
    to: shown?.to ?? range.to,
  })

  return (
    <div className="flex min-h-svh flex-col gap-6 p-6">
      <div className="flex items-start justify-between gap-4">
        <div className="min-w-0">
          <nav aria-label="Breadcrumb" className="text-sm text-muted-foreground">
            <Link to="/services" search={{ range: range.range, from: range.from, to: range.to, sort: undefined }} className="hover:underline">
              Services
            </Link>
          </nav>
          <h1 className="truncate text-xl font-semibold tracking-tight">{service}</h1>
          {operation !== undefined && (
            <p className="mt-1 flex items-center gap-1 text-sm">
              <span className="text-muted-foreground">Operation</span>
              <span className="truncate font-medium">{operation}</span>
              <Button variant="ghost" size="icon" className="size-6" aria-label="Show all operations" onClick={() => chooseOperation(undefined)}>
                <X aria-hidden />
              </Button>
            </p>
          )}
          {data && <RangeNote data={data} />}
        </div>
        <div className="flex shrink-0 gap-2">
          <TimeRangePicker value={range} onChange={applyRange} allTime={false} emptyLabel={defaultRangeLabel(data)} />
          <Button variant="outline" size="sm" asChild>
            <Link to="/traces" search={tracesSearch(requestFilter(service, operation))}>
              <ListTree aria-hidden />
              Slowest traces
            </Link>
          </Button>
          <Button variant="outline" size="sm" onClick={reload} disabled={operations.isFetching}>
            <RefreshCw className={operations.isFetching ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
        </div>
      </div>

      {operations.isPending ? (
        <p className="text-sm text-muted-foreground">Loading {service}…</p>
      ) : operations.error ? (
        <p role="alert" className="text-sm text-destructive">
          {queryErrorMessage(operations.error, 'Couldn’t load this service. Check that the server is running, then refresh.')}
        </p>
      ) : (
        <>
          {selected ? (
            <Tiles row={selected} />
          ) : listed === undefined && unlisted.error ? (
            <p role="alert" className="text-sm text-destructive">
              {queryErrorMessage(unlisted.error, `Couldn’t load the numbers of ${operation}. Refresh to try again.`)}
            </p>
          ) : operations.isPlaceholderData || selectedPending ? (
            <div className="h-24" aria-hidden />
          ) : (
            <p className="text-sm text-muted-foreground">No numbers for {operation}: it has no requests in this time range or the one before.</p>
          )}

          <Panel query={series} what="the charts">
            {(data) => <Charts series={data} />}
          </Panel>

          <Panel query={latency} what="the latency histogram">
            {(data) =>
              data.buckets.length === 0 ? (
                <p className="text-sm text-muted-foreground">No requests to chart.</p>
              ) : (
                <LatencyHistogram buckets={data.buckets} service={service} operation={operation} range={shown ?? range} />
              )
            }
          </Panel>

          <section aria-label="Operations" className="flex flex-col gap-2">
            <div className="flex items-center justify-between gap-4">
              <h2 className="text-sm font-medium">
                Operations
                {data!.truncated && <span className="font-normal text-muted-foreground tabular-nums"> (the first {data!.operations.length.toLocaleString()})</span>}
              </h2>
              <div role="group" aria-label="Order" className="flex gap-1">
                {views.map((view) => (
                  <Button
                    key={view.sort}
                    variant={sort === view.sort ? 'secondary' : 'ghost'}
                    size="sm"
                    aria-pressed={sort === view.sort}
                    onClick={() => applySort(view.sort)}
                  >
                    {view.label}
                  </Button>
                ))}
              </div>
            </div>
            {data!.operations.length === 0 ? (
              <p className="text-sm text-muted-foreground">No requests in this time range or the one before.</p>
            ) : (
              <PerformanceTable
                label="Operations"
                nameHeader="Operation"
                rows={data!.operations}
                sort={sort}
                onSort={applySort}
                selected={(row) => row.name === operation}
                name={(row) =>
                  // An unnamed span's operation can't be chosen: a blank operation is every operation.
                  !row.name ? (
                    <span className="text-muted-foreground" title="Spans with an empty name">
                      (empty)
                    </span>
                  ) : (
                    <button
                      type="button"
                      className="max-w-full truncate text-left font-medium hover:underline"
                      aria-pressed={row.name === operation}
                      title={row.name === operation ? 'Show all operations' : `Show ${row.name} only`}
                      onClick={() => chooseOperation(row.name === operation ? undefined : (row.name ?? undefined))}
                    >
                      {row.name}
                    </button>
                  )
                }
                actions={(row) => (
                  <Link
                    to="/traces"
                    search={tracesSearch(requestFilter(service, row.name ?? undefined))}
                    className="text-sm text-muted-foreground hover:text-foreground hover:underline"
                    aria-label={`Traces of ${row.name}, slowest first`}
                  >
                    Traces
                  </Link>
                )}
              />
            )}
          </section>
        </>
      )}
    </div>
  )
}

/** A panel's own loading and error states around its content. */
function Panel<T>({
  query,
  what,
  children,
}: {
  query: { data: T | undefined; error: Error | null }
  what: string
  children: (data: T) => ReactNode
}) {
  if (query.error)
    return (
      <p role="alert" className="text-sm text-destructive">
        {queryErrorMessage(query.error, `Couldn’t load ${what}. Refresh to try again.`)}
      </p>
    )
  if (query.data === undefined) return <div className="h-40" aria-hidden />
  return <>{children(query.data)}</>
}

type Tile = { label: string; value: (s: RequestStats) => number | null; format: (v: number | null) => string; worse: Worse; detail?: (s: RequestStats) => string }

const tiles: Tile[] = [
  {
    label: 'Requests',
    value: (s) => s.requests,
    format: (v) => (v ?? 0).toLocaleString(),
    worse: null,
    detail: (s) => formatRate(s.rate),
  },
  {
    label: 'Error rate',
    value: (s) => s.errorRate,
    format: (v) => (v === null ? '–' : formatPercent(v)),
    worse: 'up',
    detail: (s) => `${s.errors.toLocaleString()} ${s.errors === 1 ? 'error' : 'errors'}`,
  },
  { label: 'p50', value: (s) => s.p50Ns, format: formatLatency, worse: 'up' },
  { label: 'p95', value: (s) => s.p95Ns, format: formatLatency, worse: 'up' },
  { label: 'p99', value: (s) => s.p99Ns, format: formatLatency, worse: 'up' },
]

/** The service's (or operation's) numbers in the range, each with its change since the previous period. */
function Tiles({ row }: { row: PerformanceRow }) {
  return (
    <dl className="grid grid-cols-2 gap-3 sm:grid-cols-5">
      {tiles.map((tile) => (
        <div key={tile.label} className="rounded-md border p-3">
          <dt className="text-xs text-muted-foreground">{tile.label}</dt>
          <dd className="text-lg font-semibold tabular-nums">{tile.format(tile.value(row.current))}</dd>
          {tile.detail && <dd className="text-xs text-muted-foreground tabular-nums">{tile.detail(row.current)}</dd>}
          <dd className="tabular-nums">
            <Trend current={tile.value(row.current)} previous={tile.value(row.previous)} worse={tile.worse} format={tile.format} />
          </dd>
        </div>
      ))}
    </dl>
  )
}

const ms = (ns: number | null | undefined) => (ns == null ? null : ns / 1_000_000)

/** Rate, error rate and latency per step of the range. */
function Charts({ series }: { series: ServiceSeries }) {
  const filled = useMemo(() => fillSeries(series), [series])
  const charts = useMemo(() => {
    const stats = filled.stats
    const requests = stats.reduce((sum, s) => sum + (s?.requests ?? 0), 0)
    const errors = stats.reduce((sum, s) => sum + (s?.errors ?? 0), 0)
    const step = formatDuration(series.stepSeconds * 1e9)
    return {
      rate: [{ label: 'Requests/s', values: stats.map((s) => s?.rate ?? 0), color: '--chart-2' }] as ChartLine[],
      errors: [{ label: 'Error rate', values: stats.map((s) => (s?.errorRate == null ? null : s.errorRate * 100)), color: '--level-error' }] as ChartLine[],
      latency: [
        { label: 'p50', values: stats.map((s) => ms(s?.p50Ns)), color: '--chart-2' },
        { label: 'p95', values: stats.map((s) => ms(s?.p95Ns)), color: '--level-warning' },
        { label: 'p99', values: stats.map((s) => ms(s?.p99Ns)), color: '--level-error' },
      ] as ChartLine[],
      summary: `${requests.toLocaleString()} requests, ${errors.toLocaleString()} errors, per ${step}`,
    }
  }, [filled, series.stepSeconds])

  return (
    <div className="grid gap-4 lg:grid-cols-3">
      <SeriesChart title="Request rate" series={filled} lines={charts.rate} format={(v) => formatRate(v)} summary={charts.summary} />
      <SeriesChart title="Error rate" series={filled} lines={charts.errors} format={(v) => formatPercent(v / 100)} summary={charts.summary} />
      <SeriesChart title="Latency" series={filled} lines={charts.latency} format={(v) => formatDuration(v * 1_000_000)} summary={charts.summary} />
    </div>
  )
}
