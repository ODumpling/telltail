import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { LookupTable } from '@/lib/api'

const teams: LookupTable = {
  name: 'teams',
  columns: ['service', 'team'],
  rows: 2,
  bytes: 40,
  createdAt: '2026-12-07T00:00:00Z',
  updatedAt: '2026-12-07T00:00:00Z',
  usedBy: [
    { keyId: null, keyTitle: null, index: 1 },
    { keyId: 7, keyTitle: 'Edge', index: 0 },
  ],
}

function stub(routes: Record<string, (body: BodyInit | null | undefined) => Response> = {}, auth = signedIn) {
  let tables = [teams]
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const route = routes[`${method} ${url}`]
    if (route) return route(init?.body)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/lookup-tables') return Response.json(tables)
    if (url === '/api/lookup-tables/teams') return Response.json({ ...teams, preview: [['billing', 'payments'], ['web', 'frontend']] })
    if (url.startsWith('/api/lookup-tables/') && method === 'PUT') {
      const table: LookupTable = { ...teams, name: decodeURIComponent(url.split('/').pop()!), rows: 1, usedBy: [] }
      tables = [...tables.filter((t) => t.name !== table.name), table]
      return Response.json(table, { status: 201 })
    }
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const calls = (fetchMock: ReturnType<typeof stub>, method: string) =>
  fetchMock.mock.calls.filter(([, init]) => init?.method === method).map(([input, init]) => ({ url: String(input), body: init?.body }))

describe('Settings > Lookup tables', () => {
  it('lists the tables with what uses them, and shows a table’s first rows', async () => {
    const user = userEvent.setup()
    stub()

    renderApp('/settings/lookup-tables')

    const row = (await screen.findByRole('cell', { name: 'teams' })).closest('tr')!
    expect(screen.getByRole('link', { name: 'Lookup tables' })).toHaveAttribute('aria-current', 'page')
    expect(within(row).getByText('service, team')).toBeInTheDocument()
    expect(within(row).getByText('Global pipeline, processor 2')).toBeInTheDocument()
    expect(within(row).getByText('API key Edge, processor 1')).toBeInTheDocument()
    expect(within(row).getByRole('link', { name: 'Download teams' })).toHaveAttribute('href', '/api/lookup-tables/teams/csv')

    await user.click(within(row).getByRole('button', { name: 'Show rows of teams' }))
    const preview = await screen.findByRole('region', { name: 'Rows of teams' })
    expect(within(preview).getByText('payments')).toBeInTheDocument()
    expect(within(preview).getByText('All 2 rows.')).toBeInTheDocument()
  })

  it('uploads a CSV file as multipart form data, checking the name and file first', async () => {
    const user = userEvent.setup()
    const fetchMock = stub()

    renderApp('/settings/lookup-tables')

    await screen.findByRole('cell', { name: 'teams' })
    await user.type(screen.getByLabelText('Name'), 'Hosts!')
    await user.click(screen.getByRole('button', { name: 'Upload' }))
    expect(screen.getByLabelText('Name')).toHaveAccessibleDescription(/lower-case letters/)
    expect(screen.getByLabelText('CSV file')).toHaveAccessibleDescription(/Choose a CSV file/)
    expect(calls(fetchMock, 'PUT')).toEqual([])

    await user.clear(screen.getByLabelText('Name'))
    await user.type(screen.getByLabelText('Name'), 'hosts')
    await user.upload(screen.getByLabelText('CSV file'), new File(['host,owner\nweb-1,ada\n'], 'hosts.csv', { type: 'text/csv' }))
    await user.click(screen.getByRole('button', { name: 'Upload' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Saved hosts: 1 row, columns service, team.')
    const [put] = calls(fetchMock, 'PUT')
    expect(put?.url).toBe('/api/lookup-tables/hosts')
    expect(((put!.body as FormData).get('file') as File).name).toBe('hosts.csv')
    expect(await screen.findByRole('cell', { name: 'hosts' })).toBeInTheDocument()
  })

  it('replaces a table after confirming, and shows the server’s refusals', async () => {
    const user = userEvent.setup()
    const confirm = vi.spyOn(window, 'confirm').mockReturnValue(true)
    stub({
      'PUT /api/lookup-tables/teams': () =>
        Response.json({ errors: { file: ['Line 3 has 3 cells, but the header has 2 columns.'] } }, { status: 400 }),
      'DELETE /api/lookup-tables/teams': () =>
        Response.json(
          { title: 'Table teams is used by the global pipeline (processors[1]). Remove those processors first.' },
          { status: 409 },
        ),
    })

    renderApp('/settings/lookup-tables')

    await user.click(await screen.findByRole('button', { name: 'Replace teams' }))
    expect(screen.getByLabelText('Name')).toHaveValue('teams')
    await waitFor(() => expect(screen.getByLabelText('CSV file')).toHaveFocus())
    await user.upload(screen.getByLabelText('CSV file'), new File(['service,team\na,b\nc,d,e\n'], 'teams.csv'))
    await user.click(screen.getByRole('button', { name: 'Replace' }))
    expect(confirm).toHaveBeenCalledWith(expect.stringContaining('Replace the table teams?'))
    expect(await screen.findByText('Line 3 has 3 cells, but the header has 2 columns.')).toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Delete teams' }))
    expect(await screen.findByText(/is used by the global pipeline/)).toBeInTheDocument()
  })

  it('is hidden from non-Admins', async () => {
    const fetchMock = stub({}, () => signedInAs('Editor'))

    renderApp('/settings/lookup-tables')

    expect(await screen.findByText(/Only Admins can use this page/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Lookup tables' })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.map(([input]) => String(input))).not.toContain('/api/lookup-tables')
  })
})
