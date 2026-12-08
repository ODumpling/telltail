import { describe, expect, it } from 'vitest'
import { barAt, bucketCount, bucketFor, histogramQuery, maxBuckets, stack, toHistogram, zoomRange } from '@/lib/histogram'
import { compareInstants, exactInstant, instantSpan, resolveTimeRange, shiftInstant } from '@/lib/time-range'

const minute = 60_000
const hour = 60 * minute
const day = 24 * hour

describe('histogram', () => {
  it.each([
    [5 * minute, '5s'],
    [15 * minute, '10s'],
    [hour, '30s'],
    [4 * hour, '2m'],
    [day, '15m'],
    [7 * day, '2h'],
    [30 * day, '6h'],
    [400 * day, '7d'],
    [1e6 * day, '366d'],
  ])('picks a nice bucket for a %d ms range: %s', (span, bucket) => {
    expect(bucketFor(0, span).tql).toBe(bucket)
    // The widest bucket is the fallback for ranges too long to fit.
    expect(bucket === '366d' || span / bucketFor(0, span).ms <= maxBuckets).toBe(true)
  })

  it('counts the partial buckets at both ends: an unaligned range never draws more than the maximum', () => {
    // An hour from 10:00:15: in 30s buckets that is 10:00:00 to 11:00:30, 121 bars.
    const start = Date.parse('2026-12-03T10:00:15Z')
    const end = start + hour
    expect(bucketCount(30_000, start, end)).toBe(maxBuckets + 1)
    const bucket = bucketFor(start, end)
    expect(bucket.tql).toBe('1m')
    expect(toHistogram({ columns: [], rows: [], truncated: false }, bucket.ms, start, end).times).toHaveLength(61)

    for (let offset = 0; offset < 10 * minute; offset += 7_919) {
      for (const span of [5 * minute, hour, 4 * hour, day, 7 * day]) {
        const from = start + offset
        const { ms } = bucketFor(from, from + span)
        expect(toHistogram({ columns: [], rows: [], truncated: false }, ms, from, from + span).times.length).toBeLessThanOrEqual(maxBuckets)
      }
    }
  })

  it('wraps the filter so its or-clauses stay together, and groups by level', () => {
    expect(histogramQuery('', '5m')).toBe('select count(*) group by time(5m), @Level')
    expect(histogramQuery("  a = 1 or 'x'  ", '1h')).toBe("select count(*) where (a = 1 or 'x') group by time(1h), @Level")
    expect(histogramQuery('a = 1', '1d', false)).toBe('select count(*) where (a = 1) group by time(1d)')
  })

  it('fills every bucket in the range, levels in severity order, and widens to data outside it', () => {
    const start = Date.parse('2026-12-03T10:00:30Z')
    const end = Date.parse('2026-12-03T10:03:00Z')
    const result = {
      columns: [],
      truncated: false,
      rows: [
        ['2026-12-03T10:01:00Z', 'Error', 2],
        ['2026-12-03T10:00:00Z', 'Information', 3],
        ['2026-12-03T10:01:00Z', 'Custom', 1],
        ['2026-12-03T10:03:00Z', 'Information', 1],
      ],
    }

    const h = toHistogram(result, minute, start, end)

    expect(h.times.map((t) => new Date(t).toISOString().slice(11, 16))).toEqual(['10:00', '10:01', '10:02', '10:03'])
    expect(h.total).toBe(7)
    expect(h.levels).toEqual([
      { level: 'Information', value: 'Information', counts: [3, 0, 0, 1] },
      { level: 'Error', value: 'Error', counts: [0, 2, 0, 0] },
      { level: 'Custom', value: 'Custom', counts: [0, 1, 0, 0] },
    ])
    expect(stack(h.levels)).toEqual([
      [3, 0, 0, 1],
      [3, 2, 0, 1],
      [3, 3, 0, 1],
    ])
  })

  it('keeps events without a level apart from a level named "(none)"', () => {
    const start = Date.parse('2026-12-03T10:00:00Z')
    const result = {
      columns: [],
      truncated: false,
      rows: [
        ['2026-12-03T10:00:00Z', null, 2],
        ['2026-12-03T10:00:00Z', '(none)', 1],
      ],
    }
    expect(toHistogram(result, 60_000, start, start + 60_000).levels).toEqual([
      { level: '(none)', value: null, counts: [2] },
      { level: '(none)', value: '(none)', counts: [1] },
    ])
  })

  it('turns a drag into whole-second absolute bounds, whichever way it went', () => {
    expect(zoomRange(Date.parse('2026-12-03T10:05:00.700Z'), Date.parse('2026-12-03T10:01:00.200Z'))).toEqual({
      from: '2026-12-03T10:01:00.000Z',
      to: '2026-12-03T10:05:01.000Z',
    })
  })

  it('keeps a drag over the edge buckets inside the current bounds', () => {
    const bounds = { from: '2026-12-03T10:00:30.250Z', to: '2026-12-03T11:00:30.250Z' }
    expect(zoomRange(Date.parse('2026-12-03T10:00:00Z'), Date.parse('2026-12-03T11:01:00Z'), bounds)).toEqual(bounds)
    expect(zoomRange(Date.parse('2026-12-03T09:00:00Z'), Date.parse('2026-12-03T10:00:00Z'), bounds)).toBeNull()
    // Bounds finer than a millisecond are kept as given where they cut the span.
    const fine = { from: '2026-12-03T10:00:30.2505Z', to: '2026-12-03T11:00:30.2505Z' }
    expect(zoomRange(Date.parse('2026-12-03T10:00:00Z'), Date.parse('2026-12-03T11:01:00Z'), fine)).toEqual(fine)
  })

  // GPT Sol, Gemini r5: the emptiness check cut both bounds to the same millisecond, so this bar wouldn't open.
  it('compares bounds within one millisecond exactly', () => {
    const second = { from: Date.parse('2026-12-03T12:00:00Z'), to: Date.parse('2026-12-03T12:00:01Z') }
    const populated = { from: '2026-12-03T12:00:00.0001000Z', to: '2026-12-03T12:00:00.0009000Z' }
    expect(zoomRange(second.from, second.to, populated)).toEqual(populated)
    expect(zoomRange(second.from, second.to, { from: '2026-12-03T12:00:00.0005Z', to: '2026-12-03T12:00:00.0005Z' })).toBeNull()
    expect(zoomRange(second.from, second.to, { from: populated.to, to: populated.from })).toBeNull()
  })

  it('orders instants to 100 ns, across offsets and digit counts', () => {
    expect(compareInstants('2026-12-03T12:00:00.0001Z', '2026-12-03T12:00:00.0009Z')).toBeLessThan(0)
    expect(compareInstants('2026-12-03T12:00:00.0009Z', '2026-12-03T12:00:00.0001Z')).toBeGreaterThan(0)
    expect(compareInstants('2026-12-03T12:00:00.0005Z', '2026-12-03T12:00:00.0005000Z')).toBe(0)
    expect(compareInstants('2026-12-03T12:00:00.0005Z', '2026-12-03T12:00:00.000Z')).toBeGreaterThan(0)
    expect(compareInstants('2026-12-03T14:00:00.0005+02:00', '2026-12-03T12:00:00.0005Z')).toBe(0)
    expect(compareInstants('2026-12-03T12:00:00.001Z', '2026-12-03T12:00:00.0009999Z')).toBeGreaterThan(0)
    expect(compareInstants('nope', '2026-12-03T12:00:00Z')).toBeNaN()
    // Before 1970 too: Date.parse floors the fraction to its millisecond, and the ticks past it count up from there.
    expect(compareInstants('1969-12-31T23:59:59.9995Z', '1969-12-31T23:59:59.9994Z')).toBeGreaterThan(0)
  })

  it('measures and moves instants exactly, to 100 ns', () => {
    const span = instantSpan('2026-12-03T12:00:00.0001Z', '2026-12-03T12:00:00.0009Z')
    expect(span).toEqual({ ms: 0, ticks: 8 * 1000 })
    expect(shiftInstant('2026-12-03T12:00:00.0001Z', span, -1)).toBe('2026-12-03T11:59:59.9993Z')
    expect(shiftInstant('2026-12-03T14:00:00.0005+02:00', { ms: 0, ticks: 5000 })).toBe('2026-12-03T12:00:00.001Z')
    expect(shiftInstant('2026-12-03T12:00:00Z', { ms: 1, ticks: 1 })).toBe('2026-12-03T12:00:00.0010001Z')
    expect(shiftInstant('1970-01-01T00:00:00.0002Z', { ms: 0, ticks: 7000 }, -1)).toBe('1969-12-31T23:59:59.9995Z')
  })

  it('finds the bar drawn under a pixel: none in a gap between bars, or outside them', () => {
    // Bars with gaps between them, as uPlot draws wide ones.
    const wide = [0, 1, 2].map((i) => ({ left: 10 + i * 20, width: 18 }))
    expect(barAt(wide, 10)).toBe(0)
    // Past the middle of the first bar, where the second's start is nearer: still the first.
    expect(barAt(wide, 27.9)).toBe(0)
    expect(barAt(wide, 28)).toBeNull()
    expect(barAt(wide, 30)).toBe(1)
    expect(barAt(wide, 9.9)).toBeNull()
    expect(barAt(wide, 68)).toBeNull()
    // Touching bars (uPlot drops a gap under a device pixel): 95% across the first is still the first.
    const touching = [0, 1, 2].map((i) => ({ left: i * 5, width: 5 }))
    expect(barAt(touching, 4.75)).toBe(0)
    expect(barAt(touching, 5)).toBe(1)
    expect(barAt(touching, 15)).toBeNull()
    // Nothing drawn yet (or every level hidden).
    expect(barAt([], 0)).toBeNull()
    expect(barAt(touching, Number.NaN)).toBeNull()
  })

  it('keeps an instant finer than a millisecond as given, and writes others in UTC', () => {
    expect(resolveTimeRange({ from: '2026-12-03T10:00:00.0005Z', to: '2026-12-03T11:00:00.000500+01:00' })).toEqual({
      from: '2026-12-03T10:00:00.0005Z',
      to: '2026-12-03T11:00:00.000500+01:00',
    })
    expect(resolveTimeRange({ from: '2026-12-03T10:00:00.0000Z', to: '2026-12-03T11:00:00+01:00' })).toEqual({
      from: '2026-12-03T10:00:00.000Z',
      to: '2026-12-03T10:00:00.000Z',
    })
    expect(exactInstant('2026-12-03T10:00:00.000000001Z')).toBe('2026-12-03T10:00:00.000Z')
  })
})
