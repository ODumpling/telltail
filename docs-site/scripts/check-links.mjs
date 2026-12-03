// Checks every internal link in the built site (.vitepress/dist): the page must exist and, for #fragment links, the
// target page must have an element with that id. VitePress itself only checks that linked pages exist.
import { readdirSync, readFileSync, existsSync } from 'node:fs'
import { join, relative, dirname, posix } from 'node:path'
import { fileURLToPath } from 'node:url'

const dist = fileURLToPath(new URL('../.vitepress/dist/', import.meta.url))
const base = process.env.DOCS_BASE ?? '/telltail/'

const pages = readdirSync(dist, { recursive: true }).filter((f) => f.endsWith('.html')).map((f) => f.split('\\').join('/'))
const ids = new Map(pages.map((page) => [page, new Set([...readFileSync(join(dist, page), 'utf8').matchAll(/\sid="([^"]+)"/g)].map((m) => m[1]))]))

// /telltail/guide/install#x -> guide/install.html
const resolve = (path) => {
  const clean = decodeURIComponent(path === '' || path.endsWith('/') ? `${path}index` : path)
  for (const candidate of [`${clean}.html`, clean, `${clean}/index.html`]) {
    if (ids.has(candidate)) return candidate
  }
  return existsSync(join(dist, clean)) ? clean : null
}

const problems = []
for (const page of pages) {
  const html = readFileSync(join(dist, page), 'utf8')
  for (const [, href] of html.matchAll(/<a\b[^>]*\shref="([^"]+)"/g)) {
    if (/^(https?:|mailto:|data:)/.test(href)) continue
    const [path, fragment] = href.split('#')
    let target = page
    if (path) {
      const absolute = path.startsWith('/') ? path : posix.join('/', base, posix.dirname(page), path)
      if (!absolute.startsWith(base)) {
        problems.push(`${page}: ${href} is outside the site base ${base}`)
        continue
      }
      target = resolve(absolute.slice(base.length))
      if (!target) {
        problems.push(`${page}: ${href} → no such page`)
        continue
      }
    }
    if (fragment && target.endsWith('.html') && !ids.get(target)?.has(decodeURIComponent(fragment))) {
      problems.push(`${page}: ${href} → no #${fragment} on ${target}`)
    }
  }
}

if (problems.length > 0) {
  console.error([...new Set(problems)].join('\n'))
  console.error(`\n${new Set(problems).size} broken link(s).`)
  process.exit(1)
}
console.log(`Checked links in ${pages.length} pages: all resolve.`)
