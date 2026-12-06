import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import { editorText, setEditorText } from '@/test/editor'
import type { ApiKey, IngestFilter } from '@/lib/api'

const key: ApiKey = {
  id: 7,
  title: 'Orders service',
  tokenPrefix: 'tt_abc',
  minimumLevel: null,
  appliedProperties: {},
  permissions: ['ingest'],
  redactionRules: [],
  ingestFilters: [{ filter: "Area = 'orders'", mode: 'keep' }],
  createdAt: '2026-12-01T00:00:00Z',
  revokedAt: null,
}

function stub(initial: IngestFilter[], put?: (body: unknown) => Response, auth = signedIn) {
  let current = initial
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/apikeys') return Response.json([key, { ...key, id: 8, title: 'Old', revokedAt: '2026-12-02T00:00:00Z' }])
    if (url === '/api/ingest-filters' && method === 'GET') return Response.json({ filters: current })
    if (url === '/api/ingest-filters' && method === 'PUT') {
      const body = JSON.parse(String(init?.body)) as { filters: IngestFilter[] }
      if (put) return put(body)
      current = body.filters
      return Response.json({ filters: current })
    }
    if (url === '/api/apikeys/7/ingest-filters' && method === 'PUT') return Response.json(JSON.parse(String(init?.body)).filters)
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const bodies = (fetchMock: ReturnType<typeof stub>, url: string) =>
  fetchMock.mock.calls
    .filter(([input, init]) => String(input) === url && init?.method === 'PUT')
    .map(([, init]) => JSON.parse(String(init?.body)) as unknown)

describe('Settings > Ingest filters', () => {
  it('edits and saves the global filters', async () => {
    const user = userEvent.setup()
    const fetchMock = stub([{ filter: "RequestPath = '/health'", mode: 'drop' }])

    renderApp('/settings/ingest-filters')

    await screen.findByRole('textbox', { name: 'Filter 1' })
    expect(screen.getByRole('link', { name: 'Ingest filters' })).toHaveAttribute('aria-current', 'page')
    expect(editorText('Filter 1')).toBe("RequestPath = '/health'")
    expect(screen.getByLabelText('Mode 1')).toHaveValue('drop')

    await user.click(screen.getByRole('button', { name: 'Add filter' }))
    setEditorText("  @Level in ['Warning', 'Error']  ", 'Filter 2')
    await user.selectOptions(screen.getByLabelText('Mode 2'), 'keep')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(bodies(fetchMock, '/api/ingest-filters')).toEqual([
      {
        filters: [
          { filter: "RequestPath = '/health'", mode: 'drop' },
          { filter: "@Level in ['Warning', 'Error']", mode: 'keep' },
        ],
      },
    ])

    // Removing the first row keeps the second row's text.
    await user.click(screen.getByRole('button', { name: 'Remove filter 1' }))
    expect(editorText('Filter 1')).toBe("  @Level in ['Warning', 'Error']  ")
    await user.click(screen.getByRole('button', { name: 'Save' }))
    await screen.findByRole('status')
    expect(bodies(fetchMock, '/api/ingest-filters')[1]).toEqual({ filters: [{ filter: "@Level in ['Warning', 'Error']", mode: 'keep' }] })
  })

  it('shows an empty filter locally, and the server’s errors per filter', async () => {
    const user = userEvent.setup()
    const fetchMock = stub([], () => Response.json({ errors: { 'filters[1]': ["Expected a value after '='."] } }, { status: 400 }))

    renderApp('/settings/ingest-filters')

    expect(await screen.findByText('No filters: every event is stored.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Add filter' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(screen.getByText('Enter a filter.')).toBeInTheDocument()
    expect(bodies(fetchMock, '/api/ingest-filters')).toEqual([])

    setEditorText('A = 1', 'Filter 1')
    await user.click(screen.getByRole('button', { name: 'Add filter' }))
    setEditorText('A =', 'Filter 2')
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText("Expected a value after '='.")).toBeInTheDocument()
    expect(bodies(fetchMock, '/api/ingest-filters')).toHaveLength(1)
  })

  it('edits one API key’s filters', async () => {
    const user = userEvent.setup()
    const fetchMock = stub([])

    renderApp('/settings/ingest-filters')

    const scope = await screen.findByLabelText('Filters for')
    await screen.findByRole('option', { name: 'API key: Orders service' })
    expect(screen.queryByRole('option', { name: 'API key: Old' })).not.toBeInTheDocument()
    await user.selectOptions(scope, 'API key: Orders service')

    await screen.findByRole('textbox', { name: 'Filter 1' })
    expect(editorText('Filter 1')).toBe("Area = 'orders'")
    expect(screen.getByLabelText('Mode 1')).toHaveValue('keep')
    await user.click(screen.getByRole('button', { name: 'Add filter' }))
    setEditorText("starts_with(Path, '/internal')", 'Filter 2')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(bodies(fetchMock, '/api/apikeys/7/ingest-filters')).toEqual([
      {
        filters: [
          { filter: "Area = 'orders'", mode: 'keep' },
          { filter: "starts_with(Path, '/internal')", mode: 'drop' },
        ],
      },
    ])
    expect(bodies(fetchMock, '/api/ingest-filters')).toEqual([])
  })

  it('is hidden from non-Admins', async () => {
    const fetchMock = stub([], undefined, () => signedInAs('Editor'))

    renderApp('/settings/ingest-filters')

    expect(await screen.findByText(/Only Admins can use this page/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Ingest filters' })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.map(([input]) => String(input))).not.toContain('/api/ingest-filters')
  })
})
