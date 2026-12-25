import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import type { TemplateImportResult } from '@/lib/api'

const bundle = { kind: 'Bundle', version: 1, signals: [{ title: 'Errors', filter: "@Level = 'Fatal'" }] }

const plan: TemplateImportResult = {
  dryRun: true,
  createOnly: false,
  applied: false,
  valid: true,
  summary: { create: 1, update: 2, unchanged: 1, skip: 0, invalid: 0, delete: 0 },
  items: [
    { kind: 'signal', name: 'Errors', action: 'update', changes: [{ field: 'filter', before: "@Level = 'Error'", after: "@Level = 'Fatal'" }], warnings: [], errors: {} },
    { kind: 'dashboard', name: 'Ops', action: 'unchanged', changes: [], warnings: [], errors: {} },
    {
      kind: 'channel',
      name: 'Pager',
      action: 'create',
      changes: [{ field: 'name', before: null, after: 'Pager' }, { field: 'kind', before: null, after: 'pagerduty' }],
      warnings: ['Needs its token (never in templates): enter it under Alerts → Channels; until then it doesn’t deliver.'],
      errors: {},
    },
    {
      kind: 'rollup',
      name: 'Levels',
      action: 'update',
      changes: [{ field: 'interval', before: '5m', after: '1h' }],
      warnings: ['Its query or interval changes what its buckets hold: its buckets are built again (until then, queries read the events).'],
      errors: {},
    },
  ],
}

type Call = { url: string; method: string; body: unknown }

function stub(routes: Record<string, (body: unknown) => Response>, auth = signedIn) {
  const calls: Call[] = []
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const body = init?.body ? (JSON.parse(String(init.body)) as unknown) : undefined
    calls.push({ url, method, body })
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    const route = routes[`${method} ${url}`]
    return route ? route(body) : new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return calls
}

const file = (name: string, content: string) => new File([content], name, { type: 'application/json' })

// jsdom has no object URLs or downloads: record what would be saved.
const saved: { name: string; blob: Blob }[] = []
beforeEach(() => {
  const blobs = new Map<string, Blob>()
  URL.createObjectURL = (blob: Blob) => {
    const url = `blob:test/${blobs.size}`
    blobs.set(url, blob)
    return url
  }
  URL.revokeObjectURL = () => {}
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) {
    saved.push({ name: this.download, blob: blobs.get(this.href)! })
  })
})
afterEach(() => {
  saved.length = 0
  vi.restoreAllMocks()
})

