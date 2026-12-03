import { useEffect, useRef, useState, type ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { Check, Copy, Minus, Plus, X } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { eventQuery, isTraceId, NotFoundError, queryErrorMessage, type LogEvent } from '@/lib/api'
import { isRawJson } from '@/lib/json'
import { propertyFilter, type FilterTarget } from '@/lib/property-filter'

/** Adds a TQL clause (`name = value` or `name != value`) to the current filter. */
type OnFilter = (clause: string) => void

/**
 * Side panel for one event: message, exception, built-in fields and the property tree. Loads the event by id
 * (`placeholder` shows meanwhile, e.g. the list's copy); each filterable value offers include/exclude.
 */
export function EventDetails({
  id,
  placeholder,
  onFilter,
  onClose,
}: {
  id: string
  placeholder?: LogEvent
  onFilter: OnFilter
  onClose: () => void
}) {
  const { data, error } = useQuery({ ...eventQuery(id), placeholderData: placeholder && { event: placeholder } })
  const event = data?.event
  const [copy, setCopy] = useState<'idle' | 'copied' | 'failed'>('idle')

  useEffect(() => {
    if (copy !== 'copied') return
    const timer = setTimeout(() => setCopy('idle'), 2000)
    return () => clearTimeout(timer)
  }, [copy])
  const panelRef = useRef<HTMLElement>(null)

  // Move focus into the panel when another event opens, so keyboard users land on its details.
  useEffect(() => panelRef.current?.focus(), [id])

  return (
    <aside
      ref={panelRef}
      tabIndex={-1}
      aria-label="Event details"
      onKeyDown={(e) => e.key === 'Escape' && onClose()}
      className="flex min-h-0 w-[32rem] max-w-[50%] shrink-0 flex-col overflow-y-auto rounded-md border p-4 text-sm outline-none"
    >
      <div className="flex items-start justify-between gap-2">
        <h2 className="font-semibold">Event</h2>
        <div className="flex shrink-0 gap-1">
          {data?.json !== undefined && (
            <Button
              variant="outline"
              size="sm"
              onClick={() => {
                // The clipboard API is missing on plain-HTTP origins other than localhost.
                if (!navigator.clipboard) return setCopy('failed')
                navigator.clipboard.writeText(data.json!).then(
                  () => setCopy('copied'),
                  () => setCopy('failed'),
                )
              }}
            >
              {copy === 'copied' ? <Check aria-hidden /> : <Copy aria-hidden />}
              {copy === 'copied' ? 'Copied' : 'Copy JSON'}
            </Button>
          )}
          <Button variant="ghost" size="icon-sm" aria-label="Close event details" onClick={onClose}>
            <X aria-hidden />
          </Button>
        </div>
      </div>
      {copy === 'failed' && data?.json !== undefined && (
        <div className="mt-2">
          <p className="text-destructive">Couldn’t copy. Select the JSON and copy it manually.</p>
          <textarea
            readOnly
            aria-label="Event JSON"
            value={data.json}
            onFocus={(e) => e.currentTarget.select()}
            className="mt-1 h-32 w-full resize-y rounded-md border bg-muted/50 p-2 font-mono text-xs"
          />
        </div>
      )}
      {event ? (
        <EventBody event={event} onFilter={onFilter} />
      ) : error instanceof NotFoundError ? (
        <p className="mt-2 text-muted-foreground">This event isn’t stored. Retention may have removed it.</p>
      ) : error ? (
        <p role="alert" className="mt-2 text-destructive">
          {queryErrorMessage(error, 'Couldn’t load this event. Check that the server is running, then try again.')}
        </p>
      ) : (
        <p className="mt-2 text-muted-foreground">Loading event…</p>
      )}
    </aside>
  )
}

function EventBody({ event, onFilter }: { event: LogEvent; onFilter: OnFilter }) {
  const field = (label: string, target: FilterTarget, value: string | number | null, extra?: ReactNode) =>
    value !== null && value !== '' && (
      <Field label={label} target={target} value={value} onFilter={onFilter}>
        <span className="font-mono text-xs break-all">{value}</span>
        {extra}
      </Field>
    )

  return (
    <>
      <p className="mt-2 break-words whitespace-pre-wrap">{event.message}</p>
      <dl className="mt-3 grid grid-cols-[auto_minmax(0,1fr)_auto] items-center gap-x-3 gap-y-1">
        <Field label="Timestamp">
          <time dateTime={event.timestamp} className="font-mono text-xs">
            {event.timestamp}
          </time>
        </Field>
        <Field label="Level" target={{ builtIn: 'Level' }} value={event.level} onFilter={onFilter}>
          <Badge variant="outline">{event.level}</Badge>
        </Field>
        {field('Service', { builtIn: 'Service' }, event.service)}
        {field('Environment', { builtIn: 'Environment' }, event.environment)}
        {field(
          'Trace ID',
          { builtIn: 'TraceId' },
          event.traceId,
          event.traceId && isTraceId(event.traceId) && (
            <Link
              to="/traces/$traceId"
              params={{ traceId: event.traceId }}
              className="ml-2 text-xs whitespace-nowrap underline underline-offset-2"
            >
              View trace
            </Link>
          ),
        )}
        {field('Span ID', { builtIn: 'SpanId' }, event.spanId)}
        {field('Event type', { builtIn: 'EventType' }, event.templateHash)}
        {field('Template', { builtIn: 'MessageTemplate' }, event.messageTemplate)}
      </dl>
      {event.exception && (
        <Section title="Exception">
          {/* Stack traces keep their line breaks and indentation; long lines scroll. */}
          <pre className="overflow-x-auto rounded-md bg-muted/50 p-2 font-mono text-xs whitespace-pre text-destructive">
            {event.exception}
          </pre>
        </Section>
      )}
      <Section title="Properties">
        {Object.keys(event.attributes).length > 0 ? (
          <PropertyTree value={event.attributes} path={[]} onFilter={onFilter} />
        ) : (
          <p className="text-muted-foreground">No properties.</p>
        )}
      </Section>
      {Object.keys(event.resource).length > 0 && (
        <Section title="Resource">
          <PropertyTree value={event.resource} path={null} resource onFilter={onFilter} />
        </Section>
      )}
    </>
  )
}

function Field({
  label,
  target,
  value,
  onFilter,
  children,
}: {
  label: string
  target?: FilterTarget
  value?: unknown
  onFilter?: OnFilter
  children: ReactNode
}) {
  return (
    <>
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="flex min-w-0 items-center">{children}</dd>
      <dd>{target && onFilter && <FilterActions target={target} value={value} onFilter={onFilter} />}</dd>
    </>
  )
}

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="mt-4">
      <h3 className="mb-1.5 text-xs font-medium tracking-wide text-muted-foreground uppercase">{title}</h3>
      {children}
    </section>
  )
}

