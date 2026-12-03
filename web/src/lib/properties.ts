/** Parses `name=value` lines; returns an error message for a malformed line. */
export function parseProperties(text: string): Record<string, string> | string {
  const entries: [string, string][] = []
  for (const [index, line] of text.split('\n').entries()) {
    if (!line.trim()) continue
    const separator = line.indexOf('=')
    const name = separator < 0 ? '' : line.slice(0, separator).trim()
    if (!name) return `Line ${index + 1}: expected name=value.`
    entries.push([name, line.slice(separator + 1).trim()])
  }
  // fromEntries defines own properties, so names like __proto__ are kept.
  return Object.fromEntries(entries)
}
