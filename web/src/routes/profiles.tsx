import { createFileRoute } from '@tanstack/react-router'
import { AccessGate } from '@/components/role-gate'
import { ProfilesPage } from '@/components/profiles-page'
import { parseTimeRange, type TimeRange } from '@/lib/time-range'

/**
 * `service`: one service's profiles (all when unset); `type`: `sample type:unit` (picked from the types in the range
 * when unset); `traceId`/`spanId`: only samples linked to that trace or span (from a span's "View profile");
 * `range`/`from`/`to`: the time range.
 */
export type ProfilesSearch = { service?: string; type?: string; traceId?: string; spanId?: string } & TimeRange

const text = (value: unknown) => (typeof value === 'string' && value.trim() ? value : undefined)
const hexId = (value: unknown, digits: number) =>
  typeof value === 'string' && new RegExp(`^[0-9a-f]{${digits}}$`, 'i').test(value) ? value.toLowerCase() : undefined

export const Route = createFileRoute('/profiles')({
  // Every key is set, even to undefined: the router passes unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): ProfilesSearch => {
    const { range, from, to } = parseTimeRange(search)
    return {
      service: text(search.service),
      type: text(search.type),
      traceId: hexId(search.traceId, 32),
      spanId: hexId(search.spanId, 16),
      // No range: the last hour.
      range: range ?? (from || to ? undefined : '1h'),
      from,
      to,
    }
  },
  component: () => (
    <AccessGate need="unfiltered">
      <ProfilesPage />
    </AccessGate>
  ),
})
