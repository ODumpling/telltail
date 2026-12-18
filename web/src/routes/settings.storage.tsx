import { createFileRoute } from '@tanstack/react-router'
import { AccessGate } from '@/components/role-gate'
import { StoragePage } from '@/components/storage-page'
import { isUsageBreakdown, isUsageRange, type StorageSearch } from '@/lib/storage-usage'

export const Route = createFileRoute('/settings/storage')({
  // The usage breakdown's range, grouping and sort (Admins). Every key is set, even to undefined: the router passes
  // unvalidated raw values through otherwise.
  validateSearch: (search: Record<string, unknown>): StorageSearch => ({
    range: isUsageRange(search.range) ? search.range : undefined,
    by: isUsageBreakdown(search.by) ? search.by : undefined,
    sort: search.sort === 'events' ? 'events' : undefined,
  }),
  component: () => (
    <AccessGate need="unfiltered">
      <StoragePage />
    </AccessGate>
  ),
})
