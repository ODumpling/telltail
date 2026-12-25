import { createFileRoute } from '@tanstack/react-router'
import { AccessGate } from '@/components/role-gate'
import { ServicesPage } from '@/components/services-page'
import type { PerformanceSort } from '@/lib/api'
import { parsePerformanceSort } from '@/lib/service-performance'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

export type ServicesSearch = { sort?: PerformanceSort } & TimeRange

export const Route = createFileRoute('/services/')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): ServicesSearch => {
    const { range, from, to } = parseTimeRange(search)
    return { sort: parsePerformanceSort(search.sort), range, from, to }
  },
  component: () => (
    <AccessGate need="servicePerformance">
      <ServicesPage />
    </AccessGate>
  ),
})
