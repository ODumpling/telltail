import { useMemo, useState, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { CircleAlert, Flame, ScrollText } from 'lucide-react'
import { ExplainWithAssistant } from '@/components/assistant'
import { LevelBadge } from '@/components/level-badge'
import { IfAllowed } from '@/components/role-gate'
import { Badge } from '@/components/ui/badge'
import {
  eventsPageQuery,
  isTraceId,
  NotFoundError,
  queryErrorMessage,
  traceQuery,
  type LogEvent,
  type Span,
} from '@/lib/api'
import {
  buildWaterfall,
  epochMicros,
  formatDuration,
  formatTime,
  logsBySpan,
  logsFilter,
  logsWindow,
  type Waterfall,
  type WaterfallRow,
} from '@/lib/trace'
import { profileSearch } from '@/lib/profiles'

// Distinct hues for up to eight services; more wrap around.
const serviceColors = [
  'bg-sky-500',
  'bg-violet-500',
  'bg-emerald-500',
  'bg-amber-500',
  'bg-pink-500',
  'bg-teal-500',
  'bg-indigo-500',
  'bg-lime-500',
]

export function TracePage({ traceId }: { traceId: string }) {
  const valid = isTraceId(traceId)
  const { data, error, isPending } = useQuery({ ...traceQuery(traceId), enabled: valid })

  if (!valid) return <Message title="Not a trace id" text="A trace id is 32 hexadecimal digits." />
  const notFound = (
    <Message
      title="Trace not found"
      text="No spans of this trace are stored. It may not have been sent yet, or retention removed it."
      traceId={traceId}
      logsLink
    />
  )
  if (error instanceof NotFoundError) return notFound
  if (error)
    return <Message title="Couldn’t load the trace" text={queryErrorMessage(error, 'Check that the server is running, then reload.')} alert />
  if (isPending) return <p className="p-6 text-sm text-muted-foreground">Loading trace…</p>
  // The server answers 404 rather than an empty list; treat one the same instead of failing to draw it.
  if (data.spans.length === 0) return notFound

  return <TraceView spans={data.spans} traceId={data.traceId} truncated={data.truncated} />
}

/** `logsLink`: link to the trace's logs in Events (all time: without spans the trace's time is unknown). */
function Message({
  title,
  text,
  traceId,
  alert,
  logsLink,
}: {
  title: string
  text: string
  traceId?: string
  alert?: boolean
  logsLink?: boolean
}) {
  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold tracking-tight">{title}</h1>
      {traceId && <p className="mt-1 font-mono text-xs text-muted-foreground">{traceId}</p>}
      <p role={alert ? 'alert' : undefined} className={`mt-2 text-sm ${alert ? 'text-destructive' : 'text-muted-foreground'}`}>
        {text}
      </p>
      {traceId && logsLink && (
        <Link to="/events" search={{ filter: logsFilter(traceId) }} className={`mt-3 inline-block text-sm ${linkClass}`}>
          Find this trace’s logs
        </Link>
      )}
    </div>
  )
}

const linkClass = 'underline underline-offset-2'

/** A trace's logs, loaded once (first page) and grouped by span; `window` bounds the search and the Events links. */
type TraceLogs = {
  traceId: string
  window: { from: string; to: string }
  status: 'pending' | 'error' | 'success'
  error: Error | null
  bySpan: Map<string, LogEvent[]>
  total: number
  /** More logs matched than were loaded. */
  truncated: boolean
}

function useTraceLogs(traceId: string, waterfall: Waterfall): TraceLogs {
  const window = useMemo(() => logsWindow(waterfall), [waterfall])
  const { data, status, error } = useQuery(eventsPageQuery({ filter: logsFilter(traceId), ...window }))
  const bySpan = useMemo(() => logsBySpan(data?.events ?? []), [data])
  return { traceId, window, status, error, bySpan, total: data?.events.length ?? 0, truncated: !!data?.next }
}

/** Events, filtered to the trace's (or one span's) logs over the trace's time window; `event` opens one. */
function LogsLink({ logs, spanId, event, className, children }: { logs: TraceLogs; spanId?: string; event?: string; className?: string; children: ReactNode }) {
  return (
    <Link to="/events" search={{ filter: logsFilter(logs.traceId, spanId), ...logs.window, event }} className={className ?? linkClass}>
      {children}
    </Link>
  )
}

