import { useId, useState, type FormEvent } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Pin, PinOff } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Label } from '@/components/ui/label'
import { Textarea } from '@/components/ui/textarea'
import { authStateQuery, errorsFrom, pinEvent, pinQuery, pinsQuery, unpinEvent, type Pin as PinInfo } from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { formatDateTime } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

/** Server limit on a pin's note. */
const maxNoteLength = 2000

/**
 * An event's pin: who pinned it, when and why, with Unpin for Editors; or, for Editors, Pin with an optional note.
 * Viewers see nothing for an unpinned event.
 */
export function PinControl({ eventId }: { eventId: string }) {
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  const { data: pin, isError } = useQuery(pinQuery(eventId))

  if (isError) return <p className="mt-3 text-sm text-muted-foreground">Couldn’t check whether this event is pinned.</p>
  if (pin === undefined) return null
  if (pin) return <PinnedNotice eventId={eventId} pin={pin} canEdit={canEdit} />
  return canEdit ? <PinForm eventId={eventId} /> : null
}

/** Refreshes this event's pin, the pin list and the event (which may be served from its pinned copy). */
function useRefreshPin(eventId: string) {
  const queryClient = useQueryClient()
  return async (pin?: PinInfo | null) => {
    const key = pinQuery(eventId).queryKey
    // Known after a pin or unpin (stop any lookup still in flight, so its older answer can't win); after a failure
    // (pinned or unpinned elsewhere meanwhile) ask the server.
    if (pin !== undefined) {
      await queryClient.cancelQueries({ queryKey: key, exact: true })
      queryClient.setQueryData(key, pin)
    } else void queryClient.invalidateQueries({ queryKey: key, exact: true })
    void queryClient.invalidateQueries({ queryKey: pinsQuery.queryKey, exact: true })
    // After an unpin the event may be gone: drop the shown copy rather than keep it on a failed refetch.
    if (pin === null) void queryClient.resetQueries({ queryKey: ['event', eventId] })
    else void queryClient.invalidateQueries({ queryKey: ['event', eventId] })
  }
}

/** `eventId` is the id the page loaded (its cache key), which `pin.eventId` should equal. */
function PinnedNotice({ eventId, pin, canEdit }: { eventId: string; pin: PinInfo; canEdit: boolean }) {
  const mounted = useMounted()
  const refresh = useRefreshPin(eventId)
  const [confirming, setConfirming] = useState(false)
  // Focus returns to Unpin after Cancel (the buttons swap, so focus would otherwise drop to the page).
  const [cancelled, setCancelled] = useState(false)
  const unpin = useMutation({
    mutationFn: () => unpinEvent(eventId),
    onSuccess: () => {
      if (mounted()) setConfirming(false)
      void refresh(null)
    },
    onError: () => void refresh(),
  })

  return (
    <section aria-label="Pinned" className="mt-3 rounded-md border bg-muted/40 p-3 text-sm">
      <div className="flex items-start justify-between gap-2">
        <p className="flex items-center gap-1.5">
          <Pin aria-hidden className="size-3.5 shrink-0" />
          <span>
            Pinned{pin.pinnedBy && <> by {pin.pinnedBy}</>}{' '}
            <time dateTime={pin.pinnedAt} className="text-muted-foreground">
              {formatDateTime(pin.pinnedAt)}
            </time>
          </span>
        </p>
        {canEdit && !confirming && (
          <Button variant="ghost" size="sm" autoFocus={cancelled} onClick={() => setConfirming(true)}>
            <PinOff aria-hidden />
            Unpin
          </Button>
        )}
      </div>
      {pin.note && <p className="mt-1.5 break-words whitespace-pre-wrap">{pin.note}</p>}
      {confirming && (
        <div className="mt-2 flex flex-col gap-2 border-t pt-2">
          <p>Unpin this event? Its pinned copy is deleted. If retention has removed the original, the event is gone for good.</p>
          <div className="flex gap-2">
            <Button variant="destructive" size="sm" autoFocus disabled={unpin.isPending} onClick={() => unpin.mutate()}>
              {unpin.isPending ? 'Unpinning…' : 'Unpin event'}
            </Button>
            <Button
              variant="ghost"
              size="sm"
              disabled={unpin.isPending}
              onClick={() => {
                setConfirming(false)
                setCancelled(true)
              }}
            >
              Cancel
            </Button>
          </div>
        </div>
      )}
      {unpin.isError && (
        <p role="alert" className="mt-2 text-destructive">
          {Object.values(errorsFrom(unpin.error, 'Couldn’t unpin this event. Try again.')).join(' ')}
        </p>
      )}
    </section>
  )
}

function PinForm({ eventId }: { eventId: string }) {
  const mounted = useMounted()
  const refresh = useRefreshPin(eventId)
  const [open, setOpen] = useState(false)
  const [cancelled, setCancelled] = useState(false)
  const [note, setNote] = useState('')
  const noteId = useId()
  const hintId = useId()
  const pin = useMutation({
    mutationFn: () => pinEvent(eventId, note),
    onSuccess: (created) => {
      if (mounted()) {
        setOpen(false)
        setNote('')
      }
      void refresh(created)
    },
    // Already pinned by someone else, say: show the current pin.
    onError: () => void refresh(),
  })
  const errors = pin.error ? errorsFrom(pin.error, 'Couldn’t pin this event. Try again.') : {}

  if (!open) {
    return (
      <div className="mt-3">
        <Button variant="outline" size="sm" autoFocus={cancelled} onClick={() => setOpen(true)}>
          <Pin aria-hidden />
          Pin
        </Button>
      </div>
    )
  }

  const submit = (e: FormEvent) => {
    e.preventDefault()
    pin.mutate()
  }

  return (
    <form aria-label="Pin event" onSubmit={submit} className="mt-3 flex flex-col gap-2 rounded-md border p-3 text-sm">
      <Label htmlFor={noteId}>Note (optional)</Label>
      <Textarea
        id={noteId}
        value={note}
        maxLength={maxNoteLength}
        autoFocus
        aria-describedby={hintId}
        aria-invalid={!!errors.note}
        placeholder="Why keep it, e.g. the incident it belongs to"
        onChange={(e) => setNote(e.target.value)}
        className="min-h-16"
      />
      <p id={hintId} className="text-xs text-muted-foreground">
        A copy of the event is kept, with your name and the note, after retention deletes the original.
      </p>
      {Object.values(errors).length > 0 && (
        <p role="alert" className="text-destructive">
          {Object.values(errors).join(' ')}
        </p>
      )}
      <div className="flex gap-2">
        <Button type="submit" size="sm" disabled={pin.isPending}>
          {pin.isPending ? 'Pinning…' : 'Pin event'}
        </Button>
        <Button
          type="button"
          variant="ghost"
          size="sm"
          disabled={pin.isPending}
          onClick={() => {
            setOpen(false)
            setCancelled(true)
            pin.reset()
          }}
        >
          Cancel
        </Button>
      </div>
    </form>
  )
}
