/** A JSON number kept as its exact text: what `JSON.rawJSON` returns. `JSON.stringify` writes it back as is. */
export type RawJson = { readonly rawJSON: string }

// JSON.rawJSON / JSON.isRawJSON and the reviver's `source` are newer than the TypeScript lib in use.
const json = JSON as typeof JSON & {
  rawJSON?: (text: string) => RawJson
  isRawJSON?: (value: unknown) => boolean
}

const integer = /^-?\d+$/

/** Whether {@link parseJson} can keep an integer beyond 2^53 exact here (otherwise it is plain `JSON.parse`). */
export const keepsExactIntegers = typeof json.rawJSON === 'function'

/** Whether `value` is a number {@link parseJson} kept as text. */
export const isRawJson = (value: unknown): value is RawJson => json.isRawJSON?.(value) ?? false

/**
 * `JSON.parse`, except that an integer beyond 2^53 keeps its exact digits as a {@link RawJson} (plain parsing rounds
 * it). Where the browser lacks `JSON.rawJSON` or the reviver's source text, it is plain `JSON.parse`.
 */
export function parseJson<T>(text: string): T {
  const { rawJSON } = json
  if (!rawJSON) return JSON.parse(text) as T
  return JSON.parse(text, (_key, value: unknown, context?: { source?: string }) =>
    typeof value === 'number' && !Number.isSafeInteger(value) && context?.source !== undefined && integer.test(context.source)
      ? rawJSON(context.source)
      : value,
  ) as T
}
