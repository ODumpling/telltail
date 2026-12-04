import { useCallback } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { clearQueryHistory, queryHistoryQuery, recordQuery, type QueryHistoryKind } from '@/lib/api'
import type { QueryHistory } from '@/components/query-editor'

/** What each query box recalls: the Events page runs filters and `select` queries, the Traces page span filters. */
export const eventHistoryKinds: readonly QueryHistoryKind[] = ['events', 'aggregates']
export const traceHistoryKinds: readonly QueryHistoryKind[] = ['traces']

/**
 * Records still in flight from this tab. A clear waits for them (up to a few seconds), so a run recorded just before
 * can't come back after the clear. Records themselves are sent at once, never queued: a queued request would carry
 * whichever user's cookie is current when it finally goes out.
 */
const recording = new Set<Promise<unknown>>()
const clearWaitMs = 5000

/** The user's recent queries of `kinds` for a query editor, newest first; empty until loaded or if they can't be. */
export function useQueryHistory(kinds: readonly QueryHistoryKind[]): QueryHistory {
  const queryClient = useQueryClient()
  const { data } = useQuery(queryHistoryQuery(kinds))
  return {
    queries: data?.map((entry) => entry.query) ?? [],
    onClear: () =>
      void Promise.race([Promise.allSettled([...recording]), new Promise((resolve) => setTimeout(resolve, clearWaitMs))])
        .then(() => clearQueryHistory(kinds))
        .catch(() => undefined)
        .finally(() => void queryClient.invalidateQueries({ queryKey: ['query-history'] })),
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
      const sent = recordQuery(kind, query.trim()).catch(() => undefined)
      recording.add(sent)
      void sent.finally(() => {
        recording.delete(sent)
        void queryClient.invalidateQueries({ queryKey: ['query-history'] })
      })
    },
    [queryClient],
  )
}
