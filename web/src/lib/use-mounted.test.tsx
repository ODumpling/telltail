import { StrictMode } from 'react'
import { renderHook } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { useMounted } from './use-mounted'

describe('useMounted', () => {
  it('is true while mounted and false after unmount', () => {
    const { result, unmount } = renderHook(() => useMounted())
    const mounted = result.current

    expect(mounted()).toBe(true)
    unmount()
    expect(mounted()).toBe(false)
  })

  it('returns the same function on every render', () => {
    const { result, rerender } = renderHook(() => useMounted())
    const first = result.current

    rerender()

    expect(result.current).toBe(first)
  })

  it('is mounted again after StrictMode’s simulated remount', () => {
    const { result, unmount } = renderHook(() => useMounted(), { wrapper: StrictMode })

    expect(result.current()).toBe(true)
    unmount()
    expect(result.current()).toBe(false)
  })
})
