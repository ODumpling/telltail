import type { ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { authStateQuery, type Role } from '@/lib/api'
import { accessAllows, hasRole, type AccessNeed } from '@/lib/auth'

/** Renders `children` only for users with at least the `minimum` role; others get a short explanation (UI only: the server enforces). */
export function RoleGate({ minimum, children }: { minimum: Role; children: ReactNode }) {
  const { data } = useQuery(authStateQuery)
  if (hasRole(data, minimum)) return children
  return (
    <p role="alert" className="text-sm text-muted-foreground">
      Only {minimum === 'Admin' ? 'Admins' : `${minimum}s and Admins`} can use this page. Ask an Admin if you need
      access.
    </p>
  )
}

/** Renders `children` (a link to a page) only when the user's access policies allow what that page `need`s; others get nothing. */
export function IfAllowed({ need, children }: { need: AccessNeed; children: ReactNode }) {
  const { data } = useQuery(authStateQuery)
  return accessAllows(data, need) ? children : null
}

// Reads a row filter narrows: refused only for a hidden attribute they are made from (or a policy that can't be applied).
const narrowedByRowFilters: AccessNeed[] = ['servicePerformance', 'serviceMap', 'errors']

// Why the page is refused: a broken policy's own problem on the pages that say what they need of a policy (as the server
// does), else what of the policies refuses it.
function refusal(need: AccessNeed, problem: string | null, filtersRows: boolean): string {
  const ownReasons: AccessNeed[] = ['metrics', 'profiles', 'storage']
  if (problem) {
    return ownReasons.includes(need) ? problem : 'An access policy limits which events and spans you can read, so this page isn’t available to you.'
  }
  switch (need) {
    case 'metrics':
      return 'An access policy filters on more than where data was sent from (service, environment, resource attributes) and has no metric filter, so metrics aren’t available to you.'
    case 'profiles':
      return 'An access policy filters on more than where data was sent from (service, environment, resource attributes, time), so profiles aren’t available to you.'
    case 'storage':
      return 'Storage totals count everything stored, including what an access policy keeps from you, so this page isn’t available to you.'
    default:
      return filtersRows && !narrowedByRowFilters.includes(need)
        ? 'An access policy limits which events and spans you can read, so this page isn’t available to you.'
        : 'An access policy hides attributes this page is made from, so it isn’t available to you.'
  }
}

/**
 * Renders `children` only when the user's access policies allow what the page `need`s (`accessAllows`); others get a
 * short explanation (UI only: the server refuses the reads).
 */
export function AccessGate({ need, children }: { need: AccessNeed; children: ReactNode }) {
  const { data } = useQuery(authStateQuery)
  if (accessAllows(data, need)) return children
  return (
    <p role="alert" className="p-6 text-sm text-muted-foreground">
      {refusal(need, data?.user?.access?.problem ?? null, data?.user?.access?.filtersRows ?? false)}{' '}
      Ask an Admin if you need it.
    </p>
  )
}
