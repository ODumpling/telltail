import { describe, expect, it } from 'vitest'
import type { FlameGraph, ProfileTypeInfo, Span } from '@/lib/api'
import {
  defaultProfileType,
  formatProfileValue,
  hiddenValues,
  layoutFlameGraph,
  matchedTotal,
  moveInFlameGraph,
  parseProfileType,
  percentOf,
  profileSearch,
} from '@/lib/profiles'

// total 100 → main 85 (a 45, b 40 → x 30), other 15; in pre-order, children by name.
const graph: FlameGraph = {
  names: ['total', 'main', 'a', 'b', 'x', 'other'],
  nodes: [
    { name: 0, parent: -1, total: 100, self: 0 },
    { name: 1, parent: 0, total: 85, self: 0 },
    { name: 2, parent: 1, total: 45, self: 45 },
    { name: 3, parent: 1, total: 40, self: 10 },
    { name: 4, parent: 3, total: 30, self: 30 },
    { name: 5, parent: 0, total: 15, self: 15 },
  ],
  total: 100,
  truncated: false,
  functions: [],
}

const type = (service: string | null, t: string, unit: string, profiles: number): ProfileTypeInfo => ({
  service,
  type: t,
  unit,
  profiles,
  total: 1,
  lastSeen: '2026-12-03T12:00:00Z',
})

describe('profiles', () => {
  it('lays out children from their parent’s left edge, scaled to the root', () => {
    const { rects, depth } = layoutFlameGraph(graph)
    expect(depth).toBe(4)
    expect(rects.map((r) => [graph.names[graph.nodes[r.node].name], r.depth, r.x, r.width])).toEqual([
      ['total', 0, 0, 1],
      ['main', 1, 0, 0.85],
      ['a', 2, 0, 0.45],
      ['b', 2, 0.45, 0.4],
      ['x', 3, 0.45, 0.3],
      ['other', 1, 0.85, 0.15],
    ])
  })

  it('zoomed to a node, draws its ancestors full width and only its subtree scaled to it', () => {
    const { rects, depth } = layoutFlameGraph(graph, 3)
    expect(depth).toBe(4)
    expect(rects.map((r) => [graph.names[graph.nodes[r.node].name], r.depth, r.x, r.width])).toEqual([
      ['total', 0, 0, 1],
      ['main', 1, 0, 1],
      ['b', 2, 0, 1],
      ['x', 3, 0, 0.75],
    ])
  })

  it('counts a match inside another match once', () => {
    expect(matchedTotal(graph, 'x')).toBe(30)
    expect(matchedTotal(graph, 'B')).toBe(40)
    // "total" contains an a: everything is under it.
    expect(matchedTotal(graph, 'a')).toBe(100)
    expect(matchedTotal(graph, '  ')).toBe(0)
  })

  it('matches exactly when picked from the table, by substring when typed', () => {
    const named = { ...graph, names: ['total', 'main.parse', 'main.parseX', 'b', 'x', 'other'] }
    expect(matchedTotal(named, { text: 'main.parse', exact: false })).toBe(85)
    expect(matchedTotal(named, { text: 'main.parse', exact: true })).toBe(85)
    expect(matchedTotal(named, { text: 'main.parseX', exact: true })).toBe(45)
    expect(matchedTotal(named, { text: 'MAIN.PARSEX', exact: true })).toBe(0)
  })

  it('counts what was left out of a node as its total less its self and its children', () => {
    const truncated = { ...graph, nodes: graph.nodes.filter((_, i) => i !== 4), truncated: true }
    // b (40, 10 self) lost x (30); main lost nothing; the root's self is the stacks past the limit, not left-out calls.
    expect(Array.from(hiddenValues(truncated))).toEqual([0, 0, 0, 30, 0])
  })

  it('moves between drawn frames with the arrow keys', () => {
    const { rects } = layoutFlameGraph(graph)
    const names = (node: number) => graph.names[graph.nodes[node].name]
    const walk = (from: number, ...keys: string[]) => names(keys.reduce((at, key) => moveInFlameGraph(graph, rects, at, key), from))
    expect(walk(0, 'ArrowDown')).toBe('main')
    expect(walk(0, 'ArrowDown', 'ArrowRight')).toBe('other')
    expect(walk(0, 'ArrowDown', 'ArrowRight', 'ArrowRight')).toBe('other')
    expect(walk(0, 'ArrowDown', 'ArrowDown', 'ArrowRight', 'ArrowDown')).toBe('x')
    expect(walk(4, 'ArrowUp', 'ArrowLeft', 'ArrowUp', 'ArrowUp', 'ArrowUp')).toBe('total')
    expect(walk(0, 'ArrowLeft')).toBe('total')
    // A frame not drawn (zoomed away) moves to the first drawn one.
    expect(names(moveInFlameGraph(graph, layoutFlameGraph(graph, 3).rects, 5, 'ArrowDown'))).toBe('total')
  })

  it('opens on a CPU type if one was sent, else the type with the most profiles', () => {
    const types = [
      type('checkout', 'alloc_space', 'bytes', 5),
      type('checkout', 'cpu', 'nanoseconds', 3),
      type('billing', 'samples', 'count', 9),
      type('billing', 'wall', 'nanoseconds', 2),
      type('worker', 'process_cpu', 'nanoseconds', 1),
    ]
    expect(defaultProfileType(types, 'checkout')).toBe('cpu:nanoseconds')
    expect(defaultProfileType(types, undefined)).toBe('cpu:nanoseconds')
    expect(defaultProfileType(types, 'billing')).toBe('samples:count')
    expect(defaultProfileType(types, 'worker')).toBe('process_cpu:nanoseconds')
    expect(defaultProfileType(types, 'nobody')).toBeUndefined()
  })

  it('formats values by unit and splits a type at its last colon', () => {
    expect(formatProfileValue(1_500_000, 'nanoseconds')).toBe('1.50 ms')
    expect(formatProfileValue(3, 'seconds')).toBe('3.00 s')
    expect(formatProfileValue(2048, 'bytes')).toBe('2.0 KB')
    expect(formatProfileValue(1234, 'count')).toBe((1234).toLocaleString())
    expect(formatProfileValue(5, 'objects')).toBe('5 objects')
    expect(percentOf(1, 8)).toBe('12.5%')
    expect(percentOf(1, 0)).toBe('0%')
    expect(parseProfileType('cpu:nanoseconds')).toEqual({ type: 'cpu', unit: 'nanoseconds' })
    expect(parseProfileType('a:b:count')).toEqual({ type: 'a:b', unit: 'count' })
  })

  it('links a slow span with a service to its profiles while it ran', () => {
    const span = {
      traceId: '4bf92f3577b34da6a3ce929d0e0e4736',
      spanId: '00f067aa0ba902b7',
      service: 'checkout',
      start: '2026-12-03T12:00:00.123456Z',
      durationNs: 25_500_000,
    } as Span
    expect(profileSearch(span)).toEqual({
      service: 'checkout',
      traceId: span.traceId,
      spanId: span.spanId,
      from: '2026-12-03T12:00:00.123Z',
      to: '2026-12-03T12:00:00.149Z',
    })
    expect(profileSearch({ ...span, durationNs: 9_999_999 })).toBeUndefined()
    expect(profileSearch({ ...span, service: null })).toBeUndefined()
  })
})
