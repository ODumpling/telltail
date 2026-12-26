import type { QueryClient } from '@tanstack/react-query'
import { createRootRouteWithContext, redirect } from '@tanstack/react-router'
import { PlaceholderPage } from '@/components/placeholder-page'
import { RootLayout } from '@/components/root-layout'
import { authStateQuery } from '@/lib/api'
import { consoleHome, consoleTwoFactorPath, isConsolePath, publicPaths, safeRedirect } from '@/lib/auth'

export const Route = createRootRouteWithContext<{ queryClient: QueryClient }>()({
  // Fresh install → /setup; signed out → /login (back to where they were after); signed in → away from both. The
  // super-admins' console has pages of its own, and only those.
  beforeLoad: async ({ context, location }) => {
    // Server unreachable: render the shell, which says so.
    const auth = await context.queryClient.ensureQueryData(authStateQuery).catch(() => null)
    if (!auth) return
    const onPublicPage = publicPaths.includes(location.pathname)
    const onConsolePage = isConsolePath(location.pathname)
    if (auth.console?.user) {
      if (!onConsolePage) throw redirect({ to: consoleHome })
      // Where two-factor sign-in is required and they haven't set it up, nothing else works until they have.
      if (auth.console.user.twoFactorSetupRequired && location.pathname !== consoleTwoFactorPath) throw redirect({ to: consoleTwoFactorPath })
    } else if (auth.enabled && auth.setupRequired) {
      if (location.pathname !== '/setup') throw redirect({ to: '/setup' })
    } else if (auth.enabled && !auth.user) {
      if (location.pathname !== '/login') {
        throw redirect({ to: '/login', search: { redirect: safeRedirect(location.href) } })
      }
    } else if (onPublicPage || onConsolePage) {
      throw redirect({ to: '/' })
    }
  },
  component: RootLayout,
  notFoundComponent: () => <PlaceholderPage title="Not found" description="This page does not exist." />,
})
