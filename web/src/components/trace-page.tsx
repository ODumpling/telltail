import { useMemo, useState, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { CircleAlert } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { isTraceId, NotFoundError, traceQuery, type Span } from '@/lib/api'
import { buildWaterfall, epochMicros, formatDuration, type Waterfall, type WaterfallRow } from '@/lib/trace'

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
  if (error instanceof NotFoundError)
    return (
      <Message
        title="Trace not found"
        text="No spans of this trace are stored. It may not have been sent yet, or retention removed it."
        traceId={traceId}
      />
    )
  if (error) return <Message title="Couldn’t load the trace" text="Check that the server is running, then reload." alert />
  if (isPending) return <p className="p-6 text-sm text-muted-foreground">Loading trace…</p>

  return <TraceView spans={data.spans} traceId={data.traceId} truncated={data.truncated} />
}

function Message({ title, text, traceId, alert }: { title: string; text: string; traceId?: string; alert?: boolean }) {
  return (
    <div className="p-6">
      <h1 className="text-xl font-semibold tracking-tight">{title}</h1>
      {traceId && <p className="mt-1 font-mono text-xs text-muted-foreground">{traceId}</p>}
      <p role={alert ? 'alert' : undefined} className={`mt-2 text-sm ${alert ? 'text-destructive' : 'text-muted-foreground'}`}>
        {text}
      </p>
    </div>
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
        </dl>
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
        <WaterfallChart waterfall={waterfall} selectedId={selectedId} onSelect={setSelectedId} colorOf={colorOf} />
        {selected && <SpanDetails span={selected.span} />}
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
}: {
  waterfall: Waterfall
  selectedId: string | undefined
  onSelect: (spanId: string) => void
  colorOf: (service: string | null) => string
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
}: {
  row: WaterfallRow
  totalUs: number
  selected: boolean
  onSelect: () => void
  color: string
}) {
  const left = (offsetUs / totalUs) * 100
  const width = (durationUs / totalUs) * 100
  const error = span.status === 'Error'
  const duration = formatDuration(span.durationNs)
  return (
    <button
      type="button"
      aria-pressed={selected}
      aria-label={`${span.name}, ${span.service ?? 'unknown service'}, ${duration}${error ? ', error' : ''}`}
      onClick={onSelect}
      className={`${rowColumns} h-8 w-full border-b text-left hover:bg-muted/50 focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-ring ${selected ? 'bg-muted' : ''}`}
    >
      <span className="flex min-w-0 items-center gap-1.5" style={{ paddingLeft: `${depth * 0.875}rem` }}>
        <span aria-hidden className={`size-2 shrink-0 rounded-sm ${color}`} />
        {error && <CircleAlert aria-hidden className="size-3.5 shrink-0 text-destructive" />}
        <span className={`truncate ${error ? 'text-destructive' : ''}`} title={span.name}>
          {span.name}
        </span>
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

function SpanDetails({ span }: { span: Span }) {
  const startUs = epochMicros(span.start)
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

const pad = (n: number, width = 2) => String(n).padStart(width, '0')

/** Local time as `YYYY-MM-DD HH:mm:ss.SSS`. */
function formatTime(iso: string) {
  const d = new Date(epochMicros(iso) / 1000)
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`
}
