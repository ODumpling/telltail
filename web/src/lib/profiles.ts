import type { FlameGraph, ProfileTypeInfo, Span } from '@/lib/api'
import { formatBytes, formatCount } from '@/lib/format'
import { epochMicros, formatDuration } from '@/lib/trace'

/** A profile type as the API takes it: `sample type:unit`, e.g. `cpu:nanoseconds`. */
export const profileTypeKey = (t: { type: string; unit: string }) => `${t.type}:${t.unit}`

/** `cpu:nanoseconds` → cpu and nanoseconds (a sample type may hold a colon; the unit is after the last one). */
export function parseProfileType(key: string): { type: string; unit: string } {
  const at = key.lastIndexOf(':')
  return at <= 0 ? { type: key, unit: '' } : { type: key.slice(0, at), unit: key.slice(at + 1) }
}

const nanosPer: Record<string, number> = { nanoseconds: 1, ns: 1, microseconds: 1e3, us: 1e3, milliseconds: 1e6, ms: 1e6, seconds: 1e9, s: 1e9 }

/** A summed sample value in its unit: a duration for time units, a size for bytes, else a count. */
export function formatProfileValue(value: number, unit: string): string {
  const u = unit.toLowerCase()
  if (u in nanosPer) return formatDuration(value * nanosPer[u])
  if (u === 'bytes' || u === 'by') return formatBytes(value)
  if (u === '' || u === 'count' || u === 'samples') return formatCount(value)
  return `${formatCount(value)} ${unit}`
}

/** `part` of `whole` as a percentage with one decimal (`0` when `whole` is). */
export const percentOf = (part: number, whole: number) => (whole > 0 ? `${((part / whole) * 100).toFixed(1)}%` : '0%')

/**
 * The type a page opens with when none is picked: of `service`'s types (any service's when undefined), a CPU one
 * (`cpu`, `process_cpu`, …) if sent, else the one with the most profiles.
 */
export function defaultProfileType(types: ProfileTypeInfo[], service: string | undefined): string | undefined {
  const candidates = types.filter((t) => service === undefined || t.service === service)
  const byProfiles = [...candidates].sort((a, b) => b.profiles - a.profiles)
  const cpu = byProfiles.find((t) => /(^|[_.])cpu$/i.test(t.type))
  const pick = cpu ?? byProfiles[0]
  return pick && profileTypeKey(pick)
}

/** A node's place in a drawn flame graph: `x` and `width` are fractions of the full width; row `depth` from the top. */
export type FlameRect = { node: number; depth: number; x: number; width: number }

/**
 * Lays out `graph` zoomed to node `focus`: its ancestors (and it) span the full width, its subtree is scaled to that
 * width, and the rest isn't drawn. Children start at their parent's left edge in the order the API sent them (by
 * name), so a node's self value is the gap at its right. `depth` is the number of rows.
 */
export function layoutFlameGraph(graph: FlameGraph, focus = 0): { rects: FlameRect[]; depth: number } {
  const { nodes } = graph
  if (nodes.length === 0) return { rects: [], depth: 0 }
  const at = focus >= 0 && focus < nodes.length ? focus : 0
  const x = new Float64Array(nodes.length)
  const depth = new Int32Array(nodes.length)
  const used = new Float64Array(nodes.length)
  nodes.forEach((node, i) => {
    if (node.parent < 0) return
    x[i] = x[node.parent] + used[node.parent]
    used[node.parent] += node.total
    depth[i] = depth[node.parent] + 1
  })

  const rects: FlameRect[] = []
  for (let p = at; p >= 0; p = nodes[p].parent) rects.push({ node: p, depth: depth[p], x: 0, width: 1 })
  rects.reverse()
  const scale = nodes[at].total
  // Nodes are in pre-order: the subtree is the run after `at` deeper than it.
  for (let i = at + 1; i < nodes.length && depth[i] > depth[at]; i++) {
    rects.push({ node: i, depth: depth[i], x: scale > 0 ? (x[i] - x[at]) / scale : 0, width: scale > 0 ? nodes[i].total / scale : 0 })
  }
  return { rects, depth: rects.reduce((max, r) => Math.max(max, r.depth + 1), 0) }
}

/**
 * The value of the nodes whose function name contains `search` (case-insensitive), counting a match inside another
 * match once.
 */
export function matchedTotal(graph: FlameGraph, search: string): number {
  const needle = search.trim().toLowerCase()
  if (!needle) return 0
  const matched = new Uint8Array(graph.nodes.length)
  let total = 0
  graph.nodes.forEach((node, i) => {
    const inMatch = node.parent >= 0 && matched[node.parent] === 1
    const hit = graph.names[node.name].toLowerCase().includes(needle)
    matched[i] = inMatch || hit ? 1 : 0
    if (hit && !inMatch) total += node.total
  })
  return total
}

/** A warm colour per function name, the same on every render. */
export function flameColor(name: string): string {
  let hash = 0
  for (let i = 0; i < name.length; i++) hash = (hash * 31 + name.charCodeAt(i)) | 0
  const n = Math.abs(hash)
  return `hsl(${n % 50} ${70 + (n % 20)}% ${58 + ((n >> 8) % 14)}%)`
}

/** Spans at least this long get a link to the profiles taken while they ran. */
export const profileLinkMinNs = 10_000_000

/**
 * The Profiles page's search for `span`: its service's profiles while it ran (from its start to its end, out to whole
 * milliseconds), narrowed to samples linked to the span when there are any. `undefined` for a span shorter than
 * {@link profileLinkMinNs} or without a service.
 */
export function profileSearch(span: Span) {
  if (!span.service || span.durationNs < profileLinkMinNs) return undefined
  const startUs = epochMicros(span.start)
  return {
    service: span.service,
    traceId: span.traceId,
    spanId: span.spanId,
    from: new Date(Math.floor(startUs / 1000)).toISOString(),
    to: new Date(Math.ceil(startUs / 1000 + span.durationNs / 1e6)).toISOString(),
  }
}
