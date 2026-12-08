import { useId, useState } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Bookmark } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Popover, PopoverContent, PopoverTrigger } from '@/components/ui/popover'
import { addToWorkspace, errorsFrom, maxSavedQueries, maxSavedQueryTitle, workspacesQuery, type SavedQueryKind } from '@/lib/api'
import { useWorkspace } from '@/lib/workspaces'
import { useMounted } from '@/lib/use-mounted'

/**
 * Saves the applied query (with the selected `signalIds`, on the Events page) to the current workspace under a title.
 * Shown only in a workspace the user may change, for a query that isn't empty. Adds to the workspace on the server,
 * so it never undoes someone else's change to it.
 */
export function SaveQueryButton({ query, kind, signalIds = [] }: { query: string; kind: SavedQueryKind; signalIds?: number[] }) {
  const mounted = useMounted()
  const id = useId()
  const { current: workspace } = useWorkspace()
  const queryClient = useQueryClient()
  const [open, setOpen] = useState(false)
  const [title, setTitle] = useState('')
  const [error, setError] = useState<string | null>(null)
  // The workspace this query was saved in (another one in use shows Save query again).
  const [savedIn, setSavedIn] = useState<number | null>(null)
  const save = useMutation({
    mutationFn: () => addToWorkspace(workspace!.id, { queries: [{ title: title.trim(), kind, query, ...(signalIds.length > 0 && { signalIds }) }] }),
    onSuccess: (saved) => {
      if (!mounted()) return
      setSavedIn(saved.id)
      setOpen(false)
      setTitle('')
    },
    onError: (e) => mounted() && setError(Object.values(errorsFrom(e, 'Couldn’t save the query. Try again.')).join(' ')),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: workspacesQuery.queryKey }),
  })
  if (!workspace?.canEdit || !query.trim()) return null
  const full = workspace.queries.length >= maxSavedQueries

  return (
    <Popover
      open={open}
      onOpenChange={(next) => {
        setOpen(next)
        setError(null)
      }}
    >
      <PopoverTrigger asChild>
        <Button
          variant="outline"
          size="sm"
          disabled={full}
          title={full ? `${workspace.title} holds the most saved queries (${maxSavedQueries}).` : `Save this query in ${workspace.title}`}
        >
          <Bookmark aria-hidden />
          {savedIn === workspace.id && !open ? 'Saved' : 'Save query'}
        </Button>
      </PopoverTrigger>
      <PopoverContent align="end" className="w-80">
        <form
          aria-label="Save query"
          noValidate
          className="flex flex-col gap-2"
          onSubmit={(e) => {
            e.preventDefault()
            if (!title.trim()) return setError('Enter a title.')
            setError(null)
            save.mutate()
          }}
        >
          <Label htmlFor={`${id}-title`}>Save in {workspace.title} as</Label>
          <Input
            id={`${id}-title`}
            value={title}
            maxLength={maxSavedQueryTitle}
            onChange={(e) => setTitle(e.target.value)}
            autoComplete="off"
            autoFocus
            aria-invalid={!!error}
            aria-describedby={error ? `${id}-error` : undefined}
          />
          {signalIds.length > 0 && (
            <p className="text-xs text-muted-foreground">
              The {signalIds.length === 1 ? 'selected signal is' : `${signalIds.length} selected signals are`} saved with it.
            </p>
          )}
          {error && (
            <p id={`${id}-error`} role="alert" className="text-sm text-destructive">
              {error}
            </p>
          )}
          <div className="flex gap-2">
            <Button type="submit" size="sm" disabled={save.isPending}>
              {save.isPending ? 'Saving…' : 'Save'}
            </Button>
            <Button type="button" size="sm" variant="ghost" onClick={() => setOpen(false)} disabled={save.isPending}>
              Cancel
            </Button>
          </div>
        </form>
      </PopoverContent>
    </Popover>
  )
}
