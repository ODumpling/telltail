import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { RouterProvider, createRouter } from '@tanstack/react-router'
import { shouldRetry } from '@/lib/api'
import { searchSerialization } from '@/lib/search'
import { routeTree } from './routeTree.gen'
import './index.css'

const queryClient = new QueryClient({ defaultOptions: { queries: { retry: shouldRetry } } })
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
