import { MutationCache, QueryCache, QueryClient } from '@tanstack/react-query'
import { UnauthorizedError, shouldRetry } from '@/lib/api'

/**
 * The app's query client. A 401 from any query or mutation means the session ended: cached data is dropped and
 * `onUnauthorized` (re-running the router's root guard) sends the user to sign in.
 */
export function createQueryClient({ onUnauthorized, retry = shouldRetry }: { onUnauthorized: () => void; retry?: typeof shouldRetry | false }) {
  const onError = (error: Error) => {
    if (!(error instanceof UnauthorizedError)) return
    queryClient.clear()
    onUnauthorized()
  }
  const queryClient = new QueryClient({
    queryCache: new QueryCache({ onError }),
    mutationCache: new MutationCache({ onError }),
    defaultOptions: { queries: { retry } },
  })
  return queryClient
}
