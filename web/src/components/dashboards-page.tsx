import { useId, useState } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Link, useNavigate } from '@tanstack/react-router'
import { Plus } from 'lucide-react'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { ApiError, authStateQuery, createDashboard, dashboardsQuery } from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { describeTimeRange } from '@/lib/time-range'

/** Every dashboard; Editors create new ones here (then add panels on the dashboard itself). */
export function DashboardsPage() {
  const { data, isPending, isError } = useQuery(dashboardsQuery)
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  const [creating, setCreating] = useState(false)

  return (
    <div className="flex flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Dashboards</h1>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Panels of aggregate queries, shown as charts, tables or single values over a shared time range.
          </p>
        </div>
        {canEdit && !creating && (
          <Button size="sm" onClick={() => setCreating(true)}>
            <Plus aria-hidden />
            New dashboard
          </Button>
        )}
      </div>

      {creating && <NewDashboardForm onCancel={() => setCreating(false)} />}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading dashboards…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load dashboards. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No dashboards yet.{canEdit ? ' Create one to chart your events.' : ''}</p>
      ) : (
        <Table>
          <TableHeader>
            <TableRow>
              <TableHead>Dashboard</TableHead>
              <TableHead className="text-right">Panels</TableHead>
              <TableHead>Time range</TableHead>
              <TableHead>Updated</TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((dashboard) => (
              <TableRow key={dashboard.id}>
                <TableCell className="font-medium">
                  <Link
                    to="/dashboards/$dashboardId"
                    params={{ dashboardId: String(dashboard.id) }}
                    search={{}}
                    className="underline-offset-4 hover:underline"
                  >
                    {dashboard.title}
                  </Link>
                </TableCell>
                <TableCell className="text-right tabular-nums">{dashboard.panels.length}</TableCell>
                <TableCell>{describeTimeRange(dashboard.timeRange ? { range: dashboard.timeRange } : {})}</TableCell>
                <TableCell className="whitespace-nowrap text-muted-foreground">{new Date(dashboard.updatedAt).toLocaleString()}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
      )}
    </div>
  )
}

function NewDashboardForm({ onCancel }: { onCancel: () => void }) {
  const queryClient = useQueryClient()
  const navigate = useNavigate()
  const id = useId()
  const [title, setTitle] = useState('')
  const [error, setError] = useState<string | null>(null)
  const create = useMutation({
    mutationFn: () => createDashboard({ title: title.trim(), timeRange: '24h', refreshInterval: null, panels: [] }),
    onSuccess: (dashboard) => {
      void queryClient.invalidateQueries({ queryKey: dashboardsQuery.queryKey })
      void navigate({ to: '/dashboards/$dashboardId', params: { dashboardId: String(dashboard.id) }, search: {} })
    },
    onError: (e) => setError((e instanceof ApiError && (e.errors.title?.[0] ?? e.title)) || 'Couldn’t create the dashboard. Try again.'),
  })

  return (
    <form
      aria-label="New dashboard"
      noValidate
      className="flex max-w-xl flex-col gap-2 rounded-md border p-4"
      onSubmit={(e) => {
        e.preventDefault()
        if (!title.trim()) return setError('Enter a title.')
        create.mutate()
      }}
    >
      <Label htmlFor={`${id}-title`}>Title</Label>
      <div className="flex gap-2">
        <Input
          id={`${id}-title`}
          value={title}
          onChange={(e) => setTitle(e.target.value)}
          autoComplete="off"
          autoFocus
          aria-invalid={!!error}
          aria-describedby={error ? `${id}-error` : undefined}
        />
        <Button type="submit" disabled={create.isPending}>
          {create.isPending ? 'Creating…' : 'Create'}
        </Button>
        <Button type="button" variant="ghost" onClick={onCancel} disabled={create.isPending}>
          Cancel
        </Button>
      </div>
      {error && (
        <p id={`${id}-error`} role="alert" className="text-sm text-destructive">
          {error}
        </p>
      )}
    </form>
  )
}
