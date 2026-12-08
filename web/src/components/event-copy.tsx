import { useEffect, useState } from 'react'
import { useRouter } from '@tanstack/react-router'
import { Check, Copy, Link2 } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { useMounted } from '@/lib/use-mounted'

type CopyState = { what: 'link' | 'json'; result: 'copied' | 'failed' } | null

/**
 * Copy link (the event's permalink, `/events/<id>`) and Copy JSON buttons, and what to show when the clipboard
 * refuses: the text to select and copy by hand.
 */
export function useEventCopy(id: string, json: string | undefined) {
  const router = useRouter()
  const [state, setState] = useState<CopyState>(null)
  const mounted = useMounted()

  useEffect(() => {
    if (state?.result !== 'copied') return
    const timer = setTimeout(() => setState(null), 2000)
    return () => clearTimeout(timer)
  }, [state])

  const link = new URL(router.buildLocation({ to: '/events/$eventId', params: { eventId: id } }).href, window.location.origin).href
  const copy = (what: 'link' | 'json', text: string) => {
    // The clipboard API is missing on plain-HTTP origins other than localhost.
    if (!navigator.clipboard) return setState({ what, result: 'failed' })
    navigator.clipboard.writeText(text).then(
      () => {
        if (mounted()) setState({ what, result: 'copied' })
      },
      () => {
        if (mounted()) setState({ what, result: 'failed' })
      },
    )
  }
  const copied = (what: 'link' | 'json') => state?.what === what && state.result === 'copied'

  const buttons = (
    <>
      <Button variant="outline" size="sm" onClick={() => copy('link', link)}>
        {copied('link') ? <Check aria-hidden /> : <Link2 aria-hidden />}
        {copied('link') ? 'Copied' : 'Copy link'}
      </Button>
      {json !== undefined && (
        <Button variant="outline" size="sm" onClick={() => copy('json', json)}>
          {copied('json') ? <Check aria-hidden /> : <Copy aria-hidden />}
          {copied('json') ? 'Copied' : 'Copy JSON'}
        </Button>
      )}
    </>
  )

  const fallback =
    state?.result !== 'failed' ? null : state.what === 'json' ? (
      json !== undefined && (
        <div className="mt-2">
          <p className="text-destructive">Couldn’t copy. Select the JSON and copy it manually.</p>
          <textarea
            readOnly
            aria-label="Event JSON"
            value={json}
            onFocus={(e) => e.currentTarget.select()}
            className="mt-1 h-32 w-full resize-y rounded-md border bg-muted/50 p-2 font-mono text-xs"
          />
        </div>
      )
    ) : (
      <div className="mt-2">
        <p className="text-destructive">Couldn’t copy. Select the link and copy it manually.</p>
        <input
          readOnly
          aria-label="Event link"
          value={link}
          onFocus={(e) => e.currentTarget.select()}
          className="mt-1 w-full rounded-md border bg-muted/50 p-2 font-mono text-xs"
        />
      </div>
    )

  return { buttons, fallback }
}
