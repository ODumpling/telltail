import type { EventPattern } from '@/lib/api'

export type PatternSort = { by: 'count' | 'text'; descending: boolean }

/** A share of the total as a percentage: one decimal, `<0.1%` for a sliver. */
export function formatShare(count: number, total: number): string {
  if (total <= 0) return '0%'
  const share = (count / total) * 100
  return share > 0 && share < 0.1 ? '<0.1%' : `${share.toLocaleString(undefined, { maximumFractionDigits: 1 })}%`
}

/** The listed patterns sorted for display: by events or by text (ties by events, the most first, then text). */
export function sortPatterns(patterns: EventPattern[], sort: PatternSort): EventPattern[] {
  const sign = sort.descending ? -1 : 1
  return [...patterns].sort((a, b) =>
    sort.by === 'count'
      ? sign * (a.count - b.count) || a.text.localeCompare(b.text)
      : sign * a.text.localeCompare(b.text) || b.count - a.count,
  )
}

// Longest pattern text an action's accessible name repeats.
const maxLabelText = 80

/** A pattern's text for an accessible name: at most {@link maxLabelText} characters, then `…`. */
export function labelText(text: string): string {
  const characters = Array.from(text)
  return characters.length <= maxLabelText ? text : `${characters.slice(0, maxLabelText).join('')}…`
}
