import { afterEach, describe, expect, it, vi } from 'vitest'
import { JsonHubProtocol, NullLogger, type IHubProtocol, type StreamItemMessage } from '@microsoft/signalr'
import { isRawJson } from '@/lib/json'
import { createTailConnection, exactJsonHubProtocol, type LiveBatch } from '@/lib/live-tail'

// The real library, except that the builder remembers the protocol it is given and builds nothing (there is no page
// URL to resolve `/hubs/tail` against here).
const built = vi.hoisted(() => ({ protocol: undefined as IHubProtocol | undefined }))
vi.mock('@microsoft/signalr', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@microsoft/signalr')>()
  return {
    ...actual,
    HubConnectionBuilder: class extends actual.HubConnectionBuilder {
      override withHubProtocol(protocol: IHubProtocol) {
        built.protocol = protocol
        return super.withHubProtocol(protocol)
      }
      override build() {
        return {} as ReturnType<InstanceType<typeof actual.HubConnectionBuilder>['build']>
      }
    },
  }
})

const framed = (records: string[]) => records.map((r) => r + '\x1e').join('')
const protocol = exactJsonHubProtocol(JsonHubProtocol)
const parse = (...records: string[]) => protocol.parseMessages(framed(records), NullLogger.instance)
const plain = (...records: string[]) => new JsonHubProtocol().parseMessages(framed(records), NullLogger.instance)
const batch = (message: unknown) => (message as StreamItemMessage).item as LiveBatch

const bigAttributes =
  '{"type":2,"invocationId":"1","item":{"events":[{"attributes":{"n":9007199254740993,"m":-9223372036854775808,"x":1.5,"s":"9007199254740993"}}],"dropped":12345678901234567}}'

afterEach(() => vi.restoreAllMocks())

describe('exactJsonHubProtocol', () => {
  it('keeps every digit of integers beyond 2^53 in streamed event attributes', () => {
    const { attributes } = batch(parse(bigAttributes)[0]).events[0]

    expect(isRawJson(attributes.n) && attributes.n.rawJSON).toBe('9007199254740993')
    expect(isRawJson(attributes.m) && attributes.m.rawJSON).toBe('-9223372036854775808')
    expect(attributes.x).toBe(1.5)
    expect(attributes.s).toBe('9007199254740993')
  })

  it('leaves everything outside event attributes as the JSON protocol reads it', () => {
    const [message] = parse(bigAttributes)
    const [base] = plain(bigAttributes)

    expect(typeof batch(message).dropped).toBe('number')
    expect({ ...message, item: { ...batch(message), events: [] } }).toEqual({ ...base, item: { ...batch(base), events: [] } })
  })

  it('reads a message once when it has no long integer value', () => {
    const records = [
      '{"type":2,"invocationId":"1","item":{"events":[{"attributes":{"x":0.30000000000000004,"id":"1234567890123456789"}}],"dropped":0}}',
    ]
    const expected = plain(...records)
    const reads = vi.spyOn(JSON, 'parse')

    expect(parse(...records)).toEqual(expected)
    expect(reads).toHaveBeenCalledTimes(1)
  })

  it('returns the same messages as the JSON protocol', () => {
    const records = [
      '{"type":2,"invocationId":"1","item":{"events":[{"attributes":{"n":9007199254740993}}],"dropped":0}}',
      '{"type":6}',
      '{"type":99,"x":1}',
      '{"type":3,"invocationId":"1","error":"boom"}',
    ]

    expect(parse(...records).map((m) => m.type)).toEqual(plain(...records).map((m) => m.type))
    expect(parse(...records).map((m) => m.type)).toEqual([2, 6, 3])
    expect(parse('{"type":6}')).toEqual([{ type: 6 }])
    expect(parse()).toEqual([])
  })

  it('gives each stream item its own exact values around a message type the JSON protocol skips', () => {
    const item = (n: string) => `{"type":2,"invocationId":"1","item":{"events":[{"attributes":{"n":${n}}}],"dropped":0}}`
    const messages = parse('{"type":99}', item('9007199254740993'), '{"type":99}', '{"type":6}', item('-9007199254740995'))

    expect(messages.map((m) => m.type)).toEqual([2, 6, 2])
    expect([messages[0], messages[2]].map((m) => JSON.stringify(batch(m).events[0].attributes.n))).toEqual([
      '9007199254740993',
      '-9007199254740995',
    ])
  })

  it('still rejects a malformed message', () => {
    expect(() => parse('{"type":2,"item":9007199254740993}')).toThrow('Invalid payload for StreamItem message.')
    expect(() => protocol.parseMessages('{"type":6}', NullLogger.instance)).toThrow('Message is incomplete.')
  })
})

describe('createTailConnection', () => {
  it('reads messages with the exact protocol', async () => {
    await createTailConnection()

    const [message] = built.protocol!.parseMessages(framed([bigAttributes]), NullLogger.instance)
    const { attributes } = batch(message).events[0]
    expect(isRawJson(attributes.n) && attributes.n.rawJSON).toBe('9007199254740993')
  })
})
