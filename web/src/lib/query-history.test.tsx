import type { ReactNode } from 'react'
import { QueryClientProvider } from '@tanstack/react-query'
import { renderHook, waitFor } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { createQueryClient } from '@/lib/query-client'
import { eventHistoryKinds, useQueryHistory, useRecordQuery } from '@/lib/query-history'

describe('query history', () => {
  it('clears only after a run still being recorded, so the run can’t come back', async () => {
    const pendingRecords: (() => void)[] = []
    const finishRecord = () => pendingRecords.forEach((finish) => finish())
    const sent: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (input, init) => {
        const method = init?.method ?? 'GET'
        if (method === 'GET') return Response.json([])
        sent.push(`${method} ${String(input)}`)
        if (method === 'POST') await new Promise<void>((resolve) => pendingRecords.push(resolve))
        return method === 'POST' ? Response.json({}) : new Response(null, { status: 204 })
      }),
    )
    const client = createQueryClient({ onUnauthorized: () => {}, retry: false })
    const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>
    const { result } = renderHook(() => ({ record: useRecordQuery(), history: useQueryHistory(eventHistoryKinds) }), { wrapper })

    result.current.record('events', "  'timeout'  ")
    result.current.record('events', '   ')
    result.current.history.onClear()
    await waitFor(() => expect(sent).toEqual(['POST /api/query-history']))
    // Records go out at once, never queued behind another (a queued one would carry whoever is signed in by then).
    result.current.record('aggregates', 'select count(*)')
    await waitFor(() => expect(sent).toEqual(['POST /api/query-history', 'POST /api/query-history']))
    await new Promise((resolve) => setTimeout(resolve, 20))
    expect(sent).toHaveLength(2)

    finishRecord()
    await waitFor(() => expect(sent).toHaveLength(3))
    expect(sent[2]).toBe('DELETE /api/query-history?kind=events&kind=aggregates')
  })
})
