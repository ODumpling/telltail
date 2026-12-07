import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { ComputedField } from '@/lib/api'

const user: ComputedField = {
  id: 1,
  name: 'user',
  kind: 'regex',
  source: '@Message',
  pattern: 'user=(\\w+)',
  expression: null,
  description: 'Who made the request',
  definition: "extract(@Message, 'user=(\\w+)')",
  type: 'text',
  error: null,
  createdAt: '2026-12-07T00:00:00Z',
  updatedAt: '2026-12-07T00:00:00Z',
}

const kb: ComputedField = {
  ...user,
  id: 2,
  name: 'kb',
  kind: 'expression',
  source: null,
  pattern: null,
  expression: 'Bytes / 1024',
  description: null,
  definition: 'Bytes / 1024',
  type: 'number',
}

type Handler = (body: unknown) => Response

function stub({ fields = [kb, user], auth = signedIn, routes = {} }: { fields?: ComputedField[]; auth?: () => Response; routes?: Record<string, Handler> } = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const route = routes[`${method} ${url}`]
    if (route) return route(init?.body ? JSON.parse(String(init.body)) : undefined)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/computed-fields' && method === 'GET') return Response.json(fields)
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

describe('Computed fields', () => {
  it('lists the fields with their definitions for Viewers, without edit controls', async () => {
    stub({ auth: () => signedInAs('Viewer') })

    renderApp('/settings/computed-fields')

    const table = await screen.findByRole('table', { name: 'Computed fields' })
    const rows = within(table).getAllByRole('row').slice(1)
    expect(rows.map((row) => within(row).getAllByRole('cell')[0].textContent)).toEqual(['$kb', '$userWho made the request'])
    expect(rows[0]).toHaveTextContent('Bytes / 1024')
    expect(rows[0]).toHaveTextContent('Number')
    expect(rows[1]).toHaveTextContent('user=(\\w+) on @Message')
    expect(rows[1]).toHaveTextContent('Text')
    expect(screen.queryByRole('button', { name: 'New field' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Edit $user' })).not.toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Computed fields' })).toHaveAttribute('aria-current', 'page')
  })

  it('Editors create a regular expression field', async () => {
    const created = { ...user, id: 3, name: 'order_id', pattern: 'order (\\d+)', description: null }
    const fetchMock = stub({ auth: () => signedInAs('Editor'), routes: { 'POST /api/computed-fields': () => Response.json(created, { status: 201 }) } })
    const actor = userEvent.setup()

    renderApp('/settings/computed-fields')
    await actor.click(await screen.findByRole('button', { name: 'New field' }))
    const form = screen.getByRole('form', { name: 'New computed field' })
    await actor.type(within(form).getByLabelText('Name'), '$order_id')
    expect(within(form).getByText('$order_id')).toBeInTheDocument()
    expect(within(form).getByLabelText('Read from')).toHaveValue('@Message')
    await actor.type(within(form).getByLabelText('Pattern'), 'order (\\d+)')
    await actor.click(within(form).getByRole('button', { name: 'Create' }))

    await waitFor(() => expect(sent(fetchMock, 'POST', '/api/computed-fields')).toEqual([{ name: 'order_id', kind: 'regex', source: '@Message', pattern: 'order (\\d+)', description: null }]))
    await waitFor(() => expect(screen.queryByRole('form', { name: 'New computed field' })).not.toBeInTheDocument())
  })

  it('checks the name and inputs before sending, and shows the server’s errors by input', async () => {
    const fetchMock = stub({
      routes: {
        'POST /api/computed-fields': () =>
          Response.json({ title: 'Invalid computed field', errors: { expression: ['A computed field holds a value, not a condition.'] } }, { status: 400 }),
      },
    })
    const actor = userEvent.setup()

    renderApp('/settings/computed-fields')
    await actor.click(await screen.findByRole('button', { name: 'New field' }))
    const form = screen.getByRole('form', { name: 'New computed field' })
    await actor.type(within(form).getByLabelText('Name'), '1st')
    await actor.click(within(form).getByRole('button', { name: 'Create' }))
    expect(within(form).getByText('Use 1–64 letters, digits and _, not starting with a digit (such as user_id).')).toBeInTheDocument()
    expect(within(form).getByText('Enter a pattern, such as user=(\\w+).')).toBeInTheDocument()
    expect(sent(fetchMock, 'POST', '/api/computed-fields')).toEqual([])

    await actor.clear(within(form).getByLabelText('Name'))
    await actor.type(within(form).getByLabelText('Name'), 'failed')
    await actor.selectOptions(within(form).getByLabelText('Kind'), 'expression')
    await actor.type(within(form).getByLabelText('Expression'), "@Level = 'Error'")
    await actor.click(within(form).getByRole('button', { name: 'Create' }))

    expect(await within(form).findByText('A computed field holds a value, not a condition.')).toBeInTheDocument()
    expect(within(form).getByLabelText('Expression')).toHaveAttribute('aria-invalid', 'true')
    expect(sent(fetchMock, 'POST', '/api/computed-fields')).toEqual([{ name: 'failed', kind: 'expression', expression: "@Level = 'Error'", description: null }])
  })

  it('Editors edit a field; a refusal because it is in use is shown', async () => {
    const fetchMock = stub({
      routes: {
        'PUT /api/computed-fields/2': () =>
          Response.json({ title: '$kb is in use, so it can’t be renamed: signal “Big”. Change them first.' }, { status: 409 }),
      },
    })
    const actor = userEvent.setup()

    renderApp('/settings/computed-fields')
    await actor.click(await screen.findByRole('button', { name: 'Edit $kb' }))
    const form = screen.getByRole('form', { name: 'Edit $kb' })
    expect(within(form).getByLabelText('Expression')).toHaveValue('Bytes / 1024')
    await actor.clear(within(form).getByLabelText('Name'))
    await actor.type(within(form).getByLabelText('Name'), 'kib')
    await actor.click(within(form).getByRole('button', { name: 'Save' }))

    expect(await within(form).findByRole('alert')).toHaveTextContent('$kb is in use, so it can’t be renamed: signal “Big”. Change them first.')
    expect(sent(fetchMock, 'PUT', '/api/computed-fields/2')).toEqual([{ name: 'kib', kind: 'expression', expression: 'Bytes / 1024', description: null }])
  })

  it('deletes a field after confirming, and says why it can’t when it is in use', async () => {
    let inUse = true
    const fetchMock = stub({
      routes: {
        'DELETE /api/computed-fields/1': () =>
          inUse
            ? Response.json({ title: '$user is in use, so it can’t be deleted: signal “Alice”. Change them first.' }, { status: 409 })
            : new Response(null, { status: 204 }),
      },
    })
    vi.spyOn(window, 'confirm').mockReturnValue(true)
    const actor = userEvent.setup()

    const { queryClient } = renderApp('/settings/computed-fields')
    await actor.click(await screen.findByRole('button', { name: 'Delete $user' }))
    expect(window.confirm).toHaveBeenCalledWith('Delete the computed field $user? Queries that use it will stop working.')
    expect(await screen.findByRole('alert')).toHaveTextContent('$user is in use, so it can’t be deleted: signal “Alice”. Change them first.')

    // Event details' values of the fields, cached from before, are read again.
    queryClient.setQueryData(['event-computed', 'e1'], [{ name: 'user', value: 'alice', error: null }])
    inUse = false
    await actor.click(screen.getByRole('button', { name: 'Delete $user' }))
    await waitFor(() => expect(sent(fetchMock, 'DELETE', '/api/computed-fields/1')).toHaveLength(2))
    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
    expect(queryClient.getQueryState(['event-computed', 'e1'])?.isInvalidated).toBe(true)
  })

  it('says when there are none', async () => {
    stub({ fields: [], auth: () => signedInAs('Viewer') })

    renderApp('/settings/computed-fields')

    expect(await screen.findByText('No computed fields yet.')).toBeInTheDocument()
  })
})
