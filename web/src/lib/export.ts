import type { AggregateQueryResult } from '@/lib/api'

/** Saves `blob` as a download named `fileName`. */
export function saveFile(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob)
  const link = document.createElement('a')
  link.href = url
  link.download = fileName
  link.style.display = 'none'
  document.body.append(link)
  link.click()
  link.remove()
  // After the click has handed the URL to the download.
  setTimeout(() => URL.revokeObjectURL(url), 0)
}

const pad = (n: number) => String(n).padStart(2, '0')

/** `<base>-YYYYMMDDTHHmmssZ.<extension>`, `base` reduced to lower-case letters, digits and dashes. */
export function exportFileName(base: string, extension: string, now = new Date()) {
  const slug =
    base
      .toLowerCase()
      .replace(/[^\p{L}\p{N}]+/gu, '-')
      .replace(/^-+|-+$/g, '')
      .slice(0, 60) || 'telltail'
  const stamp = `${now.getUTCFullYear()}${pad(now.getUTCMonth() + 1)}${pad(now.getUTCDate())}T${pad(now.getUTCHours())}${pad(now.getUTCMinutes())}${pad(now.getUTCSeconds())}Z`
  return `${slug}-${stamp}.${extension}`
}

/**
 * One RFC 4180 cell. As in the server's event CSV, a value starting with `= + - @` (or their full-width forms), a tab,
 * carriage return or line feed (also after a `;` or line break inside the value) gets a
 * leading `'` so spreadsheets don't run it as a formula; numbers are written as they are.
 */
export function csvCell(value: unknown): string {
  if (value === null || value === undefined) return ''
  if (typeof value === 'number') return String(value)
  let text = typeof value === 'string' ? value : JSON.stringify(value)
  const guarded = /^[=+\-@\t\r\n\uFF1D\uFF0B\uFF0D\uFF20]/.test(text)
  if (guarded) text = `'${text}`
  // Excel in locales whose list separator is ';' splits lines there and, as quotes only count at a field's start, at
  // line breaks inside values too: a formula start after one (past any quotes) would start a cell.
  text = text.replace(/([;\r\n]"*)(?=[=+\-@\t\uFF1D\uFF0B\uFF0D\uFF20])/g, "$1'")
  return guarded || /[",\r\n]/.test(text) ? `"${text.replaceAll('"', '""')}"` : text
}

/** An aggregate result as CSV: a header of column names, then one line per row (CRLF). */
export function aggregateCsv(result: AggregateQueryResult): string {
  const lines = [result.columns.map((c) => csvCell(c.name)), ...result.rows.map((row) => result.columns.map((_, i) => csvCell(row[i])))]
  return lines.map((cells) => `${cells.join(',')}\r\n`).join('')
}

/** An aggregate result as JSON, as `POST /api/query` returns it plus the concrete bounds it ran over. */
export function aggregateJson(result: AggregateQueryResult): string {
  const { from, to, columns, rows, truncated } = result
  return `${JSON.stringify({ from: from ?? null, to: to ?? null, columns, rows, truncated }, null, 2)}\n`
}

export type AggregateExportFormat = 'csv' | 'json'

/** A format in an export menu. */
export type ExportOption<F extends string> = { format: F; label: string }

export const aggregateExportOptions: ExportOption<AggregateExportFormat>[] = [
  { format: 'csv', label: 'CSV' },
  { format: 'json', label: 'JSON' },
]

/** Saves an aggregate result (what the table shows) as `<name>-<time>.csv|json`. */
export function saveAggregate(result: AggregateQueryResult, format: AggregateExportFormat, name: string) {
  const blob =
    format === 'csv'
      ? new Blob([aggregateCsv(result)], { type: 'text/csv;charset=utf-8' })
      : new Blob([aggregateJson(result)], { type: 'application/json' })
  saveFile(blob, exportFileName(name, format))
}
