import { useId, useState, type ReactNode } from 'react'
import { Link, useNavigate } from '@tanstack/react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Activity, Bell, Bug, ChartLine, Flame, Gauge, Layers, LayoutDashboard, ListTree, LogOut, Mail, Network, ScrollText, Settings, type LucideIcon } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { authStateQuery, logout, versionQuery } from '@/lib/api'
import { accessAllows, hasRole, signedOut, type AccessNeed } from '@/lib/auth'
import { useMounted } from '@/lib/use-mounted'
import { useWorkspace } from '@/lib/workspaces'

// `need`: shown only when the user's access policies allow what the page reads (`accessAllows`).
export type NavItem = { to: string; label: string; icon: LucideIcon; need?: AccessNeed }

const navItems: NavItem[] = [
  { to: '/events', label: 'Events', icon: ScrollText },
  { to: '/traces', label: 'Traces', icon: ListTree },
  { to: '/errors', label: 'Errors', icon: Bug, need: 'errors' },
  { to: '/services', label: 'Services', icon: Gauge, need: 'servicePerformance' },
  { to: '/service-map', label: 'Service map', icon: Network, need: 'serviceMap' },
  { to: '/metrics', label: 'Metrics', icon: ChartLine, need: 'metrics' },
  { to: '/profiles', label: 'Profiles', icon: Flame, need: 'profiles' },
  { to: '/dashboards', label: 'Dashboards', icon: LayoutDashboard },
  { to: '/workspaces', label: 'Workspaces', icon: Layers },
  { to: '/alerts', label: 'Alerts', icon: Bell },
  { to: '/reports', label: 'Reports', icon: Mail },
  { to: '/checks', label: 'Checks', icon: Activity, need: 'httpChecks' },
  { to: '/settings', label: 'Settings', icon: Settings },
]

export function AppShell({ children }: { children: ReactNode }) {
  const { data: auth } = useQuery(authStateQuery)
  return (
    <Shell
      items={navItems.filter(({ need }) => !need || accessAllows(auth, need))}
      header={<WorkspaceSwitcher />}
      account={<SignedInUser />}
    >
      {children}
    </Shell>
  )
}

/** The sidebar (the product's name, `header`, navigation, who is signed in) beside the page. */
export function Shell({
  items,
  exact = false,
  header,
  account,
  children,
}: {
  items: NavItem[]
  /** Only the page itself marks its link as current, not the pages below it. */
  exact?: boolean
  header?: ReactNode
  account: ReactNode
  children: ReactNode
}) {
  return (
    <div className="flex min-h-svh">
      <aside className="flex w-56 shrink-0 flex-col border-r bg-sidebar text-sidebar-foreground">
        <div className="flex h-14 items-center gap-2 px-4">
          <img src="/favicon.svg" alt="" className="size-6" />
          <span className="font-semibold tracking-tight">TellTail</span>
        </div>
        {header}
        <nav aria-label="Main" className="flex flex-1 flex-col gap-0.5 px-2">
          {items.map(({ to, label, icon: Icon }) => (
            <Link
              key={to}
              to={to}
              activeOptions={exact ? { exact: true } : undefined}
              className="flex items-center gap-2 rounded-md px-2 py-1.5 text-sm text-muted-foreground hover:bg-sidebar-accent hover:text-sidebar-accent-foreground focus-visible:outline-2 focus-visible:outline-ring"
              activeProps={{ className: 'bg-sidebar-accent text-sidebar-accent-foreground', 'aria-current': 'page' }}
            >
              <Icon className="size-4" aria-hidden />
              {label}
            </Link>
          ))}
        </nav>
        <div className="flex flex-col gap-2 border-t px-4 py-3">
          {account}
          <ServerVersionBadge />
        </div>
      </aside>
      <main className="min-w-0 flex-1">{children}</main>
    </div>
  )
}

/**
 * Chooses the workspace whose signals, dashboards and saved queries the pages list (this browser only); "All" lists
 * everything.
 */
function WorkspaceSwitcher() {
  const id = useId()
  const { data: auth } = useQuery(authStateQuery)
  const { workspaces, current, choose } = useWorkspace()
  if (!hasRole(auth, 'Viewer')) return null
  const shared = workspaces?.filter((w) => w.shared) ?? []
  const personal = workspaces?.filter((w) => !w.shared) ?? []

  return (
    <div className="flex flex-col gap-1 px-4 pb-3">
      <label htmlFor={id} className="text-xs text-muted-foreground">
        Workspace
      </label>
      <select
        id={id}
        className="h-8 w-full rounded-md border bg-background px-2 text-sm"
        value={current?.id ?? ''}
        onChange={(e) => choose(e.target.value ? Number(e.target.value) : null)}
      >
        <option value="">All</option>
        {shared.length > 0 && (
          <optgroup label="Shared">
            {shared.map((w) => (
              <option key={w.id} value={w.id}>
                {w.title}
              </option>
            ))}
          </optgroup>
        )}
        {personal.length > 0 && (
          <optgroup label="Personal">
            {personal.map((w) => (
              <option key={w.id} value={w.id}>
                {w.title}
              </option>
            ))}
          </optgroup>
        )}
      </select>
    </div>
  )
}

function SignedInUser() {
  const { data } = useQuery(authStateQuery)
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  if (!data?.user) return null

  const signedOutHere = async () => {
    // Not signed straight back in by the login page's automatic Windows sign-in.
    signedOut.set(true)
    // Cached data is dropped at the next sign-in; clearing it now would make the page refetch (and 401) before it unmounts.
    queryClient.setQueryData(authStateQuery.queryKey, { ...data, user: null })
    await navigate({ to: '/login' })
  }

  return <SignedInAs name={data.user.userName} role={data.user.role} signOut={logout} onSignedOut={signedOutHere} />
}

/** Who is signed in, with a button that ends the session (`signOut`) and goes on (`onSignedOut`). */
export function SignedInAs({
  name,
  role,
  signOut,
  onSignedOut,
}: {
  name: string
  role: string | null
  signOut: () => Promise<void>
  onSignedOut: () => Promise<void>
}) {
  const [failed, setFailed] = useState(false)
  const mounted = useMounted()
  const end = async () => {
    try {
      await signOut()
    } catch {
      if (mounted()) setFailed(true)
      return
    }
    await onSignedOut()
  }

  return (
    <div className="flex flex-col gap-1">
      <div className="flex items-center justify-between gap-2">
        <span className="flex min-w-0 flex-col" title={`Signed in as ${name}`}>
          <span className="truncate text-sm">{name}</span>
          {role && <span className="text-xs text-muted-foreground">{role}</span>}
        </span>
        <Button variant="ghost" size="sm" onClick={() => void end()}>
          <LogOut aria-hidden />
          Sign out
        </Button>
      </div>
      {failed && (
        <p role="alert" className="text-xs text-destructive">
          Sign out failed. Try again.
        </p>
      )}
    </div>
  )
}

export function ServerVersionBadge() {
  const { data, isPending, isError } = useQuery(versionQuery)
  const text = isPending ? 'Connecting…' : isError ? 'Server unreachable' : `v${data.version}`
  return (
    <Badge
      variant={isError ? 'destructive' : 'outline'}
      title={data?.commit ? `Server version (commit ${data.commit})` : 'Server version'}
      className="max-w-full font-mono"
    >
      <span className="truncate" data-testid="server-version">
        {text}
      </span>
    </Badge>
  )
}
