import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link } from '@tanstack/react-router'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { authStateQuery, pinQuery, pinsQuery, unpinEvent, type Pin } from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { formatDateTime } from '@/lib/format'

/** Settings › Pinned events: every pinned event, most recently pinned first; Editors unpin. */
export function PinnedEventsPage() {
  const { data, isPending, isError } = useQuery(pinsQuery)
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')

  return (
    <section aria-labelledby="pins-heading" className="flex flex-col gap-4">
      <div>
        <h2 id="pins-heading" className="text-lg font-semibold tracking-tight">
          Pinned events
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Pinned events are copies that retention never deletes, so their links keep working.
          {canEdit && ' Pin an event from its details on the Events page.'}
        </p>
      </div>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading pinned events…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load pinned events. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No pinned events yet.</p>
      ) : (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Event</TableHead>
              <TableHead>Note</TableHead>
              <TableHead>Pinned</TableHead>
              {canEdit && (
                <TableHead>
                  <span className="sr-only">Actions</span>
                </TableHead>
              )}
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((pin) => (
              <PinRow key={pin.eventId} pin={pin} canEdit={canEdit} />
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

function PinRow({ pin, canEdit }: { pin: Pin; canEdit: boolean }) {
  const queryClient = useQueryClient()
  const unpin = useMutation({
    mutationFn: () => unpinEvent(pin.eventId),
    onSuccess: async () => {
      // Stop any lookup still in flight, so its older answer can't overwrite this one.
      await queryClient.cancelQueries({ queryKey: pinQuery(pin.eventId).queryKey, exact: true })
      queryClient.setQueryData(pinQuery(pin.eventId).queryKey, null)
      void queryClient.resetQueries({ queryKey: ['event', pin.eventId] })
    },
    // Unpinned elsewhere meanwhile, say: an open event panel shouldn't keep showing the pin.
    onError: () => void queryClient.invalidateQueries({ queryKey: pinQuery(pin.eventId).queryKey, exact: true }),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: pinsQuery.queryKey, exact: true }),
  })

  return (
    <TableRow className="align-top">
      <TableCell className="max-w-md whitespace-normal">
        <div className="flex items-center gap-2 text-xs text-muted-foreground">
          <Badge variant="outline">{pin.level}</Badge>
          <time dateTime={pin.timestamp} className="tabular-nums">
            {formatDateTime(pin.timestamp)}
          </time>
          {pin.service && <span>{pin.service}</span>}
        </div>
        <Link
          to="/events/$eventId"
          params={{ eventId: pin.eventId }}
          className="mt-1 line-clamp-2 break-words underline-offset-2 hover:underline"
        >
          {pin.message || '(no message)'}
        </Link>
      </TableCell>
      <TableCell className="max-w-sm text-sm break-words whitespace-pre-wrap">
        {pin.note ?? <span className="text-muted-foreground">—</span>}
      </TableCell>
      <TableCell className="text-xs whitespace-nowrap">
        {pin.pinnedBy && <div>{pin.pinnedBy}</div>}
        <time dateTime={pin.pinnedAt} className="text-muted-foreground tabular-nums">
          {formatDateTime(pin.pinnedAt)}
        </time>
      </TableCell>
      {canEdit && (
        <TableCell className="text-right">
          <Button
            variant="outline"
            size="xs"
            disabled={unpin.isPending}
            aria-label={`Unpin ${!pin.message ? '(no message)' : pin.message.length > 80 ? `${pin.message.slice(0, 79)}…` : pin.message}`}
            onClick={() => {
              if (window.confirm('Unpin this event? Its pinned copy is deleted. If retention has removed the original, the event is gone for good.'))
                unpin.mutate()
            }}
          >
            Unpin
          </Button>
          {unpin.isError && (
            <p role="alert" className="mt-1 text-xs text-destructive">
              Couldn’t unpin. Try again.
            </p>
          )}
        </TableCell>
      )}
    </TableRow>
  )
}
