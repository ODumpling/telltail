import { Link, Outlet } from '@tanstack/react-router'

const sections = [
  { to: '/settings/api-keys', label: 'API keys' },
  { to: '/settings/retention', label: 'Retention' },
  { to: '/settings/storage', label: 'Storage' },
] as const

export function SettingsLayout() {
  return (
    <div className="flex flex-col gap-6 p-6">
      <div>
        <h1 className="text-xl font-semibold tracking-tight">Settings</h1>
        <nav aria-label="Settings" className="mt-3 flex gap-1 border-b">
          {sections.map(({ to, label }) => (
            <Link
              key={to}
              to={to}
              className="-mb-px border-b-2 px-3 py-2 text-sm hover:text-foreground focus-visible:outline-2 focus-visible:outline-ring"
              activeProps={{ className: 'border-primary text-foreground', 'aria-current': 'page' }}
              inactiveProps={{ className: 'border-transparent text-muted-foreground' }}
            >
              {label}
            </Link>
          ))}
        </nav>
      </div>
      <Outlet />
    </div>
  )
}
