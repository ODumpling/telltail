import { useState } from 'react'
import { useQuery } from '@tanstack/react-query'
import { Link, useNavigate, useSearch } from '@tanstack/react-router'
import { RefreshCw } from 'lucide-react'
import { RetentionRunSummary } from '@/components/retention-run'
import { StorageMigrationSection } from '@/components/storage-migration'
import { StorageUsageSection } from '@/components/storage-usage'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { authStateQuery, storageQuery, type Segment, type StorageUsage } from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { formatBytes, formatCount } from '@/lib/format'
import { defaultUsageRange } from '@/lib/storage-usage'

export function StoragePage() {
  const { data, isPending, isError, isFetching, refetch } = useQuery(storageQuery)
  const { data: auth } = useQuery(authStateQuery)
  const isAdmin = hasRole(auth, 'Admin')
  const search = useSearch({ from: '/settings/storage' })
  const navigate = useNavigate({ from: '/settings/storage' })
  // When the usage breakdown's range ends: set on a new range and on Refresh, so its views and links share one span.
  const [usageNow, setUsageNow] = useState(() => Date.now())

  const refresh = () => {
    void refetch()
    setUsageNow(Date.now())
  }

  return (
    <section aria-labelledby="storage-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="storage-heading" className="text-lg font-semibold tracking-tight">
            Storage
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            New events, spans and metric data points land in the hot table, then get sealed into compressed Parquet
            segments in the data folder.
          </p>
        </div>
        <Button variant="outline" size="sm" onClick={refresh} disabled={isFetching}>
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
          {data.profiles.missingFramesFiles.length > 0 && (
            <div
              role="alert"
              className="flex max-w-prose flex-col gap-2 rounded-md border border-destructive/50 p-3 text-sm text-destructive"
            >
              <p>
                Profile segments missing their frames file: {formatCount(data.profiles.missingFramesFiles.length)}. Their
                stacks show &lt;unknown frame …&gt;, compaction leaves them unmerged, and a move to ClickHouse stops at them.{' '}
                {isAdmin
                  ? 'Restore each file below, in the data folder, from a backup of it.'
                  : 'Ask an admin to restore each file below, in the data folder, from a backup of it.'}
              </p>
              <ul aria-label="Missing frames files" className="list-disc pl-5 font-mono text-xs break-all">
                {data.profiles.missingFramesFiles.map((path) => (
                  <li key={path}>{path}</li>
                ))}
              </ul>
            </div>
          )}
          {isAdmin && (
            <StorageUsageSection
              range={search.range ?? defaultUsageRange}
              by={search.by ?? 'service'}
              sort={search.sort ?? 'bytes'}
              now={usageNow}
              onChange={(change) => {
                if (change.range) setUsageNow(Date.now())
                void navigate({
                  search: (prev) => ({
                    ...prev,
                    ...(change.range && { range: change.range === defaultUsageRange ? undefined : change.range }),
                    ...(change.by && { by: change.by === 'service' ? undefined : change.by }),
                    ...(change.sort && { sort: change.sort === 'events' ? 'events' : undefined }),
                  }),
                  replace: true,
                })
              }}
            />
          )}
          <div className="flex flex-col gap-1">
            <h3 className="text-base font-semibold tracking-tight">Retention</h3>
            <RetentionRunSummary run={data.lastRetentionRun} />
            {isAdmin && (
              <p className="text-sm">
                <Link to="/settings/retention" className="underline underline-offset-4 hover:text-foreground">
                  Retention settings
                </Link>
              </p>
            )}
          </div>
          {isAdmin && <StorageMigrationSection />}
          <h3 className="mt-2 text-base font-semibold tracking-tight">Event segments</h3>
          {data.segments.length === 0 ? (
            <p className="text-sm text-muted-foreground">No sealed event segments yet.</p>
          ) : (
            <SegmentsTable segments={data.segments} rowsLabel="Events" label="Event segments" />
          )}
          <h3 className="mt-2 text-base font-semibold tracking-tight">Span segments</h3>
          {data.spans.segments.length === 0 ? (
            <p className="text-sm text-muted-foreground">No sealed span segments yet.</p>
          ) : (
            <SegmentsTable segments={data.spans.segments} rowsLabel="Spans" label="Span segments" />
          )}
          <h3 className="mt-2 text-base font-semibold tracking-tight">Metric segments</h3>
          {data.metrics.segments.length === 0 ? (
            <p className="text-sm text-muted-foreground">No sealed metric segments yet.</p>
          ) : (
            <SegmentsTable segments={data.metrics.segments} rowsLabel="Data points" label="Metric segments" />
          )}
          <h3 className="mt-2 text-base font-semibold tracking-tight">Profile segments</h3>
          {data.profiles.segments.length === 0 ? (
            <p className="text-sm text-muted-foreground">No sealed profile segments yet.</p>
          ) : (
            <SegmentsTable segments={data.profiles.segments} rowsLabel="Samples" label="Profile segments" />
          )}
        </>
      )}
    </section>
  )
}

