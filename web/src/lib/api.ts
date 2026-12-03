import { queryOptions } from '@tanstack/react-query'

export type ServerVersion = { name: string; version: string; commit: string | null }

async function getJson<T>(path: string): Promise<T> {
  const response = await fetch(path, { headers: { Accept: 'application/json' } })
  if (!response.ok) throw new Error(`${path} failed: ${response.status}`)
  return (await response.json()) as T
}

export const versionQuery = queryOptions({
  queryKey: ['version'],
  queryFn: () => getJson<ServerVersion>('/api/version'),
  staleTime: Infinity,
})
