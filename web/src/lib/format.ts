const units = ['B', 'KB', 'MB', 'GB', 'TB', 'PB']

/** Human-readable size in 1024-based units, e.g. `1.5 MB`. */
export function formatBytes(bytes: number): string {
  let value = bytes
  let unit = 0
  while (Math.abs(value) >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit++
  }
  return `${unit === 0 ? value : value.toFixed(value < 10 ? 1 : 0)} ${units[unit]}`
}

export const formatCount = (value: number) => value.toLocaleString()

/** `1 h 5 min`, `3 min`, `40 s`. */
export function formatDuration(seconds: number): string {
  const s = Math.max(0, Math.round(seconds))
  if (s < 60) return `${s} s`
  const minutes = Math.round(s / 60)
  if (minutes < 60) return `${minutes} min`
  return `${Math.floor(minutes / 60)} h ${minutes % 60} min`
}

/** An instant in the viewer's locale and time zone. */
export const formatDateTime = (iso: string) => new Date(iso).toLocaleString()
