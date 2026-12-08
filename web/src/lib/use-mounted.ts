import { useCallback, useEffect, useRef } from 'react'

/**
 * A stable `mounted()` that says whether the component is still mounted. Check it before setting the component's
 * state after an `await` or a `.then` in an event handler or effect: those can settle after unmount, and once a test
 * file's jsdom is gone a state setter throws on its missing `window` (#306).
 *
 * It is set by a passive effect, so it is false during render, in layout effects before the first mount, and while the
 * component is hidden inside `<Activity>` (whose effects are cleaned up). Use it only after an async boundary.
 */
export function useMounted(): () => boolean {
  const mounted = useRef(false)
  useEffect(() => {
    mounted.current = true
    return () => {
      mounted.current = false
    }
  }, [])
  return useCallback(() => mounted.current, [])
}
