import { useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type CSSProperties } from 'react'
import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate, useSearch } from '@tanstack/react-router'
import { useVirtualizer } from '@tanstack/react-virtual'
import { Mail, Pause, Play, Radio, RefreshCw } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { AggregateResults } from '@/components/aggregate-results'
import { drillFor } from '@/components/drilldown'
import { AskButton, AskPanel, ExplainQueryError } from '@/components/assistant'
import { PatternsView } from '@/components/patterns-view'
import { EventDetails } from '@/components/event-details'
import { ExportMenu } from '@/components/export-menu'
import { EventHistogram, type CompareSelection, type HistogramPick } from '@/components/event-histogram'
import { LevelBadge } from '@/components/level-badge'
import { QueryEditor } from '@/components/query-editor'
import { RateChangePanel } from '@/components/rate-change-panel'
import { SaveQueryButton } from '@/components/save-query-button'
import { SignalsSidebar } from '@/components/signals-sidebar'
import { TimeRangePicker } from '@/components/time-range-picker'
import {
  aggregateQuery,
  authStateQuery,
  eventsInfiniteQuery,
  ExportError,
  exportEvents,
  hasWordSearch,
  InvalidFilterError,
  isAggregateQuery,
  patternsQuery,
  queryErrorMessage,
  signalsQuery,
  type EventExportFormat,
  type EventPattern,
  type LogEvent,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { saveFile, type ExportOption } from '@/lib/export'
import { maxQueryLength } from '@/lib/drilldown'
import { liveRowCap, mergeNewestFirst, useLiveEvents, type LiveStatus } from '@/lib/live-tail'
import { firstLine, formatTimestamp } from '@/lib/format'
import { appendFilter, hasClause, propertyFilter } from '@/lib/property-filter'
import { eventHistoryKinds, traceHistoryKinds, useQueryHistory, useRecordQuery } from '@/lib/query-history'
import type { BaselineOption } from '@/lib/rate-change'
import { formatSignalIds, selectSignals, signalIds, toggleSignalId } from '@/lib/signals'
import { resolveTimeRange, type TimeRange } from '@/lib/time-range'
import { useMounted } from '@/lib/use-mounted'

const eventExportOptions: ExportOption<EventExportFormat>[] = [
  { format: 'csv', label: 'CSV' },
  { format: 'json', label: 'JSON' },
  { format: 'clef', label: 'CLEF (newline-delimited JSON)' },
]

export function EventsPage() {
  const { filter = '', signals: signalsParam, event: openId, view, range: preset, from, to, signalsInFilter, order } = useSearch({ from: '/events/' })
  const range = useMemo<TimeRange>(
    () => ({ ...(preset && { range: preset }), ...(from && { from }), ...(to && { to }) }),
    [preset, from, to],
  )
  const navigate = useNavigate({ from: '/events/' })
  const queryClient = useQueryClient()
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  // Selected signals (shared saved filters) narrow the filter on the server (OR within a group, AND across groups), for
  // searches, aggregates and live.
  const [liveWanted, setLiveWanted] = useState(false)
  // While live, re-read the shared signals now and then, so someone else's edit restarts the stream.
  const signalList = useQuery({ ...signalsQuery, refetchInterval: liveWanted ? 30_000 : false })
  const selectedIds = useMemo(() => signalIds(signalsParam), [signalsParam])
  // A list that lacks a selected id may just be old (a link to a new signal): trust it only once refetched for these ids.
  const unknownIds = Boolean(signalList.data) && selectedIds.some((id) => !signalList.data?.some((s) => s.id === id))
  // A failed refetch keeps the ids as they are (the server skips unknown ones).
  const [checked, setChecked] = useState<{ ids: string | undefined; ok: boolean }>()
  const mounted = useMounted()
  const checkedNow = checked !== undefined && checked.ids === signalsParam
  const { refetch: refetchSignals } = signalList
  useEffect(() => {
    if (unknownIds && !checkedNow)
      void refetchSignals().then((result) => {
        if (mounted()) setChecked({ ids: signalsParam, ok: !result.isError })
      })
  }, [unknownIds, checkedNow, signalsParam, refetchSignals, mounted])
  const trustedList = unknownIds && !(checkedNow && checked.ok) ? undefined : signalList.data
  const signals = useMemo(() => selectSignals(selectedIds, trustedList), [selectedIds, trustedList])
  // Wait for the list so the first search already knows which ids still exist.
  const signalsReady = selectedIds.length === 0 || (!signalList.isPending && (!unknownIds || checkedNow))
  // A `select ...` or piped query runs as an aggregate query (chart/table) instead of an event search.
  const aggregate = isAggregateQuery(filter)
  // The log patterns of the matching events instead of the events (not for an aggregate query).
  const patterns = view === 'patterns' && !aggregate
  // Best matches first, for a filter with a word search (`search '...'`): one ranked page instead of newest first.
  const wordSearch = !aggregate && !patterns && hasWordSearch(filter)
  const relevance = wordSearch && order === 'relevance'
  const query = eventsInfiniteQuery({ filter, range, signals, relevance })
  const { data, error, isPending, isError, isFetching, hasNextPage, isFetchingNextPage, fetchNextPage } =
    useInfiniteQuery({ ...query, enabled: !aggregate && !patterns && signalsReady })
  const selectQuery = aggregateQuery({ query: filter, range, signals })
  const results = useQuery({ ...selectQuery, enabled: aggregate && signalsReady })
  const patternQuery = patternsQuery({ filter, range, signals })
  const patternResults = useQuery({ ...patternQuery, enabled: patterns && signalsReady })
  const history = useMemo(() => data?.pages.flatMap((page) => page.events) ?? [], [data])
  const activeError = aggregate ? results.error : patterns ? patternResults.error : error
  const filterError = activeError instanceof InvalidFilterError ? activeError : null
  // Live mode streams new events matching the filter on top of the history, so it needs a valid filter and a range
  // that runs to now. Changing the filter starts a new stream.
  const liveBlocked = aggregate ? 'aggregate' : patterns ? 'patterns' : relevance ? 'relevance' : filterError ? 'invalid' : to ? 'range' : null
  const liveFilter = filter.trim()
  const [paused, setPaused] = useState(false)
  const live = liveWanted && !liveBlocked && signalsReady
  // Start a stream only for a filter the history search accepted, so an invalid one turns live mode off (above)
  // instead of failing the stream first. Kept across the reload below; any other search error doesn't hold it back.
  const streamKey = `${liveFilter}\n${signals.key}`
  // Checked afresh on every change (even back to an earlier filter), so the search's round trip always separates the
  // old stream's end from the new one's start.
  const [check, setCheck] = useState({ key: streamKey, ok: false })
  if (check.key !== streamKey) setCheck({ key: streamKey, ok: false })
  else if (!check.ok && (data || (isError && !filterError))) setCheck({ key: streamKey, ok: true })
  const filterChecked = check.key === streamKey && check.ok
  const feed = useLiveEvents(
    live,
    liveFilter,
    paused,
    () =>
      // Subscribed: reload history now so nothing stored before the stream started is missed.
      void queryClient.resetQueries({ queryKey: query.queryKey, exact: true }),
    signals,
    filterChecked,
  )
  const events = useMemo(() => (live ? mergeNewestFirst(feed.rows, history) : history), [live, feed.rows, history])
  const filtered = Boolean(filter) || signals.ids.length > 0
  const narrowed = Boolean(filtered || preset || from || to)
  const refreshing = aggregate ? results.isFetching : patterns ? patternResults.isFetching : isFetching && !isFetchingNextPage

  // Back to the first page: refetching in place would re-run every loaded page.
  const reload = () => {
    void queryClient.invalidateQueries({ queryKey: signalsQuery.queryKey })
    if (patterns) {
      void queryClient.resetQueries({ queryKey: patternQuery.queryKey, exact: true })
      return
    }
    void queryClient.resetQueries({ queryKey: aggregate ? selectQuery.queryKey : query.queryKey, exact: true })
    if (!aggregate) {
      void queryClient.resetQueries({ queryKey: ['histogram'] })
      void queryClient.resetQueries({ queryKey: ['rate-change'] })
    }
  }

  // Rate change: while comparing, a drag on the histogram picks the spike to compare with a baseline.
  const [comparing, setComparing] = useState(false)
  const [comparison, setComparison] = useState<CompareSelection | null>(null)
  const [baseline, setBaseline] = useState<BaselineOption>('previous')

  const recordQuery = useRecordQuery()
  const applyFilter = (next: string) => {
    if (next.trim() === filter.trim()) reload()
    else void navigate({ search: (prev) => ({ ...prev, filter: next.trim() ? next : undefined, signalsInFilter: undefined }) })
  }

  const applyRange = (next: TimeRange) => {
    // A spike picked in the old range may be outside the new one.
    setComparison(null)
    void navigate({
      search: (prev) => ({
        filter: prev.filter,
        signals: prev.signals,
        event: prev.event,
        view: prev.view,
        signalsInFilter: prev.signalsInFilter,
        range: next.range,
        from: next.from,
        to: next.to,
      }),
    })
  }

  // A histogram bar: its bucket, and the level clicked, if one was (a filter that already narrows to it keeps it once),
  // with the filter the bar counted (the list's, or as it ran when it reads now(); then with the signals written in when
  // one of them does). Past the longest query the server takes, as a chart point's drilldown does: the bucket without
  // the level, or, when the filter alone is too long, nothing.
  const pickBar = ({ from: start, to: end, level, filter: counted, signalsInWhere }: HistogramPick) => {
    const clause = level === undefined ? null : propertyFilter({ builtIn: 'Level' }, level, 'include')
    const withLevel = !clause || hasClause(counted, clause) ? counted.trim() : appendFilter(counted, clause)
    const narrowed = withLevel.length <= maxQueryLength ? withLevel : counted.trim()
    if (narrowed.length > maxQueryLength) return
    void navigate({
      search: (prev) => ({
        filter: narrowed || undefined,
        signals: signalsInWhere ? undefined : prev.signals,
        event: undefined,
        view: prev.view,
        signalsInFilter: signalsInWhere ? true : prev.signalsInFilter,
        range: undefined,
        from: start,
        to: end,
      }),
    })
  }
  // An aggregate result's groups open their events here, over the bounds it ran over, with the same signals.
  const drill = useMemo(() => (results.data ? drillFor(results.data, signalsParam) : undefined), [results.data, signalsParam])

  // Signals picked now are the ones selected: the note on signals written into the filter no longer applies.
  const toggleSignal = (id: number) =>
    void navigate({
      search: (prev) => ({ ...prev, signals: formatSignalIds(toggleSignalId(signalIds(prev.signals), id)), signalsInFilter: undefined }),
    })

  // Drop ids with no signal (deleted, maybe by someone else) from the URL once the list says so.
  const knownIds = trustedList ? formatSignalIds(signals.ids) : signalsParam
  useEffect(() => {
    if (knownIds !== signalsParam) void navigate({ search: (prev) => ({ ...prev, signals: knownIds }), replace: true })
  }, [knownIds, signalsParam, navigate])

  const openEvent = (id: string | undefined) => void navigate({ search: (prev) => ({ ...prev, event: id }) })

  const showOrder = (next: 'time' | 'relevance') => {
    if (next === 'relevance') setLiveWanted(false)
    void navigate({ search: (prev) => ({ ...prev, order: next === 'relevance' ? 'relevance' : undefined }) })
  }

  const showView = (next: 'events' | 'patterns') =>
    void navigate({ search: (prev) => ({ ...prev, view: next === 'patterns' ? 'patterns' : undefined, event: undefined }) })

  // A pattern's events: narrowed to them here, left out, or listed (a filter that already narrows to the clause keeps it once).
  const narrowTo = (clause: string, next: 'events' | 'patterns') => {
    const narrowed = hasClause(filter, clause) ? filter.trim() : appendFilter(filter, clause)
    void navigate({ search: (prev) => ({ ...prev, filter: narrowed, view: next === 'patterns' ? 'patterns' : undefined, event: undefined }) })
  }
  const patternActions = {
    onFilter: (p: EventPattern) => narrowTo(p.filter, 'patterns'),
    onExclude: (p: EventPattern) => narrowTo(`not (${p.filter})`, 'patterns'),
    onViewEvents: (p: EventPattern) => narrowTo(p.filter, 'events'),
  }

  // The bounds the list was searched with, so the file has the list's events; live, the range up to now.
  // A mutation, so a lost session sends the user to sign in like any other request.
  const exportList = useMutation({
    mutationFn: async (format: EventExportFormat) => {
      const bounds = live || !data ? resolveTimeRange(range) : { from: data.pages[0].from, to: data.pages[0].to }
      const { blob, fileName } = await exportEvents({ format, filter, signals: signals.ids, ...bounds })
      saveFile(blob, fileName)
    },
  })

  return (
    <div className="flex h-svh flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Events</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            {aggregate
              ? 'Aggregate query results.'
              : patterns
                ? `Log patterns of the ${narrowed ? 'matching ' : ''}events, the most events first.`
                : relevance
                  ? 'Matching events, best matches of the word search first.'
                  : narrowed
                    ? 'Matching events, newest first.'
                    : 'Structured log events, newest first.'}
            {!aggregate && !patterns && !live && data && events.length > 0 && (
              <span className="tabular-nums">
                {' '}
                {events.length.toLocaleString()} loaded{hasNextPage ? ', scroll for more.' : '.'}
                {relevance && data.pages[0].truncated && (
                  <>
                    {' '}Ranked among the newest {(data.pages[0].ranked ?? 0).toLocaleString()} matches; narrow the time range to reach older ones.
                  </>
                )}
              </span>
            )}
          </p>
          {live && (
            <LiveStatusLine
              status={feed.status}
              reason={feed.reason}
              filtered={Boolean(liveFilter) || signals.ids.length > 0}
              paused={paused}
              waiting={feed.waiting}
              behind={feed.behind}
              dropped={feed.dropped}
            />
          )}
        </div>
        <div className="flex shrink-0 gap-2">
          {!aggregate && (
            <div role="group" aria-label="View" className="flex">
              <Button
                variant={patterns ? 'outline' : 'secondary'}
                size="sm"
                className="rounded-r-none"
                aria-pressed={!patterns}
                onClick={() => showView('events')}
              >
                Events
              </Button>
              <Button
                variant={patterns ? 'secondary' : 'outline'}
                size="sm"
                className="-ml-px rounded-l-none"
                aria-pressed={patterns}
                title="Group the matching events by message template, or by message with what varies masked"
                onClick={() => {
                  setLiveWanted(false)
                  showView('patterns')
                }}
              >
                Patterns
              </Button>
            </div>
          )}
          {wordSearch && (
            <div role="group" aria-label="Order" className="flex">
              <Button
                variant={relevance ? 'outline' : 'secondary'}
                size="sm"
                className="rounded-r-none"
                aria-pressed={!relevance}
                onClick={() => showOrder('time')}
              >
                Newest
              </Button>
              <Button
                variant={relevance ? 'secondary' : 'outline'}
                size="sm"
                className="-ml-px rounded-l-none"
                aria-pressed={relevance}
                title="Rank the matching events by how well they match the word search: more occurrences, in shorter text, first"
                onClick={() => showOrder('relevance')}
              >
                Relevance
              </Button>
            </div>
          )}
          <TimeRangePicker value={range} onChange={applyRange} />
          {!aggregate && !patterns && (
            <Button
              variant={live ? 'secondary' : 'outline'}
              size="sm"
              aria-pressed={live}
              disabled={Boolean(liveBlocked)}
              title={
                liveBlocked === 'invalid'
                  ? 'Fix the filter to use live mode.'
                  : liveBlocked === 'relevance'
                    ? 'Live mode shows the newest events: order by Newest to use it.'
                    : liveBlocked === 'range'
                      ? 'Live mode needs a time range that runs to now.'
                      : liveFilter
                        ? 'Show new matching events as they arrive'
                        : 'Show new events as they arrive'
              }
              onClick={() => {
                setLiveWanted(!live)
                setPaused(false)
                // Back to paged history.
                if (live) reload()
              }}
            >
              <Radio className={live && !paused ? 'text-emerald-500' : undefined} aria-hidden />
              Live
            </Button>
          )}
          {live && (
            <Button
              variant="outline"
              size="sm"
              onClick={() => {
                if (paused) feed.resume()
                setPaused(!paused)
              }}
            >
              {paused ? <Play aria-hidden /> : <Pause aria-hidden />}
              {paused ? 'Resume' : 'Pause'}
            </Button>
          )}
          <SaveQueryButton key={`${filter}\n${signals.ids.join(',')}`} query={filter} kind={aggregate ? 'aggregates' : 'events'} signalIds={signals.ids} />
          {canEdit && (
            <Button variant="outline" size="sm" asChild>
              {/* A report of this search or query, with its signals (a range it was viewed with, too). */}
              <Link
                to="/reports"
                search={{
                  new: 'query',
                  dashboardId: undefined,
                  vars: undefined,
                  query: filter || undefined,
                  signals: formatSignalIds(signals.ids),
                  range: preset,
                }}
              >
                <Mail aria-hidden />
                Schedule
              </Link>
            </Button>
          )}
          <Button variant="outline" size="sm" onClick={reload} disabled={refreshing || live}>
            <RefreshCw className={refreshing ? 'animate-spin' : undefined} aria-hidden />
            Refresh
          </Button>
          {!aggregate && !patterns && (
            <ExportMenu
              // A new search clears an earlier export's error.
              key={`${filter}\n${signals.key}\n${preset ?? ''}\n${from ?? ''}\n${to ?? ''}`}
              options={eventExportOptions}
              onExport={exportList.mutateAsync}
              note="Matching events, newest first, up to the server’s row limit."
              disabled={Boolean(filterError) || events.length === 0}
              errorMessage={(e) => (e instanceof InvalidFilterError || e instanceof ExportError ? e.message : queryErrorMessage(e, 'Couldn’t export. Check that the server is running, then try again.'))}
            />
          )}
        </div>
      </div>
      {signalsInFilter && filter && (
        <p className="-mt-2 text-xs text-muted-foreground">
          The signals this group was counted with use now(), so they are written into the filter as they ran, not selected.
        </p>
      )}
      {/* Keyed so the draft resets when the applied filter changes, e.g. on back/forward. */}
      <FilterForm
        key={filter}
        filter={filter}
        error={filterError}
        // Only queries run from the query box are recalled, not ones built by include/exclude clicks.
        onApply={(next) => {
          recordQuery(isAggregateQuery(next) ? 'aggregates' : 'events', next)
          applyFilter(next)
        }}
      />
      {/* Over the bounds the list's first page used; live mode adds rows past them, so it hides. */}
      {!aggregate && !patterns && !live && data && data.pages[0].events.length > 0 && (
        <EventHistogram
          filter={filter}
          signals={signals}
          from={data.pages[0].from}
          to={data.pages[0].to}
          onZoom={applyRange}
          onPick={pickBar}
          comparing={comparing}
          spike={comparison?.spike ?? null}
          onComparingChange={(on) => {
            setComparing(on)
            if (!on) setComparison(null)
          }}
          onCompare={setComparison}
        />
      )}
      {!aggregate && !patterns && !live && comparing && comparison && (
        <RateChangePanel
          filter={filter}
          signals={signals}
          spike={comparison.spike}
          shown={comparison.shown}
          baseline={baseline}
          onSpikeChange={(spike) => setComparison({ spike, shown: comparison.shown })}
          onBaselineChange={setBaseline}
          onFilter={(clause) => applyFilter(appendFilter(filter, clause))}
          onClose={() => {
            setComparing(false)
            setComparison(null)
          }}
        />
      )}
      <div className="flex min-h-0 flex-1 gap-4">
        <SignalsSidebar
          // Room for the list beside the details panel on narrower screens.
          className={!aggregate && !patterns && openId ? 'max-2xl:hidden' : undefined}
          selected={selectedIds}
          onToggle={toggleSignal}
          currentFilter={aggregate ? '' : filter}
        />
        <div className="flex min-h-0 min-w-0 flex-1 flex-col">
          {aggregate ? (
            results.isPending ? (
              <p className="text-sm text-muted-foreground">Running query…</p>
            ) : filterError ? null : results.isError ? (
              <p role="alert" className="text-sm text-destructive">
                {queryErrorMessage(results.error, 'Couldn’t run the query. Check that the server is running, then refresh.')}
              </p>
            ) : (
              <AggregateResults result={results.data} drill={drill} />
            )
          ) : patterns ? (
            patternResults.isPending ? (
              <p className="text-sm text-muted-foreground">Finding patterns…</p>
            ) : filterError ? null : patternResults.isError ? (
              <p role="alert" className="text-sm text-destructive">
                {queryErrorMessage(patternResults.error, 'Couldn’t load patterns. Check that the server is running, then refresh.')}
              </p>
            ) : (
              <PatternsView data={patternResults.data} filtered={filtered} ranged={Boolean(preset || from || to)} {...patternActions} />
            )
          ) : isPending ? (
            <p className="text-sm text-muted-foreground">Loading events…</p>
          ) : filterError ? null : isError && events.length === 0 ? (
            <p role="alert" className="text-sm text-destructive">
              {queryErrorMessage(error, 'Couldn’t load events. Check that the server is running, then refresh.')}
            </p>
          ) : events.length === 0 ? (
            <p className="text-sm text-muted-foreground">
              {filtered ? (
                `No events match ${filter ? 'this filter' : 'the selected signals'}${filter && signals.ids.length > 0 ? ' and the selected signals' : ''}${preset || from || to ? ' in this time range' : ''}.`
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
              hasNextPage={hasNextPage && !live}
              isFetchingNextPage={isFetchingNextPage}
              nextPageError={!live ? error : null}
              fetchNextPage={() => void fetchNextPage()}
              openId={openId}
              onOpen={openEvent}
            />
          )}
        </div>
        {!aggregate && !patterns && openId && (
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

function LiveStatusLine({
  status,
  reason,
  filtered,
  paused,
  waiting,
  behind,
  dropped,
}: {
  status: LiveStatus
  reason?: string
  filtered: boolean
  paused: boolean
  waiting: number
  behind: boolean
  dropped: number
}) {
  const text =
    status === 'error'
      ? reason
        ? `Live updates stopped: ${reason}`
        : 'Live updates stopped. Check that the server is running, then turn live mode off and on.'
      : status === 'reconnecting'
        ? 'Connection lost, reconnecting…'
        : status === 'connecting'
          ? 'Connecting…'
          : paused && behind
            ? 'Paused. New events load when you resume.'
            : paused
              ? `Paused. ${waiting ? `${waiting.toLocaleString()} new ${waiting === 1 ? 'event' : 'events'} waiting.` : 'No new events yet.'}`
              : `Live: new ${filtered ? 'matching ' : ''}events appear at the top (the newest ${liveRowCap.toLocaleString()} are kept).`
  return (
    <p className={`mt-1 text-sm ${status === 'error' ? 'text-destructive' : 'text-muted-foreground'}`}>
      <span className="tabular-nums">{text}</span>
      {dropped > 0 && (
        <span className="tabular-nums text-amber-700 dark:text-amber-400">
          {' '}
          {/* The server counts skipped events before filtering, so with a filter only some of them matched. */}
          {filtered && 'Up to '}
          {dropped.toLocaleString()} {filtered && 'matching '}
          {dropped === 1 ? 'event was' : 'events were'} skipped because they arrived faster than this page could
          receive them.
        </span>
      )}
    </p>
  )
}

/** TQL filter box + Apply; the server's error shows below and is underlined in the editor. */
export function FilterForm({
  filter,
  error,
  onApply,
  placeholder = "@Level >= 'Warning' and 'timeout', or select count(*) group by time(5m)",
  target,
}: {
  filter: string
  error: InvalidFilterError | null
  onApply: (filter: string) => void
  placeholder?: string
  target?: 'events' | 'spans'
}) {
  const [draft, setDraft] = useState(filter)
  // What the editor starts with; a query taken from the assistant remounts it (`n`) with that text.
  const [seed, setSeed] = useState({ text: filter, n: 0 })
  const [asking, setAsking] = useState(false)
  const errorId = useId()
  const askId = useId()
  const formRef = useRef<HTMLFormElement>(null)
  const history = useQueryHistory(target === 'spans' ? traceHistoryKinds : eventHistoryKinds)
  // The error is about the applied filter: hidden once a query from the assistant replaces it in the box, until the
  // next Apply (which may apply the same filter again) or a new error.
  const [hiddenError, setHiddenError] = useState<InvalidFilterError | null>(null)
  const shownError = error !== hiddenError ? error : null
  const apply = (query: string) => {
    setHiddenError(null)
    onApply(query)
  }

  useEffect(() => {
    if (seed.n > 0) formRef.current?.querySelector<HTMLElement>('.cm-content')?.focus()
  }, [seed.n])

  return (
    <form
      ref={formRef}
      role="search"
      className="flex flex-col gap-2"
      onSubmit={(e) => {
        e.preventDefault()
        apply(draft)
      }}
    >
      <div className="flex gap-2">
        <QueryEditor
          key={seed.n}
          label="Filter"
          placeholder={placeholder}
          target={target}
          value={seed.text}
          onChange={setDraft}
          onSubmit={apply}
          error={shownError}
          describedBy={shownError ? errorId : undefined}
          history={history}
        />
        <AskButton open={asking} controls={askId} onToggle={() => setAsking((open) => !open)} />
        <Button type="submit">Apply</Button>
      </div>
      {shownError && (
        <>
          <FilterErrorMessage id={errorId} filter={filter} error={shownError} />
          <ExplainQueryError query={filter} target={target ?? 'events'} />
        </>
      )}
      {asking && (
        <AskPanel
          id={askId}
          target={target ?? 'events'}
          current={draft}
          onClose={() => setAsking(false)}
          onUse={(query) => {
            setAsking(false)
            setHiddenError(error)
            setDraft(query)
            setSeed((s) => ({ text: query, n: s.n + 1 }))
          }}
        />
      )}
      {history.clearFailed && (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t clear your recent queries. Try again.
        </p>
      )}
    </form>
  )
}

/** The server's message; the editor underlines the offending part. */
function FilterErrorMessage({ id, filter, error }: { id: string; filter: string; error: InvalidFilterError }) {
  const start = Math.min(Math.max(error.position, 0), filter.length)
  return (
    <p id={id} role="alert" className="text-sm text-destructive">
      {error.message} <span className="text-muted-foreground">(at character {start + 1})</span>
    </p>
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
  nextPageError,
  fetchNextPage,
  openId,
  onOpen,
}: {
  events: LogEvent[]
  hasNextPage: boolean
  isFetchingNextPage: boolean
  nextPageError: Error | null
  fetchNextPage: () => void
  openId: string | undefined
  onOpen: (id: string) => void
}) {
  const scrollRef = useRef<HTMLDivElement>(null)
  const nextPageFailed = nextPageError !== null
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

  // Rows added on top (live mode) push the rest down; unless already at the top, scroll by as much so the rows in
  // view stay put.
  const topId = useRef<string | undefined>(undefined)
  useLayoutEffect(() => {
    const previous = topId.current
    topId.current = events[0]?.id
    const scroller = scrollRef.current
    if (!scroller || !previous || scroller.scrollTop <= 0) return
    const added = events.findIndex((e) => e.id === previous)
    if (added > 0) scroller.scrollTop += added * rowHeight
  }, [events])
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
                <div role="cell" className="min-w-0 text-muted-foreground">
                  {nextPageFailed ? (
                    // One line (the row is fixed height): the message truncates, the retry stays visible.
                    <span className="flex items-center gap-1 text-destructive">
                      <span className="truncate" title={queryErrorMessage(nextPageError, 'Couldn’t load more events.')}>
                        {queryErrorMessage(nextPageError, 'Couldn’t load more events.')}
                      </span>
                      <Button variant="link" size="sm" className="h-auto shrink-0 p-0" onClick={fetchNextPage}>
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
