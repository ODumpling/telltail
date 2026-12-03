import type { ReactNode } from 'react'
import { Link } from '@tanstack/react-router'
import { useQuery } from '@tanstack/react-query'
import { Bell, LayoutDashboard, ListTree, Radio, ScrollText, Settings, type LucideIcon } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { versionQuery } from '@/lib/api'

type NavItem = { to: string; label: string; icon: LucideIcon }

const navItems: NavItem[] = [
  { to: '/events', label: 'Events', icon: ScrollText },
  { to: '/traces', label: 'Traces', icon: ListTree },
  { to: '/signals', label: 'Signals', icon: Radio },
  { to: '/dashboards', label: 'Dashboards', icon: LayoutDashboard },
  { to: '/alerts', label: 'Alerts', icon: Bell },
  { to: '/settings', label: 'Settings', icon: Settings },
]

export function AppShell({ children }: { children: ReactNode }) {
  return (
    <div className="flex min-h-svh">
      <aside className="flex w-56 shrink-0 flex-col border-r bg-sidebar text-sidebar-foreground">
        <div className="flex h-14 items-center gap-2 px-4">
          <img src="/favicon.svg" alt="" className="size-6" />
          <span className="font-semibold tracking-tight">TellTail</span>
        </div>
        <nav aria-label="Main" className="flex flex-1 flex-col gap-0.5 px-2">
          {navItems.map(({ to, label, icon: Icon }) => (
            <Link
              key={to}
              to={to}
              className="flex items-center gap-2 rounded-md px-2 py-1.5 text-sm text-muted-foreground hover:bg-sidebar-accent hover:text-sidebar-accent-foreground focus-visible:outline-2 focus-visible:outline-ring"
              activeProps={{ className: 'bg-sidebar-accent text-sidebar-accent-foreground', 'aria-current': 'page' }}
            >
              <Icon className="size-4" aria-hidden />
              {label}
            </Link>
          ))}
        </nav>
        <div className="border-t px-4 py-3">
          <ServerVersionBadge />
        </div>
      </aside>
      <main className="min-w-0 flex-1">{children}</main>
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
