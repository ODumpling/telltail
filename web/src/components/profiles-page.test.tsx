import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { renderApp, signedIn } from '@/test/render-app'
import type { FlameGraph, ProfileSeries, ProfileTypeInfo } from '@/lib/api'

type Options = { hooks: { setSelect: ((u: unknown) => void)[] } }

// uPlot draws on a canvas jsdom doesn't have; record what the chart is given instead.
const plots = vi.hoisted(() => [] as { options: Options; data: number[][] }[])
vi.mock('uplot', () => ({
  default: Object.assign(
    class {
      constructor(options: Options, data: number[][]) {
        plots.push({ options, data })
      }
      setSize() {}
      destroy() {}
    },
    { paths: { bars: () => () => null } },
  ),
}))

afterEach(() => {
  plots.length = 0
})

const type = (service: string, t: string, unit: string, profiles: number): ProfileTypeInfo => ({
  service,
  type: t,
  unit,
  profiles,
  total: 100,
  lastSeen: '2026-12-03T12:00:00Z',
})

const types = [type('billing', 'cpu', 'nanoseconds', 2), type('checkout', 'alloc_space', 'bytes', 9), type('checkout', 'cpu', 'nanoseconds', 3)]

// 100 ms of CPU: main → parse 60 ms (json.decode 40 ms), render 30 ms; gc 10 ms at the root.
const graph: FlameGraph = {
  names: ['total', 'main', 'parse', 'json.decode', 'render', 'gc'],
  nodes: [
    { name: 0, parent: -1, total: 100_000_000, self: 0 },
    { name: 5, parent: 0, total: 10_000_000, self: 10_000_000 },
    { name: 1, parent: 0, total: 90_000_000, self: 0 },
    { name: 2, parent: 2, total: 60_000_000, self: 20_000_000 },
    { name: 3, parent: 3, total: 40_000_000, self: 40_000_000 },
    { name: 4, parent: 2, total: 30_000_000, self: 30_000_000 },
  ],
  total: 100_000_000,
  truncated: false,
  functions: [
    { name: 3, self: 40_000_000, total: 40_000_000 },
    { name: 4, self: 30_000_000, total: 30_000_000 },
    { name: 2, self: 20_000_000, total: 60_000_000 },
    { name: 5, self: 10_000_000, total: 10_000_000 },
    { name: 1, self: 0, total: 90_000_000 },
  ],
}

const empty: FlameGraph = { names: ['total'], nodes: [{ name: 0, parent: -1, total: 0, self: 0 }], total: 0, truncated: false, functions: [] }

const series: ProfileSeries = {
  step: 60,
  points: [
    { time: '2026-12-03T11:58:00Z', value: 40_000_000 },
    { time: '2026-12-03T11:59:00Z', value: 60_000_000 },
  ],
}

function stubApi({ list = types, linked = graph, flame = graph }: { list?: ProfileTypeInfo[]; linked?: FlameGraph; flame?: FlameGraph } = {}) {
  const fetchMock = vi.fn<typeof fetch>(async (input) => {
    const url = String(input)
    if (url === '/api/auth/state') return signedIn()
    if (url === '/api/version') return Response.json({ name: 'TellTail', version: '1', commit: null })
    if (url.startsWith('/api/profiles/types?')) return Response.json({ types: list, truncated: false })
    if (url.startsWith('/api/profiles/flamegraph?')) return Response.json(new URL(url, 'http://localhost').searchParams.has('spanId') ? linked : flame)
    if (url.startsWith('/api/profiles/series?')) return Response.json(series)
    return new Response(null, { status: 404 })
  })
  vi.stubGlobal('fetch', fetchMock)
  return fetchMock
}

const requests = (fetchMock: ReturnType<typeof stubApi>, path: string) =>
  fetchMock.mock.calls.map(([input]) => new URL(String(input), 'http://localhost')).filter((url) => url.pathname === path)

const frame = (name: string) => screen.getByRole('button', { name: new RegExp(`^${name.replace('.', '\\.')}:`) })

