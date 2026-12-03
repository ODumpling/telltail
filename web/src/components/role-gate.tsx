import type { ReactNode } from 'react'
import { useQuery } from '@tanstack/react-query'
import { authStateQuery, type Role } from '@/lib/api'
import { hasRole } from '@/lib/auth'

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
