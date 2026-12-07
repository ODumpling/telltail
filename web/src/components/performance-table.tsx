import type { ReactNode } from 'react'
import { ArrowDown } from 'lucide-react'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import type { PerformanceRow, PerformanceSort, RequestStats } from '@/lib/api'
import { formatDateTime } from '@/lib/format'
import { change, describeChange, formatLatency, formatPercent, formatRate, type Worse } from '@/lib/service-performance'

type Column = {
  header: string
  sort: PerformanceSort | null
  value: (stats: RequestStats) => number | null
  format: (value: number | null) => string
  worse: Worse
}

const columns: Column[] = [
  { header: 'Requests', sort: 'requests', value: (s) => s.requests, format: (v) => (v ?? 0).toLocaleString(), worse: null },
  { header: 'Rate', sort: null, value: (s) => s.rate, format: (v) => formatRate(v ?? 0), worse: null },
  { header: 'Errors', sort: 'errors', value: (s) => s.errors, format: (v) => (v ?? 0).toLocaleString(), worse: 'up' },
  { header: 'Error rate', sort: 'errorRate', value: (s) => s.errorRate, format: (v) => (v === null ? '–' : formatPercent(v)), worse: 'up' },
  { header: 'p50', sort: 'p50', value: (s) => s.p50Ns, format: formatLatency, worse: 'up' },
  { header: 'p95', sort: 'p95', value: (s) => s.p95Ns, format: formatLatency, worse: 'up' },
  { header: 'p99', sort: 'p99', value: (s) => s.p99Ns, format: formatLatency, worse: 'up' },
]

/**
 * Services or operations with their numbers in the range and the change since the previous period. The headers sort
 * (on the server, the greatest first); rows without requests in the range come last.
 */
export function PerformanceTable({
  label,
  nameHeader,
  rows,
  sort,
  onSort,
  name,
  actions,
  selected,
}: {
  label: string
  nameHeader: string
  rows: PerformanceRow[]
  sort: PerformanceSort
  onSort: (sort: PerformanceSort) => void
  name: (row: PerformanceRow) => ReactNode
  actions?: (row: PerformanceRow) => ReactNode
  selected?: (row: PerformanceRow) => boolean
}) {
  return (
    <Table aria-label={label}>
      <TableHeader>
        <TableRow>
          <TableHead>{nameHeader}</TableHead>
          {columns.map((column) => (
            <SortableHead key={column.header} column={column} sort={sort} onSort={onSort} />
          ))}
          {actions && <TableHead className="sr-only">Actions</TableHead>}
        </TableRow>
      </TableHeader>
      <TableBody>
        {rows.map((row) => (
          <TableRow key={row.name ?? ''} data-state={selected?.(row) ? 'selected' : undefined}>
            <TableCell className="max-w-md truncate">{name(row)}</TableCell>
            {columns.map((column) => (
              <TableCell key={column.header} className="text-right align-top tabular-nums">
                <div>{column.format(column.value(row.current))}</div>
                <Trend current={column.value(row.current)} previous={column.value(row.previous)} worse={column.worse} format={column.format} />
              </TableCell>
            ))}
            {actions && <TableCell className="text-right">{actions(row)}</TableCell>}
          </TableRow>
        ))}
      </TableBody>
    </Table>
  )
}

/** The change since the previous period, red when for the worse and green when for the better; the previous value on hover. */
export function Trend({
  current,
  previous,
  worse,
  format,
}: {
  current: number | null
  previous: number | null
  worse: Worse
  format: (value: number | null) => string
}) {
  const { text, bad } = describeChange(change(current, previous), worse)
  if (!text) return null
  const tone = bad === null ? 'text-muted-foreground' : bad ? 'text-destructive' : 'text-emerald-600 dark:text-emerald-500'
  return (
    <div className={`text-xs ${tone}`} title={`Previous period: ${format(previous)}`}>
      <span>{text}</span>
      <span className="sr-only"> since the previous period ({format(previous)})</span>
    </div>
  )
}

function SortableHead({ column, sort, onSort }: { column: Column; sort: PerformanceSort; onSort: (sort: PerformanceSort) => void }) {
  if (column.sort === null) return <TableHead className="text-right">{column.header}</TableHead>
  const by = column.sort
  const active = sort === by
  return (
    <TableHead aria-sort={active ? 'descending' : undefined} className="text-right">
      <button
        type="button"
        className={`inline-flex items-center gap-1 hover:text-foreground ${active ? 'text-foreground' : ''}`}
        onClick={() => onSort(by)}
        title={`Sort by ${column.header.toLowerCase()}, the greatest first`}
      >
        {column.header}
        {active && <ArrowDown className="size-3.5" aria-hidden />}
      </button>
    </TableHead>
  )
}

/** The range read and the period it is compared with. */
export function RangeNote({ data }: { data: { from: string; to: string; previousFrom: string } }) {
  return (
    <p className="mt-1 text-xs text-muted-foreground tabular-nums">
      Requests starting {formatDateTime(data.from)} to {formatDateTime(data.to)}, compared with {formatDateTime(data.previousFrom)} to{' '}
      {formatDateTime(data.from)}
    </p>
  )
}