function TraceView({ spans, traceId, truncated }: { spans: Span[]; traceId: string; truncated: boolean }) {
  const waterfall = useMemo(() => buildWaterfall(spans), [spans])
  const [selectedId, setSelectedId] = useState(waterfall.rows[0]?.span.spanId)
  const selected = waterfall.rows.find((row) => row.span.spanId === selectedId)
  const root = waterfall.rows[0].span
  const errors = spans.filter((span) => span.status === 'Error').length
  const colorOf = (service: string | null) =>
    serviceColors[waterfall.services.indexOf(service ?? 'unknown') % serviceColors.length]
  const logs = useTraceLogs(traceId, waterfall)

  return (
    <div className="flex h-svh flex-col gap-4 p-6">
      <header>
        <h1 className="text-xl font-semibold tracking-tight">
          {root.service && <span className="text-muted-foreground">{root.service}: </span>}
          {root.name}
        </h1>
        <p className="mt-1 font-mono text-xs text-muted-foreground">{traceId}</p>
        <dl className="mt-3 flex flex-wrap gap-x-6 gap-y-1 text-sm">
          <Stat label="Started">{formatTime(root.start)}</Stat>
          <Stat label="Duration">{formatDuration(waterfall.totalUs * 1000)}</Stat>
          <Stat label="Spans">{spans.length.toLocaleString()}</Stat>
          <Stat label="Services">{waterfall.services.length}</Stat>
          <Stat label="Errors">
            <span className={errors ? 'text-destructive' : undefined}>{errors}</span>
          </Stat>
          <Stat label="Logs">
            {logs.status === 'pending' ? '…' : logs.status === 'error' ? '—' : `${logs.total.toLocaleString()}${logs.truncated ? '+' : ''}`}
            {' · '}
            <LogsLink logs={logs}>View in Events</LogsLink>
          </Stat>
        </dl>
        <ExplainWithAssistant key={traceId} subject={{ traceId }} />
        {logs.status === 'error' && (
          <p role="alert" className="mt-2 text-sm text-destructive">
            {queryErrorMessage(logs.error, 'Couldn’t load this trace’s logs.')}
          </p>
        )}
        {logs.truncated && (
          <p role="status" className="mt-2 text-sm text-amber-700 dark:text-amber-400">
            Only the newest {logs.total.toLocaleString()} logs of this trace are counted below; Events has them all.
          </p>
        )}
        {truncated && (
          <p role="status" className="mt-2 text-sm text-amber-700 dark:text-amber-400">
            This trace is too large to show in full; only its first {spans.length.toLocaleString()} spans are shown.
          </p>
        )}
        <ul aria-label="Services" className="mt-3 flex flex-wrap gap-3 text-xs text-muted-foreground">
          {waterfall.services.map((service) => (
            <li key={service} className="flex items-center gap-1.5">
              <span aria-hidden className={`size-2.5 rounded-sm ${colorOf(service)}`} />
              {service}
            </li>
          ))}
        </ul>
      </header>
      <div className="grid min-h-0 flex-1 gap-4 lg:grid-cols-[minmax(0,1fr)_26rem]">
        <WaterfallChart waterfall={waterfall} selectedId={selectedId} onSelect={setSelectedId} colorOf={colorOf} logs={logs} />
        {selected && <SpanDetails span={selected.span} logs={logs} />}
      </div>
    </div>
  )
}

function Stat({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex gap-1.5">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="tabular-nums">{children}</dd>
    </div>
  )
}

const rowColumns = 'grid grid-cols-[minmax(10rem,2fr)_minmax(0,3fr)] items-center gap-3 px-3'

function WaterfallChart({
  waterfall,
  selectedId,
  onSelect,
  colorOf,
  logs,
}: {
  waterfall: Waterfall
  selectedId: string | undefined
  onSelect: (spanId: string) => void
  colorOf: (service: string | null) => string
  logs: TraceLogs
}) {
  const ticks = [0, 0.25, 0.5, 0.75, 1]
  return (
    <section aria-label="Waterfall" className="flex min-h-0 flex-col rounded-md border text-sm">
      <div className={`${rowColumns} h-9 shrink-0 border-b text-xs text-muted-foreground`}>
        <span>Span</span>
        <div aria-hidden className="relative h-full">
          {ticks.map((tick) => (
            <span
              key={tick}
              className="absolute top-1/2 -translate-y-1/2 tabular-nums"
              style={tick === 1 ? { right: 0 } : { left: `${tick * 100}%` }}
            >
              {formatDuration(tick * waterfall.totalUs * 1000)}
            </span>
          ))}
        </div>
      </div>
      <ol aria-label="Spans" className="min-h-0 flex-1 overflow-y-auto">
        {waterfall.rows.map((row) => (
          <li key={row.span.spanId}>
            <WaterfallRowButton
              row={row}
              totalUs={waterfall.totalUs}
              selected={row.span.spanId === selectedId}
              onSelect={() => onSelect(row.span.spanId)}
              color={colorOf(row.span.service)}
              logCount={logs.bySpan.get(row.span.spanId)?.length ?? 0}
            />
          </li>
        ))}
      </ol>
    </section>
  )
}

