import { describe, expect, it } from 'vitest'
import { autoStep, composeMetricQuery, defaultMetricQuery, describeMetric, metricText, parseMetricQuery } from '@/lib/metrics'
import { isMetricQuery } from '@/lib/api'

describe('metric queries', () => {
  it('writes plain dotted names bare and quotes the rest', () => {
    expect(metricText('http.server.request.duration')).toBe('http.server.request.duration')
    expect(metricText('queue-depth')).toBe("'queue-depth'")
    expect(metricText('jobs.by.group')).toBe("'jobs.by.group'")
    expect(metricText("it's")).toBe("'it''s'")
  })

  it('composes and parses back what the builder writes', () => {
    const parts = { fn: 'percentile', metric: 'http.server.request.duration', percentile: 99, where: "@Service = 'checkout'", step: '1m', by: '@Service' } as const
    const query = composeMetricQuery(parts)
    expect(query).toBe("metric percentile(http.server.request.duration, 99) where @Service = 'checkout' group by time(1m), @Service")
    expect(parseMetricQuery(query)).toEqual(parts)

    const quoted = composeMetricQuery({ fn: 'rate', metric: "it's.up", step: '5m' })
    expect(quoted).toBe("metric rate('it''s.up') group by time(5m)")
    expect(parseMetricQuery(quoted)).toEqual({ fn: 'rate', metric: "it's.up", step: '5m' })
    expect(isMetricQuery(quoted)).toBe(true)
  })

  it('leaves queries the builder couldn’t write to the text box', () => {
    expect(parseMetricQuery('metric rate(x)')).toBeNull()
    expect(parseMetricQuery('metric rate(x) group by time(1m), @Service, @Environment')).toBeNull()
    expect(parseMetricQuery('select count(*) group by time(1m)')).toBeNull()
  })

  it('picks a step for the range and starts each type with its default function', () => {
    expect(autoStep({ range: '1h' })).toBe('30s')
    expect(autoStep({ range: '24h' })).toBe('15m')
    expect(autoStep({ range: '30d' })).toBe('6h')
    expect(autoStep({ from: '2026-12-03T10:00:00Z', to: '2026-12-03T10:10:00Z' })).toBe('10s')
    expect(autoStep({})).toBe('1h')
    expect(defaultMetricQuery({ name: 'requests', type: 'sum' }, { range: '1h' })).toBe('metric rate(requests) group by time(30s)')
    expect(defaultMetricQuery({ name: 'cpu', type: 'gauge' }, { range: '1h' })).toBe('metric avg(cpu) group by time(30s)')
    expect(defaultMetricQuery({ name: 'latency', type: 'histogram' }, { range: '1h' })).toBe('metric percentile(latency, 95) group by time(30s)')
  })

  it('describes type and temporality', () => {
    const base = { name: 'm', unit: null, description: null, points: 1, lastSeen: '2026-12-03T10:00:00Z' }
    expect(describeMetric({ ...base, type: 'gauge', temporality: 'Unspecified', monotonic: false })).toBe('gauge')
    expect(describeMetric({ ...base, type: 'sum', temporality: 'Cumulative', monotonic: true })).toBe('sum · cumulative, monotonic')
    expect(describeMetric({ ...base, type: 'histogram', temporality: 'Delta', monotonic: true })).toBe('histogram · delta')
  })
})
