import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import { setEditorText } from '@/test/editor'
import type { Rollup } from '@/lib/api'

const requests: Rollup = {
  id: 1,
  name: 'Requests',
  description: 'For the Requests dashboard',
  query: 'select count(*), avg(Elapsed) group by @Level, @Service',
  interval: '5m',
  retainDays: null,
  status: 'ready',
  builtTo: '2026-12-17T23:55:00Z',
  error: null,
  managed: false,
  createdAt: '2026-12-07T00:00:00Z',
  updatedAt: '2026-12-07T00:00:00Z',
  rows: 1_234_567,
  bytes: 3_250_000,
  large: false,
}

const bytes: Rollup = {
  ...requests,
  id: 2,
  name: 'Bytes',
  description: null,
  query: 'select sum(Bytes) group by RequestPath',
  interval: '1h',
  retainDays: 400,
  status: 'building',
  builtTo: '2026-06-01T00:00:00Z',
  rows: 250_000_000,
  bytes: 2.5 * 1024 ** 3,
  large: true,
}

const broken: Rollup = {
  ...requests,
  id: 3,
  name: 'Broken',
  description: null,
  query: 'select count(*) group by $user',
  status: 'error',
  builtTo: null,
  rows: null,
  bytes: null,
  large: false,
  error: 'A rollup can’t group by a computed field.',
}

type Handler = (body: unknown) => Response | Promise<Response>

