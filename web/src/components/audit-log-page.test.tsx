import { screen, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { AuditEntry, AuditPage } from '@/lib/api'

const entry = (id: number, overrides: Partial<AuditEntry> = {}): AuditEntry => ({
  id,
  timestamp: '2026-12-03T12:00:00Z',
  actor: { type: 'user', id: 'a1', name: 'admin' },
  action: 'user.role_change',
  target: { type: 'user', id: 'u2', name: 'bob' },
  outcome: 'success',
  details: 'Role: Viewer → Editor',
  ipAddress: '203.0.113.7',
  userAgent: 'Firefox',
  ...overrides,
})

function stubAudit(page: (params: URLSearchParams) => AuditPage) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url.startsWith('/api/audit?')) return Response.json(page(new URL(url, 'http://x').searchParams))
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const auditParams = (fetchMock: ReturnType<typeof stubAudit>) =>
  fetchMock.mock.calls
    .map(([input]) => String(input))
    .filter((url) => url.startsWith('/api/audit?'))
    .map((url) => Object.fromEntries(new URL(url, 'http://x').searchParams))

describe('Settings > Audit log', () => {
  it('lists who did what to whom, failures marked, and loads older pages', async () => {
    const user = userEvent.setup()
    const fetchMock = stubAudit((params) =>
      params.get('before') === '2'
        ? { entries: [entry(1, { action: 'auth.setup', target: null, details: 'Created the first Admin' })], next: null }
        : {
            entries: [
              entry(3, {
                action: 'auth.login',
                actor: { type: 'anonymous', id: null, name: 'mallory' },
                target: null,
                outcome: 'failure',
                details: 'Unknown user name',
              }),
              entry(2),
            ],
            next: 2,
          },
    )

    renderApp('/settings/audit-log')

    const table = await screen.findByRole('table')
    expect(screen.getByRole('link', { name: 'Audit log' })).toHaveAttribute('aria-current', 'page')
    const rows = within(table).getAllByRole('row').slice(1)
    expect(rows.map((row) => within(row).getAllByRole('cell').slice(1).map((cell) => cell.textContent))).toEqual([
      ['mallory(Not signed in)', 'Sign-in', '—', 'Failed', 'Unknown user name', '203.0.113.7'],
      ['admin', 'Role changed', 'bob', 'OK', 'Role: Viewer → Editor', '203.0.113.7'],
    ])

    await user.click(screen.getByRole('button', { name: 'Load older entries' }))
    expect(await within(table).findByRole('cell', { name: 'First-run setup' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Load older entries' })).not.toBeInTheDocument()
    expect(auditParams(fetchMock)).toEqual([{ limit: '100' }, { limit: '100', before: '2' }])
  })

  it('filters by action, result, user and target', async () => {
    const user = userEvent.setup()
    const fetchMock = stubAudit((params) => ({ entries: params.size > 1 ? [] : [entry(1)], next: null }))

    renderApp('/settings/audit-log')
    await screen.findByRole('table')

    await user.selectOptions(screen.getByLabelText('Action'), 'User changes')
    await user.selectOptions(screen.getByLabelText('Result'), 'Failed')
    await user.type(screen.getByLabelText('By'), ' admin ')
    await user.type(screen.getByLabelText('Target'), 'bob{Enter}')

    expect(await screen.findByText('No entries match these filters.')).toBeInTheDocument()
    expect(auditParams(fetchMock).at(-1)).toEqual({ limit: '100', action: 'user', outcome: 'failure', actor: 'admin', target: 'bob' })
  })
})
