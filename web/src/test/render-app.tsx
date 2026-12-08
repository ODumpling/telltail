import { QueryClientProvider } from '@tanstack/react-query'
import { RouterProvider, createMemoryHistory, createRouter } from '@tanstack/react-router'
import { render } from '@testing-library/react'
import type { Role } from '@/lib/api'
import { createQueryClient } from '@/lib/query-client'
import { searchSerialization } from '@/lib/search'
import { routeTree } from '@/routeTree.gen'
import { trackRenderedRouter } from './rendered-routers'

/** Renders the full app (router + query client) at the given path; returns the router too, to check where it went. */
export function renderApp(path = '/') {
  const queryClient = createQueryClient({ onUnauthorized: () => void router.invalidate(), retry: false })
  const router = createRouter({
    routeTree,
    context: { queryClient },
    history: createMemoryHistory({ initialEntries: [path] }),
    ...searchSerialization,
  })
  trackRenderedRouter(router)
  return {
    router,
    queryClient,
    ...render(
      <QueryClientProvider client={queryClient}>
        <RouterProvider router={router} />
      </QueryClientProvider>,
    ),
  }
}

/** `/api/auth/state` for a signed-in user named after their role in lower case. */
export const signedInAs = (role: Role) =>
  Response.json({ enabled: true, setupRequired: false, user: { userName: role.toLowerCase(), role } })

/** `/api/auth/state` for the signed-in admin. */
export const signedIn = () => signedInAs('Admin')
