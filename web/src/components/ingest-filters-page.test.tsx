import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import { editorBox, editorText, setEditorText } from '@/test/editor'
import type { ApiKey, IngestFilter } from '@/lib/api'

const key: ApiKey = {
  id: 7,
  title: 'Orders service',
  tokenPrefix: 'tt_abc',
  minimumLevel: null,
  appliedProperties: {},
  permissions: ['ingest'],
  public: false,
  allowedOrigins: [],
  requestsPerMinute: null,
  clientRequestsPerMinute: null,
  redactionRules: [],
  ingestFilters: [{ filter: "Area = 'orders'", mode: 'keep' }],
  pipeline: [],
  createdAt: '2026-12-01T00:00:00Z',
  revokedAt: null,
}

function stub(
  initial: IngestFilter[],
  put?: (body: unknown) => Response,
  auth = signedIn,
  routes: Record<string, () => Response> = {},
) {
  let current = initial
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const route = routes[`${method} ${url}`]
    if (route) return route()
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

  it('keeps a server error with its row when rows above it are removed, and clears it when the row is edited', async () => {
    const user = userEvent.setup()
    stub(
      [
        { filter: 'A = 1', mode: 'drop' },
        { filter: 'B = 2', mode: 'drop' },
        { filter: 'C = 3', mode: 'drop' },
      ],
      () => Response.json({ errors: { 'filters[2]': ['Not valid here.'] } }, { status: 400 }),
    )

    renderApp('/settings/ingest-filters')

    await screen.findByRole('textbox', { name: 'Filter 3' })
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Not valid here.')
    expect(editorBox('Filter 3')).toHaveAttribute('aria-invalid', 'true')
    expect(editorBox('Filter 3')).toHaveAccessibleDescription('Not valid here.')
    expect(editorBox('Filter 1')).not.toHaveAttribute('aria-invalid')

    // The row with the error is now the second one: the error moves with it.
    await user.click(screen.getByRole('button', { name: 'Remove filter 1' }))
    expect(editorText('Filter 2')).toBe('C = 3')
    expect(editorBox('Filter 2')).toHaveAccessibleDescription('Not valid here.')
    expect(editorBox('Filter 1')).not.toHaveAttribute('aria-invalid')

    setEditorText('C = 4', 'Filter 2')
    await waitFor(() => expect(screen.queryByText('Not valid here.')).not.toBeInTheDocument())
    expect(editorBox('Filter 2')).not.toHaveAttribute('aria-invalid')
  })

  it('stops adding filters at the limit', async () => {
    stub(Array.from({ length: 50 }, (_, i) => ({ filter: `N = ${i}`, mode: 'drop' as const })))

    renderApp('/settings/ingest-filters')

    await screen.findByRole('textbox', { name: 'Filter 50' })
    expect(screen.getByRole('button', { name: 'Add filter' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Add filter' })).toHaveAccessibleDescription('There can be at most 50 global filters.')
  })

  it('edits a key’s filters even when the global ones can’t be loaded, and says when keys can’t be', async () => {
    const user = userEvent.setup()
    stub([], undefined, signedIn, { 'GET /api/ingest-filters': () => new Response(null, { status: 500 }) })

    renderApp('/settings/ingest-filters')

    expect(await screen.findByText(/Couldn’t load ingest filters/)).toBeInTheDocument()
    await screen.findByRole('option', { name: 'API key: Orders service' })
    await user.selectOptions(screen.getByLabelText('Filters for'), 'API key: Orders service')
    await screen.findByRole('textbox', { name: 'Filter 1' })
    expect(editorText('Filter 1')).toBe("Area = 'orders'")
  })

  it('says when API keys can’t be loaded', async () => {
    stub([], undefined, signedIn, { 'GET /api/apikeys': () => new Response(null, { status: 500 }) })

    renderApp('/settings/ingest-filters')

    expect(await screen.findByText(/Couldn’t load API keys/)).toBeInTheDocument()
    expect(screen.getByText('No filters: every event is stored.')).toBeInTheDocument()
  })

  it('goes back to the global filters when the selected key is revoked', async () => {
    const user = userEvent.setup()
    let revoked = false
    stub([{ filter: 'Global = true', mode: 'drop' }], undefined, signedIn, {
      'GET /api/apikeys': () => Response.json([revoked ? { ...key, revokedAt: '2026-12-03T00:00:00Z' } : key]),
    })

    renderApp('/settings/ingest-filters')

    await screen.findByRole('option', { name: 'API key: Orders service' })
    await user.selectOptions(screen.getByLabelText('Filters for'), 'API key: Orders service')
    expect(await screen.findByRole('textbox', { name: 'Filter 1' })).toBeInTheDocument()
    expect(editorText('Filter 1')).toBe("Area = 'orders'")

    // Saving refetches the keys: by then this one has been revoked elsewhere.
    revoked = true
    await user.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(screen.getByLabelText('Filters for')).toHaveValue('global'))
    expect(screen.queryByRole('option', { name: 'API key: Orders service' })).not.toBeInTheDocument()
    await waitFor(() => expect(editorText('Filter 1')).toBe('Global = true'))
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
