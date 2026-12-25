import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedInAs } from '@/test/render-app'
import { detachRenderedRouters } from '@/test/rendered-routers'
import { settleWithoutWindow } from '@/test/without-window'
import type { Role, User } from '@/lib/api'

type Handler = (init: RequestInit | undefined) => Response | Promise<Response>

const version = () => Response.json({ name: 'TellTail', version: '1.2.3', commit: null })

function stubApi(role: Role, routes: Record<string, Handler> = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state') return signedInAs(role)
    if (url === '/api/version') return version()
    if (url.startsWith('/api/events')) return Response.json({ events: [] })
    if (url === '/api/admin/storage')
      return Response.json({
        totalRows: 0,
        totalBytes: 0,
        hotRows: 0,
        hotBytes: 0,
        segmentCount: 0,
        segmentRows: 0,
        segmentBytes: 0,
        sidecarBytes: 0,
        segments: [],
        spans: { totalRows: 0, totalBytes: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [] },
        metrics: { totalRows: 0, totalBytes: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [] },
        profiles: { totalRows: 0, totalBytes: 0, hotRows: 0, segmentCount: 0, segmentRows: 0, segmentBytes: 0, sidecarBytes: 0, segments: [], missingFramesFiles: [], cutSegmentCount: 0, cutSegmentBytes: 0 },
        lastRetentionRun: null,
      })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const user = (overrides: Partial<User>): User => ({ id: 'u1', userName: 'admin', role: 'Admin', disabled: false, ...overrides })

const bob = user({ id: 'u2', userName: 'bob', role: 'Viewer' })
const dave = user({ id: 'u4', userName: 'dave', role: 'Viewer' })

type Actor = ReturnType<typeof userEvent.setup>
type Settle = { resolve: (response: Response) => void; reject: (error: Error) => void }

/** Opens `name`'s reset form unless it's open, and submits a new password. */
async function setPassword(actor: Actor, name: string, password = 'another long password') {
  if (!screen.queryByRole('form', { name: `Reset password for ${name}` }))
    await actor.click(await screen.findByRole('button', { name: `Reset password for ${name}` }))
  const form = screen.getByRole('form', { name: `Reset password for ${name}` })
  await actor.type(within(form).getByLabelText(`New password for ${name}`), password)
  await actor.click(within(form).getByRole('button', { name: 'Set password' }))
}

/** Opens the add form and submits `name`. */
async function addUser(actor: Actor, name: string) {
  await actor.click(await screen.findByRole('button', { name: 'Add user' }))
  const form = screen.getByRole('form', { name: 'Add user' })
  await actor.type(within(form).getByLabelText('User name'), name)
  await actor.type(within(form).getByLabelText('Initial password'), 'a long enough password')
  await actor.click(within(form).getByRole('button', { name: 'Add user' }))
}

const body = (fetchMock: ReturnType<typeof stubApi>, method: string, url: string) =>
  JSON.parse(String(fetchMock.mock.calls.find(([u, init]) => String(u) === url && init?.method === method)?.[1]?.body)) as unknown

describe('Settings > Users', () => {
  it('shows the groups a user’s last single sign-on recorded, and as of when', async () => {
    const asOf = '2026-12-20T10:00:00Z'
    stubApi('Admin', {
      'GET /api/users': () =>
        Response.json([
          user({}),
          user({ id: 'u2', userName: 'bob', role: 'Viewer', sso: true, groups: ['ops', 'staff'], groupsUpdatedAt: asOf, groupsProvider: 'OIDC' }),
          user({ id: 'u3', userName: 'carol', role: 'Viewer', ldap: true, groupsUpdatedAt: null }),
          user({ id: 'u4', userName: 'dave', role: 'Viewer' }),
        ]),
    })

    renderApp('/settings/users')

    const rows = await screen.findAllByRole('row')
    expect(within(rows[2]).getByText(`2 groups, as of ${new Date(asOf).toLocaleString()} (OIDC)`)).toBeInTheDocument()
    expect(within(within(rows[2]).getByRole('list', { name: 'Groups of bob', hidden: true })).getAllByRole('listitem', { hidden: true }).map((li) => li.textContent)).toEqual([
      'ops',
      'staff',
    ])
    expect(within(rows[3]).getByText('Groups: recorded at their next sign-in')).toBeInTheDocument()
    expect(within(rows[4]).queryByText(/group/i)).not.toBeInTheDocument()
  })

  it('lists users; your own row has no role, disable or delete controls', async () => {
    stubApi('Admin', {
      'GET /api/users': () =>
        Response.json([user({}), user({ id: 'u2', userName: 'bob', role: 'Editor', disabled: true, sso: true })]),
    })

    renderApp('/settings/users')

    const rows = await screen.findAllByRole('row')
    expect(rows).toHaveLength(3)
    expect(within(rows[1]).getByText('(you)')).toBeInTheDocument()
    expect(within(rows[1]).queryByRole('combobox')).not.toBeInTheDocument()
    expect(within(rows[1]).queryByRole('button', { name: /Disable|Delete/ })).not.toBeInTheDocument()
    expect(within(rows[1]).getByRole('button', { name: 'Reset password for admin' })).toBeInTheDocument()
    expect(within(rows[2]).getByRole('combobox', { name: 'Role for bob' })).toHaveValue('Editor')
    expect(within(rows[2]).getByText('Disabled')).toBeInTheDocument()
    expect(within(rows[2]).getByText('SSO')).toBeInTheDocument()
    expect(within(rows[1]).queryByText('SSO')).not.toBeInTheDocument()
    expect(within(rows[2]).getByRole('button', { name: 'Enable bob' })).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Users' })).toHaveAttribute('aria-current', 'page')
  })

  it('marks directory users and offers no password reset for them while LDAP sign-in is on', async () => {
    stubApi('Admin', {
      'GET /api/auth/state': () =>
        Response.json({
          enabled: true,
          setupRequired: false,
          user: { userName: 'admin', role: 'Admin' },
          ldap: { displayName: 'Acme directory' },
        }),
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'dana', role: 'Viewer', ldap: true })]),
    })

    renderApp('/settings/users')

    const rows = await screen.findAllByRole('row')
    expect(within(rows[2]).getByText('LDAP')).toBeInTheDocument()
    expect(within(rows[2]).queryByText('SSO')).not.toBeInTheDocument()
    expect(within(rows[2]).queryByRole('button', { name: 'Reset password for dana' })).not.toBeInTheDocument()
    expect(within(rows[2]).getByRole('button', { name: 'Disable dana' })).toBeInTheDocument()
    expect(within(rows[1]).getByRole('button', { name: 'Reset password for admin' })).toBeInTheDocument()
  })

  it('marks Windows sign-in users, who keep the password reset', async () => {
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'alice', role: 'Viewer', windows: true })]),
    })

    renderApp('/settings/users')

    const rows = await screen.findAllByRole('row')
    expect(within(rows[2]).getByText('Windows')).toHaveAttribute('title', 'Signs in with Windows integrated sign-in')
    expect(within(rows[2]).queryByText('SSO')).not.toBeInTheDocument()
    expect(within(rows[1]).queryByText('Windows')).not.toBeInTheDocument()
    expect(within(rows[2]).getByRole('button', { name: 'Reset password for alice' })).toBeInTheDocument()
  })

  it('adds a user with an initial password and role', async () => {
    const actor = userEvent.setup()
    let users = [user({})]
    const fetchMock = stubApi('Admin', {
      'GET /api/users': () => Response.json(users),
      'POST /api/users': (init) => {
        const request = JSON.parse(String(init?.body)) as { userName: string; role: Role }
        const created = user({ id: 'u3', userName: request.userName, role: request.role })
        users = [...users, created]
        return Response.json(created, { status: 201 })
      },
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Add user' }))
    const form = screen.getByRole('form', { name: 'Add user' })
    await actor.click(within(form).getByRole('button', { name: 'Add user' }))
    expect(within(form).getByText('Enter a user name.')).toBeInTheDocument()
    expect(within(form).getByText('Use at least 12 characters.')).toBeInTheDocument()

    await actor.type(within(form).getByLabelText('User name'), ' carol ')
    await actor.type(within(form).getByLabelText('Initial password'), 'a long enough password')
    await actor.selectOptions(within(form).getByLabelText('Role'), 'Editor')
    await actor.click(within(form).getByRole('button', { name: 'Add user' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Added carol')
    expect(body(fetchMock, 'POST', '/api/users')).toEqual({ userName: 'carol', password: 'a long enough password', role: 'Editor' })
    expect(await screen.findByRole('cell', { name: 'carol' })).toBeInTheDocument()
  })

  it('shows server validation errors on the add form', async () => {
    const actor = userEvent.setup()
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({})]),
      'POST /api/users': () =>
        Response.json({ title: 'One or more validation errors occurred.', errors: { userName: ["Username 'admin' is already taken."] } }, { status: 400 }),
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Add user' }))
    const form = screen.getByRole('form', { name: 'Add user' })
    await actor.type(within(form).getByLabelText('User name'), 'admin')
    await actor.type(within(form).getByLabelText('Initial password'), 'a long enough password')
    await actor.click(within(form).getByRole('button', { name: 'Add user' }))

    expect(await within(form).findByText("Username 'admin' is already taken.")).toBeInTheDocument()
    expect(within(form).getByLabelText('User name')).toHaveAttribute('aria-invalid', 'true')
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('changes a role, disables, resets a password and deletes', async () => {
    const actor = userEvent.setup()
    let bob = user({ id: 'u2', userName: 'bob', role: 'Viewer' })
    let users = () => [user({}), bob]
    const fetchMock = stubApi('Admin', {
      'GET /api/users': () => Response.json(users()),
      'PATCH /api/users/u2': (init) => {
        bob = { ...bob, ...(JSON.parse(String(init?.body)) as Partial<User>) }
        return Response.json(bob)
      },
      'POST /api/users/u2/password': () => new Response(null, { status: 204 }),
      'DELETE /api/users/u2': () => {
        users = () => [user({})]
        return new Response(null, { status: 204 })
      },
    })
    vi.spyOn(window, 'confirm').mockReturnValue(true)

    renderApp('/settings/users')
    await actor.selectOptions(await screen.findByRole('combobox', { name: 'Role for bob' }), 'Editor')
    expect(body(fetchMock, 'PATCH', '/api/users/u2')).toEqual({ role: 'Editor' })
    await waitFor(() => expect(screen.getByRole('combobox', { name: 'Role for bob' })).toHaveValue('Editor'))

    await actor.click(screen.getByRole('button', { name: 'Disable bob' }))
    expect(await screen.findByRole('button', { name: 'Enable bob' })).toBeInTheDocument()

    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    const form = screen.getByRole('form', { name: 'Reset password for bob' })
    await actor.type(within(form).getByLabelText('New password for bob'), 'another long password')
    await actor.click(within(form).getByRole('button', { name: 'Set password' }))
    expect(await screen.findByRole('status')).toHaveTextContent('Password for bob changed')
    expect(body(fetchMock, 'POST', '/api/users/u2/password')).toEqual({ password: 'another long password' })

    await actor.click(screen.getByRole('button', { name: 'Delete bob' }))
    await waitFor(() => expect(screen.queryByRole('cell', { name: 'bob' })).not.toBeInTheDocument())
    // Says what becomes of their alert rules.
    expect(window.confirm).toHaveBeenCalledWith(expect.stringContaining('if an access policy applies to them, those stop'))
  })

  it('a password reset that finishes after another user’s form opened says so and leaves that form open', async () => {
    const actor = userEvent.setup()
    let answer!: (response: Response) => void
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'bob', role: 'Viewer' })]),
      'POST /api/users/u2/password': () => new Promise<Response>((resolve) => (answer = resolve)),
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Reset password for bob' }))
    const form = screen.getByRole('form', { name: 'Reset password for bob' })
    await actor.type(within(form).getByLabelText('New password for bob'), 'another long password')
    await actor.click(within(form).getByRole('button', { name: 'Set password' }))
    await waitFor(() => expect(answer).toBeDefined())
    // While bob's is saved, start on admin's (bob's form goes away).
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    answer(new Response(null, { status: 204 }))

    expect(await screen.findByRole('status')).toHaveTextContent('Password for bob changed')
    expect(screen.getByRole('form', { name: 'Reset password for admin' })).toBeInTheDocument()
  })

  it('a reset that finishes after the same user’s form was opened again leaves that form, and its own save, alone', async () => {
    const actor = userEvent.setup()
    const answers: ((response: Response) => void)[] = []
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'bob', role: 'Viewer' })]),
      'POST /api/users/u2/password': () => new Promise<Response>((resolve) => answers.push(resolve)),
    })
    const setPassword = async (password: string) => {
      const form = await screen.findByRole('form', { name: 'Reset password for bob' })
      await actor.type(within(form).getByLabelText('New password for bob'), password)
      await actor.click(within(form).getByRole('button', { name: 'Set password' }))
    }

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Reset password for bob' }))
    await setPassword('a first long password')
    await waitFor(() => expect(answers).toHaveLength(1))
    // Away to admin's form and back to bob's, which starts a second save of its own.
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    await setPassword('a second long password')
    await waitFor(() => expect(answers).toHaveLength(2))

    answers[0](new Response(null, { status: 204 }))
    expect(await screen.findByRole('status')).toHaveTextContent('Password for bob changed')
    const reopened = screen.getByRole('form', { name: 'Reset password for bob' })

    answers[1](Response.json({ title: 'One or more validation errors occurred.', errors: { password: ['Too weak.'] } }, { status: 400 }))
    expect(await within(reopened).findByText('Too weak.')).toBeInTheDocument()
  })

  it('an add that finishes after its form closed says so and leaves a newly opened form open', async () => {
    const actor = userEvent.setup()
    let answer!: (response: Response) => void
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'bob', role: 'Viewer' })]),
      'POST /api/users': () => new Promise<Response>((resolve) => (answer = resolve)),
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Add user' }))
    const form = screen.getByRole('form', { name: 'Add user' })
    await actor.type(within(form).getByLabelText('User name'), 'carol')
    await actor.type(within(form).getByLabelText('Initial password'), 'a long enough password')
    await actor.click(within(form).getByRole('button', { name: 'Add user' }))
    await waitFor(() => expect(answer).toBeDefined())
    // While carol is added, start on bob's password (the add form goes away), then open a new add form.
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    await actor.click(screen.getByRole('button', { name: 'Add user' }))
    answer(Response.json(user({ id: 'u3', userName: 'carol', role: 'Viewer' }), { status: 201 }))

    expect(await screen.findByRole('status')).toHaveTextContent('Added carol')
    expect(screen.getByRole('form', { name: 'Add user' })).toBeInTheDocument()
  })

  it('a password reset that fails after another user’s form opened says why on the page and leaves that form alone', async () => {
    const actor = userEvent.setup()
    let answer!: (response: Response) => void
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'bob', role: 'Viewer' })]),
      'POST /api/users/u2/password': () => new Promise<Response>((resolve) => (answer = resolve)),
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Reset password for bob' }))
    const form = screen.getByRole('form', { name: 'Reset password for bob' })
    await actor.type(within(form).getByLabelText('New password for bob'), 'another long password')
    await actor.click(within(form).getByRole('button', { name: 'Set password' }))
    await waitFor(() => expect(answer).toBeDefined())
    // While bob's is saved, start on admin's (bob's form goes away).
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    const admins = screen.getByRole('form', { name: 'Reset password for admin' })
    await actor.type(within(admins).getByLabelText('New password for admin'), 'half typed')
    answer(Response.json({ title: 'One or more validation errors occurred.', errors: { password: ['Too weak.'] } }, { status: 400 }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t change the password for bob. Too weak.')
    expect(screen.getByRole('form', { name: 'Reset password for admin' })).toBe(admins)
    expect(within(admins).getByLabelText('New password for admin')).toHaveValue('half typed')
    expect(within(admins).getByLabelText('New password for admin')).not.toHaveAttribute('aria-invalid', 'true')
    expect(within(admins).queryByText('Too weak.')).not.toBeInTheDocument()
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })

  it('an add that fails after its form closed says why on the page and leaves a newly opened form alone', async () => {
    const actor = userEvent.setup()
    let answer!: (response: Response) => void
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'bob', role: 'Viewer' })]),
      'POST /api/users': () => new Promise<Response>((resolve) => (answer = resolve)),
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Add user' }))
    const form = screen.getByRole('form', { name: 'Add user' })
    await actor.type(within(form).getByLabelText('User name'), 'carol')
    await actor.type(within(form).getByLabelText('Initial password'), 'a long enough password')
    await actor.click(within(form).getByRole('button', { name: 'Add user' }))
    await waitFor(() => expect(answer).toBeDefined())
    // While carol is added, start on bob's password (the add form goes away), then open a new add form.
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    await actor.click(screen.getByRole('button', { name: 'Add user' }))
    const reopened = screen.getByRole('form', { name: 'Add user' })
    await actor.type(within(reopened).getByLabelText('User name'), 'dave')
    answer(Response.json({ title: 'One or more validation errors occurred.', errors: { userName: ["Username 'carol' is already taken."] } }, { status: 400 }))

    expect(await screen.findByRole('alert')).toHaveTextContent("Couldn’t add carol. Username 'carol' is already taken.")
    expect(screen.getByRole('form', { name: 'Add user' })).toBe(reopened)
    expect(within(reopened).getByLabelText('User name')).toHaveValue('dave')
    expect(within(reopened).getByLabelText('User name')).not.toHaveAttribute('aria-invalid', 'true')
    expect(within(reopened).queryByText("Username 'carol' is already taken.")).not.toBeInTheDocument()
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
  })

  it('a reset of bob that fails after his form was closed and opened again says why and leaves the new form alone', async () => {
    const actor = userEvent.setup()
    const answers: ((response: Response) => void)[] = []
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob]),
      'POST /api/users/u2/password': () => new Promise<Response>((resolve) => answers.push(resolve)),
    })

    renderApp('/settings/users')
    await setPassword(actor, 'bob')
    await waitFor(() => expect(answers).toHaveLength(1))
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    const reopened = screen.getByRole('form', { name: 'Reset password for bob' })
    await actor.type(within(reopened).getByLabelText('New password for bob'), 'half typed')
    answers[0](Response.json({ title: 'One or more validation errors occurred.', errors: { password: ['Too weak.'] } }, { status: 400 }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t change the password for bob. Too weak.')
    expect(screen.getByRole('form', { name: 'Reset password for bob' })).toBe(reopened)
    expect(within(reopened).getByLabelText('New password for bob')).toHaveValue('half typed')
    expect(within(reopened).getByLabelText('New password for bob')).not.toHaveAttribute('aria-invalid', 'true')
    expect(within(reopened).getByRole('button', { name: 'Set password' })).toBeEnabled()
  })

  it('clicking the open user’s reset button again keeps the form, what is typed and its save in flight', async () => {
    const actor = userEvent.setup()
    const answers: ((response: Response) => void)[] = []
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob]),
      'POST /api/users/u2/password': () => new Promise<Response>((resolve) => answers.push(resolve)),
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Reset password for bob' }))
    const form = screen.getByRole('form', { name: 'Reset password for bob' })
    await actor.type(within(form).getByLabelText('New password for bob'), 'a long enough password')
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    expect(screen.getByRole('form', { name: 'Reset password for bob' })).toBe(form)
    expect(within(form).getByLabelText('New password for bob')).toHaveValue('a long enough password')

    await actor.click(within(form).getByRole('button', { name: 'Set password' }))
    await waitFor(() => expect(answers).toHaveLength(1))
    // Submitting again (Enter can't: the button is disabled) sends nothing while the save runs.
    fireEvent.submit(form)
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    expect(screen.getByRole('form', { name: 'Reset password for bob' })).toBe(form)
    expect(within(form).getByRole('button', { name: 'Saving…' })).toBeDisabled()
    expect(answers).toHaveLength(1)

    answers[0](new Response(null, { status: 204 }))
    expect(await screen.findByRole('status')).toHaveTextContent('Password for bob changed')
    expect(screen.queryByRole('form', { name: 'Reset password for bob' })).not.toBeInTheDocument()
  })

  it('moves focus from a dismissed alert to the next one, else the previous one, else the heading', async () => {
    const actor = userEvent.setup()
    const answers: Record<string, (response: Response) => void> = {}
    const hold = (key: string) => () => new Promise<Response>((resolve) => (answers[key] = resolve))
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob, dave]),
      'POST /api/users/u2/password': hold('bob'),
      'POST /api/users/u4/password': hold('dave'),
      'POST /api/users': hold('carol'),
    })
    const refused = () => Response.json({ title: 'Refused' }, { status: 409 })

    renderApp('/settings/users')
    await setPassword(actor, 'bob')
    await waitFor(() => expect(answers.bob).toBeDefined())
    await setPassword(actor, 'dave')
    await waitFor(() => expect(answers.dave).toBeDefined())
    await addUser(actor, 'carol')
    await waitFor(() => expect(answers.carol).toBeDefined())
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    answers.bob(refused())
    expect(await screen.findByRole('alert')).toHaveTextContent('bob')
    answers.dave(refused())
    await waitFor(() => expect(screen.getAllByRole('alert')).toHaveLength(2))
    answers.carol(refused())
    await waitFor(() => expect(screen.getAllByRole('alert')).toHaveLength(3))
    const dismiss = (who: RegExp) => screen.getByRole('button', { name: 'Dismiss', description: who })

    await actor.click(dismiss(/for dave/))
    expect(dismiss(/add carol/)).toHaveFocus()
    await actor.click(dismiss(/add carol/))
    expect(dismiss(/for bob/)).toHaveFocus()
    await actor.click(dismiss(/for bob/))
    expect(screen.getByRole('heading', { name: 'Users' })).toHaveFocus()
  })

  it.each([
    ['its Dismiss button', 'the heading'],
    ['a form field', 'that field'],
  ] as const)('a later success removing an alert while %s has focus leaves focus on %s, even with a failure not yet shown', async (focused, kept) => {
    const actor = userEvent.setup()
    const bobAnswers: ((response: Response) => void)[] = []
    let daveAnswer: ((response: Response) => void) | undefined
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob, dave]),
      'POST /api/users/u2/password': () => new Promise<Response>((resolve) => bobAnswers.push(resolve)),
      'POST /api/users/u4/password': () => new Promise<Response>((resolve) => (daveAnswer = resolve)),
    })
    const refused = () => Response.json({ title: 'Refused' }, { status: 409 })

    renderApp('/settings/users')
    await setPassword(actor, 'bob', 'a first long password')
    await waitFor(() => expect(bobAnswers).toHaveLength(1))
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    await setPassword(actor, 'bob', 'a second long password')
    await waitFor(() => expect(bobAnswers).toHaveLength(2))
    await setPassword(actor, 'dave')
    await waitFor(() => expect(daveAnswer).toBeDefined())
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    bobAnswers[0](refused())
    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t change the password for bob. Refused.')
    const target =
      focused === 'its Dismiss button'
        ? screen.getByRole('button', { name: 'Dismiss' })
        : screen.getByLabelText('New password for admin')
    target.focus()

    // dave's failure is recorded, then bob's later save succeeds and removes bob's alert, before either renders.
    // React renders in a later task: microtasks alone settle the first request without showing its failure.
    daveAnswer?.(refused())
    for (let step = 0; step < 50; step++) await Promise.resolve()
    expect(screen.getAllByRole('alert')).toHaveLength(1)
    bobAnswers[1](new Response(null, { status: 204 }))

    expect(await screen.findByRole('status')).toHaveTextContent('Password for bob changed')
    expect(screen.getAllByRole('alert').map((alert) => alert.textContent)).toEqual(['Couldn’t change the password for dave. Refused.'])
    expect(kept === 'the heading' ? screen.getByRole('heading', { name: 'Users' }) : target).toHaveFocus()
  })

  it.each([
    ['password reset', 'bob'],
    ['add', 'carol'],
  ] as const)('a later %s attempt that fails stays shown when an earlier attempt succeeds after it', async (kind, who) => {
    const actor = userEvent.setup()
    const answers: ((response: Response) => void)[] = []
    const hold = () => new Promise<Response>((resolve) => answers.push(resolve))
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob]),
      'POST /api/users/u2/password': hold,
      'POST /api/users': hold,
    })
    const attempt = () => (kind === 'add' ? addUser(actor, 'carol') : setPassword(actor, 'bob'))

    renderApp('/settings/users')
    await attempt()
    await waitFor(() => expect(answers).toHaveLength(1))
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    await attempt()
    await waitFor(() => expect(answers).toHaveLength(2))
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))

    answers[1](Response.json({ title: 'Refused' }, { status: 409 }))
    expect(await screen.findByRole('alert')).toHaveTextContent(who)
    answers[0](kind === 'add' ? Response.json(user({ id: 'u3', userName: 'carol' }), { status: 201 }) : new Response(null, { status: 204 }))

    expect(await screen.findByRole('status')).toHaveTextContent(kind === 'add' ? 'Added carol' : 'Password for bob changed')
    expect(screen.getByRole('alert')).toHaveTextContent(`${who}. Refused.`)
  })

  it.each([
    ['carol', 'gone'],
    ['dave', 'shown'],
  ] as const)('an earlier failed add of Carol is moot once an add of %s succeeds: %s', async (second, outcome) => {
    const actor = userEvent.setup()
    const answers: ((response: Response) => void)[] = []
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob]),
      'POST /api/users': () => new Promise<Response>((resolve) => answers.push(resolve)),
    })

    renderApp('/settings/users')
    await addUser(actor, 'Carol')
    await waitFor(() => expect(answers).toHaveLength(1))
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    await addUser(actor, second)
    await waitFor(() => expect(answers).toHaveLength(2))
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))

    answers[0](Response.json({ title: 'Refused' }, { status: 409 }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t add Carol. Refused.')
    answers[1](Response.json(user({ id: 'u3', userName: second }), { status: 201 }))

    expect(await screen.findByRole('status')).toHaveTextContent(`Added ${second}`)
    expect(screen.queryAllByRole('alert')).toHaveLength(outcome === 'gone' ? 0 : 1)
  })

  it.each([
    ['reset', 'switches to another form', 'Couldn’t change the password for bob. Too weak.'],
    ['add', 'switches to another form', 'Couldn’t add carol. Too weak.'],
    ['reset', 'cancels, then opens another form', null],
    ['add', 'cancels, then opens another form', null],
    ['reset', 'submits again, then switches', null],
    ['add', 'submits again, then switches', null],
  ] as const)('an error shown in the %s form when the admin %s', async (kind, then, message) => {
    const actor = userEvent.setup()
    let calls = 0
    // The first request is refused; a second one stays in flight.
    const respond = () =>
      ++calls === 1
        ? Response.json({ title: 'One or more validation errors occurred.', errors: { password: ['Too weak.'] } }, { status: 400 })
        : new Promise<Response>(() => {})
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob]),
      'POST /api/users/u2/password': respond,
      'POST /api/users': respond,
    })
    const name = kind === 'add' ? 'Add user' : 'Reset password for bob'

    renderApp('/settings/users')
    await (kind === 'add' ? addUser(actor, 'carol') : setPassword(actor, 'bob'))
    const form = screen.getByRole('form', { name })
    expect(await within(form).findByText('Too weak.')).toBeInTheDocument()
    if (then === 'cancels, then opens another form') await actor.click(within(form).getByRole('button', { name: 'Cancel' }))
    const again = then === 'submits again, then switches'
    if (again) await actor.click(within(form).getByRole('button', { name: kind === 'add' ? 'Add user' : 'Set password' }))
    await waitFor(() => expect(calls).toBe(again ? 2 : 1))
    // Submitting while that request runs (Enter can't: the button is disabled) sends nothing.
    if (again) fireEvent.submit(form)
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))

    expect(calls).toBe(again ? 2 : 1)
    expect(screen.queryByRole('form', { name })).not.toBeInTheDocument()
    expect(screen.queryAllByRole('alert').map((alert) => alert.textContent)).toEqual(message ? [message] : [])
  })

  it.each([
    ['a password reset that succeeds', 'reset', (answer: Settle) => answer.resolve(new Response(null, { status: 204 })), 'success'],
    ['a password reset that fails', 'reset', (answer: Settle) => answer.reject(new TypeError('Failed to fetch')), 'error'],
    ['an add that fails', 'add', (answer: Settle) => answer.reject(new TypeError('Failed to fetch')), 'error'],
    ['an add that succeeds', 'add', (answer: Settle) => answer.resolve(Response.json(user({ id: 'u3', userName: 'carol' }), { status: 201 })), 'success'],
  ] as const)('%s after the page is gone changes nothing on it', async (_, kind, settle, status) => {
    const actor = userEvent.setup()
    let answer!: Settle
    const hold = () => new Promise<Response>((resolve, reject) => (answer = { resolve, reject }))
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob]),
      'POST /api/users/u2/password': hold,
      'POST /api/users': hold,
    })

    const { unmount, queryClient } = renderApp('/settings/users')
    await (kind === 'add' ? addUser(actor, 'carol') : setPassword(actor, 'bob'))
    await waitFor(() => expect(answer).toBeDefined())
    // Away from the page, then the request settles after the test's teardown (no `window`).
    unmount()
    detachRenderedRouters()

    expect(await settleWithoutWindow(() => settle(answer))).toEqual([])
    // A success whose callback threw would have run onError and ended as an error.
    expect(queryClient.getMutationCache().getAll().at(-1)?.state.status).toBe(status)
  })

  it('shows each late failure with a late success between, keeps them when a form opens and dismisses each alone', async () => {
    const actor = userEvent.setup()
    const answers: Record<string, (response: Response) => void> = {}
    const hold = (key: string) => () => new Promise<Response>((resolve) => (answers[key] = resolve))
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob, dave]),
      'POST /api/users/u2/password': hold('bob'),
      'POST /api/users/u4/password': hold('dave'),
      'POST /api/users': hold('carol'),
    })
    const weak = () => Response.json({ title: 'One or more validation errors occurred.', errors: { password: ['Too weak.'] } }, { status: 400 })

    renderApp('/settings/users')
    // bob's save, then dave's, then carol's add, each closing the form before it.
    await setPassword(actor, 'bob')
    await waitFor(() => expect(answers.bob).toBeDefined())
    await setPassword(actor, 'dave')
    await waitFor(() => expect(answers.dave).toBeDefined())
    await addUser(actor, 'carol')
    await waitFor(() => expect(answers.carol).toBeDefined())
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))

    answers.bob(weak())
    expect(await screen.findByRole('alert')).toHaveTextContent('Couldn’t change the password for bob. Too weak.')
    answers.carol(Response.json(user({ id: 'u3', userName: 'carol', role: 'Viewer' }), { status: 201 }))
    expect(await screen.findByRole('status')).toHaveTextContent('Added carol')
    answers.dave(weak())
    await waitFor(() =>
      expect(screen.getAllByRole('alert').map((alert) => alert.textContent)).toEqual([
        'Couldn’t change the password for bob. Too weak.',
        'Couldn’t change the password for dave. Too weak.',
      ]),
    )
    expect(screen.getByRole('form', { name: 'Reset password for admin' })).toBeInTheDocument()

    // Opening bob's form to retry clears the success notice, not the failures.
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    expect(screen.queryByRole('status')).not.toBeInTheDocument()
    expect(screen.getAllByRole('alert')).toHaveLength(2)

    await actor.click(screen.getByRole('button', { name: 'Dismiss', description: /for bob/ }))
    expect(screen.getAllByRole('alert').map((alert) => alert.textContent)).toEqual(['Couldn’t change the password for dave. Too weak.'])
    await actor.click(screen.getByRole('button', { name: 'Dismiss', description: /for dave/ }))
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it.each([
    ['fails, then the later save succeeds', [0, 1], 'alert', 'Couldn’t change the password for bob. Too weak.'],
    ['the later save succeeds, then the earlier one fails', [1, 0], 'status', 'Password for bob changed'],
  ] as const)('an earlier reset of bob that fails is moot once a later one succeeds: %s', async (_, order, firstRole, firstText) => {
    const actor = userEvent.setup()
    const answers: ((response: Response) => void)[] = []
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob]),
      'POST /api/users/u2/password': () => new Promise<Response>((resolve) => answers.push(resolve)),
    })
    const outcomes = [
      () => Response.json({ title: 'One or more validation errors occurred.', errors: { password: ['Too weak.'] } }, { status: 400 }),
      () => new Response(null, { status: 204 }),
    ]

    const { queryClient } = renderApp('/settings/users')
    await setPassword(actor, 'bob', 'a first long password')
    await waitFor(() => expect(answers).toHaveLength(1))
    await actor.click(screen.getByRole('button', { name: 'Reset password for admin' }))
    await setPassword(actor, 'bob', 'a second long password')
    await waitFor(() => expect(answers).toHaveLength(2))

    answers[order[0]](outcomes[order[0]]())
    expect(await screen.findByRole(firstRole)).toHaveTextContent(firstText)
    // The earlier failure's Dismiss button has focus when the later success removes it: focus goes to the heading.
    screen.queryByRole('button', { name: 'Dismiss' })?.focus()
    answers[order[1]](outcomes[order[1]]())
    // Both saves settled: a moot failure shows nothing to wait for.
    expect(await screen.findByRole('status')).toHaveTextContent('Password for bob changed')
    await waitFor(() => expect(queryClient.isMutating()).toBe(0))

    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(screen.queryByRole('form', { name: 'Reset password for bob' })).not.toBeInTheDocument()
    expect(firstRole === 'alert' ? screen.getByRole('heading', { name: 'Users' }) : document.body).toHaveFocus()
  })

  it.each([
    ['a refusal without field errors', () => Response.json({ title: 'User limit reached' }, { status: 409 }), 'Couldn’t add carol. User limit reached.'],
    ['a network error', () => Promise.reject(new TypeError('Failed to fetch')), 'Couldn’t add carol. Try again.'],
    [
      'empty field messages',
      () => Response.json({ title: 'One or more validation errors occurred.', errors: { userName: [], password: [' '] } }, { status: 400 }),
      'Couldn’t add carol. One or more validation errors occurred.',
    ],
    [
      'field messages without a full stop',
      () => Response.json({ title: 'Invalid', errors: { userName: ['Name taken'], role: ['Unknown role!'] } }, { status: 400 }),
      'Couldn’t add carol. Name taken. Unknown role!',
    ],
  ])('a late add failure says why after %s', async (_, respond, message) => {
    const actor = userEvent.setup()
    let answer!: () => void
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), bob]),
      'POST /api/users': () => new Promise<Response>((resolve, reject) => (answer = () => Promise.resolve().then(respond).then(resolve, reject))),
    })

    renderApp('/settings/users')
    await addUser(actor, 'carol')
    await waitFor(() => expect(answer).toBeDefined())
    await actor.click(screen.getByRole('button', { name: 'Reset password for bob' }))
    answer()

    expect(await screen.findByRole('alert')).toHaveTextContent(message)
  })

  it('a password reset that fails while its form is open shows why in the form only', async () => {
    const actor = userEvent.setup()
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'bob', role: 'Viewer' })]),
      'POST /api/users/u2/password': () =>
        Response.json({ title: 'One or more validation errors occurred.', errors: { password: ['Too weak.'] } }, { status: 400 }),
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Reset password for bob' }))
    const form = screen.getByRole('form', { name: 'Reset password for bob' })
    await actor.type(within(form).getByLabelText('New password for bob'), 'another long password')
    await actor.click(within(form).getByRole('button', { name: 'Set password' }))

    expect(await within(form).findByText('Too weak.')).toBeInTheDocument()
    expect(within(form).getByLabelText('New password for bob')).toHaveAttribute('aria-invalid', 'true')
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
  })

  it('shows why the server refused a change', async () => {
    const actor = userEvent.setup()
    stubApi('Admin', {
      'GET /api/users': () => Response.json([user({}), user({ id: 'u2', userName: 'root', role: 'Admin' })]),
      'PATCH /api/users/u2': () => Response.json({ title: 'At least one enabled Admin must remain.' }, { status: 409 }),
    })

    renderApp('/settings/users')
    await actor.click(await screen.findByRole('button', { name: 'Disable root' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('At least one enabled Admin must remain.')
  })
})

describe('Role-based UI', () => {
  it.each(['Viewer', 'Editor'] as const)('%s sees only Storage, Computed fields, Rollups, Pinned events, Access tokens (and Templates if an Editor) in Settings and no admin pages', async (role) => {
    const fetchMock = stubApi(role)

    const { router } = renderApp('/settings')

    await waitFor(() => expect(router.state.location.pathname).toBe('/settings/storage'))
    const nav = await screen.findByRole('navigation', { name: 'Settings' })
    expect(within(nav).getAllByRole('link').map((link) => link.textContent)).toEqual(role === 'Editor' ? ['Storage', 'Templates', 'Computed fields', 'Rollups', 'Pinned events', 'Access tokens'] : ['Storage', 'Computed fields', 'Rollups', 'Pinned events', 'Access tokens'])
    expect(screen.getByText(role)).toBeInTheDocument()
    expect(await screen.findByText('Retention hasn’t run since the server started.')).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Retention settings' })).not.toBeInTheDocument()

    await router.navigate({ to: '/settings/users' })
    expect(await screen.findByRole('alert')).toHaveTextContent('Only Admins can use this page.')
    await router.navigate({ to: '/settings/api-keys' })
    expect(await screen.findByRole('alert')).toHaveTextContent('Only Admins can use this page.')
    await router.navigate({ to: '/settings/retention' })
    expect(await screen.findByRole('alert')).toHaveTextContent('Only Admins can use this page.')
    await router.navigate({ to: '/settings/audit-log' })
    expect(await screen.findByRole('alert')).toHaveTextContent('Only Admins can use this page.')
    expect(fetchMock.mock.calls.some(([url]) => String(url).startsWith('/api/audit'))).toBe(false)
    expect(fetchMock.mock.calls.map(([url]) => String(url))).not.toContain('/api/users')
    expect(fetchMock.mock.calls.map(([url]) => String(url))).not.toContain('/api/apikeys')
    expect(fetchMock.mock.calls.map(([url]) => String(url))).not.toContain('/api/retention')
  })

  it('re-reads the role after a 403, so a demoted Admin loses the admin pages', async () => {
    let role: Role = 'Admin'
    stubApi('Admin', {
      'GET /api/auth/state': () => signedInAs(role),
      'GET /api/users': () => {
        role = 'Viewer'
        return new Response(null, { status: 403 })
      },
    })

    renderApp('/settings/users')

    expect(await screen.findByText(/Only Admins can use this page/)).toBeInTheDocument()
    const nav = screen.getByRole('navigation', { name: 'Settings' })
    expect(within(nav).getAllByRole('link').map((link) => link.textContent)).toEqual(['Storage', 'Computed fields', 'Rollups', 'Pinned events', 'Access tokens'])
  })

  it('Admin sees every Settings section', async () => {
    stubApi('Admin', { 'GET /api/apikeys': () => Response.json([]) })

    const { router } = renderApp('/settings')

    await waitFor(() => expect(router.state.location.pathname).toBe('/settings/api-keys'))
    const nav = await screen.findByRole('navigation', { name: 'Settings' })
    expect(within(nav).getAllByRole('link').map((link) => link.textContent)).toEqual(['API keys', 'Users', 'Access policies', 'Redaction', 'Ingest filters', 'Pipelines', 'Lookup tables', 'Forwarding', 'Plugins', 'Assistant', 'Retention', 'Backup', 'Audit log', 'Storage', 'Templates', 'Computed fields', 'Rollups', 'Pinned events', 'Access tokens'])
  })
})
