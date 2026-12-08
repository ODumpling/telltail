// Regenerates countries-110m.json from Natural Earth's 1:110m Admin 0 countries (public domain):
//   curl -LO https://raw.githubusercontent.com/nvkelso/natural-earth-vector/master/geojson/ne_110m_admin_0_countries.geojson
//   node web/src/lib/geo/countries-110m.mjs ne_110m_admin_0_countries.geojson web/src/lib/geo/countries-110m.json
// Each country becomes { c: ISO 3166-1 alpha-2 code ('' when it has none), n: name, d: SVG path } in an
// equirectangular projection (x = longitude + 180, y = 90 - latitude, to 0.1 degree). Antarctica is left out.
import fs from 'node:fs'

const [input, output] = process.argv.slice(2)
const geo = JSON.parse(fs.readFileSync(input, 'utf8'))
const round = (v) => Math.round(v * 10) / 10
const countries = []
for (const feature of geo.features) {
  const p = feature.properties
  // ISO_A2 is -99 for a few (France, Norway); ISO_A2_EH fills those in.
  const code = [p.ISO_A2_EH, p.ISO_A2].find((c) => c && c !== '-99') ?? ''
  if (code === 'AQ') continue
  const polygons = feature.geometry.type === 'Polygon' ? [feature.geometry.coordinates] : feature.geometry.coordinates
  let d = ''
  for (const polygon of polygons)
    for (const ring of polygon) {
      let previous = null
      let segment = ''
      for (const [lon, lat] of ring) {
        const point = `${round(lon + 180)} ${round(90 - lat)}`
        if (point === previous) continue
        segment += (segment ? ' ' : 'M') + point
        previous = point
      }
      d += segment + 'Z'
    }
  countries.push({ c: code, n: p.NAME, d })
}
countries.sort((a, b) => a.c.localeCompare(b.c) || a.n.localeCompare(b.n))
fs.writeFileSync(output, JSON.stringify(countries))
