import { parseSearchWith, stringifySearchWith } from '@tanstack/react-router'

/**
 * Router search (de)serialization that keeps values as typed in the URL: no JSON decoding, so
 * `?filter=null` or `?filter="x"` stay filter text. Canonical numbers/booleans still decode to
 * primitives (e.g. `123`), which `String()` turns back into the same text.
 */
export const searchSerialization = {
  parseSearch: parseSearchWith((value) => value),
  stringifySearch: stringifySearchWith(JSON.stringify),
}
