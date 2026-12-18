import { createFileRoute } from '@tanstack/react-router'
import { AccessGate } from '@/components/role-gate'
import { ErrorsPage } from '@/components/errors-page'
import type { ErrorGroupSort, ErrorGroupStatusFilter } from '@/lib/api'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

/** `status` is the tab (unresolved when missing), `q` text in the title, type, culprit or fingerprint. */
export type ErrorsSearch = { status?: ErrorGroupStatusFilter; sort?: ErrorGroupSort; q?: string; service?: string } & TimeRange

const statuses: readonly ErrorGroupStatusFilter[] = ['resolved', 'ignored', 'all']
const sorts: readonly ErrorGroupSort[] = ['firstSeen', 'count']

/** The trimmed value (a number as text), or undefined when blank. */
const text = (value: unknown) => {
  const s = typeof value === 'string' ? value.trim() : typeof value === 'number' ? String(value) : ''
  return s || undefined
}

export const Route = createFileRoute('/errors/')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): ErrorsSearch => {
    const { status, sort, q, service } = search
    const { range, from, to } = parseTimeRange(search)
    return {
      status: statuses.find((s) => s === status),
      sort: sorts.find((s) => s === sort),
      q: text(q),
      service: text(service),
      range,
      from,
      to,
    }
  },
  component: () => (
    <AccessGate need="unfiltered">
      <ErrorsPage />
    </AccessGate>
  ),
})