describe('Profiles page', () => {
  it('opens on the CPU profiles of every service, with a flame graph, the top functions and a series', async () => {
    const fetchMock = stubApi()

    renderApp('/profiles')

    const tree = await screen.findByRole('group', { name: 'Call tree' })
    expect(within(tree).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'total: 100 ms total (100.0%), 0 ns self',
      'gc: 10.0 ms total (10.0%), 10.0 ms self',
      'main: 90.0 ms total (90.0%), 0 ns self',
      'parse: 60.0 ms total (60.0%), 20.0 ms self',
      'json.decode: 40.0 ms total (40.0%), 40.0 ms self',
      'render: 30.0 ms total (30.0%), 30.0 ms self',
    ])
    expect(screen.getByRole('combobox', { name: 'Service' })).toHaveValue('')
    expect(within(screen.getByRole('combobox', { name: 'Service' })).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'All services',
      'billing',
      'checkout',
    ])
    expect(screen.getByRole('combobox', { name: 'Profile type' })).toHaveValue('cpu:nanoseconds')
    const [request] = requests(fetchMock, '/api/profiles/flamegraph')
    expect(request.searchParams.get('type')).toBe('cpu:nanoseconds')
    expect(request.searchParams.has('service')).toBe(false)
    expect(request.searchParams.get('from')).not.toBeNull()

    const functions = screen.getByRole('table', { name: 'Functions by self value' })
    expect(within(functions).getAllByRole('row').slice(1).map((r) => r.textContent)).toEqual([
      'json.decode40.0 ms 40.0%40.0 ms 40.0%',
      'render30.0 ms 30.0%30.0 ms 30.0%',
      'parse20.0 ms 20.0%60.0 ms 60.0%',
      'gc10.0 ms 10.0%10.0 ms 10.0%',
      'main0 ns 0.0%90.0 ms 90.0%',
    ])
    await waitFor(() => expect(plots).toHaveLength(1))
    expect(plots[0].data[1]).toEqual([40_000_000, 60_000_000])
  })

  it('zooms into a frame, highlights matching functions and shows a frame’s values on hover', async () => {
    stubApi()
    const user = userEvent.setup()
    renderApp('/profiles?service=checkout')

    await screen.findByRole('group', { name: 'Call tree' })
    await user.click(frame('parse'))
    expect(frame('parse')).toHaveAttribute('aria-current', 'true')
    // Its subtree and ancestors only.
    expect(within(screen.getByRole('group', { name: 'Call tree' })).getAllByRole('button').map((b) => b.getAttribute('aria-label')?.split(':')[0])).toEqual([
      'total',
      'main',
      'parse',
      'json.decode',
    ])
    await user.click(screen.getByRole('button', { name: 'Reset zoom' }))
    expect(screen.queryByRole('button', { name: 'Reset zoom' })).not.toBeInTheDocument()
    expect(frame('render')).toBeInTheDocument()

    await user.click(within(screen.getByRole('table', { name: 'Functions by self value' })).getByRole('button', { name: 'json.decode' }))
    expect(screen.getByRole('searchbox')).toHaveValue('json.decode')
    expect(screen.getByText(/Highlighted: 40.0 ms \(40.0%\)/)).toBeInTheDocument()

    await user.hover(frame('render'))
    const tooltip = await screen.findByRole('tooltip')
    expect(tooltip).toHaveTextContent('render')
    expect(tooltip).toHaveTextContent('Total 30.0 ms (30.0%)')
    expect(tooltip).toHaveTextContent('Self 30.0 ms (30.0%)')
  })

  it('moves between frames with the arrow keys and zooms with Enter or Space', async () => {
    stubApi()
    const user = userEvent.setup()
    renderApp('/profiles')

    const tree = await screen.findByRole('group', { name: 'Call tree' })
    // One frame at a time is in the tab order.
    expect(within(tree).getAllByRole('button').filter((b) => b.getAttribute('tabindex') === '0')).toEqual([frame('total')])
    act(() => frame('total').focus())

    await user.keyboard('{ArrowDown}')
    expect(frame('gc')).toHaveFocus()
    await user.keyboard('{ArrowRight}{ArrowDown}')
    expect(frame('parse')).toHaveFocus()
    await user.keyboard('{ArrowRight}')
    expect(frame('render')).toHaveFocus()
    expect(frame('render')).toHaveAttribute('tabindex', '0')
    expect(frame('parse')).toHaveAttribute('tabindex', '-1')
    await user.keyboard('{ArrowLeft}{Enter}')
    expect(frame('parse')).toHaveAttribute('aria-current', 'true')
    expect(frame('parse')).toHaveFocus()
    expect(screen.getByRole('button', { name: 'Reset zoom' })).toBeInTheDocument()

    await user.keyboard('{ArrowUp}{ArrowUp}[Space]')
    expect(frame('total')).toHaveAttribute('aria-current', 'true')
    expect(screen.queryByRole('button', { name: 'Reset zoom' })).not.toBeInTheDocument()

    // Enter on the frame already zoomed into changes nothing, so a later click doesn't pull focus back to a frame.
    await user.keyboard('{ArrowDown}{ArrowRight}{ArrowDown}{Enter}{Enter}')
    expect(frame('parse')).toHaveAttribute('aria-current', 'true')
    await user.click(screen.getByRole('button', { name: 'Reset zoom' }))
    expect(frame('total')).not.toHaveFocus()
  })

  it('highlights exactly the function picked in the table, and names containing what is typed', async () => {
    // main.parse (60 ms) calls main.parseX (40 ms).
    const names = ['total', 'main', 'main.parse', 'main.parseX', 'render', 'gc']
    stubApi({ flame: { ...graph, names, functions: [{ name: 2, self: 20_000_000, total: 60_000_000 }, { name: 3, self: 40_000_000, total: 40_000_000 }] } })
    const user = userEvent.setup()
    renderApp('/profiles')

    await screen.findByRole('group', { name: 'Call tree' })
    await user.click(within(screen.getByRole('table', { name: 'Functions by self value' })).getByRole('button', { name: 'main.parse' }))
    expect(screen.getByRole('searchbox')).toHaveValue('main.parse')
    // main.parse (60 ms) alone, not main.parseX inside it twice over.
    expect(screen.getByText(/Highlighted: 60.0 ms \(60.0%\)/)).toBeInTheDocument()
    expect(frame('main.parseX').querySelector('rect')).toHaveClass('fill-muted')

    await user.type(screen.getByRole('searchbox'), 'X')
    expect(screen.getByText(/Highlighted: 40.0 ms \(40.0%\)/)).toBeInTheDocument()
    await user.clear(screen.getByRole('searchbox'))
    await user.type(screen.getByRole('searchbox'), 'main.pars')
    expect(screen.getByText(/Highlighted: 60.0 ms \(60.0%\)/)).toBeInTheDocument()
    expect(frame('main.parseX').querySelector('rect')).not.toHaveClass('fill-muted')
  })

  it('says how much of a frame was left out when small calls are', async () => {
    // json.decode (40 ms under parse) left out.
    stubApi({ flame: { ...graph, nodes: graph.nodes.filter((_, i) => i !== 4), truncated: true } })
    const user = userEvent.setup()
    renderApp('/profiles')

    await screen.findByRole('group', { name: 'Call tree' })
    expect(screen.getByText(/Small call paths are left out: they show as unlabelled space under their callers/)).toBeInTheDocument()
    expect(frame('parse')).toHaveAttribute('aria-label', 'parse: 60.0 ms total (60.0%), 20.0 ms self, 40.0 ms in calls left out')
    await user.hover(frame('parse'))
    expect(await screen.findByRole('tooltip')).toHaveTextContent('Calls left out 40.0 ms (40.0%)')
    await user.hover(frame('render'))
    expect(screen.getByRole('tooltip')).not.toHaveTextContent('left out')
  })

  it('reads one service’s profiles, and picking a service resets the type', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp('/profiles?type=alloc_space%3Abytes')

    await screen.findByRole('group', { name: 'Call tree' })
    expect(requests(fetchMock, '/api/profiles/flamegraph').at(-1)?.searchParams.get('type')).toBe('alloc_space:bytes')
    await user.selectOptions(screen.getByRole('combobox', { name: 'Service' }), 'billing')

    await waitFor(() => expect(router.state.location.search).toMatchObject({ service: 'billing', range: '1h' }))
    expect(router.state.location.search.type).toBeUndefined()
    await waitFor(() => expect(requests(fetchMock, '/api/profiles/flamegraph').at(-1)?.searchParams.get('service')).toBe('billing'))
    expect(within(screen.getByRole('combobox', { name: 'Profile type' })).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'cpu (nanoseconds)',
    ])
  })

  it('narrows the range to what is dragged across on the series', async () => {
    stubApi()
    const { router } = renderApp('/profiles?from=2026-12-03T11%3A00%3A00.000Z&to=2026-12-03T12%3A00%3A00.000Z')

    await waitFor(() => expect(plots).toHaveLength(1))
    const at = Date.parse('2026-12-03T11:58:00Z') / 1000
    const select = { left: 10, width: 50 }
    plots[0].options.hooks.setSelect[0]({ select, posToVal: (px: number) => (px === 10 ? at : at + 90), setSelect: () => {} })

    await waitFor(() => expect(router.state.location.search).toMatchObject({ from: '2026-12-03T11:58:00.000Z', to: '2026-12-03T11:59:30.000Z' }))
    expect(router.state.location.search.range).toBeUndefined()
  })

  it('from a span, shows the samples linked to it', async () => {
    const fetchMock = stubApi()
    const user = userEvent.setup()
    const { router } = renderApp(
      '/profiles?service=checkout&traceId=4bf92f3577b34da6a3ce929d0e0e4736&spanId=00f067aa0ba902b7&from=2026-12-03T12%3A00%3A00.000Z&to=2026-12-03T12%3A00%3A00.050Z',
    )

    expect(await screen.findByRole('status')).toHaveTextContent('Showing only samples linked to span 00f067aa0ba902b7.')
    const linked = requests(fetchMock, '/api/profiles/flamegraph')
    expect(linked.every((url) => url.searchParams.get('spanId') === '00f067aa0ba902b7')).toBe(true)
    // Its series would count profiles by their start, before the span: it isn't read or drawn.
    await screen.findByRole('group', { name: 'Call tree' })
    expect(screen.getByRole('status')).toHaveTextContent('The chart over time is hidden')
    expect(requests(fetchMock, '/api/profiles/series')).toEqual([])
    expect(plots).toHaveLength(0)
    // Types are looked up from a little earlier: a profile started before the span may cover it.
    expect(requests(fetchMock, '/api/profiles/types')[0].searchParams.get('from')).toBe('2026-12-03T11:55:00.000Z')

    await user.click(screen.getByRole('button', { name: 'Clear' }))
    await waitFor(() => expect(router.state.location.search.spanId).toBeUndefined())
    expect(router.state.location.search).toMatchObject({ service: 'checkout', from: '2026-12-03T12:00:00.000Z' })
    expect(router.state.location.search.traceId).toBeUndefined()
  })

  it('from a span without linked samples, shows its service’s profiles while it ran', async () => {
    const fetchMock = stubApi({ linked: empty })

    renderApp('/profiles?service=checkout&spanId=00f067aa0ba902b7&from=2026-12-03T12%3A00%3A00.000Z&to=2026-12-03T12%3A00%3A00.050Z')

    expect(await screen.findByRole('status')).toHaveTextContent('No samples are linked to span 00f067aa0ba902b7; showing checkout’s profiles while it ran.')
    await screen.findByRole('group', { name: 'Call tree' })
    const last = requests(fetchMock, '/api/profiles/flamegraph').at(-1)!
    expect(last.searchParams.has('spanId')).toBe(false)
    expect(last.searchParams.get('service')).toBe('checkout')
    expect(requests(fetchMock, '/api/profiles/series').every((url) => !url.searchParams.has('spanId'))).toBe(true)
  })

  it('says how to send profiles when there are none', async () => {
    stubApi({ list: [] })

    renderApp('/profiles')

    expect(await screen.findByText(/No profiles in this time range/)).toHaveTextContent('POST /ingest/pprof')
  })
})
