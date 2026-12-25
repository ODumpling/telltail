import type { AuthState, Role, SourcedRead } from '@/lib/api'

/** Pages shown without the app shell, to signed-out users. */
export const publicPaths = ['/login', '/setup']

/** Where the super-admins' console is, on its own host (`AuthState.console`); no other host has these pages. */
export const consoleHome = '/tenants'

/**
 * Whether a same-app path (its query included) is one of the console's pages: as the server's check, no `\` and no `.`
 * or `..` segment (`%2e` too), which would resolve to a page outside them.
 */
export const isConsolePath = (path: string) =>
  /^\/tenants(?:[/?#]|$)/.test(path) &&
  !(path.split(/[?#]/)[0] ?? '').split('/').some((segment) => /^(?:\.|%2e){1,2}$/i.test(segment)) &&
  !(path.split(/[?#]/)[0] ?? '').includes('\\')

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

/**
 * What a feature reads, for access policies: `unfiltered`, what a row filter can't narrow (error groups, service
 * performance, the service map, profiles, storage totals); `unrestricted`, what no policy applies to (metrics); a
 * `SourcedRead`, what is also refused when a policy hides an attribute it is made from.
 */
export type AccessNeed = 'unfiltered' | 'unrestricted' | SourcedRead

/**
 * Whether the signed-in user's access policies let them use a feature that `need`s it: an Admin, a user no policy
 * applies to, and everyone with sign-in off can. Only for hiding UI: the server refuses the reads.
 */
export function accessAllows(auth: AuthState | null | undefined, need: AccessNeed): boolean {
  const access = auth?.user?.access
  if (!access) return true
  if (need === 'unrestricted' || access.filtersRows || access.problem) return false
  return need === 'unfiltered' || !access.refused.includes(need)
}

const signedOutKey = 'telltail.signed-out'

/**
 * Whether this tab signed out (and hasn't signed in since): the login page then doesn't start Windows sign-in on its own,
 * which would sign the user straight back in. Storage may be unavailable (private windows, blocked site data): then it
 * is never set, and signing out may sign straight back in with `autoSignIn`.
 */
export const signedOut = {
  get: (): boolean => {
    try {
      return sessionStorage.getItem(signedOutKey) === '1'
    } catch {
      return false
    }
  },
  set: (value: boolean): void => {
    try {
      if (value) sessionStorage.setItem(signedOutKey, '1')
      else sessionStorage.removeItem(signedOutKey)
    } catch {
      // Nothing to remember it in.
    }
  },
}

/** Full-page navigation (to a sign-in endpoint); an object so tests can replace it. */
export const browser = {
  assign: (href: string): void => window.location.assign(href),
}
