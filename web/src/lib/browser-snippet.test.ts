import { describe, expect, it } from 'vitest'
import { browserSnippet } from '@/lib/browser-snippet'

describe('browserSnippet', () => {
  it('fills in the server and token, sending traces and logs over OTLP/HTTP', () => {
    const snippet = browserSnippet('https://telltail.example.com/', 'tt_abc')

    expect(snippet).toContain('const telltail = "https://telltail.example.com"')
    expect(snippet).toContain('Authorization: "Bearer tt_abc"')
    expect(snippet).toContain('url: `${telltail}/v1/traces`')
    expect(snippet).toContain('url: `${telltail}/v1/logs`')
    expect(snippet).toContain('ignoreUrls: [/\\/v1\\/(traces|logs)$/]')
  })

  it('uses a placeholder when the token is no longer known', () => {
    expect(browserSnippet('http://localhost:5341', null)).toContain('"Bearer tt_..."')
  })
})