/** Include / exclude buttons; nothing when TQL can't express a filter on this property or value. */
function FilterActions({ target, value, onFilter }: { target: FilterTarget; value: unknown; onFilter: OnFilter }) {
  const include = propertyFilter(target, value, 'include')
  const exclude = propertyFilter(target, value, 'exclude')
  if (!include || !exclude) return null
  return (
    <span className="flex shrink-0">
      <Button variant="ghost" size="icon-xs" aria-label={`Include ${include}`} title={`Add ${include}`} onClick={() => onFilter(include)}>
        <Plus aria-hidden />
      </Button>
      <Button variant="ghost" size="icon-xs" aria-label={`Exclude ${exclude}`} title={`Add ${exclude}`} onClick={() => onFilter(exclude)}>
        <Minus aria-hidden />
      </Button>
    </span>
  )
}

// A number kept as raw JSON (an integer beyond 2^53) is an object too, but a scalar.
const isBranch = (value: unknown): value is Record<string, unknown> | unknown[] =>
  typeof value === 'object' && value !== null && !isRawJson(value)

/**
 * Nested properties: objects and arrays expand and collapse, scalars show with filter actions. `path` is the key path
 * of `value` for TQL, or null where TQL can't reach (inside arrays); `resource` lists flat resource attributes.
 */
function PropertyTree({
  value,
  path,
  resource = false,
  onFilter,
}: {
  value: Record<string, unknown> | unknown[]
  path: readonly string[] | null
  resource?: boolean
  onFilter: OnFilter
}) {
  const array = Array.isArray(value)
  return (
    <ul className="flex flex-col gap-0.5 font-mono text-xs">
      {Object.entries(value).map(([key, child]) => {
        const childPath = path && !array ? [...path, key] : null
        const target: FilterTarget | null = resource ? { resource: key } : childPath && { path: childPath }
        const label = array ? `[${key}]` : key
        return (
          <li key={key}>
            {isBranch(child) && Object.keys(child).length > 0 ? (
              <details open className="group">
                <summary className="cursor-pointer text-muted-foreground select-none">
                  <span>{label}</span>{' '}
                  <span className="opacity-70">
                    {Array.isArray(child) ? `[${child.length}]` : `{${Object.keys(child).length}}`}
                  </span>
                </summary>
                <div className="ml-1.5 border-l pl-3">
                  <PropertyTree value={child} path={childPath} onFilter={onFilter} />
                </div>
              </details>
            ) : (
              <div className="flex items-start gap-2 leading-6">
                <span className="shrink-0 text-muted-foreground">{label}</span>
                <ScalarValue value={child} />
                {target && <FilterActions target={target} value={child} onFilter={onFilter} />}
              </div>
            )}
          </li>
        )
      })}
    </ul>
  )
}

function ScalarValue({ value }: { value: unknown }) {
  const text = typeof value === 'string' ? value : JSON.stringify(value)
  const tone =
    value === null
      ? 'italic text-muted-foreground'
      : typeof value === 'string'
        ? ''
        : 'text-sky-700 dark:text-sky-400'
  return <span className={`min-w-0 flex-1 break-all whitespace-pre-wrap ${tone}`}>{text}</span>
}
