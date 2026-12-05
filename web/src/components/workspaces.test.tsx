import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import type { Role, Signal, Workspace } from '@/lib/api'
import { resetWorkspaceChoices, resolveWorkspace } from '@/lib/workspaces'

const stamp = '2026-12-03T10:00:00Z'

const signal = (id: number, title: string): Signal => ({ id, title, filter: `Tag = '${title}'`, createdAt: stamp, updatedAt: stamp })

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

function stubApi({ role = 'Editor', workspaces = [] as Workspace[] }: { role?: Role; workspaces?: Workspace[] } = {}) {
  let list = workspaces
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url.startsWith('/api/events')) return Response.json({ events: [] })
    if (url.startsWith('/api/query-history')) return Response.json([])
    if (url === '/api/signals') return Response.json([signal(1, 'Errors'), signal(2, 'Api'), signal(3, 'Web')])
    if (url === '/api/dashboards') return Response.json([dashboard(5, 'Ops'), dashboard(6, 'Payments')])
    if (url === '/api/workspaces' && method === 'GET') return Response.json(list)
    if (url === '/api/workspaces' && method === 'POST') {
      const created = workspace(50, '', { ...(JSON.parse(String(init!.body)) as Partial<Workspace>) })
      list = [...list, created]
      return Response.json(created, { status: 201 })
    }
    if (url === '/api/workspaces/default') {
      const { workspaceId } = JSON.parse(String(init!.body)) as { workspaceId: number | null }
      list = list.map((w) => ({ ...w, isDefault: w.id === workspaceId }))
      return new Response(null, { status: 204 })
    }
    const match = /^\/api\/workspaces\/(\d+)$/.exec(url)
    if (match && method === 'PUT') {
      list = list.map((w) => (w.id === Number(match[1]) ? { ...w, ...(JSON.parse(String(init!.body)) as Partial<Workspace>) } : w))
      return Response.json(list.find((w) => w.id === Number(match[1])))
    }
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const bodyOf = (fetchMock: ReturnType<typeof stubApi>, method: string, url: string) =>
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

describe('Workspaces', () => {
  it('starts in the default workspace and narrows the signals and dashboards to it', async () => {
    stubApi({
      workspaces: [
        workspace(10, 'Team', { signalIds: [2], dashboardIds: [6], isDefault: true, queries: [{ title: 'Slow spans', kind: 'traces', query: '@Duration > 500' }] }),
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

    // All lists everything, and is remembered by this browser.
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

  it('saves the applied query in the current workspace', async () => {
    const fetchMock = stubApi({ workspaces: [workspace(10, 'Team', { isDefault: true, signalIds: [1] })] })
    vi.spyOn(window, 'prompt').mockReturnValue(' By service ')
    const user = userEvent.setup()
    renderApp('/events?filter=select%20count(*)%20group%20by%20%40Service')

    await user.click(await screen.findByRole('button', { name: 'Save query' }))

    await waitFor(() =>
      expect(bodyOf(fetchMock, 'PUT', '/api/workspaces/10')).toEqual({
        title: 'Team',
        signalIds: [1],
        dashboardIds: [],
        queries: [{ title: 'By service', kind: 'aggregates', query: 'select count(*) group by @Service' }],
      }),
    )
    expect(await screen.findByRole('button', { name: 'Saved' })).toBeInTheDocument()
  })

  it('offers Save query only in a workspace the user may change', async () => {
    stubApi({ role: 'Viewer', workspaces: [workspace(10, 'Team', { isDefault: true, canEdit: false })] })
    renderApp('/events?filter=Elapsed%20%3E%20500')

    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Workspace' })).toHaveValue('10'))
    expect(screen.queryByRole('button', { name: 'Save query' })).not.toBeInTheDocument()
  })

  it('creates a workspace from chosen signals, dashboards and queries, then uses it', async () => {
    const fetchMock = stubApi()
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
      expect(bodyOf(fetchMock, 'POST', '/api/workspaces')).toEqual({
        title: 'Payments',
        shared: true,
        signalIds: [2],
        dashboardIds: [6],
        queries: [{ title: 'Slow', kind: 'events', query: 'Elapsed > 500' }],
      }),
    )
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Workspace' })).toHaveValue('50'))
  })

  it('makes a workspace the default', async () => {
    const fetchMock = stubApi({ role: 'Viewer', workspaces: [workspace(10, 'Team', { canEdit: false })] })
    const user = userEvent.setup()
    renderApp('/workspaces')

    await user.click(await screen.findByRole('button', { name: 'Make default' }))

    expect(bodyOf(fetchMock, 'PUT', '/api/workspaces/default')).toEqual({ workspaceId: 10 })
    expect(await screen.findByRole('button', { name: 'Clear default' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Edit' })).not.toBeInTheDocument()
  })
})
