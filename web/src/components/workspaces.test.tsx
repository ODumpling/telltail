import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { Role, SavedQuery, Signal, Workspace } from '@/lib/api'
import { resetWorkspaceChoices, resolveWorkspace, savedQueryLink } from '@/lib/workspaces'

const stamp = '2026-12-03T10:00:00Z'

const signal = (id: number, title: string): Signal => ({ id, title, filter: `Tag = '${title}'`, group: null, createdAt: stamp, updatedAt: stamp })

const workspace = (id: number, title: string, rest: Partial<Workspace> = {}): Workspace => ({
  id,
  title,
  shared: true,
  canEdit: true,
  isDefault: false,
  signalIds: [],
  dashboardIds: [],
  queries: [],
  createdAt: stamp,
  updatedAt: stamp,
  version: 1,
  ...rest,
})

const dashboard = (id: number, title: string) => ({
  id,
  title,
  timeRange: null,
  refreshInterval: null,
  panels: [],
  createdAt: stamp,
  updatedAt: stamp,
  version: 1,
})

type Additions = { signalIds?: number[]; dashboardIds?: number[]; queries?: SavedQuery[] }

function stubApi({ role = 'Editor', workspaces = [] as Workspace[] }: { role?: Role; workspaces?: Workspace[] } = {}) {
  let list = workspaces
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const body = () => JSON.parse(String(init!.body)) as unknown
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url.startsWith('/api/events')) return Response.json({ events: [] })
    if (url.startsWith('/api/query-history')) return Response.json([])
    if (url === '/api/signals' && method === 'POST') return Response.json(signal(4, 'New'), { status: 201 })
    if (url === '/api/signals') return Response.json([signal(1, 'Errors'), signal(2, 'Api'), signal(3, 'Web')])
    if (url === '/api/dashboards') return Response.json([dashboard(5, 'Ops'), dashboard(6, 'Payments')])
    if (url === '/api/workspaces' && method === 'GET') return Response.json(list)
    if (url === '/api/workspaces' && method === 'POST') {
      const created = workspace(50, '', body() as Partial<Workspace>)
      list = [...list, created]
      return Response.json(created, { status: 201 })
    }
    if (url === '/api/workspaces/default') {
      const { workspaceId } = body() as { workspaceId: number | null }
      list = list.map((w) => ({ ...w, isDefault: w.id === workspaceId }))
      return new Response(null, { status: 204 })
    }
    const [, id, items] = url.match(/^\/api\/workspaces\/(\d+)(\/items)?$/) ?? []
    const current = list.find((w) => w.id === Number(id))
    if (!current) return new Response(null, { status: 404 })
    let changed: Workspace
    if (items && method === 'POST') {
      const add = body() as Additions
      changed = {
        ...current,
        signalIds: [...current.signalIds, ...(add.signalIds ?? [])],
        dashboardIds: [...current.dashboardIds, ...(add.dashboardIds ?? [])],
        queries: [...current.queries, ...(add.queries ?? []).map((q) => ({ ...q, signalIds: q.signalIds ?? [] }))],
      }
    } else if (!items && method === 'PUT') {
      const change = body() as Workspace
      if (change.version !== current.version) return Response.json({ title: 'This workspace changed since this edit started.' }, { status: 409 })
      changed = { ...current, ...change }
    } else return new Response(null, { status: 404 })
    changed = { ...changed, version: current.version + 1 }
    list = list.map((w) => (w === current ? changed : w))
    return Response.json(changed)
  })
  vi.stubGlobal('fetch', fetchMock)
  return {
    fetchMock,
    /** Someone else's edit, made after the page loaded. */
    changeElsewhere: (id: number) => (list = list.map((w) => (w.id === id ? { ...w, title: `${w.title} (renamed)`, version: w.version + 1 } : w))),
  }
}

const bodyOf = ({ fetchMock }: ReturnType<typeof stubApi>, method: string, url: string) =>
  JSON.parse(String(fetchMock.mock.calls.find(([input, init]) => String(input) === url && init?.method === method)![1]!.body)) as unknown

afterEach(() => {
  vi.restoreAllMocks()
  window.localStorage.clear()
  resetWorkspaceChoices()
})

describe('resolveWorkspace', () => {
  const a = workspace(1, 'A')
  const b = workspace(2, 'B', { isDefault: true })

  it('uses the browser’s choice while it exists, else the default, else none', () => {
    expect(resolveWorkspace(1, [a, b])).toBe(a)
    expect(resolveWorkspace(undefined, [a, b])).toBe(b)
    expect(resolveWorkspace(9, [a, b])).toBe(b)
    expect(resolveWorkspace('all', [a, b])).toBeNull()
    expect(resolveWorkspace(9, [a])).toBeNull()
    expect(resolveWorkspace(1, undefined)).toBeNull()
  })
})

