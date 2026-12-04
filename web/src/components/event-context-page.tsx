import { useEffect, useMemo, useRef } from 'react'
import { keepPreviousData, useInfiniteQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate } from '@tanstack/react-router'
import { ArrowLeft, Check, RefreshCw } from 'lucide-react'
import { EventDetails } from '@/components/event-details'
import { LevelBadge } from '@/components/level-badge'
import { Button } from '@/components/ui/button'
import {
  ApiError,
  canNarrowContext,
  contextNarrowings,
  eventContextQuery,
  maxContextResourceAttributes,
  NotFoundError,
  queryErrorMessage,
  type ContextNarrowing,
  type LogEvent,
} from '@/lib/api'
import { firstLine, formatDateTime, formatTimestamp } from '@/lib/format'

const narrowingLabels: Record<ContextNarrowing, string> = {
  service: 'Same service',
  resource: 'Same resource',
  trace: 'Same trace',
}

// Narrow (the details panel open on a small screen): the time without the date, and narrower still without the level
// (still read out), so the message keeps its room.
const columns =
  'grid grid-cols-[13rem_7rem_minmax(0,1fr)] @max-xl:grid-cols-[6.5rem_6.5rem_minmax(0,1fr)] @max-sm:grid-cols-[6.5rem_minmax(0,1fr)] @max-3xs:grid-cols-[minmax(0,1fr)_minmax(0,2fr)] items-center gap-4 @max-xl:gap-2 px-3'

/**
 * The events just before and after one event, by timestamp, whatever the search filter: newest at the top, the event
 * itself highlighted. Loads more on either side, and can narrow to the event's service, resource or trace.
 */
