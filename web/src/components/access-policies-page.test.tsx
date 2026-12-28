import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { parseHidden } from '@/lib/access-policies'
import type { AccessPolicy, AccessPolicyInput, NamedRead, User } from '@/lib/api'
import { renderApp, signedIn } from '@/test/render-app'

function policy(overrides: Partial<AccessPolicy>): AccessPolicy {
  return {
    id: 1,
    name: 'Tenant A',
    description: null,
    filter: "Tenant = 'a'",
    hiddenAttributes: ['Email'],
    roles: ['Viewer'],
    groups: [],
    userIds: [],
    apiKeyIds: [],
    createdAt: '2026-12-03T10:00:00Z',
    updatedAt: '2026-12-03T10:00:00Z',
    version: 1,
    problem: null,
    ...overrides,
  }
}

const users: User[] = [
  { id: 'u-admin', userName: 'admin', role: 'Admin', disabled: false },
  { id: 'u-vic', userName: 'vic', role: 'Viewer', disabled: false, sso: true, groups: ['contractors', 'staff'], groupsUpdatedAt: '2026-12-20T10:00:00Z', groupsProvider: 'OIDC' },
  { id: 'u-eve', userName: 'eve', role: 'Editor', disabled: false, ldap: true, groups: ['staff'], groupsUpdatedAt: '2026-12-21T10:00:00Z', groupsProvider: 'LDAP' },
]

type Handler = (init: RequestInit | undefined) => Response

