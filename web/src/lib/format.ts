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