function stub({ rollups = [requests, bytes, broken], auth = signedIn, routes = {} }: { rollups?: Rollup[]; auth?: () => Response; routes?: Record<string, Handler> } = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const route = routes[`${method} ${url}`]
    if (route) return route(init?.body ? JSON.parse(String(init.body)) : undefined)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/properties') return Response.json({ sampled: 0, attributes: [], resource: [] })
    if (url === '/api/computed-fields') return Response.json([])
    if (url === '/api/rollups' && method === 'GET') return Response.json(rollups)
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const sent = (fetchMock: ReturnType<typeof stub>, method: string, url: string) =>
  fetchMock.mock.calls
    .filter(([input, init]) => String(input) === url && init?.method === method)
    .map(([, init]) => (init?.body ? (JSON.parse(String(init.body)) as unknown) : undefined))

afterEach(() => vi.restoreAllMocks())

describe('Rollups', () => {
  it('lists the rollups with how far each is built for Viewers, without edit controls', async () => {
    stub({ auth: () => signedInAs('Viewer') })

    renderApp('/settings/rollups')

    const table = await screen.findByRole('table', { name: 'Rollups' })
    const rows = within(table).getAllByRole('row').slice(1)
    expect(rows.map((row) => within(row).getAllByRole('cell')[0].textContent)).toEqual(['RequestsFor the Requests dashboard', 'Bytes', 'Broken'])
    expect(rows[0]).toHaveTextContent('select count(*), avg(Elapsed) group by @Level, @Service')
    expect(rows[0]).toHaveTextContent('5m')
    expect(rows[0]).toHaveTextContent('For good')
    expect(rows[0]).toHaveTextContent(`ReadyBuilt to ${new Date(requests.builtTo!).toLocaleString()}`)
    expect(rows[1]).toHaveTextContent('400 days')
    expect(rows[0]).toHaveTextContent(`3.1 MB${(1_234_567).toLocaleString()} rows`)
    expect(within(rows[0]).queryByRole('note')).not.toBeInTheDocument()
    expect(rows[1]).toHaveTextContent('Building')
    expect(rows[1]).toHaveTextContent(`2.5 GB${(250_000_000).toLocaleString()} rows`)
    expect(within(rows[1]).getByRole('note')).toHaveTextContent('Large: fewer group-by keys, a longer interval or a shorter Keep for would make it smaller.')
    expect(within(rows[2]).getAllByRole('cell')[4]).toHaveTextContent('–')
    expect(rows[2]).toHaveTextContent('Invalid')
    expect(within(rows[2]).getByRole('alert')).toHaveTextContent('A rollup can’t group by a computed field.')
    expect(screen.queryByRole('button', { name: 'New rollup' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Edit Requests' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Rebuild Requests' })).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Rollups' })).toHaveAttribute('aria-current', 'page')
  })

  it('Editors create a rollup', async () => {
    const created: Rollup = { ...bytes, id: 4, name: 'Errors', status: 'pending', builtTo: null }
    const fetchMock = stub({ auth: () => signedInAs('Editor'), routes: { 'POST /api/rollups': () => Response.json(created, { status: 201 }) } })
    const actor = userEvent.setup()

    renderApp('/settings/rollups')
    await actor.click(await screen.findByRole('button', { name: 'New rollup' }))
    const form = screen.getByRole('form', { name: 'New rollup' })
    await actor.type(within(form).getByLabelText('Name'), 'Errors')
    setEditorText("select count(*) where @Level = 'Error' group by @Service", 'Query')
    await actor.clear(within(form).getByLabelText('Interval'))
    await actor.type(within(form).getByLabelText('Interval'), '1H')
    await actor.type(within(form).getByLabelText('Keep for (days, optional)'), '90')
    await actor.click(within(form).getByRole('button', { name: 'Create' }))

    await waitFor(() =>
      expect(sent(fetchMock, 'POST', '/api/rollups')).toEqual([
        { name: 'Errors', query: "select count(*) where @Level = 'Error' group by @Service", interval: '1h', retainDays: 90, description: null },
      ]),
    )
    await waitFor(() => expect(screen.queryByRole('form', { name: 'New rollup' })).not.toBeInTheDocument())
  })

  it('checks the inputs before sending, and shows the server’s errors by input', async () => {
    const fetchMock = stub({
      routes: {
        'POST /api/rollups': () =>
          Response.json(
            { title: 'Invalid rollup', errors: { query: ['A rollup can’t keep percentile(Elapsed, 95): its buckets can’t be added up.'] }, position: 7, length: 23 },
            { status: 400 },
          ),
      },
    })
    const actor = userEvent.setup()

    renderApp('/settings/rollups')
    await actor.click(await screen.findByRole('button', { name: 'New rollup' }))
    const form = screen.getByRole('form', { name: 'New rollup' })
    await actor.clear(within(form).getByLabelText('Interval'))
    await actor.type(within(form).getByLabelText('Interval'), '90s')
    await actor.type(within(form).getByLabelText('Keep for (days, optional)'), 'a year')
    await actor.click(within(form).getByRole('button', { name: 'Create' }))
    expect(within(form).getByText('Enter a name.')).toBeInTheDocument()
    expect(within(form).getByText('Use a whole number of minutes, hours or a day, from 1m to 1d (such as 5m or 1h).')).toBeInTheDocument()
    expect(within(form).getByText('Enter a whole number of days, or leave it empty to keep the buckets for good.')).toBeInTheDocument()
    expect(sent(fetchMock, 'POST', '/api/rollups')).toEqual([])

    await actor.type(within(form).getByLabelText('Name'), 'Latency')
    await actor.clear(within(form).getByLabelText('Interval'))
    await actor.type(within(form).getByLabelText('Interval'), '5m')
    await actor.clear(within(form).getByLabelText('Keep for (days, optional)'))
    setEditorText('select percentile(Elapsed, 95)', 'Query')
    await actor.click(within(form).getByRole('button', { name: 'Create' }))

    expect(await within(form).findByText('A rollup can’t keep percentile(Elapsed, 95): its buckets can’t be added up.')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Query' })).toHaveAttribute('aria-invalid', 'true')
    expect(sent(fetchMock, 'POST', '/api/rollups')).toEqual([{ name: 'Latency', query: 'select percentile(Elapsed, 95)', interval: '5m', retainDays: null, description: null }])
  })

  it('Editors edit a rollup; a refusal is shown', async () => {
    const fetchMock = stub({
      routes: { 'PUT /api/rollups/2': () => Response.json({ title: 'Invalid rollup', errors: { name: ['There’s already a rollup called Requests (names ignore case).'] } }, { status: 400 }) },
    })
    const actor = userEvent.setup()

    renderApp('/settings/rollups')
    await actor.click(await screen.findByRole('button', { name: 'Edit Bytes' }))
    const form = screen.getByRole('form', { name: 'Edit Bytes' })
    expect(within(form).getByLabelText('Interval')).toHaveValue('1h')
    expect(within(form).getByLabelText('Keep for (days, optional)')).toHaveValue('400')
    expect(within(form).getByText('Changing the query or interval builds the rollup again from the events stored now.')).toBeInTheDocument()
    await actor.clear(within(form).getByLabelText('Name'))
    await actor.type(within(form).getByLabelText('Name'), 'requests')
    await actor.click(within(form).getByRole('button', { name: 'Save' }))

    expect(await within(form).findByText('There’s already a rollup called Requests (names ignore case).')).toBeInTheDocument()
    expect(within(form).getByLabelText('Name')).toHaveAttribute('aria-invalid', 'true')
    expect(sent(fetchMock, 'PUT', '/api/rollups/2')).toEqual([
      { name: 'requests', query: 'select sum(Bytes) group by RequestPath', interval: '1h', retainDays: 400, description: null },
    ])
  })

  it('badges a rollup the startup templates manage, and says edits to it are overwritten at the next start', async () => {
    const fetchMock = stub({ rollups: [requests, { ...bytes, managed: true }], routes: { 'DELETE /api/rollups/2': () => new Response(null, { status: 204 }) } })
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    const actor = userEvent.setup()

    renderApp('/settings/rollups')
    const table = await screen.findByRole('table', { name: 'Rollups' })
    const [requestsRow, bytesRow] = within(table).getAllByRole('row').slice(1)
    expect(within(bytesRow).getByText('Managed by startup templates')).toBeInTheDocument()
    expect(within(requestsRow).queryByText('Managed by startup templates')).not.toBeInTheDocument()

    await actor.click(screen.getByRole('button', { name: 'Edit Bytes' }))
    expect(within(screen.getByRole('form', { name: 'Edit Bytes' })).getByRole('note')).toHaveTextContent('changes made here are overwritten by the next start that applies them')
    await actor.click(screen.getByRole('button', { name: 'Cancel' }))
    await actor.click(screen.getByRole('button', { name: 'Edit Requests' }))
    expect(within(screen.getByRole('form', { name: 'Edit Requests' })).queryByRole('note')).not.toBeInTheDocument()

    await actor.click(screen.getByRole('button', { name: 'Delete Bytes' }))
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('the next start creates it again'))
    await waitFor(() => expect(sent(fetchMock, 'DELETE', '/api/rollups/2')).toHaveLength(1))
  })

  it('rebuilds and deletes after confirming; an invalid rollup can’t be rebuilt', async () => {
    let deleted = false
    const fetchMock = stub({
      routes: {
        'POST /api/rollups/1/rebuild': () => Response.json({ ...requests, status: 'pending', builtTo: null }),
        'DELETE /api/rollups/2': () => (deleted ? new Response(null, { status: 204 }) : Response.json({ title: 'Couldn’t reach the database.' }, { status: 500 })),
      },
    })
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    const actor = userEvent.setup()

    renderApp('/settings/rollups')
    expect(await screen.findByRole('button', { name: 'Rebuild Broken' })).toBeDisabled()
    await actor.click(screen.getByRole('button', { name: 'Rebuild Requests' }))
    expect(confirm).toHaveBeenLastCalledWith('Rebuild the rollup Requests from the events stored now? Its buckets older than the events kept are lost.')
    await waitFor(() => expect(sent(fetchMock, 'POST', '/api/rollups/1/rebuild')).toHaveLength(1))

    await actor.click(screen.getByRole('button', { name: 'Delete Bytes' }))
    expect(confirm).toHaveBeenLastCalledWith('Delete the rollup Bytes? Queries read the events instead, and its buckets are deleted.')
    expect(await screen.findByText('Couldn’t reach the database.')).toHaveAttribute('role', 'alert')
    deleted = true
    await actor.click(screen.getByRole('button', { name: 'Delete Bytes' }))
    await waitFor(() => expect(sent(fetchMock, 'DELETE', '/api/rollups/2')).toHaveLength(2))
    await waitFor(() => expect(screen.queryByText('Couldn’t reach the database.')).not.toBeInTheDocument())
  })

  it('doesn’t rebuild or delete without confirming', async () => {
    const fetchMock = stub()
    vi.spyOn(window, 'confirm').mockReturnValue(false)
    const actor = userEvent.setup()

    renderApp('/settings/rollups')
    await actor.click(await screen.findByRole('button', { name: 'Rebuild Requests' }))
    await actor.click(screen.getByRole('button', { name: 'Delete Requests' }))

    expect(sent(fetchMock, 'POST', '/api/rollups/1/rebuild')).toEqual([])
    expect(sent(fetchMock, 'DELETE', '/api/rollups/1')).toEqual([])
  })

  it('says when a rollup is failing and why; it can still be rebuilt', async () => {
    const failing: Rollup = { ...bytes, status: 'failing', error: 'Couldn’t read the segment 2026/06/01.parquet.' }
    stub({ rollups: [failing], auth: () => signedInAs('Editor') })

    renderApp('/settings/rollups')

    const table = await screen.findByRole('table', { name: 'Rollups' })
    const row = within(table).getAllByRole('row')[1]
    expect(row).toHaveTextContent(`FailingBuilt to ${new Date(bytes.builtTo!).toLocaleString()}`)
    expect(within(row).getByRole('alert')).toHaveTextContent('Building it failed (tried again shortly): Couldn’t read the segment 2026/06/01.parquet.')
    expect(within(row).getByRole('button', { name: 'Rebuild Bytes' })).toBeEnabled()
  })

  it('a save that settles after its form was closed leaves the form shown alone, and says if it failed', async () => {
    const settle: Record<string, (response: Response) => void> = {}
    const pending = (route: string) => () => new Promise<Response>((resolve) => (settle[route] = resolve))
    const fetchMock = stub({ routes: { 'PUT /api/rollups/2': pending('bytes'), 'PUT /api/rollups/1': pending('requests') } })
    const lists = () => fetchMock.mock.calls.filter(([input, init]) => String(input) === '/api/rollups' && (init?.method ?? 'GET') === 'GET').length
    const actor = userEvent.setup()

    renderApp('/settings/rollups')
    await actor.click(await screen.findByRole('button', { name: 'Edit Bytes' }))
    await actor.click(within(screen.getByRole('form', { name: 'Edit Bytes' })).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(settle.bytes).toBeDefined())
    await actor.click(within(screen.getByRole('form', { name: 'Edit Bytes' })).getByRole('button', { name: 'Cancel' }))
    await actor.click(screen.getByRole('button', { name: 'Edit Requests' }))
    const listed = lists()
    settle.bytes(Response.json(bytes))
    // Saved (the list is read again), and the form opened since stays open.
    await waitFor(() => expect(lists()).toBeGreaterThan(listed))
    expect(screen.getByRole('form', { name: 'Edit Requests' })).toBeInTheDocument()

    await actor.click(within(screen.getByRole('form', { name: 'Edit Requests' })).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(settle.requests).toBeDefined())
    await actor.click(within(screen.getByRole('form', { name: 'Edit Requests' })).getByRole('button', { name: 'Cancel' }))
    settle.requests(Response.json({ title: 'Couldn’t reach the database.' }, { status: 500 }))
    expect(await screen.findByText('Couldn’t save the rollup Requests: Couldn’t reach the database.')).toHaveAttribute('role', 'alert')
    expect(screen.queryByRole('form')).not.toBeInTheDocument()
  })

  it('says when there are none', async () => {
    stub({ rollups: [], auth: () => signedInAs('Viewer') })

    renderApp('/settings/rollups')

    expect(await screen.findByText('No rollups yet.')).toBeInTheDocument()
  })
})
