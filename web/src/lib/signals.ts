import { noSignals, type SelectedSignals, type Signal } from '@/lib/api'

/**
 * The `?signals=` URL value as canonical text (`1,4`: unique positive ids, ascending), or undefined for none. A lone
 * id arrives as a number (see searchSerialization).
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
 * out and the key carries each filter, so an edited signal reruns the search; until then the ids go as they are.
 */
export function selectSignals(ids: number[], list: Signal[] | undefined): SelectedSignals {
  if (ids.length === 0) return noSignals
  if (!list) return { ids, key: ids.join(',') }
  const selected = list.filter((s) => ids.includes(s.id)).sort((a, b) => a.id - b.id)
  return { ids: selected.map((s) => s.id), key: JSON.stringify(selected.map((s) => [s.id, s.filter])) }
}
