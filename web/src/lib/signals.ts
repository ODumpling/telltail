import { noSignals, type SelectedSignals, type Signal } from '@/lib/api'

/**
 * The `?signals=` URL value as canonical text (`1,4`: unique positive ids, ascending), or undefined for none. A lone
 * id arrives as a number (see searchSerialization). Not capped: a view that combines them uses the first
 * {@link maxSelectedSignals} and says so (the router rewrites the URL to this text, so the extra ones would vanish).
 */
export function parseSignalsParam(value: unknown): string | undefined {
  if (typeof value !== 'string' && typeof value !== 'number') return undefined
  return formatSignalIds(String(value).split(',').map((part) => Number(part.trim())))
}

/** Ids as `?signals=` text; undefined when there are none. */
export function formatSignalIds(ids: number[]): string | undefined {
  const valid = [...new Set(ids.filter((id) => Number.isSafeInteger(id) && id > 0))].sort((a, b) => a - b)
  return valid.length > 0 ? valid.join(',') : undefined
}

/** At most this many signals combine into one search (`SignalService.MaxSelected` on the server). */
export const maxSelectedSignals = 50

export const signalIds = (param: string | undefined): number[] => (param ? param.split(',').map(Number) : [])

/** `ids` with `id` added, or removed if it was there. */
export const toggleSignalId = (ids: number[], id: number) => (ids.includes(id) ? ids.filter((i) => i !== id) : [...ids, id])

/**
 * What to send for the selected `ids`. Once the list is loaded, ids with no signal (deleted, or never valid) are left
 * out, or with `keepUnknown` kept (the server skips them), and the key carries each listed signal's filter and group,
 * so an edited signal reruns the search; until then the ids go as they are.
 */
export function selectSignals(ids: number[], list: Signal[] | undefined, { keepUnknown = false } = {}): SelectedSignals {
  if (ids.length === 0) return noSignals
  if (!list) return { ids, key: ids.join(',') }
  const known = new Map(list.map((s) => [s.id, s]))
  const sent = [...new Set(ids)].filter((id) => keepUnknown || known.has(id)).sort((a, b) => a - b)
  const key = sent.map((id) => {
    const signal = known.get(id)
    return signal ? [id, groupKey(signal.group) ?? null, signal.filter] : [id]
  })
  return { ids: sent, key: JSON.stringify(key) }
}

/** A group as compared: trimmed and lower-cased (the server compares case-insensitively); undefined = none. */
export const groupKey = (group: string | null | undefined): string | undefined => group?.trim().toLowerCase() || undefined

/**
 * Signals in one group (ORed when selected together). `name` is the spelling of its lowest-id signal, as on the server
 * (`SignalFilter.GroupName`): saving re-spells a group alike, but a race can leave two spellings.
 */
export type SignalGroup = { key: string; name: string; signals: Signal[] }

/**
 * `signals` for display: the ungrouped ones, then each group by name, both keeping the order given (the server lists
 * signals by title).
 */
export function arrangeSignals(signals: Signal[]): { ungrouped: Signal[]; groups: SignalGroup[] } {
  const ungrouped: Signal[] = []
  const groups = new Map<string, SignalGroup & { nameId: number }>()
  for (const signal of signals) {
    const key = groupKey(signal.group)
    if (key === undefined) ungrouped.push(signal)
    else {
      const group = groups.get(key) ?? { key, name: signal.group!.trim(), nameId: signal.id, signals: [] }
      if (signal.id < group.nameId) Object.assign(group, { name: signal.group!.trim(), nameId: signal.id })
      group.signals.push(signal)
      groups.set(key, group)
    }
  }
  const sorted = [...groups.values()].sort((a, b) => compareNames(a.name, b.name))
  return { ungrouped, groups: sorted.map(({ key, name, signals: members }) => ({ key, name, signals: members })) }
}

/** The distinct group names, sorted (for the signal form's suggestions). */
export const groupNames = (signals: Signal[]): string[] => arrangeSignals(signals).groups.map((g) => g.name)

/**
 * The selected signals' combination in words, as the server combines them (`SignalFilter.Describe`): ungrouped ones
 * by title, then each group as `Name: A or B` (groups by name, signals by id), joined by ` · `. Undefined for none.
 */
export function describeSignals(selected: Signal[]): string | undefined {
  const { ungrouped, groups } = arrangeSignals([...selected].sort((a, b) => a.id - b.id))
  const parts = [...ungrouped.map((s) => s.title), ...groups.map((g) => `${g.name}: ${g.signals.map((s) => s.title).join(' or ')}`)]
  return parts.length > 0 ? parts.join(' · ') : undefined
}

const compareNames = (a: string, b: string) => {
  const la = a.toLowerCase()
  const lb = b.toLowerCase()
  return la < lb ? -1 : la > lb ? 1 : a < b ? -1 : a > b ? 1 : 0
}
