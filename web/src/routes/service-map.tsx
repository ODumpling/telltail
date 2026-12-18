import { createFileRoute } from '@tanstack/react-router'
import { AccessGate } from '@/components/role-gate'
import { ServiceMapPage } from '@/components/service-map-page'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

export type ServiceMapSearch = TimeRange

export const Route = createFileRoute('/service-map')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): ServiceMapSearch => {
    const { range, from, to } = parseTimeRange(search)
    return { range, from, to }
  },
  component: () => (
    <AccessGate need="serviceMap">
      <ServiceMapPage />
    </AccessGate>
  ),
})
