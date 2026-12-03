import { useEffect, useId, useMemo, useRef, useState, type CSSProperties } from 'react'
import { useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query'
import { useNavigate, useSearch } from '@tanstack/react-router'
import { useVirtualizer } from '@tanstack/react-virtual'
import { RefreshCw } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { AggregateResults } from '@/components/aggregate-results'
import { EventDetails } from '@/components/event-details'
import { TimeRangePicker } from '@/components/time-range-picker'
import { aggregateQuery, eventsInfiniteQuery, InvalidFilterError, isAggregateQuery, type LogEvent } from '@/lib/api'
import { appendFilter } from '@/lib/property-filter'
import type { TimeRange } from '@/lib/time-range'

export function EventsPage() {
  const { filter = '', event: openId, range: preset, from, to } = useSearch({ from: '/events' })
  const range = useMemo<TimeRange>(
    () => ({ ...(preset && { range: preset }), ...(from && { from }), ...(to && { to }) }),
    [preset, from, to],
  )
  const navigate = useNavigate({ from: '/events' })
  const queryClient = useQueryClient()
  // A `select ...` runs as an aggregate query (chart/table) instead of an event search.
  const aggregate = isAggregateQuery(filter)
  const query = eventsInfiniteQuery({ filter, range })
  const { data, error, isPending, isError, isFetching, hasNextPage, isFetchingNextPage, fetchNextPage } =
    useInfiniteQuery({ ...query, enabled: !aggregate })
  const selectQuery = aggregateQuery({ query: filter, range })
  const results = useQuery({ ...selectQuery, enabled: aggregate })
  const events = useMemo(() => data?.pages.flatMap((page) => page.events) ?? [], [data])
  const activeError = aggregate ? results.error : error
  const filterError = activeError instanceof InvalidFilterError ? activeError : null
  const narrowed = Boolean(filter || preset || from || to)
  const refreshing = aggregate ? results.isFetching : isFetching && !isFetchingNextPage

  // Back to the first page: refetching in place would re-run every loaded page.
  const reload = () =>
    void queryClient.resetQueries({ queryKey: aggregate ? selectQuery.queryKey : query.queryKey, exact: true })

  const applyFilter = (next: string) => {
    if (next.trim() === filter.trim()) reload()
    else void navigate({ search: (prev) => ({ ...prev, filter: next.trim() ? next : undefined }) })
  }

  const applyRange = (next: TimeRange) =>
    void navigate({
      search: (prev) => ({ filter: prev.filter, event: prev.event, range: next.range, from: next.from, to: next.to }),
    })

  const openEvent = (id: string | undefined) => void navigate({ search: (prev) => ({ ...prev, event: id }) })

  return (
    <div className="flex h-svh flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Events</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            {aggregate
              ? 'Aggregate query results.'
              : narrowed
                ? 'Matching events, newest first.'
                : 'Structured log events, newest first.'}
            {!aggregate && data && events.length > 0 && (
              <span className="tabular-nums">
                {' '}
                {events.length.toLocaleString()} loaded{hasNextPage ? ', scroll for more.' : '.'}
              </span>
            )}
          </p>
        </div>
        <div className="flex shrink-0 gap-2">
          <TimeRangePicker value={range} onChange={applyRange} />
          <Button variant="outline" size="sm" onClick={reload} disabled={refreshing}>
            <RefreshCw className={refreshing ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
        </div>
      </div>
      {/* Keyed so the draft resets when the applied filter changes, e.g. on back/forward. */}
      <FilterForm key={filter} filter={filter} error={filterError} onApply={applyFilter} />
      <div className="flex min-h-0 flex-1 gap-4">
        <div className="flex min-h-0 min-w-0 flex-1 flex-col">
          {aggregate ? (
            results.isPending ? (
              <p className="text-sm text-muted-foreground">Running query…</p>
            ) : filterError ? null : results.isError ? (
              <p role="alert" className="text-sm text-destructive">
                Couldn’t run the query. Check that the server is running, then refresh.
              </p>
            ) : (
              <AggregateResults result={results.data} />
            )
          ) : isPending ? (
            <p className="text-sm text-muted-foreground">Loading events…</p>
          ) : filterError ? null : isError && events.length === 0 ? (
            <p role="alert" className="text-sm text-destructive">
              Couldn’t load events. Check that the server is running, then refresh.
            </p>
          ) : events.length === 0 ? (
            <p className="text-sm text-muted-foreground">
              {filter && (preset || from || to) ? (
                'No events match this filter in this time range.'
              ) : filter ? (
                'No events match this filter.'
              ) : narrowed ? (
                'No events in this time range.'
              ) : (
                <>
                  No events yet. Send some with <code className="font-mono">POST /api/ingest/json</code>.
                </>
              )}
            </p>
          ) : (
            <EventList
              events={events}
              hasNextPage={hasNextPage}
              isFetchingNextPage={isFetchingNextPage}
              nextPageFailed={isError}
              fetchNextPage={() => void fetchNextPage()}
              openId={openId}
              onOpen={openEvent}
            />
          )}
        </div>
        {!aggregate && openId && (
          <EventDetails
            key={openId}
            id={openId}
            placeholder={events.find((e) => e.id === openId)}
            onFilter={(clause) => applyFilter(appendFilter(filter, clause))}
            onClose={() => openEvent(undefined)}
          />
        )}
      </div>
    </div>
  )
}

function FilterForm({
  filter,
  error,
  onApply,
}: {
  filter: string
  error: InvalidFilterError | null
  onApply: (filter: string) => void
}) {
  const [draft, setDraft] = useState(filter)
  const errorId = useId()

  return (
    <form
      role="search"
      className="flex flex-col gap-2"
      onSubmit={(e) => {
        e.preventDefault()
        onApply(draft)
      }}
    >
      <div className="flex gap-2">
        <Input
          aria-label="Filter"
          className="font-mono"
          placeholder="@Level >= 'Warning' and 'timeout', or select count(*) group by time(5m)"
          value={draft}
          onChange={(e) => setDraft(e.target.value)}
          spellCheck={false}
          autoComplete="off"
          aria-invalid={error ? true : undefined}
          aria-describedby={error ? errorId : undefined}
        />
        <Button type="submit">Apply</Button>
      </div>
      {error && <FilterErrorMessage id={errorId} filter={filter} error={error} />}
    </form>
  )
}

/** The server's message, plus the filter with the offending part highlighted. */
function FilterErrorMessage({ id, filter, error }: { id: string; filter: string; error: InvalidFilterError }) {
  const start = Math.min(Math.max(error.position, 0), filter.length)
  const end = Math.min(start + Math.max(error.length, 0), filter.length)

  return (
    <div id={id} role="alert" className="rounded-md border border-destructive/40 bg-destructive/5 px-3 py-2 text-sm">
      <p className="text-destructive">
        {error.message} <span className="text-muted-foreground">(at character {start + 1})</span>
      </p>
      <pre aria-hidden className="mt-1 overflow-x-auto font-mono text-xs">
        {filter.slice(0, start)}
        <mark data-testid="filter-error-span" className="rounded-sm bg-destructive/20 text-destructive">
          {filter.slice(start, end) || ' '}
        </mark>
        {filter.slice(end)}
      </pre>
    </div>
  )
}

const rowHeight = 36
/** Start loading the next page this many rows before the end. */
const prefetchRows = 100
const columns = 'grid grid-cols-[13rem_7rem_minmax(0,1fr)] items-center gap-4 px-3'

/** Virtualized newest-first list; loads the next page as the end scrolls into view. */
function EventList({
  events,
  hasNextPage,
  isFetchingNextPage,
  nextPageFailed,
  fetchNextPage,
  openId,
  onOpen,
}: {
  events: LogEvent[]
  hasNextPage: boolean
  isFetchingNextPage: boolean
  nextPageFailed: boolean
  fetchNextPage: () => void
  openId: string | undefined
  onOpen: (id: string) => void
}) {
  const scrollRef = useRef<HTMLDivElement>(null)
  const footer = hasNextPage || nextPageFailed
  // The virtualizer's methods aren't memoizable; fine here, the app doesn't use the React Compiler.
  // oxlint-disable-next-line react/incompatible-library
  const virtualizer = useVirtualizer({
    count: events.length + (footer ? 1 : 0),
    getScrollElement: () => scrollRef.current,
    estimateSize: () => rowHeight,
    overscan: 20,
  })
  const items = virtualizer.getVirtualItems()
  const lastVisible = items.at(-1)?.index ?? 0

  useEffect(() => {
    if (hasNextPage && !isFetchingNextPage && !nextPageFailed && lastVisible >= events.length - prefetchRows)
      fetchNextPage()
  }, [hasNextPage, isFetchingNextPage, nextPageFailed, lastVisible, events.length, fetchNextPage])

  return (
    <div
      role="table"
      aria-label="Events"
      aria-rowcount={hasNextPage ? -1 : events.length + 1}
      className="flex min-h-0 flex-1 flex-col rounded-md border text-sm"
    >
      {/* Same gutter as the body, so columns line up whether or not a scrollbar shows. */}
      <div role="rowgroup" className="overflow-hidden border-b [scrollbar-gutter:stable]">
        <div role="row" aria-rowindex={1} className={`${columns} h-10 font-medium text-muted-foreground`}>
          <div role="columnheader">Timestamp</div>
          <div role="columnheader">Level</div>
          <div role="columnheader">Message</div>
        </div>
      </div>
      <div ref={scrollRef} role="rowgroup" className="min-h-0 flex-1 overflow-y-auto [scrollbar-gutter:stable]">
        <div className="relative w-full" style={{ height: virtualizer.getTotalSize() }}>
          {items.map((item) => {
            const style: CSSProperties = { height: item.size, transform: `translateY(${item.start}px)` }
            const event = events[item.index]
            return event ? (
              <EventRow
                key={event.id}
                event={event}
                rowIndex={item.index + 2}
                style={style}
                open={event.id === openId}
                onOpen={onOpen}
              />
            ) : (
              <div key="footer" role="row" style={style} className="absolute inset-x-0 top-0 flex items-center px-3">
                <div role="cell" className="text-muted-foreground">
                  {nextPageFailed ? (
                    <span className="text-destructive">
                      Couldn’t load more events.{' '}
                      <Button variant="link" size="sm" className="h-auto p-0" onClick={fetchNextPage}>
                        Try again
                      </Button>
                    </span>
                  ) : (
                    'Loading more…'
                  )}
                </div>
              </div>
            )
          })}
        </div>
      </div>
    </div>
  )
}

function EventRow({
  event,
  rowIndex,
  style,
  open,
  onOpen,
}: {
  event: LogEvent
  rowIndex: number
  style: CSSProperties
  open: boolean
  onOpen: (id: string) => void
}) {
  return (
    // The message is the keyboard target (a button); clicking anywhere on the row opens the event too.
    <div
      role="row"
      aria-rowindex={rowIndex}
      style={style}
      onClick={() => onOpen(event.id)}
      className={`${columns} absolute inset-x-0 top-0 cursor-pointer border-b hover:bg-muted/50 ${open ? 'bg-muted' : ''}`}
    >
      <div role="cell" className="font-mono text-xs text-muted-foreground tabular-nums">
        <time dateTime={event.timestamp} title={event.timestamp}>
          {formatTimestamp(event.timestamp)}
        </time>
      </div>
      <div role="cell">
        <LevelBadge level={event.level} />
      </div>
      {/* whitespace-pre keeps alignment padding; rows are fixed-height, so only the first line shows. */}
      <div role="cell" className="min-w-0">
        <button
          type="button"
          aria-expanded={open}
          className="w-full overflow-hidden text-left text-ellipsis whitespace-pre rounded-sm outline-ring focus-visible:outline-2"
          title={event.message}
        >
          {firstLine(event.message)}
        </button>
      </div>
    </div>
  )
}

function firstLine(message: string) {
  const end = message.search(/[\n\r\u2028\u2029]/)
  return end < 0 ? message : `${message.slice(0, end)} …`
}

function LevelBadge({ level }: { level: string }) {
  if (level === 'Error' || level === 'Fatal') return <Badge variant="destructive">{level}</Badge>
  if (level === 'Warning')
    return <Badge className="bg-amber-500/15 text-amber-700 dark:text-amber-400">{level}</Badge>
  return <Badge variant="outline">{level}</Badge>
}

const pad = (n: number, width = 2) => String(n).padStart(width, '0')

/** Local time as `YYYY-MM-DD HH:mm:ss.SSS`. */
function formatTimestamp(iso: string) {
  const d = new Date(iso)
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`
}
