import { useQuery } from '@tanstack/react-query'
import { RefreshCw } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { newestEventsQuery, type LogEvent } from '@/lib/api'

export function EventsPage() {
  const { data, isPending, isError, isFetching, refetch } = useQuery(newestEventsQuery())

  return (
    <div className="flex flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Events</h1>
          <p className="mt-1 text-sm text-muted-foreground">Newest 100 structured log events.</p>
        </div>
        <Button variant="outline" size="sm" onClick={() => void refetch()} disabled={isFetching}>
          <RefreshCw className={isFetching ? 'animate-spin' : undefined} aria-hidden />
          Refresh
        </Button>
      </div>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading events…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load events. Check that the server is running, then refresh.
        </p>
      ) : data.events.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No events yet. Send some with <code className="font-mono">POST /api/ingest/json</code>.
        </p>
      ) : (
        <EventsTable events={data.events} />
      )}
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
            <TableCell className="max-w-0 truncate" title={event.message}>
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
