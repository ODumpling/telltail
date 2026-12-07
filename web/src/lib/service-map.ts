import type { ServiceMap, ServiceMapEdge, ServiceMapNode, ServiceMapNodeKind, ServiceMapStats } from '@/lib/api'
import { appendFilter, propertyFilter } from '@/lib/property-filter'

/** A node's identity: its kind and name (null: spans without a service). */
export const nodeKey = (kind: ServiceMapNodeKind, name: string | null) => JSON.stringify([kind, name])

export const edgeKey = (edge: ServiceMapEdge) => JSON.stringify([edge.source, edge.targetKind, edge.target])

export const nodeLabel = (name: string | null) => name ?? 'unknown'

export const kindLabels: Record<ServiceMapNodeKind, string> = {
  service: 'Service',
  database: 'Database',
  messaging: 'Messaging',
  external: 'External host',
}

export type LaidOutNode = { key: string; node: ServiceMapNode; column: number; x: number; y: number }

export type LaidOutEdge = { key: string; edge: ServiceMapEdge; from: LaidOutNode; to: LaidOutNode }

export type Layout = { nodes: LaidOutNode[]; edges: LaidOutEdge[]; width: number; height: number }

export const nodeWidth = 184
export const nodeHeight = 60
const columnGap = 96
const rowGap = 28
const margin = 16

/**
 * Columns by call depth, left to right: a node sits one column right of its deepest caller (calls that close a cycle
 * are left out of the depth). Within a column, nodes follow their callers' order, then the busiest first.
 */
export function layoutServiceMap(map: Pick<ServiceMap, 'nodes' | 'edges'>): Layout {
  const keys = map.nodes.map((n) => nodeKey(n.kind, n.name))
  const byKey = new Map(map.nodes.map((n, i) => [keys[i], n]))
  const calls = map.edges
    .map((edge) => ({ edge, from: nodeKey('service', edge.source), to: nodeKey(edge.targetKind, edge.target) }))
    .filter((c) => byKey.has(c.from) && byKey.has(c.to))
  const out = new Map<string, string[]>(keys.map((k) => [k, []]))
  const callers = new Map<string, string[]>(keys.map((k) => [k, []]))
  for (const { from, to } of calls) {
    if (from === to) continue
    out.get(from)!.push(to)
    callers.get(to)!.push(from)
  }

  // Calls back to a node still being explored (a cycle) don't set depth. Explore from nodes nobody calls first, the
  // busiest first, then from whatever is left (nodes only on cycles).
  const busiest = (a: string, b: string) => (byKey.get(b)!.stats?.requests ?? 0) - (byKey.get(a)!.stats?.requests ?? 0)
  const starts = [...keys.filter((k) => callers.get(k)!.length === 0).sort(busiest), ...[...keys].sort(busiest)]
  const state = new Map<string, 'open' | 'done'>()
  const back = new Set<string>()
  for (const start of starts) {
    if (state.has(start)) continue
    // Iterative depth-first search: [node, index of the next callee to visit].
    const stack: [string, number][] = [[start, 0]]
    state.set(start, 'open')
    while (stack.length) {
      const top = stack[stack.length - 1]
      const next = out.get(top[0])![top[1]++]
      if (next === undefined) {
        state.set(top[0], 'done')
        stack.pop()
      } else if (state.get(next) === 'open') back.add(JSON.stringify([top[0], next]))
      else if (!state.has(next)) {
        state.set(next, 'open')
        stack.push([next, 0])
      }
    }
  }

  // Longest path over the remaining (acyclic) calls, in topological order.
  const depth = new Map(keys.map((k) => [k, 0]))
  const pending = new Map(keys.map((k) => [k, 0]))
  const forward = (from: string, to: string) => from !== to && !back.has(JSON.stringify([from, to]))
  for (const { from, to } of calls) if (forward(from, to)) pending.set(to, pending.get(to)! + 1)
  const ready = keys.filter((k) => pending.get(k) === 0)
  const seen = new Set<string>()
  while (ready.length) {
    const key = ready.shift()!
    for (const to of out.get(key)!) {
      if (!forward(key, to) || seen.has(JSON.stringify([key, to]))) continue
      seen.add(JSON.stringify([key, to]))
      depth.set(to, Math.max(depth.get(to)!, depth.get(key)! + 1))
      pending.set(to, pending.get(to)! - 1)
      if (pending.get(to) === 0) ready.push(to)
    }
  }

  const columns: string[][] = []
  for (const key of keys) (columns[depth.get(key)!] ??= []).push(key)
  const row = new Map<string, number>()
  for (const column of columns) {
    if (!column) continue
    const place = (key: string) => {
      const placed = callers.get(key)!.map((c) => row.get(c)).filter((r) => r !== undefined)
      return placed.length ? placed.reduce((a, b) => a + b, 0) / placed.length : Number.POSITIVE_INFINITY
    }
    column.sort((a, b) => place(a) - place(b) || busiest(a, b))
    column.forEach((key, i) => row.set(key, i))
  }

  const tallest = Math.max(1, ...columns.map((c) => c?.length ?? 0))
  const height = margin * 2 + tallest * nodeHeight + (tallest - 1) * rowGap
  const laidOut = new Map<string, LaidOutNode>()
  columns.forEach((column, c) => {
    if (!column) return
    // Each column is centered vertically.
    const top = (height - (column.length * nodeHeight + (column.length - 1) * rowGap)) / 2
    column.forEach((key, i) =>
      laidOut.set(key, { key, node: byKey.get(key)!, column: c, x: margin + c * (nodeWidth + columnGap), y: top + i * (nodeHeight + rowGap) }),
    )
  })

  return {
    nodes: keys.map((k) => laidOut.get(k)!),
    edges: calls.map(({ edge, from, to }) => ({ key: edgeKey(edge), edge, from: laidOut.get(from)!, to: laidOut.get(to)! })),
    width: margin * 2 + columns.length * nodeWidth + Math.max(0, columns.length - 1) * columnGap,
    height,
  }
}

