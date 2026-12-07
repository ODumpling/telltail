import { describe, expect, it } from 'vitest'
import {
  bucketFilter,
  bucketLabel,
  change,
  describeChange,
  fillSeries,
  formatPercent,
  formatRate,
  parsePerformanceSort,
  requestFilter,
} from '@/lib/service-performance'
import type { RequestStats } from '@/lib/api'

const stats = (requests: number): RequestStats => ({ requests, rate: requests / 60, errors: 0, errorRate: 0, p50Ns: 1e6, p95Ns: 2e6, p99Ns: 3e6 })

describe('service performance', () => {
  it('formats rates and percentages', () => {
    expect([formatRate(0), formatRate(0.004), formatRate(1.5), formatRate(12.34), formatRate(250)]).toEqual(['0/s', '<0.01/s', '1.50/s', '12.3/s', '250/s'])
    expect([formatPercent(0), formatPercent(0.0004), formatPercent(0.0123), formatPercent(0.5)]).toEqual(['0%', '<0.1%', '1.2%', '50%'])
  })

  it('describes the change since the previous period, and whether it is for the worse', () => {
    expect(change(120, 100)).toEqual({ kind: 'up', ratio: 0.2 })
    expect(describeChange(change(120, 100), 'up')).toEqual({ text: '+20%', bad: true })
    expect(describeChange(change(80, 100), 'up')).toEqual({ text: '−20%', bad: false })
    expect(describeChange(change(80, 100), null)).toEqual({ text: '−20%', bad: null })
    expect(describeChange(change(100.2, 100), 'up')).toEqual({ text: '±0%', bad: null })
    expect(describeChange(change(5000, 100), 'up')).toEqual({ text: '×50', bad: true })
    // Nothing to compare with, or nothing now.
    expect(describeChange(change(5, 0), 'up').text).toBe('new')
    expect(describeChange(change(5, null), 'up').text).toBe('new')
    expect(describeChange(change(0, 0), null).text).toBe('±0%')
    expect(describeChange(change(null, 5), 'up').text).toBe('none now')
    expect(describeChange(change(null, null), 'up').text).toBe('')
  })

  it('labels latency buckets', () => {
    expect(bucketLabel({ minNs: 0, maxNs: 1_000 })).toBe('<1 µs')
    expect(bucketLabel({ minNs: 500_000, maxNs: 1_000_000 })).toBe('500 µs – 1 ms')
    expect(bucketLabel({ minNs: 1e12, maxNs: null })).toBe('≥1000 s')
  })

  it('writes the trace search for a latency bucket in milliseconds, quoting names', () => {
    expect(bucketFilter('checkout', undefined, { minNs: 2_000, maxNs: 5_000 })).toBe("@Service = 'checkout' and @Duration >= 0.002 and @Duration < 0.005")
    expect(bucketFilter("o'brien", 'GET /orders/{id}', { minNs: 0, maxNs: 1_000 })).toBe(
      "@Service = 'o''brien' and @Name = 'GET /orders/{id}' and @Duration < 0.001",
    )
    expect(bucketFilter('api', 'cron', { minNs: 1e12, maxNs: null })).toBe("@Service = 'api' and @Name = 'cron' and @Duration >= 1000000")
    expect(requestFilter('api')).toBe("@Service = 'api'")
  })

  it('fills the steps without requests', () => {
    const filled = fillSeries({
      from: '2026-12-03T12:00:00Z',
      to: '2026-12-03T12:03:30Z',
      stepSeconds: 60,
      points: [
        { start: '2026-12-03T12:01:00Z', stats: stats(2) },
        { start: '2026-12-03T12:03:00Z', stats: stats(4) },
      ],
    })
    expect(filled.times.map((t) => new Date(t).toISOString())).toEqual([
      '2026-12-03T12:00:00.000Z',
      '2026-12-03T12:01:00.000Z',
      '2026-12-03T12:02:00.000Z',
      '2026-12-03T12:03:00.000Z',
    ])
    expect(filled.stats.map((s) => s?.requests ?? null)).toEqual([null, 2, null, 4])
  })

  it('reads a list order from the URL', () => {
    expect([parsePerformanceSort('p95'), parsePerformanceSort('errorRate'), parsePerformanceSort('requests'), parsePerformanceSort('x'), parsePerformanceSort(3)]).toEqual([
      'p95',
      'errorRate',
      undefined,
      undefined,
      undefined,
    ])
  })
})
