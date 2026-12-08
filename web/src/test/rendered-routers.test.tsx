import { expect, it, vi } from 'vitest'
import { renderApp, signedIn } from './render-app'
import { detachRenderedRouters } from './rendered-routers'

it('a route load that ends after the test does not reach the unmounted app (#302)', async () => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => (String(input).includes('/api/auth/state') ? signedIn() : Response.json([]))))
  const { router, unmount } = renderApp('/settings')
  await vi.waitFor(() => expect(router.state.status).toBe('idle'))
  unmount()
  detachRenderedRouters()
  // Let React finish the unmount's own effects, which also read `window`.
  await new Promise((resolve) => setTimeout(resolve, 50))

  // Once a test file's jsdom is torn down there is no `window`; the unmounted app's state setter would throw on it.
  vi.stubGlobal('window', undefined)
  try {
    await expect(router.navigate({ to: '/' })).resolves.toBeUndefined()
  } finally {
    vi.unstubAllGlobals()
  }
})
