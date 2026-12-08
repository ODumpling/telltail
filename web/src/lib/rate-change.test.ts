import { describe, expect, it, vi } from 'vitest'
import { parseJson } from '@/lib/json'
import {
  baselineWindow,
  changeClause,
  displayValue,
  formatChange,
  formatRatio,
  formatShare,
  overlapNote,
  type RateChange,
  type RateChangeProperty,
} from '@/lib/rate-change'

const property = (p: Partial<RateChangeProperty>): RateChangeProperty => ({ name: 'x', builtIn: null, path: null, resource: null, ...p })

const change = (p: Partial<RateChange>): RateChange => ({
  property: property({ builtIn: 'Level', name: '@Level' }),
  value: 'Error',
  label: null,
  events: 12,
  baselineEvents: 0,
  share: 0.6,
  baselineShare: 0,
  change: 0.6,
  ratio: null,
  zScore: null,
  significant: true,
  ...p,
})

describe('baselineWindow', () => {
  const spike = { from: '2026-12-03T10:10:00.000Z', to: '2026-12-03T10:15:00.000Z' }
  const shown = { from: '2026-12-03T10:00:00.000Z', to: '2026-12-03T11:00:00.000Z' }

  it('is the period as long just before the spike, or a day or week earlier, or the range shown', () => {
    expect(baselineWindow('previous', spike, shown)).toEqual({ from: '2026-12-03T10:05:00.000Z', to: '2026-12-03T10:10:00.000Z' })
    expect(baselineWindow('day', spike, shown)).toEqual({ from: '2026-12-02T10:10:00.000Z', to: '2026-12-02T10:15:00.000Z' })
    expect(baselineWindow('week', spike, shown)).toEqual({ from: '2026-11-26T10:10:00.000Z', to: '2026-11-26T10:15:00.000Z' })
    expect(baselineWindow('range', spike, shown)).toEqual(shown)
  })

  // GPT Sol r6: within one millisecond, Date.parse gave the spike no length, and Compare sent an empty baseline.
  it('moves windows exactly, to 100 ns, when they are finer than a millisecond', () => {
    const tiny = { from: '2026-12-03T10:10:00.0001Z', to: '2026-12-03T10:10:00.0009Z' }
    expect(baselineWindow('previous', tiny, shown)).toEqual({ from: '2026-12-03T10:09:59.9993Z', to: '2026-12-03T10:10:00.0001Z' })
    expect(baselineWindow('day', tiny, shown)).toEqual({ from: '2026-12-02T10:10:00.0001Z', to: '2026-12-02T10:10:00.0009Z' })
    // Across a millisecond: 1.5 ms back, borrowing from the millisecond.
    const across = { from: '2026-12-03T10:10:00.0012Z', to: '2026-12-03T10:10:00.0027Z' }
    expect(baselineWindow('previous', across, shown)).toEqual({ from: '2026-12-03T10:09:59.9997Z', to: '2026-12-03T10:10:00.0012Z' })
  })

  it('keeps the local time of day across a daylight saving change', () => {
    vi.stubEnv('TZ', 'America/New_York')
    try {
      // 10:00-11:00 EDT on 8 March 2026, the day clocks went forward: a day and a week earlier are 10:00 EST (an hour
      // later in UTC), not 09:00.
      const sunday = { from: '2026-03-08T14:00:00.000Z', to: '2026-03-08T15:00:00.000Z' }
      expect(baselineWindow('day', sunday, shown)).toEqual({ from: '2026-03-07T15:00:00.000Z', to: '2026-03-07T16:00:00.000Z' })
      expect(baselineWindow('week', sunday, shown)).toEqual({ from: '2026-03-01T15:00:00.000Z', to: '2026-03-01T16:00:00.000Z' })
      // 02:50-03:10 EDT on 9 March: 02:50 on 8 March was skipped (02:00 became 03:00), so the day before starts at 03:50
      // EDT and is as long as the spike (not 03:50-03:10, which the server refuses).
      const monday = { from: '2026-03-09T06:50:00.000Z', to: '2026-03-09T07:10:00.000Z' }
      expect(baselineWindow('day', monday, shown)).toEqual({ from: '2026-03-08T07:50:00.000Z', to: '2026-03-08T08:10:00.000Z' })
      expect(baselineWindow('week', monday, shown)).toEqual({ from: '2026-03-02T07:50:00.000Z', to: '2026-03-02T08:10:00.000Z' })
    } finally {
      vi.unstubAllEnvs()
    }
  })
})

