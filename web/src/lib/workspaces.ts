import { useSyncExternalStore } from 'react'
import { useQuery } from '@tanstack/react-query'
import { authStateQuery, workspacesQuery, type AuthState, type SavedQuery, type Workspace, type WorkspaceInput } from '@/lib/api'

/**
 * The workspace chosen in this browser: a workspace id, `'all'` (none: everything is listed), or undefined (never
 * chosen: start in the user's default). Kept in localStorage per user, so switching applies to this browser only.
 */
export type WorkspaceChoice = number | 'all' | undefined

const listeners = new Set<() => void>()
// What was chosen, by storage key: storage can fail (private mode, blocked), so the choice also lives here.
const memory = new Map<string, WorkspaceChoice>()

const storageKey = (auth: AuthState | undefined) => `telltail.workspace:${auth?.enabled ? (auth.user?.userName ?? '') : ''}`

function read(key: string): WorkspaceChoice {
  if (memory.has(key)) return memory.get(key)
  try {
    const value = window.localStorage.getItem(key)
    if (value === 'all') return 'all'
    const id = Number(value)
    return value && Number.isSafeInteger(id) && id > 0 ? id : undefined
  } catch {
    return undefined
  }
}

function write(key: string, choice: Exclude<WorkspaceChoice, undefined>) {
  memory.set(key, choice)
  try {
    window.localStorage.setItem(key, String(choice))
  } catch {
    // Kept in memory for this page only.
  }
  listeners.forEach((listener) => listener())
}

function subscribe(listener: () => void) {
  listeners.add(listener)
  const onStorage = (e: StorageEvent) => {
    if (e.key?.startsWith('telltail.workspace:')) {
      memory.delete(e.key)
      listener()
    }
  }
  window.addEventListener('storage', onStorage)
  return () => {
    listeners.delete(listener)
    window.removeEventListener('storage', onStorage)
  }
}

/**
 * The workspace in use: the one chosen in this browser if the user still sees it, else their default, else none
 * (null: everything listed). `choose(null)` picks none.
 */
export function resolveWorkspace(choice: WorkspaceChoice, workspaces: Workspace[] | undefined): Workspace | null {
  if (!workspaces || choice === 'all') return null
  return (choice !== undefined && workspaces.find((w) => w.id === choice)) || workspaces.find((w) => w.isDefault) || null
}

export function useWorkspace(): {
  workspaces: Workspace[] | undefined
  current: Workspace | null
  choose: (id: number | null) => void
} {
  const { data: auth } = useQuery(authStateQuery)
  const { data: workspaces } = useQuery(workspacesQuery)
  const key = storageKey(auth)
  const choice = useSyncExternalStore(subscribe, () => read(key))
  return {
    workspaces,
    current: resolveWorkspace(choice, workspaces),
    choose: (id) => write(key, id ?? 'all'),
  }
}

/** Where a saved query runs: the Events page for event filters and `select` queries, the Traces page for span filters. */
export function savedQueryLink(query: SavedQuery): { to: '/events' | '/traces'; search: { filter: string } } {
  return { to: query.kind === 'traces' ? '/traces' : '/events', search: { filter: query.query } }
}

/** What an update sends to keep `workspace` as it is, for changing one list. */
export const workspaceInput = (workspace: Workspace): WorkspaceInput => ({
  title: workspace.title,
  signalIds: workspace.signalIds,
  dashboardIds: workspace.dashboardIds,
  queries: workspace.queries,
})

/** Forgets every choice kept in memory (tests). */
export function resetWorkspaceChoices() {
  memory.clear()
}
