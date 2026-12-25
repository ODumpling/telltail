import { describe, expect, it } from 'vitest'
import { errorGroupRange } from '@/lib/time-range'

describe('errorGroupRange', () => {
  const now = Date.parse('2026-12-10T12:00:00Z')

  it('keeps the default range for a recent event', () => {
    expect(errorGroupRange('2026-12-10T01:00:00Z', now)).toEqual({})
    expect(errorGroupRange('not a time', now)).toEqual({})
  })

  it('opens on the day around an older event, never past now', () => {
    expect(errorGroupRange('2026-12-07T08:00:00Z', now)).toEqual({ from: '2026-12-06T20:00:00.000Z', to: '2026-12-07T20:00:00.000Z' })
    expect(errorGroupRange('2026-12-09T11:30:00Z', now)).toEqual({ from: '2026-12-08T23:30:00.000Z', to: '2026-12-09T23:30:00.000Z' })
  })

  it('opens on the day around an event stamped ahead of this clock', () => {
    expect(errorGroupRange('2026-12-10T12:05:00Z', now)).toEqual({ from: '2026-12-10T00:05:00.000Z', to: '2026-12-11T00:05:00.000Z' })
  })
})
