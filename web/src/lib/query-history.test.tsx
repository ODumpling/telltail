import type { ReactNode } from 'react'
import { QueryClientProvider } from '@tanstack/react-query'
import { renderHook, waitFor } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { createQueryClient } from '@/lib/query-client'
import { eventHistoryKinds, useQueryHistory, useRecordQuery } from '@/lib/query-history'

describe('query history', () => {
  it('sends records and clears at once, never held back for another request', async () => {
    const sent: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (input, init) => {
        const method = init?.method ?? 'GET'
        if (method === 'GET') return Response.json([])
        sent.push(`${method} ${String(input)} ${String(init?.body ?? '')}`.trim())
        // Records never answer: nothing else may wait for them (it would go out under whoever is signed in by then).
        if (method === 'POST') return new Promise<Response>(() => {})
        return new Response(null, { status: 204 })
      }),
    )
    const client = createQueryClient({ onUnauthorized: () => {}, retry: false })
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>
    const { result } = renderHook(() => ({ record: useRecordQuery(), history: useQueryHistory(eventHistoryKinds) }), { wrapper })

    result.current.record('events', "  'timeout'  ")
    result.current.record('events', '   ')
    result.current.record('aggregates', 'select count(*)')
    result.current.history.onClear()

    await waitFor(() =>
      expect(sent).toEqual([
        `POST /api/query-history {"kind":"events","query":"'timeout'"}`,
        'POST /api/query-history {"kind":"aggregates","query":"select count(*)"}',
        'DELETE /api/query-history?kind=events&kind=aggregates',
      ]),
    )
  })
})
