import { createFileRoute } from '@tanstack/react-router'
import { TracesPage } from '@/components/traces-page'
import type { TraceSort } from '@/lib/api'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

export type TracesSearch = { filter?: string; sort?: TraceSort } & TimeRange

export const Route = createFileRoute('/traces/')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): TracesSearch => {
    const { filter, sort } = search
    const { range, from, to } = parseTimeRange(search)
    return {
      filter:
        (typeof filter === 'string' && filter.trim()) || typeof filter === 'number' || typeof filter === 'boolean'
          ? String(filter)
          : undefined,
      sort: sort === 'duration' ? 'duration' : undefined,
      range,
      from,
      to,
    }
  },
  component: TracesPage,
})