function stubApi(routes: Record<string, Handler>, auth: () => Response = signedIn) {
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const handler = routes[`${init?.method ?? 'GET'} ${url}`]
    if (handler) return handler(init)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/users') return Response.json(users)
    if (url === '/api/apikeys' || url === '/api/signals' || url === '/api/computed-fields' || url === '/api/workspaces' || url.startsWith('/api/query-history'))
      return Response.json([])
    return url.startsWith('/api/events') ? Response.json({ events: [] }) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

// What the server refuses a caller whose policies filter rows on an attribute: what such a row filter can't narrow, metrics too.
const rowFiltered: NamedRead[] = ['profiles', 'httpChecks', 'storage', 'metrics']

/**
 * A Viewer whose access policies filter rows (or only hide attributes), and the reads the server says they refuse: by
 * default, as it would say with nothing else hidden (storage totals to any restricted caller).
 */
const restricted = (filtersRows: boolean, refused: NamedRead[] = filtersRows ? rowFiltered : ['storage']) => () =>
  Response.json({
    enabled: true,
    setupRequired: false,
    user: { userName: 'vic', role: 'Viewer', access: { policies: ['Tenant A'], filtersRows, hidden: ['Email'], refused, problem: null } },
  })

describe('Settings > Access policies', () => {
  it('lists policies with whom they apply to and any problem', async () => {
    stubApi({
      'GET /api/access-policies': () =>
        Response.json([
          policy({ userIds: ['u-vic', 'gone'], groups: ['contractors'], description: 'Support for tenant a' }),
          policy({ id: 2, name: 'Broken', filter: 'Tenant = ', roles: [], problem: 'Its filter no longer parses: Expected a value.' }),
        ]),
    })

    renderApp('/settings/access-policies')

    const rows = await screen.findAllByRole('row')
    expect(rows).toHaveLength(3)
    expect(within(rows[1]).getByText('Tenant A')).toBeInTheDocument()
    expect(within(rows[1]).getByText("Tenant = 'a'")).toBeInTheDocument()
    expect(within(rows[1]).getByText('Email')).toBeInTheDocument()
    expect(within(rows[1]).getByText('Viewers, group “contractors”, vic, 1 more')).toBeInTheDocument()
    expect(within(rows[2]).getByRole('alert')).toHaveTextContent('Its filter no longer parses')
    expect(screen.getByRole('link', { name: 'Access policies' })).toHaveAttribute('aria-current', 'page')
  })

  it('creates a policy and shows the server’s field errors', async () => {
    const user = userEvent.setup()
    let policies: AccessPolicy[] = []
    const bodies: unknown[] = []
    let refuse = true
    stubApi({
      'GET /api/access-policies': () => Response.json(policies),
      'POST /api/access-policies': (init) => {
        const body = JSON.parse(String(init?.body)) as AccessPolicy
        bodies.push(body)
        if (refuse) {
          refuse = false
          return Response.json({ title: 'Invalid access policy', errors: { filter: ['Unexpected end of the query.'] } }, { status: 400 })
        }
        policies = [policy({ ...body, id: 5 })]
        return Response.json(policies[0], { status: 201 })
      },
    })

    renderApp('/settings/access-policies')
    await user.click(await screen.findByRole('button', { name: 'New policy' }))
    const form = screen.getByRole('form', { name: 'New access policy' })
    await user.type(within(form).getByLabelText('Name'), 'Tenant A')
    await user.type(within(form).getByLabelText('Filter (optional)'), "Tenant = 'a")
    await user.type(within(form).getByLabelText('Hidden attributes (optional)'), 'Email, `a,b`{enter}@Resource.host.name')
    await user.click(within(form).getByRole('checkbox', { name: 'Every Viewer' }))
    await user.click(within(form).getByRole('checkbox', { name: 'vic' }))
    // Admins are never restricted: not offered.
    expect(within(form).queryByRole('checkbox', { name: /admin/ })).not.toBeInTheDocument()
    await user.click(within(form).getByRole('button', { name: 'Create' }))

    expect(await within(form).findByText('Unexpected end of the query.')).toBeInTheDocument()
    await user.type(within(form).getByLabelText('Filter (optional)'), "'")
    await user.click(within(form).getByRole('button', { name: 'Create' }))

    await waitFor(() => expect(screen.queryByRole('form')).not.toBeInTheDocument())
    expect(bodies[1]).toEqual({
      name: 'Tenant A',
      description: null,
      filter: "Tenant = 'a'",
      metricFilter: null,
      hiddenAttributes: ['Email', '`a,b`', '@Resource.host.name'],
      roles: ['Viewer'],
      groups: [],
      userIds: ['u-vic'],
      apiKeyIds: [],
    })
    expect(await screen.findByText('Tenant A')).toBeInTheDocument()
  })

  it('edits a metric filter, shows its error, and says when a policy keeps metrics from its callers', async () => {
    const user = userEvent.setup()
    let policies: AccessPolicy[] = [
      policy({ metricsRefused: true }),
      policy({ id: 2, name: 'Host a', metricFilter: "host = 'a'", metricsRefused: false }),
    ]
    const bodies: AccessPolicyInput[] = []
    let refuse = true
    stubApi({
      'GET /api/access-policies': () => Response.json(policies),
      'PUT /api/access-policies/1': (init) => {
        const body = JSON.parse(String(init?.body)) as AccessPolicyInput
        bodies.push(body)
        if (refuse) {
          refuse = false
          return Response.json(
            { title: 'Invalid access policy', errors: { metricFilter: ['A metric filter can’t read the time: …'] } },
            { status: 400 },
          )
        }
        policies = [policy({ ...body, id: 1, metricsRefused: false }), policies[1]]
        return Response.json(policies[0])
      },
    })

    renderApp('/settings/access-policies')
    const rows = await screen.findAllByRole('row')
    expect(rows[1]).toHaveTextContent('Metrics aren’t available to its users and keys: the filter reads more than service, environment and resource attributes. Add a metric filter to allow them; it can’t keep a time condition of the filter, so it lets through each series’ whole history.')
    expect(within(rows[2]).getByText("host = 'a'")).toBeInTheDocument()
    expect(rows[2]).not.toHaveTextContent('Metrics aren’t available')

    await user.click(within(rows[1]).getByRole('button', { name: 'Edit Tenant A' }))
    const form = screen.getByRole('form', { name: 'Edit Tenant A' })
    const metricFilter = within(form).getByLabelText('Metric filter (optional)')
    await user.type(metricFilter, 'hour_of_day(@Timestamp) < 12')
    await user.click(within(form).getByRole('button', { name: 'Save' }))
    expect(await within(form).findByText('A metric filter can’t read the time: …')).toBeInTheDocument()
    expect(metricFilter).toHaveAttribute('aria-invalid', 'true')

    await user.clear(metricFilter)
    await user.type(metricFilter, "  tenant = 'a' ")
    await user.click(within(form).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(screen.queryByRole('form')).not.toBeInTheDocument())
    expect(bodies[1]).toMatchObject({ filter: "Tenant = 'a'", metricFilter: "tenant = 'a'" })
    expect(await screen.findByText("tenant = 'a'")).toBeInTheDocument()
    expect(screen.queryByText(/Metrics aren’t available/)).not.toBeInTheDocument()
  })

  it('lists groups as chips, suggesting the groups users were last seen in', async () => {
    const user = userEvent.setup()
    let sent: unknown
    stubApi({
      'GET /api/access-policies': () => Response.json([policy({ groups: ['CN=Ops,DC=corp,DC=example,DC=com'] })]),
      'PUT /api/access-policies/1': (init) => {
        sent = JSON.parse(String(init?.body))
        return Response.json(policy({}))
      },
    })

    renderApp('/settings/access-policies')
    await user.click(await screen.findByRole('button', { name: 'Edit Tenant A' }))
    const form = screen.getByRole('form', { name: 'Edit Tenant A' })
    const input = within(form).getByLabelText('Groups (optional)')
    // Distinct groups of every user, sorted.
    const suggestions = [...document.querySelectorAll(`datalist#${CSS.escape(input.getAttribute('list')!)} option`)].map((o) => o.getAttribute('value'))
    expect(suggestions).toEqual(['contractors', 'staff'])

    await user.type(input, ' contractors {enter}')
    await user.type(input, 'contractors{enter}')
    await user.click(within(form).getByRole('button', { name: 'Remove group CN=Ops,DC=corp,DC=example,DC=com' }))
    expect(within(within(form).getByRole('list', { name: 'Listed groups' })).getAllByRole('listitem').map((li) => li.textContent)).toEqual(['contractors'])
    // Several lines pasted after some typing: the typed part is kept, joined to the first line.
    await user.type(input, 'sta')
    await user.paste('ff\nauditors')
    expect(input).toHaveValue('')
    // Typed and not added: saving adds it rather than dropping it.
    await user.type(input, 'temps')
    await user.click(within(form).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(sent).toMatchObject({ groups: ['contractors', 'staff', 'auditors', 'temps'] }))
  })

  it('shows a Windows group name with the SID it was looked up as, and can look the names up again', async () => {
    const user = userEvent.setup()
    const sent: unknown[] = []
    stubApi({
      'GET /api/access-policies': () =>
        Response.json([policy({ groups: ['CORP\\Contractors', 'contractors'], groupSids: { 'CORP\\Contractors': 'S-1-5-21-1-2-3-1107' } })]),
      'PUT /api/access-policies/1': (init) => {
        sent.push(JSON.parse(String(init?.body)))
        return Response.json(policy({}))
      },
    })

    renderApp('/settings/access-policies')
    await user.click(await screen.findByRole('button', { name: 'Edit Tenant A' }))
    const form = screen.getByRole('form', { name: 'Edit Tenant A' })
    const chips = within(within(form).getByRole('list', { name: 'Listed groups' })).getAllByRole('listitem')
    expect(chips.map((li) => li.textContent)).toEqual(['CORP\\ContractorsS-1-5-21-1-2-3-1107', 'contractors'])
    // Added again in other case: the server keeps the SID it holds, and so is it shown.
    await user.click(within(form).getByRole('button', { name: 'Remove group CORP\\Contractors' }))
    await user.type(within(form).getByLabelText('Groups (optional)'), 'corp\\contractors{enter}')
    expect(within(within(form).getByRole('list', { name: 'Listed groups' })).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
      'contractors',
      'corp\\contractorsS-1-5-21-1-2-3-1107',
    ])

    // Kept as looked up unless asked.
    await user.click(within(form).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(sent).toHaveLength(1))
    expect(sent[0]).toMatchObject({ groups: ['contractors', 'corp\\contractors'] })
    expect(sent[0]).not.toHaveProperty('lookUpGroupsAgain')

    await user.click(await screen.findByRole('button', { name: 'Edit Tenant A' }))
    const again = screen.getByRole('form', { name: 'Edit Tenant A' })
    await user.click(within(again).getByRole('checkbox', { name: /Look up the Windows group names again/ }))
    await user.click(within(again).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(sent).toHaveLength(2))
    expect(sent[1]).toMatchObject({ lookUpGroupsAgain: true })
  })

  it('offers no new look-up for a policy without Windows group names', async () => {
    const user = userEvent.setup()
    stubApi({ 'GET /api/access-policies': () => Response.json([policy({ groups: ['S-1-5-21-1-2-3-1107'] })]) })
    renderApp('/settings/access-policies')
    await user.click(await screen.findByRole('button', { name: 'Edit Tenant A' }))
    const form = screen.getByRole('form', { name: 'Edit Tenant A' })
    expect(within(form).queryByRole('checkbox', { name: /Look up the Windows group names again/ })).not.toBeInTheDocument()
  })

  it('saves with the version read and says when someone changed it meanwhile', async () => {
    const user = userEvent.setup()
    let sent: unknown
    stubApi({
      'GET /api/access-policies': () => Response.json([policy({ version: 3 })]),
      'PUT /api/access-policies/1': (init) => {
        sent = JSON.parse(String(init?.body))
        return Response.json({ title: 'The access policy changed meanwhile; reload and try again.' }, { status: 409 })
      },
    })

    renderApp('/settings/access-policies')
    await user.click(await screen.findByRole('button', { name: 'Edit Tenant A' }))
    const form = screen.getByRole('form', { name: 'Edit Tenant A' })
    await user.click(within(form).getByRole('button', { name: 'Save' }))

    expect(await within(form).findByRole('alert')).toHaveTextContent('Someone changed this policy meanwhile')
    expect(sent).toMatchObject({ name: 'Tenant A', version: 3, hiddenAttributes: ['Email'] })
  })

  it('splits hidden names on lines and commas outside backticks', () => {
    expect(parseHidden(' Email ,\n\n`user.email`, `a,b`\n@Resource.host.name ')).toEqual(['Email', '`user.email`', '`a,b`', '@Resource.host.name'])
  })
})

