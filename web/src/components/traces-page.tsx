import { useMemo } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate, useSearch } from '@tanstack/react-router'
import { ArrowDown, Network, RefreshCw } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { FilterForm } from '@/components/events-page'
import { IfAllowed } from '@/components/role-gate'
import { SaveQueryButton } from '@/components/save-query-button'
import { TimeRangePicker } from '@/components/time-range-picker'
import { InvalidFilterError, isTraceId, queryErrorMessage, tracesQuery, type TraceSort } from '@/lib/api'
import type { TimeRange } from '@/lib/time-range'
import { useRecordQuery } from '@/lib/query-history'
import { formatDuration, formatTime } from '@/lib/trace'

/** Recent traces, filtered with span TQL (a trace matches if any of its spans does); a row opens its waterfall. */
export function TracesPage() {
  const { filter = '', sort = 'start', range: preset, from, to } = useSearch({ from: '/traces/' })
  const range = useMemo<TimeRange>(
    () => ({ ...(preset && { range: preset }), ...(from && { from }), ...(to && { to }) }),
    [preset, from, to],
  )
  const navigate = useNavigate({ from: '/traces/' })
  const queryClient = useQueryClient()
  const query = tracesQuery({ filter, range, sort })
  const { data, error, isPending, isFetching } = useQuery(query)
  const filterError = error instanceof InvalidFilterError ? error : null
  const narrowed = Boolean(filter || preset || from || to)

  const reload = () => void queryClient.resetQueries({ queryKey: query.queryKey, exact: true })
  const recordQuery = useRecordQuery()
  const applyFilter = (next: string) => {
    // A pasted trace id opens that trace (and isn't a query to recall).
    if (isTraceId(next.trim())) return void navigate({ to: '/traces/$traceId', params: { traceId: next.trim().toLowerCase() } })
    recordQuery('traces', next)
    if (next.trim() === filter.trim()) reload()
    else void navigate({ search: (prev) => ({ ...prev, filter: next.trim() ? next : undefined }) })
  }
  const applyRange = (next: TimeRange) =>
    void navigate({ search: (prev) => ({ filter: prev.filter, sort: prev.sort, range: next.range, from: next.from, to: next.to }) })
  const applySort = (next: TraceSort) =>
    void navigate({ search: (prev) => ({ ...prev, sort: next === 'start' ? undefined : next }) })

  return (
    <div className="flex h-svh flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Traces</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            {sort === 'duration' ? 'Longest first.' : 'Newest first.'} A trace matches when any of its spans does.
            {data?.truncated && (
              <span className="tabular-nums"> Showing the first {data.traces.length.toLocaleString()}; narrow the filter or range to see others.</span>
            )}
          </p>
        </div>
        <div className="flex shrink-0 gap-2">
          <TimeRangePicker value={range} onChange={applyRange} />
          <SaveQueryButton key={filter} query={filter} kind="traces" />
          <IfAllowed need="serviceMap">
            <Button variant="outline" size="sm" asChild>
              <Link to="/service-map" search={{ range: preset, from, to }}>
                <Network aria-hidden />
                Service map
              </Link>
            </Button>
          </IfAllowed>
          <Button variant="outline" size="sm" onClick={reload} disabled={isFetching}>
            <RefreshCw className={isFetching ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
        </div>
      </div>
      <FilterForm
        key={filter}
        filter={filter}
        error={filterError}
        onApply={applyFilter}
        target="spans"
        placeholder="@Service = 'checkout' and @Duration > 500, @Status = 'Error', or paste a trace id"
      />
      <div className="min-h-0 flex-1 overflow-auto">
        {isPending ? (
          <p className="text-sm text-muted-foreground">Loading traces…</p>
        ) : filterError ? null : error ? (
          <p role="alert" className="text-sm text-destructive">
            {queryErrorMessage(error, 'Couldn’t load traces. Check that the server is running, then refresh.')}
          </p>
        ) : data.traces.length === 0 ? (
          <p className="text-sm text-muted-foreground">
            {narrowed ? (
              'No traces match this filter in this time range.'
            ) : (
              <>
                No traces yet. Send some over OTLP to <code className="font-mono">POST /v1/traces</code>.
              </>
            )}
          </p>
        ) : (
          <Table>
            <TableHeader>
              <TableRow>
                <SortableHead label="Started" by="start" sort={sort} onSort={applySort} />
                <TableHead>Service</TableHead>
                <TableHead>Root span</TableHead>
                <SortableHead label="Duration" by="duration" sort={sort} onSort={applySort} align="right" />
                <TableHead className="text-right">Spans</TableHead>
                <TableHead>Status</TableHead>
              </TableRow>
            </TableHeader>
            <TableBody>
              {data.traces.map((trace) => (
                <TableRow
                  key={trace.traceId}
                  className="cursor-pointer"
                  onClick={() => void navigate({ to: '/traces/$traceId', params: { traceId: trace.traceId } })}
                >
                  <TableCell className="font-mono text-xs tabular-nums">{formatTime(trace.start)}</TableCell>
                  <TableCell>{trace.rootService ?? <span className="text-muted-foreground">unknown</span>}</TableCell>
                  <TableCell className="max-w-md truncate">
                    <Link
                      to="/traces/$traceId"
                      params={{ traceId: trace.traceId }}
                      className="hover:underline"
                      onClick={(e) => e.stopPropagation()}
                    >
                      {trace.rootName}
                    </Link>
                    {!trace.hasRoot && <span className="ml-2 text-xs text-muted-foreground">(root not received)</span>}
                  </TableCell>
                  <TableCell className="text-right tabular-nums">{formatDuration(trace.durationNs)}</TableCell>
                  <TableCell className="text-right tabular-nums">{trace.spanCount.toLocaleString()}</TableCell>
                  <TableCell>
                    {trace.errorCount > 0 ? (
                      <Badge variant="destructive">
                        {trace.errorCount.toLocaleString()} {trace.errorCount === 1 ? 'error' : 'errors'}
                      </Badge>
                    ) : (
                      <span className="text-muted-foreground">OK</span>
                    )}
                  </TableCell>
                </TableRow>
              ))}
            </TableBody>
          </Table>
        )}
      </div>
    </div>
  )
}

function SortableHead({
  label,
  by,
  sort,
  onSort,
  align,
}: {
  label: string
  by: TraceSort
  sort: TraceSort
  onSort: (sort: TraceSort) => void
  align?: 'right'
}) {
  const active = sort === by
  return (
    <TableHead aria-sort={active ? 'descending' : undefined} className={align === 'right' ? 'text-right' : undefined}>
      <button
        type="button"
        className={`inline-flex items-center gap-1 hover:text-foreground ${active ? 'text-foreground' : ''}`}
        onClick={() => onSort(by)}
        title={by === 'start' ? 'Sort newest first' : 'Sort longest first'}
      >
        {label}
        {active && <ArrowDown className="size-3.5" aria-hidden />}
      </button>
    </TableHead>
  )
}