export function EventContextPage({
  id,
  same,
  openId,
}: {
  id: string
  same: readonly ContextNarrowing[]
  openId: string | undefined
}) {
  const navigate = useNavigate({ from: '/events/$eventId/context' })
  const queryClient = useQueryClient()
  const query = eventContextQuery(id, same)
  // A new narrowing keeps the current rows on screen (placeholder, not loadable further) until its own arrive.
  const {
    data,
    isPlaceholderData,
    error,
    isPending,
    isFetching,
    isFetchNextPageError,
    isFetchPreviousPageError,
    hasNextPage,
    hasPreviousPage,
    isFetchingNextPage,
    isFetchingPreviousPage,
    fetchNextPage,
    fetchPreviousPage,
  } = useInfiniteQuery({ ...query, placeholderData: keepPreviousData })
  // One query holds both sides, so one load at a time: a second would cancel the first.
  const busy = isFetchingNextPage || isFetchingPreviousPage || isPlaceholderData
  // From scratch, picking up events stored since: a refetch in place would re-run only the first page's direction.
  const refresh = () => void queryClient.resetQueries({ queryKey: query.queryKey, exact: true })
  const target = data?.pages[0]?.event
  // Newest at the top: each page's newer side (oldest first) reversed, pages in order (farthest newer page first),
  // then each page's older side (newest first).
  const newer = useMemo(() => data?.pages.flatMap((page) => [...(page.newer?.events ?? [])].reverse()) ?? [], [data])
  const older = useMemo(() => data?.pages.flatMap((page) => page.older?.events ?? []) ?? [], [data])
  const all = useMemo(() => [...newer, ...(target ? [target] : []), ...older], [newer, target, older])

  // Bring the event into view once it loads, so it starts in the middle of its context.
  const targetRef = useRef<HTMLDivElement>(null)
  // Again once a new narrowing's rows replace the old ones.
  const loaded = Boolean(target) && !isPlaceholderData
  const narrowing = same.join(',')
  useEffect(() => {
    if (loaded) targetRef.current?.scrollIntoView?.({ block: 'center' })
  }, [loaded, id, narrowing])

  const toggle = (narrowing: ContextNarrowing) =>
    void navigate({
      search: (prev) => {
        const next = same.includes(narrowing) ? same.filter((n) => n !== narrowing) : [...same, narrowing]
        // In a fixed order, so the same narrowing is one URL (and one cached query).
        return { ...prev, same: contextNarrowings.filter((n) => next.includes(n)).join(',') || undefined }
      },
    })
  const openEvent = (eventId: string | undefined) => void navigate({ search: (prev) => ({ ...prev, event: eventId }) })
  // Closing the details puts focus back on the event's row, so keyboard users carry on from where they were.
  const lastOpen = useRef(openId)
  useEffect(() => {
    const closed = lastOpen.current
    lastOpen.current = openId
    // Its row may be gone (narrowed away): the event in the middle then.
    if (closed && !openId)
      (document.querySelector<HTMLElement>(`[data-event-id="${CSS.escape(closed)}"] button`) ?? targetRef.current?.querySelector('button'))?.focus()
  }, [openId])
  // Only during the first load: later pages say so on their own buttons.
  const firstError = !data && error
  const gone = firstError instanceof NotFoundError
  const narrowingError = firstError instanceof ApiError ? firstError.errors.same?.[0] : undefined

  return (
    <div className="flex h-svh flex-col gap-4 p-6">
      <div>
        <Link
          to="/events/$eventId"
          params={{ eventId: id }}
          className="flex w-fit items-center gap-1 text-sm text-muted-foreground hover:text-foreground"
        >
          <ArrowLeft aria-hidden className="size-4" />
          Event
        </Link>
        <h1 className="mt-3 text-xl font-semibold tracking-tight">Surrounding events</h1>
        <p className="mt-1 text-sm text-muted-foreground">
          The events just before and after this one, by timestamp, whatever the search filter. Newest at the top.
        </p>
      </div>
      <div role="group" aria-label="Narrow to" className="flex flex-wrap items-center gap-2">
        {contextNarrowings.map((narrowing) => {
          const available = target ? canNarrowContext(target, narrowing) : same.includes(narrowing)
          const pressed = same.includes(narrowing)
          return (
            <Button
              key={narrowing}
              variant={pressed ? 'secondary' : 'outline'}
              size="sm"
              aria-pressed={pressed}
              // Kept enabled when pressed, so a narrowing the event lacks (from an edited URL) can be turned off.
              disabled={!available && !pressed}
              title={available ? narrowingTitle(narrowing, target) : unavailableTitle(narrowing, target)}
              onClick={() => toggle(narrowing)}
            >
              {pressed && <Check aria-hidden />}
              {narrowingLabels[narrowing]}
            </Button>
          )
        })}
        {isFetching && !isFetchingNextPage && !isFetchingPreviousPage && data && (
          <span className="text-sm text-muted-foreground">Loading…</span>
        )}
        <Button variant="outline" size="sm" className="ml-auto" disabled={isFetching} onClick={refresh}>
          <RefreshCw className={isFetching && !isFetchingNextPage && !isFetchingPreviousPage ? 'animate-spin' : undefined} aria-hidden />
          Refresh
        </Button>
      </div>
      <div className="flex min-h-0 flex-1 gap-4">
        <div className="flex min-h-0 min-w-0 flex-1 flex-col">
          {isPending ? (
            <p className="text-sm text-muted-foreground">Loading events…</p>
          ) : gone ? (
            <p className="text-sm text-muted-foreground">This event isn’t stored or pinned. Retention may have removed it.</p>
          ) : firstError ? (
            <p role="alert" className="text-sm text-destructive">
              {narrowingError ??
                queryErrorMessage(firstError, 'Couldn’t load the surrounding events. Check that the server is running, then try again.')}
            </p>
          ) : (
            <div role="table" aria-label="Surrounding events" aria-rowcount={-1} className="@container flex min-h-0 flex-1 flex-col rounded-md border text-sm">
              <div role="rowgroup" className="overflow-hidden border-b [scrollbar-gutter:stable]">
                <div role="row" className={`${columns} h-10 font-medium text-muted-foreground`}>
                  <div role="columnheader" className="truncate">
                    Timestamp
                  </div>
                  <div role="columnheader" className="truncate @max-sm:sr-only">
                    Level
                  </div>
                  <div role="columnheader" className="truncate">
                    Message
                  </div>
                </div>
              </div>
              <div role="rowgroup" className="min-h-0 flex-1 overflow-y-auto [scrollbar-gutter:stable]">
                <LoadMore
                  label="Load newer events"
                  none={data?.pages[0] ? `No newer events up to ${formatDateTime(data.pages[0].to)}.` : 'No newer events.'}
                  hasMore={hasPreviousPage}
                  loading={isFetchingPreviousPage}
                  busy={busy}
                  failed={isFetchPreviousPageError}
                  onLoad={() => void fetchPreviousPage()}
                />
                {all.map((event) => (
                  <ContextRow
                    key={event.id}
                    ref={event.id === target?.id ? targetRef : undefined}
                    event={event}
                    target={event.id === target?.id}
                    open={event.id === openId}
                    onOpen={openEvent}
                  />
                ))}
                <LoadMore
                  label="Load older events"
                  none={data?.pages[0] ? `No older events since ${formatDateTime(data.pages[0].from)}.` : 'No older events.'}
                  hasMore={hasNextPage}
                  loading={isFetchingNextPage}
                  busy={busy}
                  failed={isFetchNextPageError}
                  onLoad={() => void fetchNextPage()}
                />
              </div>
            </div>
          )}
        </div>
        {openId && (
          <EventDetails
            key={openId}
            id={openId}
            placeholder={all.find((e) => e.id === openId)}
            onFilter={(clause) => void navigate({ to: '/events', search: { filter: clause } })}
            onClose={() => openEvent(undefined)}
          />
        )}
      </div>
    </div>
  )
}

