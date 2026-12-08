import { useCallback, useEffect, useRef } from 'react'

/**
 * A stable `mounted()` that says whether the component is still mounted. Check it before setting the component's
 * state (or calling a prop that sets its parent's) after an `await`, a `.then` or a hook-level `useMutation` callback:
 * those can settle after unmount, and once a test file's jsdom is gone a state setter throws on its missing `window`
 * (#306). Cache work (invalidating, `setQueryData`) still belongs outside the check.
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