function WaterfallRowButton({
  row: { span, depth, offsetUs, durationUs },
  totalUs,
  selected,
  onSelect,
  color,
  logCount,
}: {
  row: WaterfallRow
  totalUs: number
  selected: boolean
  onSelect: () => void
  color: string
  logCount: number
}) {
  const left = (offsetUs / totalUs) * 100
  const width = (durationUs / totalUs) * 100
  const error = span.status === 'Error'
  const duration = formatDuration(span.durationNs)
  return (
    <button
      type="button"
      aria-pressed={selected}
      aria-label={`${span.name}, ${span.service ?? 'unknown service'}, ${duration}${error ? ', error' : ''}${logCount ? `, ${logCount} ${logCount === 1 ? 'log' : 'logs'}` : ''}`}
      onClick={onSelect}
      className={`${rowColumns} h-8 w-full border-b text-left hover:bg-muted/50 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-ring ${selected ? 'bg-muted' : ''}`}
    >
      <span className="flex min-w-0 items-center gap-1.5" style={{ paddingLeft: `${depth * 0.875}rem` }}>
        <span aria-hidden className={`size-2 shrink-0 rounded-sm ${color}`} />
        {error && <CircleAlert aria-hidden className="size-3.5 shrink-0 text-destructive" />}
        <span className={`truncate ${error ? 'text-destructive' : ''}`} title={span.name}>
          {span.name}
        </span>
        {logCount > 0 && (
          <span aria-hidden className="ml-auto flex shrink-0 items-center gap-0.5 text-xs text-muted-foreground tabular-nums">
            <ScrollText className="size-3" />
            {logCount}
          </span>
        )}
      </span>
      <span aria-hidden className="relative h-full">
        <span
          className={`absolute top-1/2 h-3 min-w-px -translate-y-1/2 rounded-sm ${error ? 'bg-destructive' : color}`}
          style={{ left: `${left}%`, width: `${width}%` }}
        />
        {/* After the bar if it fits, else before it, else inside its right end. */}
        <span
          className={`absolute top-1/2 -translate-y-1/2 px-1.5 text-xs whitespace-nowrap tabular-nums ${left + width <= 75 || left >= 15 ? 'text-muted-foreground' : 'font-medium text-white'}`}
          style={
            left + width <= 75
              ? { left: `${left + width}%` }
              : left >= 15
                ? { right: `${100 - left}%` }
                : { right: `${100 - left - width}%` }
          }
        >
          {duration}
        </span>
      </span>
    </button>
  )
}

