import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClientProvider } from '@tanstack/react-query'
import { RouterProvider, createRouter } from '@tanstack/react-router'
import { createQueryClient } from '@/lib/query-client'
import { searchSerialization } from '@/lib/search'
import { routeTree } from './routeTree.gen'
import './index.css'

const queryClient = createQueryClient({ onUnauthorized: () => void router.invalidate() })
const router = createRouter({ routeTree, context: { queryClient }, ...searchSerialization })

declare module '@tanstack/react-router' {
  interface Register {
    router: typeof router
  }
}

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <QueryClientProvider client={queryClient}>
      <RouterProvider router={router} />
    </QueryClientProvider>
  </StrictMode>,
)
