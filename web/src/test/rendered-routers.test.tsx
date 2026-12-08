import { expect, it, vi } from 'vitest'
import { renderApp, signedIn } from './render-app'
import { detachRenderedRouters } from './rendered-routers'

it('a route load still in flight when the test ends does not reach the unmounted app (#302)', async () => {
  // Hold the root route's auth check, so the first load is still running at unmount and no page's queries mount.
  let answer!: (response: Response) => void
  const authState = new Promise<Response>((resolve) => (answer = resolve))
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => (String(input).includes('/api/auth/state') ? authState : Response.json([]))))
  const { router, unmount } = renderApp('/settings')
  await vi.waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalledWith('/api/auth/state', expect.anything()))
  expect(router.state.status).toBe('pending')

  unmount()
  detachRenderedRouters()
  // Once a test file's jsdom is torn down there is no `window`; the unmounted app's state setter would throw on it.
  vi.stubGlobal('window', undefined)
  try {
    answer(signedIn())
    // The redirect to /settings/api-keys imports that page on first use; give a cold CI run time for it.
    await vi.waitFor(() => expect(router.state.status).toBe('idle'), { timeout: 5000 })
    expect(router.state.location.pathname).toMatch(/^\/settings/)
  } finally {
    vi.unstubAllGlobals()
  }
})
