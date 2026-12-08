import type { AnyRouter } from '@tanstack/react-router'

const rendered = new Set<AnyRouter>()

/** Remembers a router `renderApp` mounted, so `detachRenderedRouters` can let go of it after the test. */
export function trackRenderedRouter(router: AnyRouter) {
  rendered.add(router)
}

/**
 * After unmount, hands each rendered router back its own React-free `startTransition`.
 * A route load still in flight when a test ends would otherwise call the unmounted
 * `<Transitioner>`'s state setter, and once the file's jsdom is torn down that throws
 * "window is not defined" as an unhandled error, failing the run (#302).
 */
export function detachRenderedRouters() {
  for (const router of rendered) {
    router.startTransition = async (fn) => {
      fn()
      return false
    }
  }
  rendered.clear()
}
