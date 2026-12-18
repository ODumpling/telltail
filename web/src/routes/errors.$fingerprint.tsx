import { createFileRoute } from '@tanstack/react-router'
import { AccessGate } from '@/components/role-gate'
import { ErrorGroupPage } from '@/components/error-group-page'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

export const Route = createFileRoute('/errors/$fingerprint')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): TimeRange => {
    const { range, from, to } = parseTimeRange(search)
    return { range, from, to }
  },
  component: function ErrorGroupRoute() {
    const { fingerprint } = Route.useParams()
    return (
      <AccessGate need="unfiltered">
        <ErrorGroupPage key={fingerprint} fingerprint={fingerprint.toLowerCase()} />
      </AccessGate>
    )
  },
})
