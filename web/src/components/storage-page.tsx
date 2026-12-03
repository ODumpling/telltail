import { useQuery } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { RefreshCw } from 'lucide-react'
import { RetentionRunSummary } from '@/components/retention-run'
import { StorageMigrationSection } from '@/components/storage-migration'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { authStateQuery, storageQuery, type Segment, type StorageUsage } from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { formatBytes, formatCount } from '@/lib/format'

export function StoragePage() {
  const { data, isPending, isError, isFetching, refetch } = useQuery(storageQuery)
  const { data: auth } = useQuery(authStateQuery)
  const canChangeRetention = hasRole(auth, 'Admin')

  return (
    <section aria-labelledby="storage-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="storage-heading" className="text-lg font-semibold tracking-tight">
            Storage
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            New events land in the hot table, then get sealed into compressed Parquet segments in the data folder.
          </p>
        </div>
        <Button variant="outline" size="sm" onClick={() => void refetch()} disabled={isFetching}>
          <RefreshCw className={isFetching ? 'animate-spin' : undefined} aria-hidden />
          Refresh
        </Button>
      </div>

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading storage usage…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load storage usage. Check that the server is running, then refresh.
        </p>
      ) : (
        <>
          <StorageStats usage={data} />
          <div className="flex flex-col gap-1">
            <h3 className="text-base font-semibold tracking-tight">Retention</h3>
            <RetentionRunSummary run={data.lastRetentionRun} />
            {canChangeRetention && (
              <p className="text-sm">
                <Link to="/settings/retention" className="underline underline-offset-4 hover:text-foreground">
                  Retention settings
                </Link>
              </p>
            )}
          </div>
          {canChangeRetention && <StorageMigrationSection />}
          <h3 className="mt-2 text-base font-semibold tracking-tight">Segments</h3>
          {data.segments.length === 0 ? (
            <p className="text-sm text-muted-foreground">No sealed segments yet.</p>
          ) : (
            <SegmentsTable segments={data.segments} />
          )}
        </>
      )}
    </section>
  )
}

function StorageStats({ usage }: { usage: StorageUsage }) {
  const stats = [
    { label: 'Total events', value: formatCount(usage.totalRows), detail: 'Hot table and segments' },
    { label: 'On disk', value: formatBytes(usage.totalBytes), detail: 'Hot database and segment files' },
    {
      label: 'Hot table',
      value: formatCount(usage.hotRows),
      detail: `Events not yet sealed · ${formatBytes(usage.hotBytes)}`,
    },
    {
      label: 'Segments',
      value: formatCount(usage.segmentCount),
      detail: `${formatCount(usage.segmentRows)} events · ${formatBytes(usage.segmentBytes)}`,
    },
  ]

  return (
    <dl className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-4">
      {stats.map(({ label, value, detail }) => (
        <div key={label} className="flex flex-col gap-1 rounded-md border p-4">
          <dt className="text-sm text-muted-foreground">{label}</dt>
          <dd className="text-2xl font-semibold tabular-nums">{value}</dd>
          <dd className="text-xs text-muted-foreground tabular-nums">{detail}</dd>
        </div>
      ))}
    </dl>
  )
}

function SegmentsTable({ segments }: { segments: Segment[] }) {
  return (
    <Table>
      <TableHeader>
        <TableRow>
          <TableHead>Time range</TableHead>
          <TableHead className="text-right">Events</TableHead>
          <TableHead className="text-right">Size</TableHead>
          <TableHead>Services</TableHead>
          <TableHead>Sealed</TableHead>
        </TableRow>
      </TableHeader>
      <TableBody>
        {segments.map((segment) => (
          <TableRow key={segment.id}>
            <TableCell className="text-xs tabular-nums" title={segment.path}>
              <time dateTime={segment.minTimestamp}>{formatTime(segment.minTimestamp)}</time>
              {' – '}
              <time dateTime={segment.maxTimestamp}>{formatTime(segment.maxTimestamp)}</time>
            </TableCell>
            <TableCell className="text-right tabular-nums">{formatCount(segment.rows)}</TableCell>
            <TableCell className="text-right tabular-nums">{formatBytes(segment.bytes)}</TableCell>
            <TableCell className="text-xs">{segment.services.length === 0 ? '—' : segment.services.join(', ')}</TableCell>
            <TableCell className="text-xs tabular-nums">
              <time dateTime={segment.sealedAt}>{formatTime(segment.sealedAt)}</time>
            </TableCell>
          </TableRow>
        ))}
      </TableBody>
    </Table>
  )
}

const formatTime = (iso: string) => new Date(iso).toLocaleString()
