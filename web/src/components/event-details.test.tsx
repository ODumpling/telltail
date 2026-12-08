import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { ComputedValue, LogEvent } from '@/lib/api'
import { editorText } from '@/test/editor'
import { detachRenderedRouters } from '@/test/rendered-routers'
import { settleWithoutWindow } from '@/test/without-window'

const id = '0193a5c2-7d1e-7c3a-8f00-123456789abc'

const stored: LogEvent = {
  id,
  timestamp: '2026-12-03T10:00:00Z',
  ingestedAt: '2026-12-03T10:00:00Z',
  level: 'Error',
  messageTemplate: 'Checkout failed for {Name}',
  message: 'Checkout failed for O’Brien',
  templateHash: 3735928559,
  exception: 'System.InvalidOperationException: boom\n   at Checkout.Pay()\n   at Checkout.Run()',
  service: 'checkout',
  environment: null,
  traceId: '4bf92f3577b34da6a3ce929d0e0e4736',
  spanId: '00f067aa0ba902b7',
  attributes: {
    Elapsed: 501.5,
    Name: "O'Brien",
    Missing: null,
    Customer: { Tier: 'gold', Address: { City: 'Zürich' } },
    Tags: ['a', { Sku: 'X1' }],
    Empty: {},
    'http.method': 'GET',
  },
  resource: { 'host.name': 'web-1' },
  apiKeyId: null,
}

/**
 * `/api/events/{id}` answers with `detail`, its `/computed` with `computed`; `/api/events` with `stored`. Returns the
 * fetch mock.
 */
function stubApi(detail: () => Response = () => Response.json(stored), computed: ComputedValue[] = []) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url.endsWith('/computed')) return Response.json(computed)
    if (url.startsWith('/api/events/')) return detail()
    if (url.startsWith('/api/events')) return Response.json({ events: [stored] })
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const panel = () => screen.findByRole('complementary', { name: 'Event details' })

