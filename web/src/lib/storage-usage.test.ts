import { describe, expect, it } from 'vitest'
import type { StorageUsageBreakdown } from '@/lib/api'
import { formatShare, groupEventsSearch, groupName, isUsageRange, trendSeries, usageBounds } from '@/lib/storage-usage'

const trend = (overrides: Partial<StorageUsageBreakdown>): StorageUsageBreakdown => ({
  by: 'time',
  from: '2026-12-04T10:07:00Z',
  to: '2026-12-04T11:00:00Z',
  total: { events: 0, bytes: 0 },
  groups: [],
  other: null,
  bucketMs: 15 * 60_000,
  skipped: 0,
  ...overrides,
})

describe('storage usage', () => {
  it('fills every bucket of the range, from the one holding the start, with 0 where there were no events', () => {
    const series = trendSeries(
      trend({ groups: [{ key: '2026-12-04T10:30:00+00:00', label: null, events: 5, bytes: 500 }] }),
    )!

    expect(series.times.map((t) => new Date(t).toISOString())).toEqual([
      '2026-12-04T10:00:00.000Z',
      '2026-12-04T10:15:00.000Z',
      '2026-12-04T10:30:00.000Z',
      '2026-12-04T10:45:00.000Z',
    ])
    expect(series.series).toEqual([{ label: 'Events', values: [0, 0, 5, 0] }])
    expect(trendSeries(trend({ bucketMs: null }))).toBeNull()
  })

  it('links a group to its events', () => {
    expect(groupEventsSearch('service', { key: "o'neil", label: null, events: 1, bytes: 1 })).toEqual({ filter: "@Service = 'o''neil'" })
    expect(groupEventsSearch('service', { key: null, label: null, events: 1, bytes: 1 })).toEqual({ filter: '@Service = null' })
    expect(groupEventsSearch('level', { key: 'Error', label: null, events: 1, bytes: 1 })).toEqual({ filter: "@Level = 'Error'" })
    expect(groupEventsSearch('eventType', { key: 42, label: 'x', events: 1, bytes: 1 })).toEqual({ filter: '@EventType = 42' })
    expect(groupEventsSearch('signal', { key: 3, label: 'Errors', events: 1, bytes: 1 })).toEqual({ signals: '3' })
  })

  it('names groups', () => {
    expect(groupName('service', { key: null, label: null, events: 1, bytes: 1 })).toBe('(no service)')
    expect(groupName('eventType', { key: 42, label: 'Order {Id}', events: 1, bytes: 1 })).toBe('Order {Id}')
    expect(groupName('signal', { key: 3, label: 'Errors', events: 1, bytes: 1 })).toBe('Errors')
  })

  it('formats shares', () => {
    expect(formatShare(1, 4)).toBe('25.0%')
    expect(formatShare(1, 100_000)).toBe('<0.1%')
    expect(formatShare(0, 10)).toBe('0.0%')
    expect(formatShare(0, 0)).toBe('0%')
  })

  it('offers bounded ranges only', () => {
    expect(isUsageRange('24h')).toBe(true)
    expect(isUsageRange('5m')).toBe(false)
    expect(isUsageRange('all')).toBe(false)
    expect(usageBounds('1h', Date.parse('2026-12-04T12:00:00Z'))).toEqual({ from: '2026-12-04T11:00:00.000Z', to: '2026-12-04T12:00:00.000Z' })
  })
})
