import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn, signedInAs } from '@/test/render-app'
import { editorText, setEditorText } from '@/test/editor'
import { settleWithoutWindow } from '@/test/without-window'
import type { ApiKey, LogEvent, PipelineProcessor, PipelineTestResult } from '@/lib/api'

const key: ApiKey = {
  id: 7,
  title: 'Web servers',
  tokenPrefix: 'tt_abc',
  minimumLevel: null,
  appliedProperties: {},
  permissions: ['ingest'],
  public: false,
  allowedOrigins: [],
  requestsPerMinute: null,
  clientRequestsPerMinute: null,
  redactionRules: [],
  ingestFilters: [],
  pipeline: [{ type: 'kv', field: '@Message', pairSeparator: '&', valueSeparator: '=', prefix: 'q.', ignoreFailure: true }],
  createdAt: '2026-12-01T00:00:00Z',
  revokedAt: null,
}

const event = (message: string, attributes: Record<string, unknown> = {}): LogEvent => ({
  id: '0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b',
  timestamp: '2026-12-07T10:30:00Z',
  ingestedAt: '2026-12-07T10:30:00Z',
  level: 'Information',
  messageTemplate: message,
  message,
  templateHash: 1,
  exception: null,
  service: null,
  environment: null,
  traceId: null,
  spanId: null,
  attributes,
  resource: {},
  apiKeyId: null,
})

