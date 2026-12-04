import type { ReactNode } from 'react'
import { QueryClientProvider, onlineManager } from '@tanstack/react-query'
import { act, renderHook, waitFor } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { createQueryClient } from '@/lib/query-client'
import { eventHistoryKinds, useQueryHistory, useRecordQuery } from '@/lib/query-history'

function renderHistory() {
  const client = createQueryClient({ onUnauthorized: () => {}, retry: false })
  const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>
  return renderHook(() => ({ record: useRecordQuery(), history: useQueryHistory(eventHistoryKinds) }), { wrapper }).result
}

describe('query history', () => {
  it('sends runs at once and disables clearing until they are recorded', async () => {
    const sent: string[] = []
    const pending: (() => void)[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (input, init) => {
        const method = init?.method ?? 'GET'
        if (method === 'GET') return Response.json([])
        sent.push(`${method} ${String(input)} ${String(init?.body ?? '')}`.trim())
        if (method === 'POST') await new Promise<void>((resolve) => pending.push(resolve))
        return method === 'POST' ? Response.json({}) : new Response(null, { status: 204 })
      }),
    )
    const result = renderHistory()

    result.current.record('events', "  'timeout'  ")
    result.current.record('events', '   ')
    result.current.record('aggregates', 'select count(*)')

    // Neither waits for the other (a held request would go out under whoever is signed in by then).
    await waitFor(() =>
      expect(sent).toEqual([
        `POST /api/query-history {"kind":"events","query":"'timeout'"}`,
        'POST /api/query-history {"kind":"aggregates","query":"select count(*)"}',
      ]),
    )
    expect(result.current.history.clearDisabled).toBe(true)

    pending.forEach((finish) => finish())
    await waitFor(() => expect(result.current.history.clearDisabled).toBe(false))
    act(() => result.current.history.onClear())
    await waitFor(() => expect(sent.at(-1)).toBe('DELETE /api/query-history?kind=events&kind=aggregates'))
  })

  it('sends a run even while offline, never later under another session', async () => {
    const sent: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (input, init) => {
        if (init?.method === 'POST') sent.push(String(input))
        return Response.json([])
      }),
    )
    const result = renderHistory()
    onlineManager.setOnline(false)
    try {
      result.current.record('events', "'timeout'")
      await waitFor(() => expect(sent).toEqual(['/api/query-history']))
    } finally {
      onlineManager.setOnline(true)
    }
  })

  it('can clear again once a run is saved, even while the list is still reloading', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (_input, init) => {
        if (init?.method === 'POST') return Response.json({})
        // The reload after the run never answers.
        if (vi.mocked(fetch).mock.calls.filter(([, i]) => !i?.method).length > 1) return new Promise<Response>(() => {})
        return Response.json([])
      }),
    )
    const result = renderHistory()
    await waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled())

    result.current.record('events', "'timeout'")
    await waitFor(() => expect(vi.mocked(fetch).mock.calls.filter(([, i]) => !i?.method)).toHaveLength(2))
    await waitFor(() => expect(result.current.history.clearDisabled).toBe(false))
  })

  it('forgets cleared queries at once, even if the reload stalls', async () => {
    let loads = 0
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (_input, init) => {
        if (init?.method === 'DELETE') return new Response(null, { status: 204 })
        loads += 1
        if (loads > 1) return new Promise<Response>(() => {})
        return Response.json([
          { kind: 'events', query: "'a'", ranAt: '2026-12-04T00:00:00Z' },
          { kind: 'events', query: "'multi\nline'", ranAt: '2026-12-04T00:00:00Z' },
        ])
      }),
    )
    const result = renderHistory()
    // A query with a line break isn't offered: the one-line box would change it.
    await waitFor(() => expect(result.current.history.queries).toEqual(["'a'"]))

    act(() => result.current.history.onClear())

    await waitFor(() => expect(result.current.history.queries).toEqual([]))
  })

  it('says when clearing failed', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (_input, init) => (init?.method === 'DELETE' ? new Response(null, { status: 500 }) : Response.json([]))),
    )
    const result = renderHistory()

    act(() => result.current.history.onClear())

    await waitFor(() => expect(result.current.history.clearFailed).toBe(true))
  })

  it('shows a run recorded while the first load was still on its way', async () => {
    let stored: string[] = []
    let firstLoad: (() => void) | null = null
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(async (_input, init) => {
        if (init?.method === 'POST') {
          stored = ["'timeout'"]
          return Response.json({})
        }
        // The first load reads the list before the run is stored, and answers after it is.
        const snapshot = stored.map((query) => ({ kind: 'events', query, ranAt: '2026-12-04T00:00:00Z' }))
        if (!firstLoad) await new Promise<void>((resolve) => (firstLoad = resolve))
        return Response.json(snapshot)
      }),
    )
    const result = renderHistory()
    await waitFor(() => expect(firstLoad).not.toBeNull())

    result.current.record('events', "'timeout'")
    await new Promise((resolve) => setTimeout(resolve, 20))
    firstLoad!()

    await waitFor(() => expect(result.current.history.queries).toEqual(["'timeout'"]))
  })
})