describe('savedQueryLink', () => {
  it('opens event queries with their signals selected, and span filters on Traces', () => {
    expect(savedQueryLink({ title: 'Api errors', kind: 'events', query: "@Level = 'Error'", signalIds: [2, 1] })).toEqual({
      to: '/events',
      search: { filter: "@Level = 'Error'", signals: '1,2' },
    })
    expect(savedQueryLink({ title: 'Slow', kind: 'traces', query: '@Duration > 500' })).toEqual({ to: '/traces', search: { filter: '@Duration > 500' } })
  })
})

describe('Workspaces', () => {
  it('starts in the default workspace and narrows the signals and dashboards to it', async () => {
    stubApi({
      workspaces: [
        workspace(10, 'Team', {
          signalIds: [2],
          dashboardIds: [6],
          isDefault: true,
          queries: [{ title: 'Slow spans', kind: 'traces', query: '@Duration > 500', signalIds: [] }],
        }),
        workspace(11, 'Mine', { shared: false }),
      ],
    })
    const user = userEvent.setup()
    const { router } = renderApp('/events')

    const switcher = await screen.findByRole('combobox', { name: 'Workspace' })
    await waitFor(() => expect(switcher).toHaveValue('10'))
    const sidebar = screen.getByRole('complementary', { name: 'Signals' })
    expect(await within(sidebar).findByRole('checkbox', { name: 'Api' })).toBeInTheDocument()
    expect(within(sidebar).queryByRole('checkbox', { name: 'Errors' })).not.toBeInTheDocument()
    expect(within(sidebar).getByRole('status')).toHaveTextContent('Team: 1 of 3 signals.')

    // A saved query runs on its page.
    await user.click(within(sidebar).getByRole('link', { name: /Slow spans/ }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/traces'))
    expect(router.state.location.search).toEqual({ filter: '@Duration > 500' })

    await router.navigate({ to: '/dashboards' })
    expect(await screen.findByRole('link', { name: 'Payments' })).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Ops' })).not.toBeInTheDocument()

    // All lists everything, and is remembered by this browser for this user.
    await user.selectOptions(screen.getByRole('combobox', { name: 'Workspace' }), 'All')
    expect(await screen.findByRole('link', { name: 'Ops' })).toBeInTheDocument()
    expect(window.localStorage.getItem('telltail.workspace:editor')).toBe('all')
  })

  it('keeps selected signals listed even when the workspace doesn’t hold them', async () => {
    stubApi({ workspaces: [workspace(10, 'Team', { signalIds: [2], isDefault: true })] })
    renderApp('/events?signals=1')

    const sidebar = await screen.findByRole('complementary', { name: 'Signals' })
    expect(await within(sidebar).findByRole('checkbox', { name: 'Errors' })).toBeChecked()
    expect(within(sidebar).getByRole('checkbox', { name: 'Api' })).not.toBeChecked()
  })

  it('saves the applied query, with its selected signals, by adding it to the current workspace', async () => {
    const api = stubApi({ workspaces: [workspace(10, 'Team', { isDefault: true, signalIds: [1] })] })
    const user = userEvent.setup()
    renderApp("/events?filter=%40Level%20%3D%20'Error'&signals=1")

    await user.click(await screen.findByRole('button', { name: 'Save query' }))
    const form = await screen.findByRole('form', { name: 'Save query' })
    await user.click(within(form).getByRole('button', { name: 'Save' }))
    expect(within(form).getByRole('alert')).toHaveTextContent('Enter a title.')
    expect(within(form).getByText('The selected signal is saved with it.')).toBeInTheDocument()

    await user.type(within(form).getByLabelText('Save in Team as'), ' Errors ')
    await user.click(within(form).getByRole('button', { name: 'Save' }))

    await waitFor(() =>
      expect(bodyOf(api, 'POST', '/api/workspaces/10/items')).toEqual({
        queries: [{ title: 'Errors', kind: 'events', query: "@Level = 'Error'", signalIds: [1] }],
      }),
    )
    expect(await screen.findByRole('button', { name: 'Saved' })).toBeInTheDocument()
    expect(screen.queryByRole('form', { name: 'Save query' })).not.toBeInTheDocument()
  })

  it('offers Save query only in a workspace the user may change', async () => {
    stubApi({ role: 'Viewer', workspaces: [workspace(10, 'Team', { isDefault: true, canEdit: false })] })
    renderApp('/events?filter=Elapsed%20%3E%20500')

    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Workspace' })).toHaveValue('10'))
    expect(screen.queryByRole('button', { name: 'Save query' })).not.toBeInTheDocument()
  })

  it('adds a new signal to the current workspace', async () => {
    const api = stubApi({ workspaces: [workspace(10, 'Team', { isDefault: true, signalIds: [2] })] })
    const user = userEvent.setup()
    renderApp('/events')

    const sidebar = await screen.findByRole('complementary', { name: 'Signals' })
    await user.click(await within(sidebar).findByRole('button', { name: 'New signal' }))
    await user.type(within(sidebar).getByLabelText('Title'), 'New')
    await user.type(within(sidebar).getByLabelText('Filter'), 'Elapsed > 1')
    await user.click(within(sidebar).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(bodyOf(api, 'POST', '/api/workspaces/10/items')).toEqual({ signalIds: [4] }))
  })

  it('creates a workspace from chosen signals, dashboards and queries, then uses it', async () => {
    const api = stubApi()
    const user = userEvent.setup()
    renderApp('/workspaces')

    await user.click(await screen.findByRole('button', { name: 'New workspace' }))
    const form = screen.getByRole('form', { name: 'New workspace' })
    await user.type(within(form).getByLabelText('Title'), 'Payments')
    await user.click(within(form).getByRole('checkbox', { name: /Shared with everyone/ }))
    await user.click(await within(form).findByRole('checkbox', { name: 'Api' }))
    await user.click(await within(form).findByRole('checkbox', { name: 'Payments' }))
    await user.click(within(form).getByRole('button', { name: 'Add query' }))
    await user.type(within(form).getByRole('textbox', { name: 'Query title' }), 'Slow')
    await user.type(within(form).getByRole('textbox', { name: 'Query' }), 'Elapsed > 500')
    await user.click(within(form).getByRole('button', { name: 'Save' }))

    await waitFor(() =>
      expect(bodyOf(api, 'POST', '/api/workspaces')).toEqual({
        title: 'Payments',
        shared: true,
        signalIds: [2],
        dashboardIds: [6],
        queries: [{ title: 'Slow', kind: 'events', query: 'Elapsed > 500' }],
      }),
    )
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Workspace' })).toHaveValue('50'))
  })

  it('refuses an edit over someone else’s newer change', async () => {
    const api = stubApi({ workspaces: [workspace(10, 'Team')] })
    const user = userEvent.setup()
    renderApp('/workspaces')

    await user.click(await screen.findByRole('button', { name: 'Edit' }))
    const form = screen.getByRole('form', { name: 'Edit Team' })
    api.changeElsewhere(10)
    await user.clear(within(form).getByLabelText('Title'))
    await user.type(within(form).getByLabelText('Title'), 'Platform')
    await user.click(within(form).getByRole('button', { name: 'Save' }))

    expect(await within(form).findByRole('alert')).toHaveTextContent('This workspace changed since this edit started.')
    expect(bodyOf(api, 'PUT', '/api/workspaces/10')).toMatchObject({ title: 'Platform', version: 1 })

    // Starting again from the current version saves over it.
    await user.click(await within(form).findByRole('button', { name: /Load the current version/ }))
    expect(within(form).getByLabelText('Title')).toHaveValue('Team (renamed)')
    await user.clear(within(form).getByLabelText('Title'))
    await user.type(within(form).getByLabelText('Title'), 'Platform')
    await user.click(within(form).getByRole('button', { name: 'Save' }))
    expect(await screen.findByRole('cell', { name: /^Platform/ })).toBeInTheDocument()
  })

  it('drops a saved query’s signals when it becomes a traces query', async () => {
    const api = stubApi({
      workspaces: [workspace(10, 'Team', { queries: [{ title: 'Errors', kind: 'events', query: "@Level = 'Error'", signalIds: [1] }] })],
    })
    const user = userEvent.setup()
    renderApp('/workspaces')

    await user.click(await screen.findByRole('button', { name: 'Edit' }))
    const form = screen.getByRole('form', { name: 'Edit Team' })
    expect(within(form).getByText('Runs with 1 signal selected.')).toBeInTheDocument()
    await user.selectOptions(within(form).getByRole('combobox', { name: 'Kind' }), 'traces')
    expect(within(form).queryByText('Runs with 1 signal selected.')).not.toBeInTheDocument()
    await user.click(within(form).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(bodyOf(api, 'PUT', '/api/workspaces/10')).toMatchObject({ queries: [{ kind: 'traces', signalIds: [] }] }))
  })

  it('makes a workspace the default and uses it', async () => {
    const api = stubApi({ role: 'Viewer', workspaces: [workspace(10, 'Team', { canEdit: false }), workspace(11, 'Other', { canEdit: false })] })
    window.localStorage.setItem('telltail.workspace:viewer', '11')
    const user = userEvent.setup()
    renderApp('/workspaces')

    const row = (await screen.findByRole('cell', { name: /^Team/ })).closest('tr')!
    await user.click(within(row).getByRole('button', { name: 'Make default' }))

    expect(bodyOf(api, 'PUT', '/api/workspaces/default')).toEqual({ workspaceId: 10 })
    expect(await within(row).findByRole('button', { name: 'Clear default' })).toBeInTheDocument()
    expect(screen.getByRole('combobox', { name: 'Workspace' })).toHaveValue('10')
    expect(screen.queryByRole('button', { name: 'Edit' })).not.toBeInTheDocument()
  })
})
