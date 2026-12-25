import { useMemo, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link, useNavigate, useSearch } from '@tanstack/react-router'
import { ArrowLeft, ListTree, ScrollText } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Sparkline, StatusActions, StatusBadge } from '@/components/error-group-parts'
import { TimeRangePicker } from '@/components/time-range-picker'
import {
  authStateQuery,
  defaultErrorRange,
  errorGroupFilter,
  errorGroupQuery,
  isErrorFingerprint,
  NotFoundError,
  queryErrorMessage,
  type ErrorGroup,
  type Span,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { formatCount, formatDateTime, timeAgo as ago } from '@/lib/format'
import { propertyFilter } from '@/lib/property-filter'
import { describeTimeRange, type TimeRange } from '@/lib/time-range'

/** One error group: what it is, its trend over the range, the latest occurrence, and links to all of them. */
export function ErrorGroupPage({ fingerprint }: { fingerprint: string }) {
  const search = useSearch({ from: '/errors/$fingerprint' })
  const range = useMemo<TimeRange>(
    () =>
      search.range || search.from || search.to
        ? { ...(search.range && { range: search.range }), ...(search.from && { from: search.from }), ...(search.to && { to: search.to }) }
        : { range: defaultErrorRange },
    [search.range, search.from, search.to],
  )
  const navigate = useNavigate({ from: '/errors/$fingerprint' })
  const valid = isErrorFingerprint(fingerprint)
  const { data, error, isPending } = useQuery({ ...errorGroupQuery(fingerprint, range), enabled: valid })
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')

  const back = (
    <Link to="/errors" search={range} className="flex w-fit items-center gap-1 text-sm text-muted-foreground hover:text-foreground">
      <ArrowLeft className="size-4" aria-hidden />
      Errors
    </Link>
  )

  if (!valid || error instanceof NotFoundError) {
    return (
      <div className="flex flex-col gap-4 p-6">
        {back}
        {valid && auth?.user?.access?.filtersRows ? (
          // A row filter: the server knows of a group only by an occurrence the user may read in the range.
          <>
            <p role="alert" className="text-sm text-muted-foreground">
              No occurrence of error group {fingerprint} that you can read in this range ({describeTimeRange(range)}). Try a wider one.
            </p>
            <TimeRangePicker
              value={range}
              onChange={(next) => void navigate({ search: { range: next.range, from: next.from, to: next.to } })}
            />
          </>
        ) : (
          <p role="alert" className="text-sm text-muted-foreground">
            No error group {fingerprint}. It may never have occurred, or the metadata was restored from before it did.
          </p>
        )}
      </div>
    )
  }

  if (isPending || error) {
    return (
      <div className="flex flex-col gap-4 p-6">
        {back}
        {error ? (
          <p role="alert" className="text-sm text-destructive">
            {queryErrorMessage(error, 'Couldn’t load the error group. Check that the server is running, then reload.')}
          </p>
        ) : (
          <p className="text-sm text-muted-foreground">Loading error group…</p>
        )}
      </div>
    )
  }

  const { group, sampleEvent, sampleSpan } = data
  const filter = errorGroupFilter(group.fingerprint)
  return (
    <div className="flex flex-col gap-6 p-6">
      {back}
      <div className="flex items-start justify-between gap-4">
        <div className="min-w-0">
          <div className="flex items-center gap-2">
            <StatusBadge group={group} />
            {group.source === 'span' && <Badge variant="outline">span error</Badge>}
            <code className="font-mono text-xs text-muted-foreground">{group.fingerprint}</code>
          </div>
          <h1 className="mt-2 text-xl font-semibold tracking-tight break-words">{group.title}</h1>
          {group.culprit && <p className="mt-1 font-mono text-sm text-muted-foreground">{group.culprit}</p>}
          <StatusLine group={group} />
        </div>
        <div className="flex shrink-0 flex-col items-end gap-2">
          <TimeRangePicker value={range} onChange={(next) => void navigate({ search: { range: next.range, from: next.from, to: next.to } })} />
          {canEdit && <StatusActions group={group} />}
        </div>
      </div>

      <dl className="grid grid-cols-2 gap-4 text-sm sm:grid-cols-4">
        <Stat label={`Occurrences (${describeTimeRange(range).toLowerCase()})`}>
          {formatCount(group.count)}
          {group.events > 0 && group.spans > 0 && (
            <span className="ml-1 text-xs text-muted-foreground">
              ({formatCount(group.events)} events, {formatCount(group.spans)} spans)
            </span>
          )}
        </Stat>
        <Stat label="First seen">
          <span title={formatDateTime(group.firstSeen)}>{ago(group.firstSeen)}</span>
        </Stat>
        <Stat label="Last seen">
          {group.lastSeen ? <span title={formatDateTime(group.lastSeen)}>{ago(group.lastSeen)}</span> : 'Not in this range'}
        </Stat>
        <Stat label="Services">{group.services.length > 0 ? group.services.join(', ') : 'unknown'}</Stat>
      </dl>

      <section aria-label="Trend">
        <Sparkline
          trend={group.trend}
          label={`${formatCount(group.count)} occurrences, ${data.bucketSeconds} seconds a bar`}
          className="h-20 w-full text-destructive"
        />
        <div className="flex justify-between text-xs text-muted-foreground tabular-nums">
          <span>{formatDateTime(data.from)}</span>
          <span>{formatDateTime(data.to)}</span>
        </div>
      </section>

      <div className="flex flex-wrap gap-2">
        {group.events > 0 && (
          <Button asChild variant="outline" size="sm">
            <Link to="/events" search={{ filter, ...range }}>
              <ScrollText aria-hidden />
              All events in this group
            </Link>
          </Button>
        )}
        {group.spans > 0 && (
          <Button asChild variant="outline" size="sm">
            <Link to="/traces" search={{ filter, ...range }}>
              <ListTree aria-hidden />
              Traces with this error
            </Link>
          </Button>
        )}
      </div>

      {sampleEvent && (
        <section aria-labelledby="sample-event" className="flex flex-col gap-2">
          <div className="flex items-center justify-between gap-2">
            <h2 id="sample-event" className="text-sm font-semibold">
              Latest event
            </h2>
            <div className="flex gap-3 text-sm">
              <Link to="/events/$eventId" params={{ eventId: sampleEvent.id }} className="hover:underline">
                Open event
              </Link>
              {sampleEvent.traceId && (
                <Link to="/traces/$traceId" params={{ traceId: sampleEvent.traceId }} className="hover:underline">
                  Open trace
                </Link>
              )}
            </div>
          </div>
          <p className="text-sm">
            <span className="text-muted-foreground">{formatDateTime(sampleEvent.timestamp)}</span> {sampleEvent.message}
          </p>
          {sampleEvent.exception && (
            <pre className="overflow-x-auto rounded-md bg-muted/50 p-3 font-mono text-xs whitespace-pre text-destructive">
              {sampleEvent.exception}
            </pre>
          )}
        </section>
      )}

      {sampleSpan && <SampleSpan span={sampleSpan} />}
      {!sampleEvent && !sampleSpan && (
        <p className="text-sm text-muted-foreground">No occurrence in this time range to show; widen the range.</p>
      )}
    </div>
  )
}

function SampleSpan({ span }: { span: Span }) {
  const exception = span.events.find((e) => e.name === 'exception')
  const stack = exception?.attributes['exception.stacktrace']
  return (
    <section aria-labelledby="sample-span" className="flex flex-col gap-2">
      <div className="flex items-center justify-between gap-2">
        <h2 id="sample-span" className="text-sm font-semibold">
          Latest span
        </h2>
        <Link to="/traces/$traceId" params={{ traceId: span.traceId }} className="text-sm hover:underline">
          Open trace
        </Link>
      </div>
      <p className="text-sm">
        <span className="text-muted-foreground">{formatDateTime(span.start)}</span> {span.service ?? 'unknown'} ·{' '}
        <span className="font-mono">{span.name}</span>
        {span.statusMessage && <span className="text-destructive"> — {span.statusMessage}</span>}
      </p>
      {typeof stack === 'string' && stack && (
        <pre className="overflow-x-auto rounded-md bg-muted/50 p-3 font-mono text-xs whitespace-pre text-destructive">{stack}</pre>
      )}
      <p className="text-xs text-muted-foreground">
        Find it on the trace with <code className="font-mono">{propertyFilter({ builtIn: 'SpanId' }, span.spanId, 'include')}</code>.
      </p>
    </section>
  )
}

function StatusLine({ group }: { group: ErrorGroup }) {
  const by = group.statusChangedBy ? ` by ${group.statusChangedBy}` : ''
  let text: string | null = null
  if (group.regressed && group.regressedAt) text = `Regressed ${formatDateTime(group.regressedAt)}, after it was resolved${group.resolvedAt ? ` ${formatDateTime(group.resolvedAt)}` : ''}.`
  else if (group.status === 'resolved' && group.resolvedAt) text = `Resolved ${formatDateTime(group.resolvedAt)}${by}. It regresses if it occurs again.`
  else if (group.status === 'ignored')
    text = `Ignored${by}${group.ignoredUntil ? ` until ${formatDateTime(group.ignoredUntil)}` : ' until reopened'}.`
  return text ? <p className="mt-2 text-sm text-muted-foreground">{text}</p> : null
}

function Stat({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div>
      <dt className="text-xs text-muted-foreground">{label}</dt>
      <dd className="mt-1 tabular-nums">{children}</dd>
    </div>
  )
}
