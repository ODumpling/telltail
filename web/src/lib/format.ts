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

/** A whole number of seconds as an interval: `30 s`, `5 min`, `2 h`, `1 day` (larger units only when exact). */
export function formatEvery(seconds: number): string {
  if (seconds % 86_400 === 0) return seconds === 86_400 ? '1 day' : `${seconds / 86_400} days`
  if (seconds % 3600 === 0) return `${seconds / 3600} h`
  if (seconds % 60 === 0) return `${seconds / 60} min`
  return `${seconds} s`
}

/** An instant in the viewer's locale and time zone. */
export const formatDateTime = (iso: string) => new Date(iso).toLocaleString()

/** A message's first line, with ` …` when there are more. */
export function firstLine(message: string) {
  const end = message.search(/[\n\r\u2028\u2029]/)
  return end < 0 ? message : `${message.slice(0, end)} …`
}

const pad = (n: number, width = 2) => String(n).padStart(width, '0')

/** Local time as `YYYY-MM-DD HH:mm:ss.SSS`. */
export function formatTimestamp(iso: string) {
  const d = new Date(iso)
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`
}

/** A short "how long ago" (`5m ago`); give the full time in a title. */
export function timeAgo(iso: string, now = Date.now()) {
  const seconds = Math.max(0, Math.round((now - Date.parse(iso)) / 1000))
  if (seconds < 60) return `${seconds}s ago`
  if (seconds < 3600) return `${Math.floor(seconds / 60)}m ago`
  if (seconds < 86_400) return `${Math.floor(seconds / 3600)}h ago`
  return `${Math.floor(seconds / 86_400)}d ago`
}

/** The span between two instants in whole days (`1 day`, `6 days`), or whole hours under a day (`5 h`); null without both. */
export function formatSpan(fromIso: string | null, toIso: string | null): string | null {
  if (!fromIso || !toIso) return null
  const hours = Math.max(0, (Date.parse(toIso) - Date.parse(fromIso)) / 3_600_000)
  if (hours < 24) return `${Math.max(1, Math.floor(hours))} h`
  const days = Math.floor(hours / 24)
  return days === 1 ? '1 day' : `${days} days`
}
