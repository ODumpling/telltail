import { Outlet, useRouterState } from '@tanstack/react-router'
import { AppShell } from '@/components/app-shell'
import { ConsoleShell } from '@/components/console-shell'
import { isConsolePath, publicPaths } from '@/lib/auth'

/** The app shell around every page except sign-in and setup; the super-admins' console has one of its own. */
export function RootLayout() {
  // Decide by the rendered matches, not `location`: that changes before the outgoing page unmounts, which would
  // remount it (and refetch) outside the shell.
  const bare = useRouterState({ select: (state) => state.matches.some((m) => publicPaths.includes(m.fullPath)) })
  const inConsole = useRouterState({ select: (state) => state.matches.some((m) => isConsolePath(m.fullPath)) })
  if (bare) return <Outlet />
  const Shell = inConsole ? ConsoleShell : AppShell
  return (
    <Shell>
      <Outlet />
    </Shell>
  )
}