function SpanDetails({ span, logs }: { span: Span; logs: TraceLogs }) {
  const startUs = epochMicros(span.start)
  const offset = (iso: string) => {
    const us = epochMicros(iso) - startUs
    return `${us < 0 ? '−' : '+'}${formatDuration(Math.abs(us) * 1000)}`
  }
  const spanLogs = logs.bySpan.get(span.spanId) ?? []
  const profile = profileSearch(span)
  return (
    <aside aria-label="Span details" className="min-h-0 overflow-y-auto rounded-md border p-4 text-sm">
      <h2 className="font-semibold break-words">{span.name}</h2>
      <div className="mt-2 flex flex-wrap gap-1.5">
        <Badge variant="outline">{span.kind}</Badge>
        {span.status === 'Error' ? (
          <Badge variant="destructive">Error</Badge>
        ) : (
          <Badge variant="outline">{span.status}</Badge>
        )}
      </div>
      {span.statusMessage && <p className="mt-2 text-destructive">{span.statusMessage}</p>}
      <dl className="mt-3 grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1">
        <Field label="Service">{span.service ?? '—'}</Field>
        <Field label="Started">{formatTime(span.start)}</Field>
        <Field label="Duration">{formatDuration(span.durationNs)}</Field>
        <Field label="Span ID" mono>
          {span.spanId}
        </Field>
        <Field label="Parent ID" mono>
          {span.parentSpanId ?? '—'}
        </Field>
      </dl>
      {profile && (
        <IfAllowed need="unfiltered">
          <Link to="/profiles" search={profile} className={`mt-3 inline-flex items-center gap-1.5 text-xs ${linkClass}`}>
            <Flame className="size-3.5" aria-hidden />
            View profile
          </Link>
        </IfAllowed>
      )}
      <section aria-label="Span logs" className="mt-4">
        <div className="mb-1.5 flex items-baseline justify-between gap-2">
          <h3 className="text-xs font-medium tracking-wide text-muted-foreground uppercase">Logs</h3>
          <LogsLink logs={logs} spanId={span.spanId} className={`text-xs ${linkClass}`}>
            View in Events
          </LogsLink>
        </div>
        {logs.status === 'pending' ? (
          <p className="text-muted-foreground">Loading logs…</p>
        ) : logs.status === 'error' ? (
          <p className="text-muted-foreground">Logs couldn’t be loaded.</p>
        ) : spanLogs.length === 0 ? (
          <p className="text-muted-foreground">{logs.truncated ? 'No logs among those loaded.' : 'No logs.'}</p>
        ) : (
          <ol className="flex flex-col">
            {spanLogs.slice(0, inlineLogLimit).map((event) => (
              <li key={event.id}>
                <LogsLink
                  logs={logs}
                  spanId={span.spanId}
                  event={event.id}
                  className="-mx-1.5 flex items-baseline gap-2 rounded px-1.5 py-0.5 hover:bg-muted/50 focus-visible:outline-2 focus-visible:outline-ring"
                >
                  <span className="w-16 shrink-0 text-xs text-muted-foreground tabular-nums">{offset(event.timestamp)}</span>
                  <LevelBadge level={event.level} />
                  <span className="min-w-0 truncate" title={event.message}>
                    {event.message}
                  </span>
                </LogsLink>
              </li>
            ))}
            {spanLogs.length > inlineLogLimit && (
              <li className="mt-1 text-muted-foreground">
                {(spanLogs.length - inlineLogLimit).toLocaleString()} more in Events.
              </li>
            )}
          </ol>
        )}
      </section>
      <Section title="Attributes" empty="No attributes.">
        {Object.keys(span.attributes).length > 0 && <Properties values={span.attributes} />}
      </Section>
      <Section title="Events" empty="No events.">
        {span.events.length > 0 && (
          <ol className="flex flex-col gap-3">
            {span.events.map((event, index) => (
              <li key={index}>
                <p className="flex items-baseline justify-between gap-2">
                  <span className={`font-medium ${event.name === 'exception' ? 'text-destructive' : ''}`}>{event.name}</span>
                  <span className="text-xs text-muted-foreground tabular-nums">
                    +{formatDuration((epochMicros(event.timestamp) - startUs) * 1000)}
                  </span>
                </p>
                {Object.keys(event.attributes).length > 0 && <Properties values={event.attributes} />}
              </li>
            ))}
          </ol>
        )}
      </Section>
      <Section title="Links" empty="No links.">
        {span.links.length > 0 && (
          <ul className="flex flex-col gap-1">
            {span.links.map((link, index) => (
              <li key={index} className="font-mono text-xs break-all">
                <Link to="/traces/$traceId" params={{ traceId: link.traceId }} className="underline underline-offset-2">
                  {link.traceId}
                </Link>{' '}
                / {link.spanId}
              </li>
            ))}
          </ul>
        )}
      </Section>
      <Section title="Resource" empty="No resource attributes.">
        {Object.keys(span.resource).length > 0 && <Properties values={span.resource} />}
      </Section>
    </aside>
  )
}

/** Logs listed inline per span; the rest are a click away in Events. */
const inlineLogLimit = 50

function Field({ label, mono, children }: { label: string; mono?: boolean; children: ReactNode }) {
  return (
    <>
      <dt className="text-muted-foreground">{label}</dt>
      <dd className={mono ? 'font-mono text-xs leading-5 break-all' : 'break-words'}>{children}</dd>
    </>
  )
}

function Section({ title, empty, children }: { title: string; empty: string; children: ReactNode }) {
  return (
    <section className="mt-4">
      <h3 className="mb-1.5 text-xs font-medium tracking-wide text-muted-foreground uppercase">{title}</h3>
      {children || <p className="text-muted-foreground">{empty}</p>}
    </section>
  )
}

/** Key/value list; multi-line strings (stack traces) keep their line breaks. */
function Properties({ values }: { values: Record<string, unknown> }) {
  return (
    <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1 font-mono text-xs">
      {Object.entries(values).map(([key, value]) => (
        <div key={key} className="contents">
          <dt className="text-muted-foreground">{key}</dt>
          <dd className="break-all whitespace-pre-wrap">{typeof value === 'string' ? value : JSON.stringify(value)}</dd>
        </div>
      ))}
    </dl>
  )
}