function unavailableTitle(narrowing: ContextNarrowing, target: LogEvent | undefined) {
  const count = target ? Object.keys(target.resource).length : 0
  return narrowing === 'resource' && count > maxContextResourceAttributes
    ? `This event has more than ${maxContextResourceAttributes} resource attributes, too many to match on.`
    : `This event has no ${narrowingNoun[narrowing]}.`
}

const narrowingNoun: Record<ContextNarrowing, string> = {
  service: 'service',
  resource: 'resource attributes',
  trace: 'trace id',
}

function narrowingTitle(narrowing: ContextNarrowing, target: LogEvent | undefined) {
  if (!target) return undefined
  if (narrowing === 'service') return `Only events from ${target.service ?? ''}`
  if (narrowing === 'trace') return `Only events in trace ${target.traceId ?? ''}`
  return `Only events with the same resource attributes (${Object.entries(target.resource)
    .map(([k, v]) => `${k}=${v}`)
    .join(', ')})`
}

/** A button that loads more on one side, or a note that there's nothing more. */
function LoadMore({
  label,
  none,
  hasMore,
  loading,
  busy,
  failed,
  onLoad,
}: {
  label: string
  none: string
  hasMore: boolean
  loading: boolean
  busy: boolean
  failed: boolean
  onLoad: () => void
}) {
  // Focus stays put for keyboard users: the button is only aria-disabled while busy (a disabled one drops focus), and
  // when it gives way to the note, the note takes focus.
  const pressed = useRef(false)
  const noteRef = useRef<HTMLSpanElement>(null)
  const ended = !hasMore && !failed
  useEffect(() => {
    if (ended && pressed.current) noteRef.current?.focus()
    pressed.current = false
  }, [ended])
  return (
    <div role="row" className="flex min-h-10 items-center border-b px-3">
      <div role="cell" aria-colspan={3} className="flex items-center gap-2 text-muted-foreground">
        {!ended ? (
          <>
            <Button
              variant="outline"
              size="sm"
              aria-disabled={busy}
              className="aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
              onClick={() => {
                if (busy) return
                pressed.current = true
                onLoad()
              }}
              onBlur={() => (pressed.current = false)}
            >
              {loading ? 'Loading…' : failed ? `${label}: try again` : label}
            </Button>
            {failed && !loading && (
              <span role="alert" className="text-destructive">
                Couldn’t load more events.
              </span>
            )}
          </>
        ) : (
          <span ref={noteRef} tabIndex={-1} className="outline-none">
            {none}
          </span>
        )}
      </div>
    </div>
  )
}

function ContextRow({
  ref,
  event,
  target,
  open,
  onOpen,
}: {
  ref?: React.Ref<HTMLDivElement>
  event: LogEvent
  target: boolean
  open: boolean
  onOpen: (id: string) => void
}) {
  return (
    // The message is the keyboard target (a button); clicking anywhere on the row opens the event too.
    <div
      ref={ref}
      role="row"
      data-event-id={event.id}
      aria-current={target || undefined}
      onClick={() => onOpen(event.id)}
      className={`${columns} min-h-9 cursor-pointer border-b py-1.5 hover:bg-muted/50 ${
        target ? 'bg-amber-500/15 shadow-[inset_3px_0_0_var(--color-amber-500)] hover:bg-amber-500/20' : open ? 'bg-muted' : ''
      }`}
    >
      <div role="cell" className="truncate font-mono text-xs text-muted-foreground tabular-nums">
        <time dateTime={event.timestamp} title={event.timestamp}>
          <span className="@max-xl:hidden">{formatTimestamp(event.timestamp).slice(0, 11)}</span>
          {formatTimestamp(event.timestamp).slice(11)}
        </time>
      </div>
      <div role="cell" className="@max-sm:sr-only">
        <LevelBadge level={event.level} />
      </div>
      <div role="cell" className="flex min-w-0 items-center gap-2">
        <button
          type="button"
          aria-expanded={open}
          className="min-w-0 flex-1 overflow-hidden text-left text-ellipsis whitespace-pre rounded-sm outline-ring focus-visible:outline-2"
          title={event.message}
        >
          {/* A bodyless event (OTLP) has no message: say so, so the button has a name. */}
          {event.message.trim() ? firstLine(event.message) : <span className="text-muted-foreground italic">(no message)</span>}
        </button>
        {/* Narrow, the left bar marks the row and the label is for screen readers only. */}
        {target && (
          <span className="shrink-0 text-xs font-medium text-amber-700 @max-xl:sr-only dark:text-amber-400">This event</span>
        )}
      </div>
    </div>
  )
}
