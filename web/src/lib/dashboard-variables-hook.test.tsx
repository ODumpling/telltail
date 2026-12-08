import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, renderHook, waitFor } from '@testing-library/react'
import type { ReactNode } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { DashboardVariable } from '@/lib/api'
import { useDashboardVariables } from '@/lib/dashboard-variables'

const service: DashboardVariable = {
  name: 'service',
  label: null,
  kind: 'query',
  options: [],
  query: 'select count(*) group by @Service',
  multi: false,
  includeAll: false,
  default: [],
}

const rows = (values: unknown[]) =>
  Response.json({ columns: [{ name: '@Service', type: 'string', kind: 'group' }], rows: values.map((v) => [v, 1]), truncated: false })

function render(respond: () => Response, retry: number | false = false) {
  vi.stubGlobal('fetch', vi.fn<typeof fetch>(async () => respond()))
  // Retries far apart, as the app's are (seconds): the hook mustn't wait for them.
  const client = new QueryClient({ defaultOptions: { queries: { retry, retryDelay: 60_000 } } })
  const wrapper = ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>
  const hook = renderHook(() => useDashboardVariables([service], undefined, { range: '1h' }), { wrapper })
  return { client, hook }
}

describe('useDashboardVariables', () => {
  afterEach(() => vi.unstubAllGlobals())

  it('offers only values a query can be given, picking the first of those', async () => {
    const { hook } = render(() => rows(['x'.repeat(1001), 'a\0b', 'api', 'web']))
    await waitFor(() => expect(hook.result.current.states[0].options).toEqual(['api', 'web']))
    expect(hook.result.current.resolved).toEqual([['api']])
  })

  it('falls back to All when no value can be given', async () => {
    const { hook } = render(() => rows(['x'.repeat(1001)]))
    await waitFor(() => expect(hook.result.current.states[0].options).toEqual([]))
    expect(hook.result.current.resolved).toEqual([null])
  })

  it('falls back on the first failure, while retries go on behind', async () => {
    const { client, hook } = render(() => new Response(null, { status: 500 }), 3)
    await waitFor(() => expect(hook.result.current.states[0].error).not.toBeNull())
    expect(hook.result.current.resolved).toEqual([null])
    expect(client.getQueryCache().getAll()[0].state.status).toBe('pending')
  })

  it('stays failed while a query that never loaded is fetched again', async () => {
    let calls = 0
    let release: (() => void) | undefined
    const { client, hook } = render(() => {
      calls++
      return new Response(null, { status: 500 })
    })
    await waitFor(() => expect(hook.result.current.states[0].error).not.toBeNull())
    const seen: unknown[] = []
    const values = () => seen.push(hook.result.current.resolved[0])

    // The refetch (auto-refresh) waits: the query is pending again, without its error.
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>(
        () =>
          new Promise<Response>((resolve) => {
            calls++
            release = () => resolve(new Response(null, { status: 500 }))
          }),
      ),
    )
    let refetch: Promise<void> | undefined
    act(() => {
      refetch = client.refetchQueries({ queryKey: ['variable-options'] })
    })
    await waitFor(() => expect(calls).toBe(2))
    expect(client.getQueryCache().getAll()[0].state.status).toBe('pending')
    hook.rerender()
    values()
    expect(hook.result.current.states[0].error).not.toBeNull()

    await act(async () => {
      release!()
      await refetch
    })
    values()
    expect(seen).toEqual([null, null])
    expect(hook.result.current.states[0].error).not.toBeNull()
  })

  it('keeps the values it had when a reload fails, and says so', async () => {
    let fail = false
    const { client, hook } = render(() => (fail ? new Response(null, { status: 500 }) : rows(['api', 'web'])))
    await waitFor(() => expect(hook.result.current.resolved).toEqual([['api']]))

    fail = true
    await act(() => client.refetchQueries({ queryKey: ['variable-options'] }))
    await waitFor(() => expect(hook.result.current.states[0].error).not.toBeNull())
    expect(hook.result.current.states[0].options).toEqual(['api', 'web'])
    expect(hook.result.current.resolved).toEqual([['api']])
  })
})
