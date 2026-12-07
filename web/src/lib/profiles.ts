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
 * What the flame graph highlights: function names containing `text` (case-insensitive) as typed, or exactly `text`
 * when picked from the functions table (so `main.parse` doesn't also light up `main.parseX`).
 */
export type FlameSearch = { text: string; exact: boolean }

/** Whether `name` is highlighted by `search`; nothing is when its text is blank. */
export function matchesSearch(name: string, search: FlameSearch): boolean {
  const needle = search.text.trim()
  if (!needle) return false
  return search.exact ? name === needle : name.toLowerCase().includes(needle.toLowerCase())
}

/** The value of the nodes `search` highlights, counting a match inside another match once. */
export function matchedTotal(graph: FlameGraph, search: FlameSearch | string): number {
  const query = typeof search === 'string' ? { text: search, exact: false } : search
  if (!query.text.trim()) return 0
  const matched = new Uint8Array(graph.nodes.length)
  let total = 0
  graph.nodes.forEach((node, i) => {
    const inMatch = node.parent >= 0 && matched[node.parent] === 1
    const hit = matchesSearch(graph.names[node.name], query)
    matched[i] = inMatch || hit ? 1 : 0
    if (hit && !inMatch) total += node.total
  })
  return total
}

/**
 * Per node, the value of the calls left out of the graph (past its node limit): its total less its self and its kept
 * children's totals. It is drawn as the unlabelled space at the right of the node's children.
 */
export function hiddenValues(graph: FlameGraph): Float64Array {
  const children = new Float64Array(graph.nodes.length)
  graph.nodes.forEach((node) => {
    if (node.parent >= 0) children[node.parent] += node.total
  })
  return Float64Array.from(graph.nodes, (node, i) => Math.max(0, node.total - node.self - children[i]))
}

/**
 * Where an arrow key moves from node `from` among the drawn `rects` (in layout order): left and right to the drawn
 * sibling before or after it, up to its parent, down to its first drawn child. Stays put when there is none; a node
 * not drawn moves to the first drawn one.
 */
export function moveInFlameGraph(graph: FlameGraph, rects: FlameRect[], from: number, key: string): number {
  const at = rects.findIndex((r) => r.node === from)
  if (at < 0) return rects[0]?.node ?? from
  const parent = graph.nodes[from].parent
  switch (key) {
    case 'ArrowUp':
      return parent >= 0 && rects.some((r) => r.node === parent) ? parent : from
    case 'ArrowDown':
      return rects.find((r) => graph.nodes[r.node].parent === from)?.node ?? from
    case 'ArrowLeft':
    case 'ArrowRight': {
      const siblings = rects.filter((r) => graph.nodes[r.node].parent === parent && r.depth === rects[at].depth)
      const i = siblings.findIndex((r) => r.node === from) + (key === 'ArrowLeft' ? -1 : 1)
      return siblings[i]?.node ?? from
    }
    default:
      return from
  }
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