function StorageStats({ usage }: { usage: StorageUsage }) {
  const { spans, metrics, profiles } = usage
  const stats = [
    { label: 'Total events', value: formatCount(usage.totalRows), detail: 'Hot table and segments' },
    { label: 'Total spans', value: formatCount(spans.totalRows), detail: 'Hot table and segments' },
    {
      label: 'Metric data points',
      value: formatCount(metrics.totalRows),
      detail: `Hot table and segments · ${formatBytes(metrics.totalBytes)}`,
    },
    {
      label: 'Profile samples',
      value: formatCount(profiles.totalRows),
      detail: `Hot table and segments · ${formatBytes(profiles.totalBytes)}`,
    },
    {
      label: 'On disk',
      value: formatBytes(usage.totalBytes),
      detail: `Hot database, segment files and the files beside them${usage.rollupBytes > 0 ? ` · ${formatBytes(usage.rollupBytes)} rollup files` : ''}`,
    },
    {
      label: 'Hot table',
      value: formatCount(usage.hotRows + spans.hotRows + metrics.hotRows + profiles.hotRows),
      detail: `${formatCount(usage.hotRows)} events · ${formatCount(spans.hotRows)} spans · ${formatCount(metrics.hotRows)} metric data points · ${formatCount(profiles.hotRows)} profile samples not yet sealed · ${formatBytes(usage.hotBytes)}`,
    },
    {
      label: 'Event segments',
      value: formatCount(usage.segmentCount),
      detail: `${formatCount(usage.segmentRows)} events · ${formatBytes(usage.segmentBytes)}${beside(usage.sidecarBytes, 'token filters')}`,
    },
    {
      label: 'Span segments',
      value: formatCount(spans.segmentCount),
      detail: `${formatCount(spans.segmentRows)} spans · ${formatBytes(spans.segmentBytes)}${beside(spans.sidecarBytes, 'trace id filters')}`,
    },
    {
      label: 'Metric segments',
      value: formatCount(metrics.segmentCount),
      detail: `${formatCount(metrics.segmentRows)} data points · ${formatBytes(metrics.segmentBytes)}${beside(metrics.sidecarBytes, 'sidecar files')}`,
    },
    {
      label: 'Profile segments',
      value: formatCount(profiles.segmentCount),
      detail: `${formatCount(profiles.segmentRows)} samples · ${formatBytes(profiles.segmentBytes)}${beside(profiles.sidecarBytes, 'frames files')}${cut(profiles)}`,
    },
  ]

  return (
    <dl className="grid grid-cols-1 gap-3 sm:grid-cols-2 lg:grid-cols-3">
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

// The files beside a kind of segment (token filters, frames files), in its card's detail when there are any.
const beside = (bytes: number, what: string) => (bytes > 0 ? ` + ${formatBytes(bytes)} ${what}` : '')

// Profile segments cut into smaller row groups for their deep stacks (which can make them larger), in the card's detail
// when there are any: how many, their bytes and their share of the profile segments' bytes, rounded down to a tenth of
// a percent so that a share just under a threshold (the docs' 20%) never reads as reaching it.
const cut = ({ cutSegmentCount, cutSegmentBytes, segmentBytes }: StorageUsage['profiles']) =>
  cutSegmentCount > 0
    ? ` · ${formatCount(cutSegmentCount)} in smaller row groups for deep stacks: ${formatBytes(cutSegmentBytes)} (${share(cutSegmentBytes, segmentBytes)}%)`
    : ''

// A share above 0 that rounds down to 0.0 reads "<0.1".
const share = (part: number, whole: number) => {
  const tenths = Math.floor((part * 1000) / Math.max(1, whole))
  const format = (value: number) => value.toLocaleString(undefined, { minimumFractionDigits: 1, maximumFractionDigits: 1 })
  return tenths === 0 && part > 0 ? `<${format(0.1)}` : format(tenths / 10)
}

function SegmentsTable({ segments, rowsLabel, label }: { segments: Segment[]; rowsLabel: string; label: string }) {
  return (
    <Table aria-label={label}>
      <TableHeader>
        <TableRow>
          <TableHead>Time range</TableHead>
          <TableHead className="text-right">{rowsLabel}</TableHead>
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
