import { describe, expect, it } from 'vitest'
import { isRawJson, parseJson } from './json'

describe('parseJson', () => {
  it('keeps integers beyond 2^53 exact and leaves other values alone', () => {
    const parsed = parseJson<{ big: unknown; neg: unknown; safe: unknown; double: unknown; nested: { list: unknown[] } }>(
      '{"big":9007199254740993,"neg":-123456789012345678901234567890,"safe":9007199254740991,"double":1.5e300,"nested":{"list":[18446744073709551615,"x"]}}',
    )

    expect(isRawJson(parsed.big)).toBe(true)
    expect(JSON.stringify(parsed.big)).toBe('9007199254740993')
    expect(JSON.stringify(parsed.neg)).toBe('-123456789012345678901234567890')
    expect(parsed.safe).toBe(9007199254740991)
    expect(parsed.double).toBe(1.5e300)
    expect(JSON.stringify(parsed.nested)).toBe('{"list":[18446744073709551615,"x"]}')
    expect(isRawJson(parsed.nested)).toBe(false)
  })
})
