import { useId, useMemo, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { useNavigate, useSearch } from '@tanstack/react-router'
import { RefreshCw } from 'lucide-react'
import { AggregateResults } from '@/components/aggregate-results'
import { selectClass } from '@/components/alert-channels'
import { TimeRangePicker } from '@/components/time-range-picker'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import {
  aggregateQuery,
  InvalidFilterError,
  metricAttributesQuery,
  metricsQuery,
  queryErrorMessage,
  type MetricInfo,
} from '@/lib/api'
import {
  composeMetricQuery,
  defaultMetricQuery,
  describeMetric,
  metricFunctions,
  metricSteps,
  parseMetricQuery,
  type MetricFunction,
  type MetricQueryParts,
} from '@/lib/metrics'
import type { TimeRange } from '@/lib/time-range'

const builtInGroups = ['@Service', '@Environment']

/**
 * The metrics explorer: the metrics with data in the range, and a chart of the one picked, built from a function, a
 * filter, a group and a time bucket, or a metric query typed by hand. The query is in the URL (`?query=`).
 */
export function MetricsPage() {
  const { query = '', range: preset, from, to } = useSearch({ from: '/metrics' })
  const range = useMemo<TimeRange>(
    () => ({ ...(preset && { range: preset }), ...(from && { from }), ...(to && { to }) }),
    [preset, from, to],
  )
  const navigate = useNavigate({ from: '/metrics' })
  const queryClient = useQueryClient()
  const metrics = useQuery(metricsQuery(range))
  const parts = useMemo(() => (query ? parseMetricQuery(query) : null), [query])
  // A name sent with several types: the one seen last, as the server's queries use.
  const selected = metrics.data?.metrics
    .filter((m) => m.name === parts?.metric)
    .reduce<MetricInfo | undefined>((latest, m) => (!latest || Date.parse(m.lastSeen) > Date.parse(latest.lastSeen) ? m : latest), undefined)

  const show = (next: string) => void navigate({ search: (prev) => ({ ...prev, query: next.trim() ? next : undefined }) })
  const applyRange = (next: TimeRange) =>
    void navigate({ search: (prev) => ({ query: prev.query, range: next.range, from: next.from, to: next.to }) })
  const reload = () => void queryClient.resetQueries({ queryKey: ['metrics'] }).then(() => queryClient.resetQueries({ queryKey: ['query'] }))

  return (
    <div className="flex h-svh flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Metrics</h1>
          <p className="mt-1 text-sm text-muted-foreground">Metrics sent over OTLP. Pick one to chart it.</p>
        </div>
        <div className="flex shrink-0 gap-2">
          <TimeRangePicker value={range} onChange={applyRange} />
          <Button variant="outline" size="sm" onClick={reload} disabled={metrics.isFetching}>
            <RefreshCw className={metrics.isFetching ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
        </div>
      </div>
      <div className="flex min-h-0 flex-1 gap-6">
        <MetricList
          metrics={metrics.data?.metrics}
          truncated={metrics.data?.truncated ?? false}
          error={metrics.error}
          selected={parts?.metric}
          onPick={(metric) => show(defaultMetricQuery(metric, range))}
        />
        <section aria-label="Chart" className="flex min-w-0 flex-1 flex-col gap-4">
          {parts && selected && (
            <MetricBuilder key={`builder:${query}`} parts={parts} metric={selected} range={range} onChange={(next) => show(composeMetricQuery(next))} />
          )}
          <MetricQueryForm key={`text:${query}`} query={query} onApply={show} />
          {query ? (
            <MetricResult query={query} range={range} />
          ) : (
            <p className="text-sm text-muted-foreground">Pick a metric, or type a query such as metric rate(http.server.request.duration) group by time(1m).</p>
          )}
        </section>
      </div>
    </div>
  )
}

function MetricList({
  metrics,
  truncated,
  error,
  selected,
  onPick,
}: {
  metrics: MetricInfo[] | undefined
  truncated: boolean
  error: Error | null
  selected: string | undefined
  onPick: (metric: MetricInfo) => void
}) {
  const [search, setSearch] = useState('')
  const shown = metrics?.filter((m) => m.name.toLowerCase().includes(search.trim().toLowerCase()))

  return (
    <nav aria-label="Metrics" className="flex w-72 shrink-0 flex-col gap-2">
      <Input type="search" aria-label="Find a metric" placeholder="Find a metric" value={search} onChange={(e) => setSearch(e.target.value)} />
      <div className="min-h-0 flex-1 overflow-auto">
        {error ? (
          <p role="alert" className="text-sm text-destructive">
            {queryErrorMessage(error, 'Couldn’t load metrics. Check that the server is running, then refresh.')}
          </p>
        ) : !shown ? (
          <p className="text-sm text-muted-foreground">Loading metrics…</p>
        ) : metrics?.length === 0 ? (
          <p className="text-sm text-muted-foreground">
            No metrics in this time range. Send some over OTLP to <code className="font-mono">POST /v1/metrics</code>.
          </p>
        ) : shown.length === 0 ? (
          <p className="text-sm text-muted-foreground">No metric name contains “{search.trim()}”.</p>
        ) : (
          <ul className="flex flex-col gap-1">
            {shown.map((metric) => (
              <li key={`${metric.name}\u0000${metric.type}`}>
                <button
                  type="button"
                  aria-current={metric.name === selected ? 'true' : undefined}
                  className="w-full rounded-md px-2 py-1.5 text-left hover:bg-accent aria-[current=true]:bg-accent"
                  title={metric.description ?? undefined}
                  onClick={() => onPick(metric)}
                >
                  <span className="block truncate font-mono text-sm">{metric.name}</span>
                  <span className="flex items-center gap-2 text-xs text-muted-foreground">
                    <Badge variant="outline">{describeMetric(metric)}</Badge>
                    {metric.unit && <span className="truncate">{metric.unit}</span>}
                  </span>
                </button>
              </li>
            ))}
          </ul>
        )}
        {truncated && !error && (
          <p className="mt-2 text-xs text-muted-foreground">Only the first {metrics?.length} metrics are listed. Narrow the time range to see others.</p>
        )}
      </div>
    </nav>
  )
}

/** Function, percentile, filter, group and step controls for a query the builder can read. */
function MetricBuilder({
  parts,
  metric,
  range,
  onChange,
}: {
  parts: MetricQueryParts
  metric: MetricInfo
  range: TimeRange
  onChange: (parts: MetricQueryParts) => void
}) {
  const attributes = useQuery(metricAttributesQuery(metric.name, range))
  const [where, setWhere] = useState(parts.where ?? '')
  const id = useId()
  const functions = metricFunctions[metric.type]
  const groups = [
    ...builtInGroups,
    ...(attributes.data?.attributes.map((a) => (/^[\p{L}_][\p{L}\p{N}_.]*$/u.test(a) ? a : `\`${a.replaceAll('`', '``')}\``)) ?? []),
    ...(attributes.data?.resource.map((r) => `@Resource.${r}`) ?? []),
  ]
  if (parts.by && !groups.includes(parts.by)) groups.push(parts.by)

  return (
    <form
      aria-label="Query builder"
      className="flex flex-wrap items-end gap-3"
      onSubmit={(e) => {
        e.preventDefault()
        onChange({ ...parts, where })
      }}
    >
      <label className="flex flex-col gap-1 text-sm">
        Function
        <select
          className={selectClass}
          value={parts.fn}
          onChange={(e) => {
            const fn = e.target.value as MetricFunction
            onChange({ ...parts, fn, percentile: fn === 'percentile' ? (parts.percentile ?? 95) : undefined })
          }}
        >
          {(functions.includes(parts.fn) ? functions : [parts.fn, ...functions]).map((fn) => (
            <option key={fn} value={fn}>
              {fn}
            </option>
          ))}
        </select>
      </label>
      {parts.fn === 'percentile' && (
        <label className="flex flex-col gap-1 text-sm">
          Percentile
          <select className={selectClass} value={parts.percentile ?? 95} onChange={(e) => onChange({ ...parts, percentile: Number(e.target.value) })}>
            {[...new Set([50, 75, 90, 95, 99, 99.9, parts.percentile ?? 95])].sort((a, b) => a - b).map((p) => (
              <option key={p} value={p}>
                {p}
              </option>
            ))}
          </select>
        </label>
      )}
      <label className="flex flex-col gap-1 text-sm">
        Group by
        <select className={selectClass} value={parts.by ?? ''} onChange={(e) => onChange({ ...parts, by: e.target.value || undefined })}>
          <option value="">Nothing</option>
          {groups.map((g) => (
            <option key={g} value={g}>
              {g}
            </option>
          ))}
        </select>
      </label>
      <label className="flex flex-col gap-1 text-sm">
        Every
        <select className={selectClass} value={parts.step} onChange={(e) => onChange({ ...parts, step: e.target.value })}>
          {[...new Set([...metricSteps, parts.step])].map((s) => (
            <option key={s} value={s}>
              {s}
            </option>
          ))}
        </select>
      </label>
      <label htmlFor={id} className="flex min-w-64 flex-1 flex-col gap-1 text-sm">
        Where
        <Input id={id} placeholder="@Service = 'checkout' and http.route = '/pay'" value={where} onChange={(e) => setWhere(e.target.value)} />
      </label>
      <Button type="submit" variant="secondary">
        Filter
      </Button>
    </form>
  )
}

function MetricQueryForm({ query, onApply }: { query: string; onApply: (query: string) => void }) {
  const [draft, setDraft] = useState(query)
  return (
    <form
      role="search"
      className="flex gap-2"
      onSubmit={(e) => {
        e.preventDefault()
        onApply(draft)
      }}
    >
      <Input
        aria-label="Metric query"
        className="font-mono"
        placeholder="metric rate(http.server.request.duration) group by time(1m), @Service"
        value={draft}
        onChange={(e) => setDraft(e.target.value)}
      />
      <Button type="submit">Run</Button>
    </form>
  )
}

function MetricResult({ query, range }: { query: string; range: TimeRange }) {
  const { data, error, isPending } = useQuery(aggregateQuery({ query, range }))
  if (isPending) return <p className="text-sm text-muted-foreground">Loading…</p>
  if (error instanceof InvalidFilterError) {
    return (
      <p role="alert" className="text-sm text-destructive">
        {error.message} <span className="text-muted-foreground">(at character {Math.min(Math.max(error.position, 0), query.length) + 1})</span>
      </p>
    )
  }
  if (error) {
    return (
      <p role="alert" className="text-sm text-destructive">
        {queryErrorMessage(error, 'Couldn’t run the query. Check that the server is running, then refresh.')}
      </p>
    )
  }
  if (data.rows.length === 0) return <p className="text-sm text-muted-foreground">No data points of this metric in this time range.</p>
  return <AggregateResults result={data} />
}
