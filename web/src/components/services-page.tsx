import { useMemo } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate, useSearch } from '@tanstack/react-router'
import { RefreshCw } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { TimeRangePicker } from '@/components/time-range-picker'
import { PerformanceTable, RangeNote } from '@/components/performance-table'
import { queryErrorMessage, servicePerformanceQuery, type PerformanceSort } from '@/lib/api'
import { defaultRangeLabel } from '@/lib/service-performance'
import type { TimeRange } from '@/lib/time-range'

/**
 * Request rate, errors and latency per service in the time range, each with its change since the period as long before
 * it. A service opens its own page. Without a range in the URL, the server picks it (the last hour, or less when its
 * maximum range is shorter), and the page shows the range it read.
 */
export function ServicesPage() {
  const { sort = 'requests', range: preset, from, to } = useSearch({ from: '/services/' })
  const range = useMemo<TimeRange>(
    () => ({ ...(preset && { range: preset }), ...(from && { from }), ...(to && { to }) }),
    [preset, from, to],
  )
  const navigate = useNavigate({ from: '/services/' })
  const queryClient = useQueryClient()
  const query = servicePerformanceQuery(range, sort)
  const { data, error, isPending, isFetching } = useQuery(query)
  const isDefault = !range.range && !range.from && !range.to
  // Links keep the range read: the server's own when it picked it.
  const linkRange = useMemo<TimeRange>(() => (isDefault && data ? { from: data.from, to: data.to } : range), [isDefault, data, range])

  const reload = () => void queryClient.resetQueries({ queryKey: query.queryKey, exact: true })
  const applyRange = (next: TimeRange) =>
    void navigate({ search: (prev) => ({ sort: prev.sort, range: next.range, from: next.from, to: next.to }) })
  const applySort = (next: PerformanceSort) =>
    void navigate({ search: (prev) => ({ ...prev, sort: next === 'requests' ? undefined : next }) })

  return (
    <div className="flex h-svh flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Services</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            Requests (server and consumer spans, and root spans) per service, with the change since the period before.
            {data?.truncated && <span className="tabular-nums"> Showing the first {data.services.length.toLocaleString()}.</span>}
          </p>
          {data && <RangeNote data={data} />}
        </div>
        <div className="flex shrink-0 gap-2">
          <TimeRangePicker value={range} onChange={applyRange} allTime={false} emptyLabel={defaultRangeLabel(data)} />
          <Button variant="outline" size="sm" onClick={reload} disabled={isFetching}>
            <RefreshCw className={isFetching ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
        </div>
      </div>
      <div className="min-h-0 flex-1 overflow-auto">
        {isPending ? (
          <p className="text-sm text-muted-foreground">Loading services…</p>
        ) : error ? (
          <p role="alert" className="text-sm text-destructive">
            {queryErrorMessage(error, 'Couldn’t load services. Check that the server is running, then refresh.')}
          </p>
        ) : data.services.length === 0 ? (
          <p className="text-sm text-muted-foreground">
            No requests in this time range or the one before. Send traces over OTLP to <code className="font-mono">POST /v1/traces</code>, or
            pick another range.
          </p>
        ) : (
          <PerformanceTable
            label="Services"
            nameHeader="Service"
            rows={data.services}
            sort={sort}
            onSort={applySort}
            name={(row) =>
              row.name === null ? (
                <span className="text-muted-foreground" title="Spans without a service.name">
                  unknown
                </span>
              ) : row.name === '' ? (
                // No page of its own: an empty path segment doesn't name it.
                <span className="text-muted-foreground" title="Spans with an empty service.name">
                  (empty)
                </span>
              ) : (
                <Link
                  to="/services/$service"
                  params={{ service: row.name }}
                  search={{ range: linkRange.range, from: linkRange.from, to: linkRange.to, operation: undefined, sort: undefined }}
                  className="font-medium hover:underline"
                >
                  {row.name}
                </Link>
              )
            }
          />
        )}
      </div>
    </div>
  )
}
