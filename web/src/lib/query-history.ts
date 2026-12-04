import { useCallback } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { clearQueryHistory, queryHistoryQuery, recordQuery, type QueryHistoryKind } from '@/lib/api'
import type { QueryHistory } from '@/components/query-editor'

/** What each query box recalls: the Events page runs filters and `select` queries, the Traces page span filters. */
export const eventHistoryKinds: readonly QueryHistoryKind[] = ['events', 'aggregates']
export const traceHistoryKinds: readonly QueryHistoryKind[] = ['traces']

/**
 * History writes from this tab, one after another: a clear sent while a run is still being recorded waits for it, so the
 * recorded query can't come back after the clear. Failures are ignored (see `useRecordQuery`).
 */
let writes: Promise<unknown> = Promise.resolve()
const write = (send: () => Promise<void>) => (writes = writes.then(send).catch(() => undefined))

/** The user's recent queries of `kinds` for a query editor, newest first; empty until loaded or if they can't be. */
export function useQueryHistory(kinds: readonly QueryHistoryKind[]): QueryHistory {
  const queryClient = useQueryClient()
  const { data } = useQuery(queryHistoryQuery(kinds))
  return {
    queries: data?.map((entry) => entry.query) ?? [],
    onClear: () =>
      void write(() => clearQueryHistory(kinds)).finally(() => void queryClient.invalidateQueries({ queryKey: ['query-history'] })),
  }
}

/**
 * Records a query the user ran in their history. Blank queries aren't kept, and the server drops ones that don't parse;
 * a failure only means it isn't recalled later, so it is ignored.
 */
export function useRecordQuery(): (kind: QueryHistoryKind, query: string) => void {
  const queryClient = useQueryClient()
  return useCallback(
    (kind, query) => {
      if (!query.trim()) return
      void write(() => recordQuery(kind, query.trim())).finally(() => void queryClient.invalidateQueries({ queryKey: ['query-history'] }))
    },
    [queryClient],
  )
}