/**
 * SVG path of a call: a curve from the caller's right side to the callee's left, around below when it goes back, or a
 * loop out of the top right corner and back into the right side when a service calls itself.
 */
export function edgePath(from: LaidOutNode, to: LaidOutNode): string {
  if (from.key === to.key) {
    // Small enough to stay clear of the node above (rowGap) and the next column (columnGap).
    const [x1, y1, x2, y2] = [from.x + nodeWidth - 28, from.y, from.x + nodeWidth, from.y + 20]
    return `M ${x1} ${y1} C ${x1} ${y1 - 36}, ${x2 + 36} ${y2}, ${x2} ${y2}`
  }
  if (to.column > from.column) {
    const [x1, y1, x2, y2] = [from.x + nodeWidth, from.y + nodeHeight / 2, to.x, to.y + nodeHeight / 2]
    const bend = (x2 - x1) / 2
    return `M ${x1} ${y1} C ${x1 + bend} ${y1}, ${x2 - bend} ${y2}, ${x2} ${y2}`
  }
  // Same column or leftwards (a cycle): from the bottom of one to the bottom of the other.
  const [x1, y1, x2, y2] = [from.x + nodeWidth / 2, from.y + nodeHeight, to.x + nodeWidth / 2, to.y + nodeHeight]
  const drop = 40 + Math.abs(x2 - x1) / 4
  return `M ${x1} ${y1} C ${x1} ${Math.max(y1, y2) + drop}, ${x2} ${Math.max(y1, y2) + drop}, ${x2} ${y2}`
}

/** Requests per second over the map's range. */
export function ratePerSecond(stats: ServiceMapStats, map: Pick<ServiceMap, 'from' | 'to'>): number {
  const seconds = (Date.parse(map.to) - Date.parse(map.from)) / 1000
  return seconds > 0 ? stats.requests / seconds : 0
}

/** `12.3/s`, `0.05/s`, `<0.01/s`. */
export function formatRate(perSecond: number): string {
  if (perSecond === 0) return '0/s'
  if (perSecond < 0.01) return '<0.01/s'
  return `${perSecond >= 100 ? perSecond.toFixed(0) : perSecond >= 10 ? perSecond.toFixed(1) : perSecond.toFixed(2)}/s`
}

/** Failed share of the calls, as a fraction. */
export const errorRate = (stats: ServiceMapStats) => (stats.requests ? stats.errors / stats.requests : 0)

/** `0%`, `0.4%`, `12%`. */
export function formatPercent(fraction: number): string {
  const percent = fraction * 100
  if (percent === 0) return '0%'
  if (percent < 0.1) return '<0.1%'
  return `${percent < 10 ? percent.toFixed(1) : percent.toFixed(0)}%`
}

const and = (...clauses: (string | null)[]) => (clauses.some((c) => c === null) ? null : clauses.reduce<string>((a, c) => appendFilter(a, c!), ''))
const or = (...clauses: (string | null)[]) => (clauses.some((c) => c === null) ? null : `(${clauses.join(' or ')})`)

/** A span of this service; `not has(@Service)` for spans without one. */
const inService = (name: string | null) => (name === null ? 'not has(@Service)' : propertyFilter({ builtIn: 'Service' }, name, 'include'))

const attribute = (key: string, value: string) => propertyFilter({ path: [key] }, value, 'include')

// The attributes that name a node of each kind, as the server reads them.
const namedBy: Record<ServiceMapNodeKind, string[]> = {
  service: ['peer.service'],
  database: ['db.system.name', 'db.system'],
  messaging: ['messaging.system'],
  external: ['server.address', 'net.peer.name'],
}

/** A client or producer span calling the node (kind, name) that sends no spans. */
function callsTo(kind: ServiceMapNodeKind, name: string): string | null {
  const names = namedBy[kind].map((key) => attribute(key, name))
  return and("@Kind in ['Client', 'Producer']", names.length === 1 ? names[0] : or(...names))
}

/**
 * Span TQL for the traces behind a node: spans in the service (or, for one known only from its callers, the client
 * spans naming it); for something that sends no spans, the calls to it. Null when the name can't be written in TQL.
 */
export function nodeFilter(node: Pick<ServiceMapNode, 'kind' | 'name'>): string | null {
  if (node.kind === 'service') {
    return node.name === null ? inService(null) : or(inService(node.name), attribute('peer.service', node.name))
  }
  return node.name === null ? null : callsTo(node.kind, node.name)
}

/**
 * Span TQL for the traces behind a call: between services, spans of the callee (trace search can't also ask for the
 * caller), or the caller's client spans naming it; to something that sends no spans, the caller's spans calling it.
 */
export function edgeFilter(edge: Pick<ServiceMapEdge, 'source' | 'target' | 'targetKind'>): string | null {
  if (edge.target === null) return edge.targetKind === 'service' ? inService(null) : null
  if (edge.targetKind === 'service') return or(inService(edge.target), and(inService(edge.source), attribute('peer.service', edge.target)))
  return and(inService(edge.source), callsTo(edge.targetKind, edge.target))
}

/** Only the failed spans of `filter`. */
export const failedOnly = (filter: string) => appendFilter(filter, "@Status = 'Error'")