describe('changeClause', () => {
  it('names built-ins, attribute paths and resource keys with the shared filter helpers', () => {
    expect(changeClause(change({}))).toBe("@Level = 'Error'")
    expect(changeClause(change({ property: property({ builtIn: 'EventType' }), value: 3735928559, label: 'Upstream {Code} failed' }))).toBe(
      '@EventType = 3735928559',
    )
    expect(changeClause(change({ property: property({ path: ['Customer', 'tier.name'] }), value: "it's" }))).toBe(
      "Customer.`tier.name` = 'it''s'",
    )
    expect(changeClause(change({ property: property({ path: ['Code'] }), value: 503 }))).toBe('Code = 503')
    expect(changeClause(change({ property: property({ path: ['Ok'] }), value: false }))).toBe('Ok = false')
    expect(changeClause(change({ property: property({ resource: 'host.name' }), value: 'web-1' }))).toBe("@Resource.host.name = 'web-1'")
  })

  it('keeps an integer beyond 2^53 exact', () => {
    const { value } = parseJson<{ value: RateChange['value'] }>('{"value":12345678901234567890}')
    expect(changeClause(change({ property: property({ path: ['Id64'] }), value }))).toBe('Id64 = 12345678901234567890')
  })

  it('is null for a value the query box can’t hold', () => {
    expect(changeClause(change({ property: property({ path: ['Lines'] }), value: 'a\nb' }))).toBeNull()
    expect(changeClause(change({ property: property({ builtIn: 'Name' }) }))).toBeNull()
  })
})

describe('formatting', () => {
  it('shows shares, changes and ratios', () => {
    expect([0, 0.0004, 0.0123, 0.6, 1].map(formatShare)).toEqual(['0%', '<0.1%', '1.2%', '60%', '100%'])
    expect([0.6, -0.6, 0.0125, -0.00001, 0.0004, 0].map(formatChange)).toEqual(['+60 pp', '−60 pp', '+1.3 pp', '−<0.1 pp', '+<0.1 pp', '0 pp'])
    expect(formatRatio(change({}))).toBe('new')
    expect(formatRatio(change({ ratio: 0, events: 0 }))).toBe('gone')
    expect(formatRatio(change({ ratio: 3 }))).toBe('×3.0')
    expect(formatRatio(change({ ratio: 12.4 }))).toBe('×12')
  })

  it('shows an @EventType by its template and other values as text or JSON', () => {
    expect(displayValue(change({ value: 1, label: 'Upstream failed' }))).toBe('Upstream failed')
    expect(displayValue(change({ value: 'web' }))).toBe('web')
    expect(displayValue(change({ value: true }))).toBe('true')
    expect(displayValue(change({ value: parseJson<{ v: RateChange['value'] }>('{"v":12345678901234567890}').v }))).toBe('12345678901234567890')
  })
})

describe('overlapNote', () => {
  const at = (hh: string) => `2026-12-03T${hh}:00.000Z`
  const spike = { from: at('10:10'), to: at('10:20') }

  it('says which window holds the other, or that they overlap in part', () => {
    expect(overlapNote(spike, { from: at('10:00'), to: at('11:00') })).toMatch(/^The baseline holds the spike/)
    expect(overlapNote(spike, { from: at('10:12'), to: at('10:18') })).toMatch(/^The spike holds the baseline/)
    expect(overlapNote(spike, { from: at('10:05'), to: at('10:15') })).toMatch(/^The windows overlap/)
    expect(overlapNote(spike, { from: at('10:15'), to: at('10:40') })).toMatch(/^The windows overlap/)
  })

  it('says nothing when the windows only meet or are apart', () => {
    expect(overlapNote(spike, { from: at('10:00'), to: at('10:10') })).toBeNull()
    expect(overlapNote(spike, { from: at('10:20'), to: at('10:30') })).toBeNull()
    expect(overlapNote(spike, { from: at('09:00'), to: at('09:10') })).toBeNull()
  })

  it('compares windows within a millisecond of each other exactly', () => {
    const tiny = { from: '2026-12-03T10:10:00.0001Z', to: '2026-12-03T10:10:00.0009Z' }
    // The period just before only meets it.
    expect(overlapNote(tiny, { from: '2026-12-03T10:09:59.9993Z', to: '2026-12-03T10:10:00.0001Z' })).toBeNull()
    expect(overlapNote(tiny, { from: '2026-12-03T10:10:00.0005Z', to: '2026-12-03T10:10:00.0007Z' })).toMatch(/^The spike holds the baseline/)
    expect(overlapNote(tiny, { from: '2026-12-03T10:10:00.0005Z', to: '2026-12-03T10:10:00.0015Z' })).toMatch(/^The windows overlap/)
  })
})
