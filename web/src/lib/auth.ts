import type { AuthState, Role } from '@/lib/api'

/** Pages shown without the app shell, to signed-out users. */
export const publicPaths = ['/login', '/setup']

/** Only same-app paths are followed after sign-in; anything else (other origins, `//host`) goes home. */
export function safeRedirect(target: unknown): string | undefined {
  if (typeof target !== 'string' || !target.startsWith('/') || target.startsWith('//') || target.startsWith('/\\')) return undefined
  return target === '/' || target.startsWith('/login') || target.startsWith('/setup') ? undefined : target
}

const rank: Record<Role, number> = { Viewer: 0, Editor: 1, Admin: 2 }

/**
 * Whether the session's role allows what `minimum` can do (Admin > Editor > Viewer). Sign-in turned off (local dev)
 * allows everything. Only for hiding UI: the server enforces roles on every API.
 */
export function hasRole(auth: AuthState | null | undefined, minimum: Role): boolean {
  if (!auth) return false
  if (!auth.enabled) return true
  const role = auth.user?.role
  return !!role && rank[role] >= rank[minimum]
}
