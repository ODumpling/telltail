import { useId, useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { useNavigate, useSearch } from '@tanstack/react-router'
import { RefreshCw } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { eventsQuery, InvalidFilterError, type LogEvent } from '@/lib/api'

export function EventsPage() {
  const { filter = '' } = useSearch({ from: '/events' })
  const navigate = useNavigate({ from: '/events' })
  const { data, error, isPending, isError, isFetching, refetch } = useQuery(eventsQuery({ filter }))
  const filterError = error instanceof InvalidFilterError ? error : null

  const applyFilter = (next: string) => {
    if (next.trim() === filter.trim()) void refetch()
    else void navigate({ search: next.trim() ? { filter: next } : {} })
  }

  return (
    <div className="flex flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Events</h1>
          <p className="mt-1 text-sm text-muted-foreground">
            {filter ? 'Newest 100 events matching the filter.' : 'Newest 100 structured log events.'}
          </p>
        </div>
        <Button variant="outline" size="sm" onClick={() => void refetch()} disabled={isFetching}>
          <RefreshCw className={isFetching ? 'animate-spin' : undefined} aria-hidden />
          Refresh
        </Button>
      </div>
      {/* Keyed so the draft resets when the applied filter changes, e.g. on back/forward. */}
      <FilterForm key={filter} filter={filter} error={filterError} onApply={applyFilter} />
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading events…</p>
      ) : filterError ? null : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load events. Check that the server is running, then refresh.
        </p>
      ) : data.events.length === 0 ? (
        filter ? (
          <p className="text-sm text-muted-foreground">No events match this filter.</p>
        ) : (
          <p className="text-sm text-muted-foreground">
            No events yet. Send some with <code className="font-mono">POST /api/ingest/json</code>.
          </p>
        )
      ) : (
        <EventsTable events={data.events} />
      )}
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
          placeholder="@Level = 'Error' and Elapsed > 500"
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

function EventsTable({ events }: { events: LogEvent[] }) {
  return (
    <Table>
      <TableHeader>
        <TableRow>
          <TableHead className="w-48">Timestamp</TableHead>
          <TableHead className="w-28">Level</TableHead>
          <TableHead>Message</TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {events.map((event) => (
          <TableRow key={event.id}>
            <TableCell className="font-mono text-xs text-muted-foreground tabular-nums">
              <time dateTime={event.timestamp} title={event.timestamp}>
                {formatTimestamp(event.timestamp)}
              </time>
            </TableCell>
            <TableCell>
              <LevelBadge level={event.level} />
            </TableCell>
            {/* whitespace-pre keeps alignment padding in messages; single line, ellipsis on overflow. */}
            <TableCell className="max-w-0 overflow-hidden text-ellipsis whitespace-pre" title={event.message}>
              {event.message}
            </TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  )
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
