import { useCallback } from 'react'
import { useIsMutating, useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { clearQueryHistory, queryHistoryQuery, recordQuery, type QueryHistoryEntry, type QueryHistoryKind } from '@/lib/api'
import type { QueryHistory } from '@/components/query-editor'

/** What each query box recalls: the Events page runs filters and `select` queries, the Traces page span filters. */
export const eventHistoryKinds: readonly QueryHistoryKind[] = ['events', 'aggregates']
export const traceHistoryKinds: readonly QueryHistoryKind[] = ['traces']

const recordKey = ['query-history', 'record']

/**
 * Reloads the lists after a write. A load still running may have read the list before the write (and, on first load,
 * would otherwise be reused as is), so it is cancelled first.
 */
async function reload(queryClient: QueryClient) {
  await queryClient.cancelQueries({ queryKey: ['query-history'] })
  await queryClient.invalidateQueries({ queryKey: ['query-history'] })
}

/**
 * The user's recent queries of `kinds` for a query editor, newest first; empty until loaded or if they can't be.
 * Clearing waits until this tab's runs are recorded (it is disabled meanwhile, never held back: a held request would go
 * out under whoever is signed in by then), so a run can't land after the clear.
 */
export function useQueryHistory(kinds: readonly QueryHistoryKind[]): QueryHistory & { clearFailed: boolean } {
  const queryClient = useQueryClient()
  const { data } = useQuery(queryHistoryQuery(kinds))
  const recording = useIsMutating({ mutationKey: recordKey }) > 0
  const clear = useMutation({
    mutationFn: () => clearQueryHistory(kinds),
    // Gone from every list at once, even if the reload below is slow or fails.
    onSuccess: () =>
      queryClient.setQueriesData<QueryHistoryEntry[]>({ queryKey: ['query-history'] }, (entries) =>
        entries?.filter((entry) => !kinds.includes(entry.kind)),
      ),
    onSettled: () => void reload(queryClient),
    retry: false,
    networkMode: 'always',
  })
  return {
    // The query box is one line: a query with a line break (recorded through the API) can't be shown as it is, and
    // recalling it with spaces could change a quoted value, so it isn't offered.
    queries: data?.map((entry) => entry.query).filter((query) => !/[\r\n]/.test(query)) ?? [],
    hasStored: (data?.length ?? 0) > 0,
    clearDisabled: recording || clear.isPending,
    clearFailed: clear.isError,
    onClear: () => clear.mutate(),
  }
}

/**
 * Records a query the user ran in their history. Blank queries aren't kept, and the server drops ones that don't parse;
 * a failure only means it isn't recalled later, so it is ignored.
 */
export function useRecordQuery(): (kind: QueryHistoryKind, query: string) => void {
  const queryClient = useQueryClient()
  const { mutate } = useMutation({
    mutationKey: recordKey,
    mutationFn: ({ kind, query }: { kind: QueryHistoryKind; query: string }) => recordQuery(kind, query),
    // Not awaited, so Clear is usable again as soon as the run is saved.
    onSettled: () => void reload(queryClient),
    retry: false,
    // Sent when run, even offline: a request paused until the network is back would go out under whoever is signed in
    // by then.
    networkMode: 'always',
  })
  return useCallback(
    (kind, query) => {
      if (query.trim()) mutate({ kind, query: query.trim() })
    },
    [mutate],
  )
}
