import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { Role, Signal } from '@/lib/api'
import { parseSignalsParam, selectSignals } from '@/lib/signals'

const signal = (id: number, title: string, filter: string): Signal => ({
  id,
  title,
  filter,
  createdAt: '2026-12-03T10:00:00Z',
  updatedAt: '2026-12-03T10:00:00Z',
})

function stubApi({ role = 'Viewer', signals = [] as Signal[] }: { role?: Role; signals?: Signal[] } = {}) {
  let list = signals
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url.startsWith('/api/events')) return Response.json({ events: [] })
    if (url === '/api/query') return Response.json({ columns: [{ name: 'count(*)', type: 'number', kind: 'aggregate' }], rows: [[3]], truncated: false })
    if (url === '/api/signals' && method === 'GET') return Response.json(list)
    if (url === '/api/signals' && method === 'POST') {
      const created = { ...signal(list.length + 10, '', ''), ...(JSON.parse(String(init!.body)) as object) }
      list = [...list, created]
      return Response.json(created, { status: 201 })
    }
    const match = /^\/api\/signals\/(\d+)$/.exec(url)
    if (match && method === 'PUT') {
      list = list.map((s) => (s.id === Number(match[1]) ? { ...s, ...(JSON.parse(String(init!.body)) as object) } : s))
      return Response.json(list.find((s) => s.id === Number(match[1])))
    }
    if (match && method === 'DELETE') {
      list = list.filter((s) => s.id !== Number(match[1]))
      return new Response(null, { status: 204 })
    }
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const eventRequests = (fetchMock: ReturnType<typeof stubApi>) =>
  fetchMock.mock.calls.map(([input]) => String(input)).filter((url) => url.startsWith('/api/events'))

afterEach(() => vi.restoreAllMocks())

