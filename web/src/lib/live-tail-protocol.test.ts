import { describe, expect, it } from 'vitest'
import { JsonHubProtocol, NullLogger, type StreamItemMessage } from '@microsoft/signalr'
import { isRawJson } from '@/lib/json'
import { exactJsonHubProtocol } from '@/lib/live-tail'

const protocol = exactJsonHubProtocol(JsonHubProtocol)
const parse = (...records: string[]) => protocol.parseMessages(records.map((r) => r + '\x1e').join(''), NullLogger.instance)

describe('exactJsonHubProtocol', () => {
  it('keeps every digit of integers beyond 2^53 in streamed events', () => {
    const [message] = parse(
      '{"type":2,"invocationId":"1","item":{"events":[{"attributes":{"n":9007199254740993,"m":-9223372036854775808,"x":1.5,"s":"9007199254740993"}}],"dropped":0}}',
    )
    const attributes = (message as StreamItemMessage).item.events[0].attributes

    expect(isRawJson(attributes.n) && attributes.n.rawJSON).toBe('9007199254740993')
    expect(isRawJson(attributes.m) && attributes.m.rawJSON).toBe('-9223372036854775808')
    expect(attributes.x).toBe(1.5)
    expect(attributes.s).toBe('9007199254740993')
  })

  it('returns the same messages as the JSON protocol', () => {
    const records = [
      '{"type":2,"invocationId":"1","item":{"events":[],"dropped":12345678901234567}}',
      '{"type":6}',
      '{"type":99,"x":1}',
      '{"type":3,"invocationId":"1","error":"boom"}',
    ]
    const plain = new JsonHubProtocol().parseMessages(records.map((r) => r + '\x1e').join(''), NullLogger.instance)

    expect(parse(...records).map((m) => m.type)).toEqual(plain.map((m) => m.type))
    expect(parse(...records).map((m) => m.type)).toEqual([2, 6, 3])
    expect(parse('{"type":6}')).toEqual([{ type: 6 }])
    expect(parse()).toEqual([])
  })

  it('still rejects a malformed message', () => {
    expect(() => parse('{"type":2,"item":9007199254740993}')).toThrow('Invalid payload for StreamItem message.')
    expect(() => protocol.parseMessages('{"type":6}', NullLogger.instance)).toThrow('Message is incomplete.')
  })
})
