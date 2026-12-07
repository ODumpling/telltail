import { describe, expect, it } from 'vitest'
import type { ServiceMapEdge, ServiceMapNode, ServiceMapStats } from '@/lib/api'
import {
  edgeFilter,
  edgePath,
  failedOnly,
  formatPercent,
  formatRate,
  layoutServiceMap,
  nodeFilter,
  nodeKey,
  ratePerSecond,
} from '@/lib/service-map'

const stats = (requests: number, errors = 0): ServiceMapStats => ({ requests, errors, p50Ns: 1e6, p95Ns: 2e6, p99Ns: 3e6 })
const service = (name: string | null, requests = 1): ServiceMapNode => ({ name, kind: 'service', stats: stats(requests), truncated: false })
const call = (source: string | null, target: string | null, requests = 1, targetKind: ServiceMapEdge['targetKind'] = 'service'): ServiceMapEdge => ({
  source,
  target,
  targetKind,
  stats: stats(requests),
})

const columns = (nodes: ReturnType<typeof layoutServiceMap>['nodes']) =>
  Object.fromEntries(nodes.map((n) => [n.node.name, n.column]))

describe('layoutServiceMap', () => {
  it('puts each node one column right of its deepest caller', () => {
    const layout = layoutServiceMap({
      nodes: [service('frontend'), service('checkout'), service('payments'), { name: 'postgresql', kind: 'database', stats: stats(1), truncated: false }],
      edges: [
        call('frontend', 'checkout'),
        call('checkout', 'payments'),
        call('payments', 'postgresql', 1, 'database'),
        // A shortcut doesn't pull postgresql left of its deepest caller.
        call('frontend', 'postgresql', 1, 'database'),
      ],
    })

    expect(columns(layout.nodes)).toEqual({ frontend: 0, checkout: 1, payments: 2, postgresql: 3 })
    expect(layout.edges).toHaveLength(4)
    expect(layout.width).toBeGreaterThan(3 * 184)
  })

  it('lays out cycles and self calls without looping', () => {
    const layout = layoutServiceMap({
      nodes: [service('a', 5), service('b'), service('c')],
      edges: [call('a', 'b'), call('b', 'a'), call('b', 'c'), call('c', 'c')],
    })

    expect(columns(layout.nodes)).toEqual({ a: 0, b: 1, c: 2 })
    // The call back to a goes around below.
    const back = layout.edges.find((e) => e.edge.source === 'b' && e.edge.target === 'a')!
    expect(edgePath(back.from, back.to)).toMatch(/^M \S+ \S+ C /)
  })

  it('draws a call from a service to itself as a loop on its corner', () => {
    const layout = layoutServiceMap({ nodes: [service('a'), service('b')], edges: [call('a', 'b'), call('b', 'b')] })
    const self = layout.edges.find((e) => e.edge.source === 'b' && e.edge.target === 'b')!
    const { x, y } = self.to

    const numbers = edgePath(self.from, self.to).match(/-?\d+(\.\d+)?/g)!.map(Number)
    const [start, end] = [numbers.slice(0, 2), numbers.slice(-2)]
    // Out of the top edge and back into the right side: two distinct points, with the curve bulging up and right.
    expect(start).toEqual([x + 184 - 28, y])
    expect(end).toEqual([x + 184, y + 20])
    const controls = numbers.slice(2, -2)
    expect(Math.min(...controls.filter((_, i) => i % 2 === 1))).toBeLessThan(y)
    expect(Math.max(...controls.filter((_, i) => i % 2 === 0))).toBeGreaterThan(x + 184)
  })

  it('orders a column by its callers, then the busiest first', () => {
    const layout = layoutServiceMap({
      nodes: [service('quiet', 1), service('busy', 9), service('x'), service('y')],
      edges: [call('quiet', 'x'), call('busy', 'y')],
    })
    const row = (name: string) => layout.nodes.find((n) => n.node.name === name)!.y

    expect(row('busy')).toBeLessThan(row('quiet'))
    expect(row('y')).toBeLessThan(row('x'))
  })

  it('keys nodes by kind and name, null for spans without a service', () => {
    const layout = layoutServiceMap({ nodes: [service(null), service('checkout')], edges: [call(null, 'checkout')] })

    expect(layout.nodes.map((n) => n.key)).toEqual([nodeKey('service', null), nodeKey('service', 'checkout')])
    expect(columns(layout.nodes)).toEqual({ null: 0, checkout: 1 })
  })
})

describe('filters', () => {
  it('finds the traces behind a node', () => {
    expect(nodeFilter({ kind: 'service', name: 'checkout' })).toBe("(@Service = 'checkout' or `peer.service` = 'checkout')")
    expect(nodeFilter({ kind: 'service', name: null })).toBe('not has(@Service)')
    expect(nodeFilter({ kind: 'database', name: "o'db" })).toBe(
      "@Kind in ['Client', 'Producer'] and (`db.system.name` = 'o''db' or `db.system` = 'o''db')",
    )
    expect(nodeFilter({ kind: 'messaging', name: 'kafka' })).toBe("@Kind in ['Client', 'Producer'] and `messaging.system` = 'kafka'")
    expect(nodeFilter({ kind: 'external', name: 'line\nbreak' })).toBeNull()
  })

  it('finds the traces behind a call', () => {
    expect(edgeFilter({ source: 'frontend', target: 'checkout', targetKind: 'service' })).toBe(
      "(@Service = 'checkout' or @Service = 'frontend' and `peer.service` = 'checkout')",
    )
    expect(edgeFilter({ source: null, target: 'checkout', targetKind: 'service' })).toBe(
      "(@Service = 'checkout' or not has(@Service) and `peer.service` = 'checkout')",
    )
    expect(edgeFilter({ source: 'checkout', target: 'api.example.com', targetKind: 'external' })).toBe(
      "@Service = 'checkout' and @Kind in ['Client', 'Producer'] and (`server.address` = 'api.example.com' or `net.peer.name` = 'api.example.com')",
    )
    expect(failedOnly("(@Service = 'a' or @Service = 'b')")).toBe("(@Service = 'a' or @Service = 'b') and @Status = 'Error'")
  })
})

describe('numbers', () => {
  it('rates calls per second over the range', () => {
    expect(ratePerSecond(stats(7200), { from: '2026-12-03T12:00:00Z', to: '2026-12-03T13:00:00Z' })).toBe(2)
    expect(formatRate(2)).toBe('2.00/s')
    expect(formatRate(12.34)).toBe('12.3/s')
    expect(formatRate(1234.5)).toBe('1235/s')
    expect(formatRate(0.001)).toBe('<0.01/s')
    expect(formatRate(0)).toBe('0/s')
    expect(formatPercent(0)).toBe('0%')
    expect(formatPercent(0.0004)).toBe('<0.1%')
    expect(formatPercent(0.0123)).toBe('1.2%')
    expect(formatPercent(0.5)).toBe('50%')
  })
})
