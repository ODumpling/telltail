import { screen } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { ApiKey, Redaction, RedactionRule } from '@/lib/api'

const builtIn: RedactionRule[] = [
  { pattern: '*password*', action: 'mask' },
  { pattern: '*token', action: 'mask' },
]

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
  redactionRules: [{ pattern: 'password', action: 'keep' }],
  ingestFilters: [],
  pipeline: [],
  createdAt: '2026-12-01T00:00:00Z',
  revokedAt: null,
}

function stub(initial: Redaction, put?: (body: unknown) => Response) {
  let current = initial
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/apikeys') return Response.json([key, { ...key, id: 8, title: 'Old', revokedAt: '2026-12-02T00:00:00Z' }])
    if (url === '/api/redaction' && method === 'GET') return Response.json(current)
    if (url === '/api/redaction' && method === 'PUT') {
      const body = JSON.parse(String(init?.body)) as { rules: RedactionRule[] }
      if (put) return put(body)
      current = { ...current, rules: body.rules }
      return Response.json(current)
    }
    if (url === '/api/apikeys/7/redaction' && method === 'PUT') return Response.json(JSON.parse(String(init?.body)).rules)
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const bodies = (fetchMock: ReturnType<typeof stub>, url: string) =>
  fetchMock.mock.calls
    .filter(([input, init]) => String(input) === url && init?.method === 'PUT')
    .map(([, init]) => JSON.parse(String(init?.body)) as unknown)

describe('Settings > Redaction', () => {
  it('edits and saves the default rules, and restores the built-in ones', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({ rules: [{ pattern: 'secret', action: 'mask' }], defaults: builtIn })

    renderApp('/settings/redaction')

    const pattern = await screen.findByLabelText('Pattern 1')
    expect(screen.getByRole('link', { name: 'Redaction' })).toHaveAttribute('aria-current', 'page')
    expect(pattern).toHaveValue('secret')
    expect(screen.queryByRole('option', { name: 'Keep' })).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: 'Add rule' }))
    await user.type(screen.getByLabelText('Pattern 2'), ' card* ')
    await user.selectOptions(screen.getByLabelText('Action 2'), 'drop')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(bodies(fetchMock, '/api/redaction')).toEqual([
      {
        rules: [
          { pattern: 'secret', action: 'mask' },
          { pattern: 'card*', action: 'drop' },
        ],
      },
    ])

    await user.click(screen.getByRole('button', { name: 'Restore defaults' }))
    await user.click(screen.getByRole('button', { name: 'Remove rule 1' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))
    await screen.findByRole('status')
    expect(bodies(fetchMock, '/api/redaction')[1]).toEqual({ rules: [builtIn[1]] })
  })

  it('shows field errors without saving an empty pattern, and server errors per rule', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({ rules: [], defaults: builtIn }, () =>
      Response.json({ errors: { 'rules[1]': ["'x' is already in the list."] } }, { status: 400 }),
    )

    renderApp('/settings/redaction')

    expect(await screen.findByText('No rules: nothing is redacted.')).toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Add rule' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(screen.getByText('Enter a property name or glob.')).toBeInTheDocument()
    expect(bodies(fetchMock, '/api/redaction')).toEqual([])

    await user.type(screen.getByLabelText('Pattern 1'), 'x')
    await user.click(screen.getByRole('button', { name: 'Add rule' }))
    await user.type(screen.getByLabelText('Pattern 2'), 'X')
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText("'x' is already in the list.")).toBeInTheDocument()
    expect(screen.getByLabelText('Pattern 2')).toHaveAttribute('aria-invalid', 'true')
  })

  it('edits one API key’s rules, with keep available', async () => {
    const user = userEvent.setup()
    const fetchMock = stub({ rules: builtIn, defaults: builtIn })

    renderApp('/settings/redaction')

    const scope = await screen.findByLabelText('Rules for')
    await screen.findByRole('option', { name: 'API key: Orders service' })
    expect(screen.queryByRole('option', { name: 'API key: Old' })).not.toBeInTheDocument()
    await user.selectOptions(scope, 'API key: Orders service')

    expect(await screen.findByLabelText('Pattern 1')).toHaveValue('password')
    expect(screen.getByLabelText('Action 1')).toHaveValue('keep')
    expect(screen.queryByRole('button', { name: 'Restore defaults' })).not.toBeInTheDocument()
    await user.click(screen.getByRole('button', { name: 'Add rule' }))
    await user.type(screen.getByLabelText('Pattern 2'), 'email')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(bodies(fetchMock, '/api/apikeys/7/redaction')).toEqual([
      {
        rules: [
          { pattern: 'password', action: 'keep' },
          { pattern: 'email', action: 'mask' },
        ],
      },
    ])
  })
})