describe('Settings > Templates', () => {
  it('previews an import with a dry run, then applies it', async () => {
    const user = userEvent.setup()
    const calls = stub({
      'POST /api/templates/import?dryRun=true': () => Response.json(plan),
      'POST /api/templates/import': () =>
        Response.json({ ...plan, dryRun: false, applied: true, items: plan.items.map((i) => ({ ...i })) } satisfies TemplateImportResult),
    })

    renderApp('/settings/templates')
    await screen.findByRole('heading', { name: 'Templates' })
    expect(screen.getByRole('link', { name: 'Templates' })).toHaveAttribute('aria-current', 'page')
    expect(screen.getByRole('button', { name: 'Preview changes' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled()

    await user.upload(screen.getByLabelText('Template files'), [file('bundle.json', JSON.stringify(bundle)), file('ops.json', '{"kind":"Dashboard","version":1,"spec":{"title":"Ops"}}')])
    await user.click(screen.getByRole('button', { name: 'Preview changes' }))

    const region = await screen.findByRole('region', { name: 'Import plan' })
    expect(within(region).getByRole('status')).toHaveTextContent('Preview: 1 to create, 2 to update, 1 unchanged. Nothing is saved until you apply.')
    const rows = within(region).getAllByRole('row')
    expect(rows[1]).toHaveTextContent("UpdateSignalErrorsfilter: @Level = 'Error' → @Level = 'Fatal'")
    expect(rows[2]).toHaveTextContent('UnchangedDashboardOps')
    expect(rows[3]).toHaveTextContent('CreateChannelPagername, kindNeeds its token')
    expect(rows[4]).toHaveTextContent('UpdateRollupLevelsinterval: 5m → 1hIts query or interval changes what its buckets hold')
    expect(calls.filter((c) => c.method === 'POST')).toEqual([
      { url: '/api/templates/import?dryRun=true', method: 'POST', body: [bundle, { kind: 'Dashboard', version: 1, spec: { title: 'Ops' } }] },
    ])

    await user.click(screen.getByRole('button', { name: 'Apply' }))
    expect(await screen.findByText('Applied: 1 created, 2 updated, 1 unchanged.')).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Import plan' })).not.toBeInTheDocument()
    expect(screen.getByText(/Channel “Pager”: Needs its token/)).toBeInTheDocument()
    expect(calls.filter((c) => c.method === 'POST').map((c) => c.url)).toEqual(['/api/templates/import?dryRun=true', '/api/templates/import'])
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled()
  })

  it('shows each object’s errors, and refuses files that aren’t JSON or templates', async () => {
    const user = userEvent.setup()
    stub({
      'POST /api/templates/import?dryRun=true&createOnly=true': () =>
        Response.json(
          {
            ...plan,
            createOnly: true,
            valid: false,
            summary: { ...plan.summary, invalid: 1 },
            items: [{ ...plan.items[0], errors: { filter: ['Expected a value after =.'] } }],
          } satisfies TemplateImportResult,
          { status: 422 },
        ),
      'POST /api/templates/import?dryRun=true': () =>
        Response.json({ title: 'Invalid template', errors: { '[0] $.spec.token': ['Unknown property token.'] } }, { status: 400 }),
    })

    renderApp('/settings/templates')
    const input = await screen.findByLabelText('Template files')

    await user.upload(input, file('broken.json', '{ "kind": '))
    expect(await screen.findByRole('alert')).toHaveTextContent('broken.json: not valid JSON')
    expect(screen.getByRole('button', { name: 'Preview changes' })).toBeDisabled()

    await user.upload(input, file('signal.json', '{"kind":"Signal","version":1,"spec":{"title":"A","filter":"x","token":"t"}}'))
    await user.click(screen.getByRole('button', { name: 'Preview changes' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('signal.json $.spec.token: Unknown property token.')

    await user.click(screen.getByLabelText(/Only create what is missing/))
    await user.click(screen.getByRole('button', { name: 'Preview changes' }))
    const region = await screen.findByRole('region', { name: 'Import plan' })
    expect(within(region).getByRole('alert')).toHaveTextContent('1 object has errors')
    expect(within(region).getAllByRole('row')[1]).toHaveTextContent('InvalidSignalErrorsfilter: Expected a value after =.')
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled()
  })

  it('downloads the chosen kinds as one bundle', async () => {
    const user = userEvent.setup()
    const calls = stub({
      'GET /api/templates/export?kinds=signals,alerts,rollups,reports': () => new Response('{"kind":"Bundle","version":1}\n', { headers: { 'Content-Type': 'application/json' } }),
    })

    renderApp('/settings/templates')
    await user.click(await screen.findByLabelText('Dashboards'))
    await user.click(screen.getByLabelText('Notification channels'))
    await user.click(screen.getByRole('button', { name: 'Download templates' }))

    await waitFor(() => expect(saved).toHaveLength(1))
    expect(saved[0].name).toMatch(/^telltail-templates-\d{8}T\d{6}Z\.json$/)
    expect(await saved[0].blob.text()).toBe('{"kind":"Bundle","version":1}\n')
    expect(calls.some((c) => c.url === '/api/templates/export?kinds=signals,alerts,rollups,reports')).toBe(true)
  })

  it('imports scheduled reports, with their warnings, and refreshes the reports', async () => {
    const user = userEvent.setup()
    const reportPlan: TemplateImportResult = {
      ...plan,
      summary: { create: 1, update: 0, unchanged: 0, skip: 0, invalid: 0, delete: 0 },
      items: [
        {
          kind: 'report',
          name: 'Weekly',
          action: 'create',
          changes: [{ field: 'title', before: null, after: 'Weekly' }],
          warnings: ['Its owner in the template (alice) is ignored: an import makes you its owner, as a save does.'],
          errors: {},
        },
      ],
    }
    stub({
      'POST /api/templates/import?dryRun=true': () => Response.json(reportPlan),
      'POST /api/templates/import': () => Response.json({ ...reportPlan, dryRun: false, applied: true } satisfies TemplateImportResult),
    })
    const { queryClient } = renderApp('/settings/templates')
    queryClient.setQueryData(['reports'], [])

    await user.upload(await screen.findByLabelText('Template files'), file('weekly.json', '{"kind":"Report","version":1,"spec":{"title":"Weekly","kind":"query"}}'))
    await user.click(screen.getByRole('button', { name: 'Preview changes' }))
    const region = await screen.findByRole('region', { name: 'Import plan' })
    expect(within(region).getAllByRole('row')[1]).toHaveTextContent('CreateReportWeekly')

    await user.click(screen.getByRole('button', { name: 'Apply' }))
    expect(await screen.findByText(/Report “Weekly”: Its owner in the template \(alice\) is ignored/)).toBeInTheDocument()
    expect(queryClient.getQueryState(['reports'])?.isInvalidated).toBe(true)
  })

  it('is for Editors: Viewers don’t see it', async () => {
    stub({}, () => signedInAs('Viewer'))
    renderApp('/settings/storage')
    await screen.findByRole('link', { name: 'Storage' })
    expect(screen.queryByRole('link', { name: 'Templates' })).not.toBeInTheDocument()
  })
})