describe('Access policies for a restricted user', () => {
  it('hide the pages the server says are refused: a row filter can’t narrow them, and metrics', async () => {
    stubApi({}, restricted(true))

    renderApp('/events')

    const nav = await screen.findByRole('navigation', { name: 'Main' })
    await waitFor(() => expect(nav).toHaveTextContent('Events'))
    for (const label of ['Metrics', 'Profiles', 'Checks']) expect(nav).not.toHaveTextContent(label)
    // Error groups, service performance and the service map count only what the policies allow.
    expect(nav).toHaveTextContent('Errors')
    expect(nav).toHaveTextContent('Traces')
    expect(nav).toHaveTextContent('Services')
    expect(nav).toHaveTextContent('Service map')
  })

  it('keep profiles for a row filter only on where data was sent from, and explain them refused otherwise', async () => {
    stubApi({}, restricted(true, ['httpChecks', 'storage', 'metrics']))
    const { unmount } = renderApp('/events')
    const nav = await screen.findByRole('navigation', { name: 'Main' })
    await waitFor(() => expect(nav).toHaveTextContent('Profiles'))
    unmount()

    stubApi({}, restricted(true))
    renderApp('/profiles')
    expect(await screen.findByRole('alert')).toHaveTextContent('An access policy filters on more than where data was sent from')
  })

  it('keep unfiltered pages and metrics for a policy that only hides attributes', async () => {
    stubApi({}, restricted(false))

    renderApp('/events')

    const nav = await screen.findByRole('navigation', { name: 'Main' })
    await waitFor(() => expect(nav).toHaveTextContent('Errors'))
    expect(nav).toHaveTextContent('Service map')
    expect(nav).toHaveTextContent('Metrics')
  })

  it('explain storage totals refused to a policy that only hides attributes', async () => {
    stubApi({}, restricted(false, ['storage']))

    renderApp('/settings/storage')

    expect(await screen.findByRole('alert')).toHaveTextContent('Storage totals count everything stored, including what an access policy keeps from you')
  })

  it.each(['/metrics', '/profiles', '/settings/storage'])('explain %s refused by a policy that can’t be applied with its problem', async (path) => {
    const problem = 'The access policy “Tenant A” can’t be applied, so nothing can be read for now: an Admin must fix it.'
    stubApi({}, () =>
      Response.json({
        enabled: true,
        setupRequired: false,
        user: { userName: 'vic', role: 'Viewer', access: { policies: ['Tenant A'], filtersRows: true, hidden: [], refused: rowFiltered, problem } },
      }),
    )

    renderApp(path)

    expect(await screen.findByRole('alert')).toHaveTextContent(problem)
  })

  it('keep metrics for a row filter only on service, environment and resource attributes', async () => {
    stubApi({}, restricted(true, ['httpChecks', 'storage']))

    renderApp('/events')

    const nav = await screen.findByRole('navigation', { name: 'Main' })
    await waitFor(() => expect(nav).toHaveTextContent('Metrics'))
    expect(nav).toHaveTextContent('Profiles')
    expect(nav).not.toHaveTextContent('Checks')
  })

  it('hide and explain what a hidden attribute is made into', async () => {
    stubApi({}, restricted(false, ['serviceMap', 'storage']))

    renderApp('/service-map')

    const nav = await screen.findByRole('navigation', { name: 'Main' })
    await waitFor(() => expect(nav).toHaveTextContent('Errors'))
    expect(nav).not.toHaveTextContent('Service map')
    expect(await screen.findByRole('alert')).toHaveTextContent('An access policy hides attributes this page is made from')
  })

  it('say a page a row filter narrows is refused for a hidden attribute, also with a row filter', async () => {
    stubApi({}, restricted(true, [...rowFiltered, 'serviceMap']))

    renderApp('/service-map')

    expect(await screen.findByRole('alert')).toHaveTextContent('An access policy hides attributes this page is made from')
  })

  it('hide the links to those pages from the ones they can open', async () => {
    const id = '0193a5c2-7d1e-7c3a-8f00-123456789abc'
    const traceId = '4bf92f3577b34da6a3ce929d0e0e4736'
    const common = { ingestedAt: '2026-12-03T12:00:01Z', service: 'checkout', environment: null, traceId, spanId: '00f067aa0ba902b7', attributes: {}, resource: {}, apiKeyId: null }
    const event = { ...common, id, timestamp: '2026-12-03T12:00:00Z', level: 'Error', messageTemplate: 'failed', message: 'failed', templateHash: 1, exception: 'System.Exception: boom', errorGroup: 'aaaaaaaaaaaaaaaa' }
    const span = { ...common, parentSpanId: null, name: 'render', kind: 'Server', start: '2026-12-03T12:00:00Z', durationNs: 40_000_000, status: 'Unset', statusMessage: null, events: [], links: [] }
    const routes = {
      [`GET /api/events/${id}`]: () => Response.json(event),
      [`GET /api/events/${id}/computed`]: () => Response.json([]),
      [`GET /api/traces/${traceId}`]: () => Response.json({ traceId, spans: [span], truncated: false }),
    }
    const opened = async (path: string, ready: () => Promise<HTMLElement>, auth: () => Response) => {
      stubApi(routes, auth)
      const { unmount } = renderApp(path)
      await ready()
      // The navigation tells when the sign-in (and its policies) is known.
      await waitFor(() => expect(screen.getByRole('navigation', { name: 'Main' })).toHaveTextContent('Events'))
      const links = screen.getAllByRole('link').map((link) => `${link.textContent} ${link.getAttribute('href')}`)
      unmount()
      return links.filter((link) => /^(Open its error group|View profile) |^Service map .*range/.test(link)).length
    }
    // Each page, and a user it refuses the linked page to: error groups and the service map narrow by a row filter, and
    // are refused only when a policy hides an attribute they are made from.
    const pages: [string, () => Promise<HTMLElement>, () => Response][] = [
      [`/events?event=${id}`, () => screen.findByText('System.Exception: boom'), restricted(false, ['errors', 'storage'])],
      [`/traces/${traceId}`, () => screen.findByRole('complementary', { name: 'Span details' }), restricted(true)],
      ['/traces?range=1h', () => screen.findByRole('heading', { name: 'Traces' }), restricted(false, ['serviceMap', 'storage'])],
    ]

    for (const [path, ready, refused] of pages) {
      expect({ path, links: await opened(path, ready, signedIn) }).toEqual({ path, links: 1 })
      expect({ path, links: await opened(path, ready, refused) }).toEqual({ path, links: 0 })
    }
    for (const [path, ready] of [pages[0], pages[2]]) {
      expect({ path, links: await opened(path, ready, restricted(true)) }).toEqual({ path, links: 1 })
    }
  })

  it('explain a page opened directly', async () => {
    stubApi({}, restricted(true))

    renderApp('/metrics')

    expect(await screen.findByRole('alert')).toHaveTextContent(
      'An access policy filters on more than where data was sent from (service, environment, resource attributes) and has no metric filter, so metrics aren’t available to you.',
    )
  })
})
