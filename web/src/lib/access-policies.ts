/** Hidden names, one a line or comma-separated (a comma inside backticks is part of the name). */
export function parseHidden(text: string): string[] {
  const names: string[] = []
  let name = ''
  let quoted = false
  for (const c of text) {
    if (c === '`') quoted = !quoted
    if (!quoted && (c === ',' || c === '\n')) {
      names.push(name)
      name = ''
    } else name += c
  }
  names.push(name)
  return names.map((n) => n.trim()).filter(Boolean)
}
