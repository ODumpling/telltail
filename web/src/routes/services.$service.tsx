import { createFileRoute } from '@tanstack/react-router'
import { AccessGate } from '@/components/role-gate'
import { ServicePage } from '@/components/service-page'
import type { PerformanceSort } from '@/lib/api'
import { parsePerformanceSort } from '@/lib/service-performance'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

export type ServiceSearch = { operation?: string; sort?: PerformanceSort } & TimeRange

export const Route = createFileRoute('/services/$service')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): ServiceSearch => {
    const { range, from, to } = parseTimeRange(search)
    // Any operation name, also one the router parsed as a number or boolean; a blank one is every operation.
    const { operation } = search
    return {
      operation: ['string', 'number', 'boolean'].includes(typeof operation) && String(operation) !== '' ? String(operation) : undefined,
      sort: parsePerformanceSort(search.sort),
      range,
      from,
      to,
    }
  },
  component: function ServiceRoute() {
    const { service } = Route.useParams()
    // Keyed so the page's state resets when another service opens.
    return (
      <AccessGate need="servicePerformance">
        <ServicePage key={service} service={service} />
      </AccessGate>
    )
  },
})