describe('Signals sidebar', () => {
  it('ANDs the checked signals into the search and keeps them in the URL', async () => {
    const fetchMock = stubApi({ signals: [signal(1, 'Errors', "@Level = 'Error'"), signal(4, 'Api', "@Service = 'api'"), signal(7, 'Web', "@Service = 'web'")] })
    const user = userEvent.setup()
    const { router } = renderApp('/events?filter=timeout')

    await user.click(await screen.findByRole('checkbox', { name: 'Api' }))
    await user.click(screen.getByRole('checkbox', { name: 'Errors' }))

    await waitFor(() => expect(router.state.location.href).toBe('/events?filter=timeout&signals=1%2C4'))
    await waitFor(() => expect(eventRequests(fetchMock).at(-1)).toBe('/api/events?limit=500&filter=timeout&signals=1%2C4'))
    expect(screen.getByRole('checkbox', { name: 'Web' })).not.toBeChecked()

    await user.click(screen.getByRole('checkbox', { name: 'Api' }))
    await waitFor(() => expect(router.state.location.href).toBe('/events?filter=timeout&signals=1'))
    await waitFor(() => expect(eventRequests(fetchMock).at(-1)).toBe('/api/events?limit=500&filter=timeout&signals=1'))
  })

  it('restores the selection from the URL and drops ids that no longer exist', async () => {
    const fetchMock = stubApi({ signals: [signal(4, 'Api', "@Service = 'api'")] })
    const { router } = renderApp('/events?signals=4,99')

    expect(await screen.findByRole('checkbox', { name: 'Api' })).toBeChecked()
    await waitFor(() => expect(router.state.location.href).toBe('/events?signals=4'))
    // The search waited for the list, so it never asked for the missing id.
    expect(eventRequests(fetchMock)).toEqual(['/api/events?limit=500&signals=4'])
  })

  it('keeps an id the loaded list doesn’t know yet once a refetch finds it', async () => {
    const fetchMock = stubApi({ signals: [signal(4, 'Api', "@Service = 'api'")] })
    const { router } = renderApp('/events')
    await screen.findByRole('checkbox', { name: 'Api' })
    // Someone else creates a signal (id 11) and shares a link to it.
    await fetch('/api/signals', { method: 'POST', body: JSON.stringify({ title: 'New', filter: 'n = 1' }) })

    await act(() => router.navigate({ to: '/events', search: { signals: '11' } }))

    expect(await screen.findByRole('checkbox', { name: 'New' })).toBeChecked()
    expect(router.state.location.href).toBe('/events?signals=11')
    await waitFor(() => expect(eventRequests(fetchMock).at(-1)).toBe('/api/events?limit=500&signals=11'))
  })

  it('keeps the ids when the refetch that would confirm them fails', async () => {
    const fetchMock = stubApi({ signals: [signal(4, 'Api', "@Service = 'api'")] })
    const { router } = renderApp('/events')
    await screen.findByRole('checkbox', { name: 'Api' })
    const base = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input, init) => (String(input) === '/api/signals' ? new Response(null, { status: 500 }) : base(input, init)))

    await act(() => router.navigate({ to: '/events', search: { signals: '4,11' } }))

    await waitFor(() => expect(eventRequests(fetchMock).at(-1)).toBe('/api/events?limit=500&signals=4%2C11'))
    expect(router.state.location.href).toBe('/events?signals=4%2C11')
  })

  it('stops at 50 signals: the rest can’t be checked, and the sidebar says why', async () => {
    const many = Array.from({ length: 52 }, (_, i) => signal(i + 1, `Signal ${i + 1}`, `n = ${i + 1}`))
    stubApi({ signals: many })
    const user = userEvent.setup()
    renderApp(`/events?signals=${many.slice(0, 49).map((s) => s.id).join(',')}`)

    expect(await screen.findByRole('checkbox', { name: 'Signal 51' })).toBeEnabled()
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
    await user.click(screen.getByRole('checkbox', { name: 'Signal 50' }))

    expect(await screen.findByRole('status')).toHaveTextContent('50 signals selected, the most one search combines.')
    expect(screen.getByRole('checkbox', { name: 'Signal 51' })).toBeDisabled()
    expect(screen.getByRole('checkbox', { name: 'Signal 50' })).toBeEnabled()
    await user.click(screen.getByRole('checkbox', { name: 'Signal 1' }))
    await waitFor(() => expect(screen.getByRole('checkbox', { name: 'Signal 51' })).toBeEnabled())
  })

  it('warns in the sidebar when the URL selects more than 50 signals', async () => {
    const many = Array.from({ length: 52 }, (_, i) => signal(i + 1, `Signal ${i + 1}`, `n = ${i + 1}`))
    stubApi({ signals: many })
    renderApp(`/events?signals=${many.map((s) => s.id).join(',')}`)

    const sidebar = await screen.findByRole('complementary', { name: 'Signals' })
    expect(await within(sidebar).findByRole('alert')).toHaveTextContent('52 signals are selected; at most 50 combine into one search.')
  })

  it('sends the selected signals with a select query', async () => {
    const fetchMock = stubApi({ signals: [signal(4, 'Api', "@Service = 'api'")] })
    renderApp(`/events?signals=4&filter=${encodeURIComponent('select count(*)')}`)

    await screen.findByText('3')
    const [, init] = fetchMock.mock.calls.find(([input]) => String(input) === '/api/query')!
    expect(JSON.parse(String(init!.body))).toMatchObject({ query: 'select count(*)', signals: [4] })
  })

  it('lets Viewers select but not change signals', async () => {
    stubApi({ signals: [signal(1, 'Errors', "@Level = 'Error'")] })
    renderApp('/events')

    const sidebar = await screen.findByRole('complementary', { name: 'Signals' })
    await within(sidebar).findByRole('checkbox', { name: 'Errors' })
    expect(within(sidebar).queryByRole('button')).not.toBeInTheDocument()
  })

  it('lets Editors save the current filter as a signal, edit it and delete it', async () => {
    const fetchMock = stubApi({ role: 'Editor' })
    const user = userEvent.setup()
    renderApp(`/events?filter=${encodeURIComponent("@Level = 'Error'")}`)

    await user.click(await screen.findByRole('button', { name: 'New signal' }))
    const form = screen.getByRole('form', { name: 'New signal' })
    expect(within(form).getByLabelText('Filter')).toHaveValue("@Level = 'Error'")
    await user.type(within(form).getByLabelText('Title'), 'Errors')
    await user.click(within(form).getByRole('button', { name: 'Save' }))
    await screen.findByRole('checkbox', { name: 'Errors' })
    const post = fetchMock.mock.calls.find(([input, init]) => String(input) === '/api/signals' && init?.method === 'POST')!
    expect(JSON.parse(String(post[1]!.body))).toEqual({ title: 'Errors', filter: "@Level = 'Error'" })

    await user.click(screen.getByRole('button', { name: 'Edit Errors' }))
    const edit = screen.getByRole('form', { name: 'Edit Errors' })
    await user.clear(within(edit).getByLabelText('Title'))
    await user.type(within(edit).getByLabelText('Title'), 'Problems')
    await user.click(within(edit).getByRole('button', { name: 'Save' }))
    await screen.findByRole('checkbox', { name: 'Problems' })

    vi.spyOn(window, 'confirm').mockReturnValue(true)
    await user.click(screen.getByRole('button', { name: 'Delete Problems' }))
    expect(await screen.findByText(/No signals yet/)).toBeInTheDocument()
  })

  it('shows the server’s reason for an invalid filter', async () => {
    const fetchMock = stubApi({ role: 'Editor' })
    const base = fetchMock.getMockImplementation()!
    fetchMock.mockImplementation(async (input, init) =>
      String(input) === '/api/signals' && init?.method === 'POST'
        ? Response.json({ title: 'Invalid signal', errors: { filter: ['Expected a value after ='] } }, { status: 400 })
        : base(input, init),
    )
    const user = userEvent.setup()
    renderApp('/events')

    await user.click(await screen.findByRole('button', { name: 'New signal' }))
    const form = screen.getByRole('form', { name: 'New signal' })
    await user.type(within(form).getByLabelText('Title'), 'Broken')
    await user.type(within(form).getByLabelText('Filter'), '@Level =')
    await user.click(within(form).getByRole('button', { name: 'Save' }))

    expect(await within(form).findByText('Expected a value after =')).toBeInTheDocument()
    expect(within(form).getByLabelText('Filter')).toHaveAttribute('aria-invalid', 'true')
  })
})

describe('signal ids', () => {
  it('normalizes the URL value', () => {
    expect(parseSignalsParam('4,1,4, 2')).toBe('1,2,4')
    expect(parseSignalsParam(7)).toBe('7')
    expect(parseSignalsParam('x,0,-3')).toBeUndefined()
    expect(parseSignalsParam('3,x')).toBe('3')
    expect(parseSignalsParam(undefined)).toBeUndefined()
  })

  it('keys the selection by each signal’s filter once the list is loaded', () => {
    const list = [signal(1, 'A', 'a = 1'), signal(2, 'B', 'b = 1')]
    expect(selectSignals([2, 9], undefined)).toEqual({ ids: [2, 9], key: '2,9' })
    expect(selectSignals([2, 9], list)).toEqual({ ids: [2], key: '[[2,"b = 1"]]' })
    expect(selectSignals([], list).ids).toEqual([])
  })
})
