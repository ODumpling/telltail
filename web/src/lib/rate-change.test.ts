import { describe, expect, it } from 'vitest'
import { parseJson } from '@/lib/json'
import {
  baselineWindow,
  changeClause,
  displayValue,
  formatChange,
  formatRatio,
  formatShare,
  isSignificant,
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
    expect([0.6, -0.6, 0.0125, -0.00001, 0].map(formatChange)).toEqual(['+60 pp', '−60 pp', '+1.3 pp', '0 pp', '0 pp'])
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

describe('isSignificant', () => {
  it('holds from a z-score of 1.96 either way, and with no z-score (a window without events)', () => {
    expect([1.96, -2.5, 1.95, -1, null].map((zScore) => isSignificant(change({ zScore })))).toEqual([true, true, false, false, true])
  })
})
