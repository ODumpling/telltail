import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Bookmark } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { errorsFrom, maxSavedQueries, updateWorkspace, workspacesQuery, type SavedQueryKind } from '@/lib/api'
import { useWorkspace, workspaceInput } from '@/lib/workspaces'

/**
 * Saves the applied query to the current workspace under a title the user types. Shown only in a workspace the user
 * may change, for a query that isn't empty.
 */
export function SaveQueryButton({ query, kind }: { query: string; kind: SavedQueryKind }) {
  const { current: workspace } = useWorkspace()
  const queryClient = useQueryClient()
  const save = useMutation({
    mutationFn: (title: string) =>
      updateWorkspace(workspace!.id, { ...workspaceInput(workspace!), queries: [...workspace!.queries, { title, kind, query }] }),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: workspacesQuery.queryKey }),
  })
  if (!workspace?.canEdit || !query.trim()) return null
  const full = workspace.queries.length >= maxSavedQueries
  const error = save.error && Object.values(errorsFrom(save.error, 'Couldn’t save the query. Try again.')).join(' ')

  return (
    <div className="flex flex-col items-end">
      <Button
        variant="outline"
        size="sm"
        disabled={save.isPending || full}
        title={full ? `${workspace.title} holds the most saved queries (${maxSavedQueries}).` : `Save this query in ${workspace.title}`}
        onClick={() => {
          const title = window.prompt(`Save this query in ${workspace.title} as:`)?.trim()
          if (title) save.mutate(title)
        }}
      >
        <Bookmark aria-hidden />
        {save.isPending ? 'Saving…' : save.isSuccess ? 'Saved' : 'Save query'}
      </Button>
      {error && (
        <p role="alert" className="mt-1 max-w-xs text-xs text-destructive">
          {error}
        </p>
      )}
    </div>
  )
}