function stub(
  initial: PipelineProcessor[],
  routes: Record<string, (body: unknown) => Response | Promise<Response>> = {},
  auth = signedIn,
) {
  let current = initial
  const fetchMock = vi.fn<typeof fetch>(async (input, init) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const body = init?.body ? (JSON.parse(String(init.body)) as unknown) : undefined
    const route = routes[`${method} ${url}`]
    if (route) return route(body)
    if (url === '/api/auth/state') return auth()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1.2.3', commit: null })
    if (url === '/api/apikeys') return Response.json([key])
    if (url === '/api/pipelines/patterns') return Response.json([{ name: 'int', pattern: '[0-9]+', type: 'number', description: 'An integer' }])
    if (url === '/api/pipelines' && method === 'GET') return Response.json({ processors: current })
    if (url === '/api/pipelines' && method === 'PUT') {
      current = (body as { processors: PipelineProcessor[] }).processors
      return Response.json({ processors: current })
    }
    if (url === '/api/apikeys/7/pipeline' && method === 'PUT') return Response.json(body)
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const bodies = (fetchMock: ReturnType<typeof stub>, url: string, method = 'PUT') =>
  fetchMock.mock.calls.filter(([input, init]) => String(input) === url && init?.method === method).map(([, init]) => JSON.parse(String(init?.body)) as unknown)

describe('Settings > Pipelines', () => {
  it('edits, reorders and saves the global pipeline', async () => {
    const user = userEvent.setup()
    const fetchMock = stub([{ type: 'extract', field: '@Message', pattern: '^%{int:status}', condition: "@Service = 'web'", ignoreFailure: false }])

    renderApp('/settings/pipelines')

    expect(await screen.findByLabelText('Pattern 1')).toHaveValue('^%{int:status}')
    expect(screen.getByRole('link', { name: 'Pipelines' })).toHaveAttribute('aria-current', 'page')
    expect(editorText('Condition 1')).toBe("@Service = 'web'")
    expect(screen.getByLabelText('Type 1')).toHaveValue('extract')

    await user.selectOptions(screen.getByLabelText('Processor to add'), 'level')
    await user.click(screen.getByRole('button', { name: 'Add processor' }))
    expect(screen.getByLabelText('Field 2')).toHaveValue('@Level')
    await user.clear(screen.getByLabelText('Field 2'))
    await user.type(screen.getByLabelText('Field 2'), 'severity')
    await user.type(screen.getByLabelText('Mapping 2'), 'notice = Information')
    await user.click(screen.getByLabelText(/Ignore failures 2/))

    await user.selectOptions(screen.getByLabelText('Processor to add'), 'set')
    await user.click(screen.getByRole('button', { name: 'Add processor' }))
    await user.type(screen.getByLabelText('Field 3'), 'retries')
    await user.selectOptions(screen.getByLabelText('Value kind 3'), 'json')
    await user.type(screen.getByLabelText('Value 3'), '3')
    await user.click(screen.getByRole('button', { name: 'Move processor 3 up' }))

    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(bodies(fetchMock, '/api/pipelines')).toEqual([
      {
        processors: [
          { type: 'extract', ignoreFailure: false, condition: "@Service = 'web'", field: '@Message', pattern: '^%{int:status}' },
          { type: 'set', ignoreFailure: false, field: 'retries', value: 3 },
          { type: 'level', ignoreFailure: true, field: 'severity', mapping: { notice: 'Information' } },
        ],
      },
    ])
  })

  it('edits the enrichment processors, choosing a lookup table and its key column from those uploaded', async () => {
    const user = userEvent.setup()
    const teams = { name: 'teams', columns: ['service', 'team', 'owner'], rows: 2, bytes: 40, createdAt: '2026-12-07T00:00:00Z', updatedAt: '2026-12-07T00:00:00Z', usedBy: [] }
    const fetchMock = stub([{ type: 'lookup', field: 'svc', table: 'gone', keyColumn: 'id', columns: [], prefix: '', ignoreCase: false }], {
      'GET /api/lookup-tables': () => Response.json([teams]),
    })

    renderApp('/settings/pipelines')

    // A saved table that isn't there any more stays chosen (the server warns about it), its column typed.
    await waitFor(() => expect(screen.getByLabelText('Lookup table 1')).toHaveDisplayValue('gone'))
    expect(screen.getByLabelText('Key column 1')).toHaveValue('id')
    await user.click(screen.getByRole('button', { name: 'Remove processor 1' }))

    await user.selectOptions(screen.getByLabelText('Processor to add'), 'geoip')
    await user.click(screen.getByRole('button', { name: 'Add processor' }))
    expect(screen.getByLabelText('Field 1')).toHaveValue('')
    expect(screen.getByLabelText('Into attribute 1')).toHaveAccessibleDescription(/the field’s name \+ _geo/)
    await user.type(screen.getByLabelText('Field 1'), 'client')

    await user.selectOptions(screen.getByLabelText('Processor to add'), 'useragent')
    await user.click(screen.getByRole('button', { name: 'Add processor' }))
    await user.type(screen.getByLabelText('Field 2'), 'ua')
    await user.type(screen.getByLabelText('Into attribute 2'), 'browser')

    await user.selectOptions(screen.getByLabelText('Processor to add'), 'lookup')
    await user.click(screen.getByRole('button', { name: 'Add processor' }))
    await user.type(screen.getByLabelText('Field 3'), 'svc')
    await user.selectOptions(screen.getByLabelText('Lookup table 3'), 'teams')
    await user.selectOptions(screen.getByLabelText('Key column 3'), 'service')
    expect(within(screen.getByLabelText('Key column 3')).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Choose a column',
      'service',
      'team',
      'owner',
    ])
    await user.type(screen.getByLabelText('Columns to copy 3'), 'team')
    await user.type(screen.getByLabelText('Attribute prefix 3'), 'team_')
    await user.click(screen.getByLabelText(/Ignore case 3/))

    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(bodies(fetchMock, '/api/pipelines')).toEqual([
      {
        processors: [
          { type: 'geoip', ignoreFailure: false, field: 'client' },
          { type: 'useragent', ignoreFailure: false, field: 'ua', target: 'browser' },
          { type: 'lookup', ignoreFailure: false, field: 'svc', table: 'teams', keyColumn: 'service', columns: ['team'], prefix: 'team_', ignoreCase: true },
        ],
      },
    ])
  })

  it('shows local errors, and the server’s errors by processor and setting, moving with their row', async () => {
    const user = userEvent.setup()
    const fetchMock = stub([{ type: 'kv' }, { type: 'extract', field: '@Message', pattern: '(?<=x)' }], {
      'PUT /api/pipelines': () =>
        Response.json({ errors: { 'processors[1].pattern': ['Lookarounds aren’t supported.'] } }, { status: 400 }),
    })

    renderApp('/settings/pipelines')

    await screen.findByLabelText('Pattern 2')
    await user.selectOptions(screen.getByLabelText('Processor to add'), 'set')
    await user.click(screen.getByRole('button', { name: 'Add processor' }))
    await user.selectOptions(screen.getByLabelText('Value kind 3'), 'json')
    await user.type(screen.getByLabelText('Value 3'), 'not json')
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(screen.getByText(/Enter a JSON value/)).toBeInTheDocument()
    expect(bodies(fetchMock, '/api/pipelines')).toEqual([])

    await user.click(screen.getByRole('button', { name: 'Remove processor 3' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('Lookarounds aren’t supported.')).toBeInTheDocument()
    expect(screen.getByLabelText('Pattern 2')).toHaveAttribute('aria-invalid', 'true')
    expect(screen.getByLabelText('Pattern 2')).toHaveAccessibleDescription(/Lookarounds aren’t supported./)

    // The row with the error moves up: its error goes with it, and clears when it is edited.
    await user.click(screen.getByRole('button', { name: 'Remove processor 1' }))
    expect(screen.getByLabelText('Pattern 1')).toHaveAttribute('aria-invalid', 'true')
    await user.type(screen.getByLabelText('Pattern 1'), 'y')
    await waitFor(() => expect(screen.queryByText('Lookarounds aren’t supported.')).not.toBeInTheDocument())
  })

  it('runs the draft on a sample line and shows each step', async () => {
    const user = userEvent.setup()
    const result: PipelineTestResult = {
      input: event('user=ada'),
      output: event('user=ada', { user: 'ada' }),
      steps: [
        { pipeline: 'global', index: 0, type: 'kv', outcome: 'applied', error: null, changes: [{ field: 'user', before: null, after: 'ada' }] },
        { pipeline: 'global', index: 1, type: 'json', outcome: 'failed', error: 'there is no JSON object', changes: [] },
      ],
      warnings: { 'processors[1].field': ['A warning about the second processor.'] },
    }
    const fetchMock = stub([{ type: 'kv' }, { type: 'json', field: '@Message' }], { 'POST /api/pipelines/test': () => Response.json(result) })

    renderApp('/settings/pipelines')

    await screen.findByLabelText('Type 2')
    await user.click(screen.getByRole('button', { name: 'Run test' }))
    expect(screen.getByText('Enter a line to test.')).toBeInTheDocument()

    await user.type(screen.getByLabelText('Sample'), 'user=ada')
    await user.click(screen.getByRole('button', { name: 'Run test' }))

    const region = await screen.findByRole('region', { name: 'Test result' })
    expect(within(region).getByText('Global 1. Key/value')).toBeInTheDocument()
    expect(within(region).getByText('Applied')).toBeInTheDocument()
    expect(within(region).getByText('Failed')).toBeInTheDocument()
    expect(within(region).getByText('there is no JSON object')).toBeInTheDocument()
    expect(within(region).getByText('user')).toBeInTheDocument()
    expect(within(region).getByRole('list', { name: 'Warnings' })).toHaveTextContent('Processor 2: A warning about the second processor.')
    expect(bodies(fetchMock, '/api/pipelines/test', 'POST')).toEqual([
      {
        processors: [
          { type: 'kv', ignoreFailure: false, field: '@Message', pairSeparator: '', valueSeparator: '=', prefix: '' },
          { type: 'json', ignoreFailure: false, field: '@Message' },
        ],
        scope: 'global',
        line: 'user=ada',
      },
    ])
    expect(bodies(fetchMock, '/api/pipelines')).toEqual([])
  })

  it('tests an event after the global pipeline when editing a key’s, and marks the server’s errors', async () => {
    const user = userEvent.setup()
    const fetchMock = stub([], {
      'POST /api/pipelines/test': () => Response.json({ errors: { 'processors[0].prefix': ['The prefix can’t start with @.'] } }, { status: 400 }),
    })

    renderApp('/settings/pipelines')

    await screen.findByRole('option', { name: 'API key: Web servers' })
    await user.selectOptions(screen.getByLabelText('Pipeline for'), 'API key: Web servers')
    expect(await screen.findByLabelText('Key prefix 1')).toHaveValue('q.')
    expect(screen.getByLabelText('Pair separator 1')).toHaveValue('&')

    await user.click(screen.getByLabelText('An event (JSON or CLEF)'))
    await user.type(screen.getByLabelText('Sample'), '{{"message":"a=1"}')
    await user.click(screen.getByRole('button', { name: 'Run test' }))

    expect(await screen.findByText('The prefix can’t start with @.')).toBeInTheDocument()
    expect(screen.getByText(/Fix the processors marked above/)).toBeInTheDocument()
    expect(bodies(fetchMock, '/api/pipelines/test', 'POST')).toEqual([
      {
        processors: [{ type: 'kv', ignoreFailure: true, field: '@Message', pairSeparator: '&', valueSeparator: '=', prefix: 'q.' }],
        scope: 'key',
        keyId: 7,
        event: { message: 'a=1' },
      },
    ])
  })

  it('a test that fails after the page is gone reaches neither the test pane nor the editor (#311)', async () => {
    const user = userEvent.setup()
    let fail!: (error: Error) => void
    const testing = new Promise<Response>((_, reject) => (fail = reject))
    const fetchMock = stub([{ type: 'kv' }], { 'POST /api/pipelines/test': () => testing })

    const { unmount } = renderApp('/settings/pipelines')
    await screen.findByLabelText('Type 1')
    await user.type(screen.getByLabelText('Sample'), 'user=ada')
    await user.click(screen.getByRole('button', { name: 'Run test' }))
    await waitFor(() => expect(bodies(fetchMock, '/api/pipelines/test', 'POST')).toHaveLength(1))
    unmount()

    expect(await settleWithoutWindow(() => fail(new TypeError('Failed to fetch')))).toEqual([])
  })

  it('edits one API key’s pipeline', async () => {
    const user = userEvent.setup()
    const fetchMock = stub([])

    renderApp('/settings/pipelines')

    expect(await screen.findByText('No processors: events are stored as sent.')).toBeInTheDocument()
    await screen.findByRole('option', { name: 'API key: Web servers' })
    await user.selectOptions(screen.getByLabelText('Pipeline for'), 'API key: Web servers')
    await screen.findByLabelText('Key prefix 1')
    setEditorText("@Service = 'web'", 'Condition 1')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Saved.')
    expect(bodies(fetchMock, '/api/apikeys/7/pipeline')).toEqual([
      {
        processors: [
          { type: 'kv', ignoreFailure: true, condition: "@Service = 'web'", field: '@Message', pairSeparator: '&', valueSeparator: '=', prefix: 'q.' },
        ],
      },
    ])
    expect(bodies(fetchMock, '/api/pipelines')).toEqual([])
  })

  it('keeps a processor this server can’t read, and shows the warnings a save returns', async () => {
    const user = userEvent.setup()
    // Its stored text goes back as it came: an integer past 2^53 and a repeated name intact.
    const raw = '{"type":"future","x":12345678901234567890,"x":1}'
    const fetchMock = stub([{ type: 'future' as PipelineProcessor['type'], raw }, { type: 'rename', field: 'password', to: 'pw' }], {
      'PUT /api/pipelines': (body) =>
        Response.json({
          ...(body as object),
          warnings: {
            'processors[0].type': ['This server doesn’t know the processor type future.'],
            'processors[1].to': ['Redaction masks password, but no rule matches pw.'],
          },
        }),
    })

    renderApp('/settings/pipelines')

    expect(await screen.findByText(/This server can’t read this processor/)).toBeInTheDocument()
    expect(screen.queryByLabelText('Type 1')).not.toBeInTheDocument()
    expect(screen.getByText(/"type": "future"/)).toBeInTheDocument()
    expect(screen.getByLabelText('Type 2')).toHaveValue('rename')
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('status', { name: 'Warnings 2' })).toHaveTextContent('no rule matches pw')
    expect(screen.getByRole('status', { name: 'Warnings 1' })).toHaveTextContent('doesn’t know the processor type future')
    expect(bodies(fetchMock, '/api/pipelines')).toEqual([
      { processors: [{ type: 'future', raw }, { type: 'rename', ignoreFailure: false, field: 'password', to: 'pw' }] },
    ])

    // Warnings are for what was saved: an edit clears them.
    await user.type(screen.getByLabelText('To 2'), 'd')
    expect(screen.queryByRole('status', { name: 'Warnings 2' })).not.toBeInTheDocument()
  })

  it('is hidden from non-Admins', async () => {
    const fetchMock = stub([], {}, () => signedInAs('Editor'))

    renderApp('/settings/pipelines')

    expect(await screen.findByText(/Only Admins can use this page/)).toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Pipelines' })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.map(([input]) => String(input))).not.toContain('/api/pipelines')
  })
})
