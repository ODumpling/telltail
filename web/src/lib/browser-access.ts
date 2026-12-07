import type { ApiKey, BrowserAccess } from '@/lib/api'

/** What the browser settings fields hold while editing: origins one per line, limits as typed. */
export type BrowserDraft = { origins: string; requestsPerMinute: string; clientRequestsPerMinute: string }

export const emptyBrowserDraft: BrowserDraft = { origins: '', requestsPerMinute: '', clientRequestsPerMinute: '' }

export function draftOf(key: ApiKey): BrowserDraft {
  return {
    origins: key.allowedOrigins.join('\n'),
    requestsPerMinute: key.requestsPerMinute?.toString() ?? '',
    clientRequestsPerMinute: key.clientRequestsPerMinute?.toString() ?? '',
  }
}

/** The draft as a request, or field errors. Origins are checked by the server; limits must be whole numbers. */
export function parseBrowserDraft(draft: BrowserDraft): BrowserAccess | Record<string, string> {
  const allowedOrigins = draft.origins
    .split('\n')
    .map((origin) => origin.trim())
    .filter((origin) => origin.length > 0)
  const errors: Record<string, string> = {}
  if (allowedOrigins.length === 0) errors.allowedOrigins = 'Enter at least one origin, such as https://app.example.com.'
  const limit = (field: 'requestsPerMinute' | 'clientRequestsPerMinute') => {
    const text = draft[field].trim()
    if (text === '') return null
    if (!/^\d+$/.test(text) || Number(text) < 1) errors[field] = 'Enter a whole number of 1 or more, or leave it empty.'
    return Number(text)
  }
  const access = {
    allowedOrigins,
    requestsPerMinute: limit('requestsPerMinute'),
    clientRequestsPerMinute: limit('clientRequestsPerMinute'),
  }
  return Object.keys(errors).length > 0 ? errors : access
}

export function isBrowserAccess(value: BrowserAccess | Record<string, string>): value is BrowserAccess {
  return Array.isArray((value as BrowserAccess).allowedOrigins)
}

