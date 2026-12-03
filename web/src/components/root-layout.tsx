import { Outlet, useRouterState } from '@tanstack/react-router'
import { AppShell } from '@/components/app-shell'
import { publicPaths } from '@/lib/auth'

/** The app shell around every page except sign-in and setup. */
export function RootLayout() {
  // Decide by the rendered matches, not `location`: that changes before the outgoing page unmounts, which would
  // remount it (and refetch) outside the shell.
  const bare = useRouterState({ select: (state) => state.matches.some((m) => publicPaths.includes(m.fullPath)) })
  if (bare) return <Outlet />
  return (
    <AppShell>
      <Outlet />
    </AppShell>
  )
}