describe('Event details', () => {
  it('opens from the list, loads the event by id and puts it in the URL', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/events')

    await user.click(await screen.findByRole('button', { name: /Checkout failed/ }))

    const details = within(await panel())
    expect(details.getByText('checkout')).toBeInTheDocument()
    expect(router.state.location.search).toMatchObject({ event: id })
    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith(`/api/events/${id}`, expect.anything()))
    expect(screen.getByRole('button', { name: /^Checkout failed/ })).toHaveAttribute('aria-expanded', 'true')
  })

  it('keeps the exception’s line breaks and indentation', async () => {
    stubApi()
    renderApp(`/events?event=${id}`)

    const exception = await within(await panel()).findByText(/InvalidOperationException/, {
      normalizer: (text) => text,
    })
    expect(exception.tagName).toBe('PRE')
    expect(exception.textContent).toBe(stored.exception)
    expect(exception).toHaveClass('whitespace-pre')
  })

  it('renders nested objects and arrays as an expandable tree', async () => {
    stubApi()
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)
    const details = within(await panel())

    const customer = (await details.findByText('Customer')).closest('details')!
    expect(customer).toHaveAttribute('open')
    expect(within(customer).getByText('{2}')).toBeInTheDocument()
    expect(within(customer).getByText('Zürich')).toBeInTheDocument()
    const tags = details.getByText('Tags').closest('details')!
    expect(within(tags).getByText('[0]')).toBeInTheDocument()
    expect(within(tags).getByText('Sku')).toBeInTheDocument()
    expect(details.getByText('{}')).toBeInTheDocument()
    expect(details.getByText('null')).toBeInTheDocument()
    expect(details.getByText('web-1')).toBeInTheDocument()

    await user.click(within(customer).getByText('Customer'))
    expect(customer).not.toHaveAttribute('open')
  })

  it('offers include/exclude only where TQL can name the property', async () => {
    stubApi()
    renderApp(`/events?event=${id}`)
    const details = within(await panel())
    await details.findByText('Customer')

    for (const clause of [
      "@Level = 'Error'",
      "@Service = 'checkout'",
      '@EventType = 3735928559',
      "@MessageTemplate = 'Checkout failed for {Name}'",
      'Elapsed = 501.5',
      "Name = 'O''Brien'",
      'Missing = null',
      "Customer.Address.City = 'Zürich'",
      "`http.method` = 'GET'",
      "@Resource.host.name = 'web-1'",
    ])
      expect(details.getByRole('button', { name: `Include ${clause}` })).toBeInTheDocument()
    expect(details.getByRole('button', { name: "Exclude Customer.Tier != 'gold'" })).toBeInTheDocument()

    const actions = details.getAllByRole('button', { name: /^(Include|Exclude) / }).map((b) => b.getAttribute('aria-label'))
    // Arrays and their items can't be filtered on; null built-ins aren't shown.
    expect(actions.filter((a) => /Sku|Tags|@Environment/.test(a!))).toEqual([])
  })

  it('adds include and exclude clauses to the filter and reruns the search', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp(`/events?filter=${encodeURIComponent("@Level = 'Error' or 'boom'")}&event=${id}`)
    const details = within(await panel())

    await user.click(await details.findByRole('button', { name: "Include Customer.Tier = 'gold'" }))

    const included = "(@Level = 'Error' or 'boom') and Customer.Tier = 'gold'"
    await waitFor(() => expect(editorText()).toBe(included))
    expect(router.state.location.search).toMatchObject({ filter: included, event: id })
    await waitFor(() =>
      expect(fetchMock).toHaveBeenCalledWith(
        `/api/events?${new URLSearchParams({ limit: '500', filter: included })}`,
        expect.anything(),
      ),
    )

    await user.click(within(await panel()).getByRole('button', { name: 'Exclude Elapsed != 501.5' }))

    const excluded = `${included} and Elapsed != 501.5`
    await waitFor(() => expect(editorText()).toBe(excluded))
    await waitFor(() =>
      expect(fetchMock).toHaveBeenCalledWith(
        `/api/events?${new URLSearchParams({ limit: '500', filter: excluded })}`,
        expect.anything(),
      ),
    )
    // Only queries run from the query box go into the query history.
    expect(fetchMock).not.toHaveBeenCalledWith('/api/query-history', expect.objectContaining({ method: 'POST' }))
  })

  it('shows computed field values, and filters on them', async () => {
    stubApi(undefined, [
      { name: 'user', value: 'alice', error: null },
      { name: 'kb', value: null, error: null },
      { name: 'broken', value: null, error: 'Unknown function nope.' },
    ])
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)
    const details = within(await panel())

    const section = within((await details.findByRole('heading', { name: 'Computed' })).parentElement!)
    const items = section.getAllByRole('listitem')
    expect(items.map((item) => item.firstChild?.textContent)).toEqual(['$user', '$kb', '$broken'])
    expect(items[0]).toHaveTextContent('alice')
    expect(items[1]).toHaveTextContent('no value')
    expect(items[2]).toHaveTextContent('Unknown function nope.')
    expect(within(items[2]).queryByRole('button')).not.toBeInTheDocument()

    await user.click(section.getByRole('button', { name: "Include $user = 'alice'" }))
    await waitFor(() => expect(editorText()).toBe("$user = 'alice'"))
    await user.click(within(await panel()).getByRole('button', { name: 'Exclude $kb != null' }))
    await waitFor(() => expect(editorText()).toBe("$user = 'alice' and $kb != null"))
  })

  it('leaves out the computed section when there are no computed fields', async () => {
    stubApi()
    renderApp(`/events?event=${id}`)
    const details = within(await panel())

    expect(await details.findByRole('heading', { name: 'Properties' })).toBeInTheDocument()
    expect(details.queryByRole('heading', { name: 'Computed' })).not.toBeInTheDocument()
  })

  it('copies the event as JSON', async () => {
    stubApi()
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)

    await user.click(await within(await panel()).findByRole('button', { name: 'Copy JSON' }))

    expect(JSON.parse(await navigator.clipboard.readText())).toEqual(stored)
    expect(await screen.findByRole('button', { name: 'Copied' })).toBeInTheDocument()
  })

  it('a copy that settles after the panel unmounts doesn’t reach it (#306)', async () => {
    stubApi()
    const user = userEvent.setup()
    let copied!: () => void
    vi.spyOn(navigator.clipboard, 'writeText').mockReturnValue(new Promise<void>((resolve) => (copied = resolve)))
    const { unmount } = renderApp(`/events?event=${id}`)

    await user.click(await within(await panel()).findByRole('button', { name: 'Copy JSON' }))
    expect(navigator.clipboard.writeText).toHaveBeenCalled()
    unmount()
    detachRenderedRouters()

    expect(await settleWithoutWindow(copied)).toEqual([])
  })

  it('copies the server’s JSON as is, so large integers keep every digit', async () => {
    const json = JSON.stringify(stored).replace('"Elapsed":501.5', '"Elapsed":12345678901234567890')
    stubApi(() => new Response(json, { headers: { 'Content-Type': 'application/json' } }))
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)

    await user.click(await within(await panel()).findByRole('button', { name: 'Copy JSON' }))

    expect(await navigator.clipboard.readText()).toBe(json)
  })

  it('shows integers beyond 2^53 with every digit and filters on them exactly', async () => {
    const json = JSON.stringify(stored).replace('"Elapsed":501.5', '"Elapsed":9007199254740993')
    stubApi(() => new Response(json, { headers: { 'Content-Type': 'application/json' } }))
    const user = userEvent.setup()
    renderApp(`/events?event=${id}`)
    const details = within(await panel())

    expect(await details.findByText('9007199254740993')).toBeInTheDocument()
    await user.click(details.getByRole('button', { name: 'Include Elapsed = 9007199254740993' }))

    await waitFor(() => expect(editorText()).toBe('Elapsed = 9007199254740993'))
  })

  it('shows the JSON to copy by hand when the clipboard is unavailable', async () => {
    stubApi()
    const user = userEvent.setup()
    vi.stubGlobal('navigator', { ...navigator, clipboard: undefined })
    renderApp(`/events?event=${id}`)

    await user.click(await within(await panel()).findByRole('button', { name: 'Copy JSON' }))

    expect(await screen.findByText(/Couldn’t copy/)).toBeInTheDocument()
    expect(JSON.parse((screen.getByRole('textbox', { name: 'Event JSON' }) as HTMLTextAreaElement).value)).toEqual(stored)
  })

  it('links to the trace waterfall', async () => {
    stubApi()
    renderApp(`/events?event=${id}`)

    const link = await within(await panel()).findByRole('link', { name: 'View trace' })
    expect(link).toHaveAttribute('href', `/traces/${stored.traceId}`)
  })

  it('closes with the close button or Escape', async () => {
    stubApi()
    const user = userEvent.setup()
    const { router } = renderApp(`/events?event=${id}`)

    await user.click(await within(await panel()).findByRole('button', { name: 'Close event details' }))
    await waitFor(() => expect(screen.queryByRole('complementary', { name: 'Event details' })).not.toBeInTheDocument())
    expect(router.state.location.search).not.toHaveProperty('event')

    await user.click(await screen.findByRole('button', { name: /Checkout failed/ }))
    await panel()
    await user.keyboard('{Escape}')
    await waitFor(() => expect(screen.queryByRole('complementary', { name: 'Event details' })).not.toBeInTheDocument())
  })

  it('says when the event is not stored', async () => {
    stubApi(() => new Response(null, { status: 404 }))
    renderApp(`/events?event=${crypto.randomUUID()}`)

    expect(await within(await panel()).findByText(/isn’t stored/)).toBeInTheDocument()
  })
})
