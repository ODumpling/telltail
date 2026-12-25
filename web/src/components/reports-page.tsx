import { useEffect, useId, useMemo, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { Link, useNavigate, useRouter, useSearch } from '@tanstack/react-router'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Download, Plus } from 'lucide-react'
import { SignalChecklist } from '@/components/signal-picker'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Textarea } from '@/components/ui/textarea'
import {
  ApiError,
  authStateQuery,
  channelsQuery,
  createReport,
  dashboardsQuery,
  deleteReport,
  errorsFrom,
  ForbiddenError,
  isMetricQuery,
  previewReport,
  reportConfigQuery,
  reportsQuery,
  sendReport,
  signalsQuery,
  UnauthorizedError,
  updateReport,
  type Dashboard,
  type DashboardVariable,
  type Report,
  type ReportFormat,
  type ReportInput,
  type ReportKind,
  type ReportPreview,
  type ReportSendResult,
  type ReportStatus,
} from '@/lib/api'
import { hasRole } from '@/lib/auth'
import { variableLabel } from '@/lib/dashboard-variables'
import { saveFile } from '@/lib/export'
import { formatBytes, formatDateTime } from '@/lib/format'
import { formatSignalIds, signalIds } from '@/lib/signals'
import { useMounted } from '@/lib/use-mounted'
import type { ReportsSearch } from '@/routes/reports'

const selectClass =
  'h-9 rounded-md border border-input bg-transparent px-3 text-sm shadow-xs outline-none focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-ring/50 dark:bg-input/30'

const statusText: Record<ReportStatus, string> = { sent: 'Sent', partial: 'Partly sent', failed: 'Failed', skipped: 'Skipped' }
const statusVariant: Record<ReportStatus, 'secondary' | 'destructive' | 'outline'> = {
  sent: 'secondary',
  partial: 'destructive',
  failed: 'destructive',
  skipped: 'outline',
}

/** The server's calendar periods, until its config says. */
const defaultPeriods = ['today', 'previous-day', 'this-week', 'previous-week', 'this-month', 'previous-month']
const durations = ['1h', '24h', '7d', '30d']

const browserZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC'
const timeZones = (): string[] => (Intl as { supportedValuesOf?: (key: string) => string[] }).supportedValuesOf?.('timeZone') ?? []

/** The link to what a report sends: its dashboard, or its query on Events (Metrics for a metric query). */
function openLink(report: Report) {
  if (report.kind === 'dashboard' && report.dashboardId !== null)
    return (
      <Link
        to="/dashboards/$dashboardId"
        params={{ dashboardId: String(report.dashboardId) }}
        search={{ range: undefined, from: undefined, to: undefined, signals: undefined, vars: report.variables, filters: undefined }}
      >
        Open
      </Link>
    )
  if (report.query && isMetricQuery(report.query))
    return (
      <Link to="/metrics" search={{ query: report.query }}>
        Open
      </Link>
    )
  return (
    <Link to="/events" search={{ filter: report.query ?? undefined, signals: formatSignalIds(report.signals) }}>
      Open
    </Link>
  )
}

function sendMessage(result: ReportSendResult): { text: string; error: boolean } {
  if (result.status === 'sent') return { text: result.error ? `Sent. ${result.error}` : 'Sent.', error: false }
  return { text: `${statusText[result.status]}: ${result.error ?? ''}`, error: true }
}

/**
 * Why a send failed. Without an answer from the server itself (the connection dropped, a proxy gave up on it) the report
 * may be going out all the same: sending goes on there.
 */
function sendFailed(error: Error): string {
  const refused =
    error instanceof UnauthorizedError ||
    error instanceof ForbiddenError ||
    (error instanceof ApiError && (error.title !== undefined || (error.status !== undefined && error.status < 500)))
  return refused
    ? (errorsFrom(error, 'Couldn’t send the report. Try again.').form ?? 'Couldn’t send the report. Try again.')
    : 'No answer from the server, so the report may still be going out. Check its latest run before you send it again.'
}

/** The form that is open: a new report's, or one for `report` as it was when it opened. */
type Opening = { report: Report | null }

/**
 * Reports: dashboards (PDF or PNG) and queries (CSV) emailed on a schedule. Everyone sees them; Editors manage them,
 * send them now and preview them. A link from a dashboard or Events (`?new=`) opens a new one filled in from there.
 */
export function ReportsPage() {
  const search = useSearch({ from: '/reports' })
  const navigate = useNavigate({ from: '/reports' })
  const router = useRouter()
  const { data, isPending, isError } = useQuery(reportsQuery)
  const { data: config } = useQuery(reportConfigQuery)
  const { data: auth } = useQuery(authStateQuery)
  const canEdit = hasRole(auth, 'Editor')
  const [opening, setOpening] = useState<Opening | null>(null)
  const atLimit = config !== undefined && (data?.length ?? 0) >= config.maxReports
  // A link's report opens once the user is known to be an Editor; closing it drops the link's parameters.
  const link = useMemo<(Opening & { search: ReportsSearch }) | null>(() => (search.new === undefined ? null : { report: null, search }), [search])
  const linked = canEdit && link !== null && opening === null
  const shown = opening ?? (linked ? link : null)
  // The form shown now: one whose save ends after it was left (for another page, or another form) closes nothing.
  const current = useRef<Opening | null>(null)
  useEffect(() => {
    current.current = shown
    return () => {
      current.current = null
    }
  }, [shown])
  const close = (from: Opening) => {
    if (current.current !== from) return
    setOpening(null)
    // This page stays until the one being opened has loaded: don't come back from that.
    if (search.new !== undefined && router.state.location.pathname === '/reports')
      void navigate({
        search: { new: undefined, dashboardId: undefined, vars: undefined, query: undefined, signals: undefined, range: undefined },
        replace: true,
      })
  }
  // Someone else saved the report being edited: start again from theirs (deleted since: nothing to edit).
  const reopen = (from: Opening, latest: Report | undefined) => {
    if (!latest) close(from)
    else if (current.current === from) setOpening({ report: latest })
  }

  return (
    <div className="flex flex-col gap-4 p-6">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h1 className="text-xl font-semibold tracking-tight">Reports</h1>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Email a dashboard (PDF or PNG) or a query’s results (CSV) on a schedule, so people get a summary without
            signing in. A report reads data as whoever saved it last.
          </p>
        </div>
        {canEdit && shown === null && data && (
          <Button size="sm" disabled={atLimit} onClick={() => setOpening({ report: null })}>
            <Plus aria-hidden />
            New report
          </Button>
        )}
      </div>

      {config && !config.emailConfigured && (
        <p role="status" className="max-w-prose text-sm text-destructive">
          Email isn’t set up on this server, so reports can’t be sent: an admin sets <code>Alerts:Email:Host</code> and{' '}
          <code>Alerts:Email:From</code>.
        </p>
      )}
      {config && config.emailConfigured && !config.schedulerEnabled && (
        <p role="status" className="max-w-prose text-sm text-muted-foreground">
          Scheduled runs are off on this server (<code>Reports:Enabled</code>): reports go only with Send now.
        </p>
      )}

      {shown !== null && (
        <ReportFormLoader
          key={shown.report ? `${shown.report.id}:${shown.report.version}` : opening ? 'new' : 'link'}
          report={shown.report}
          link={opening === null ? search : undefined}
          onDone={() => close(shown)}
          onReload={(latest) => reopen(shown, latest)}
        />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading reports…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load reports. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">
          No reports yet.{canEdit ? ' Add one here, or choose Schedule report on a dashboard or on Events.' : ''}
        </p>
      ) : (
        <Table aria-label="Reports">
          <TableHeader>
            <TableRow>
              <TableHead>Report</TableHead>
              <TableHead>Sends</TableHead>
              <TableHead>Schedule</TableHead>
              <TableHead>Latest run</TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((report) => (
              <ReportRow
                key={report.id}
                report={report}
                canEdit={canEdit}
                editing={shown !== null}
                // Without an owner it reads as nobody while sign-in is on (a startup template made it): it fails until saved.
                needsOwner={auth?.enabled === true && report.ownerName === null}
                onEdit={() => setOpening({ report })}
              />
            ))}
          </TableBody>
        </Table>
      )}
    </div>
  )
}

function LatestRun({ report }: { report: Report }) {
  if (report.running) return <span className="text-muted-foreground">Running…</span>
  if (!report.lastStatus || !report.lastRunAt) return <span className="text-muted-foreground">Not run yet</span>
  return (
    <div className="flex flex-col gap-0.5">
      <span>
        <Badge variant={statusVariant[report.lastStatus]}>{statusText[report.lastStatus] ?? report.lastStatus}</Badge>
      </span>
      {report.lastError && <span className="text-xs whitespace-pre-line text-destructive">{report.lastError}</span>}
      <span className="text-xs text-muted-foreground">{formatDateTime(report.lastRunAt)}</span>
    </div>
  )
}

function ReportRow({
  report,
  canEdit,
  editing,
  needsOwner,
  onEdit,
}: {
  report: Report
  canEdit: boolean
  editing: boolean
  needsOwner: boolean
  onEdit: () => void
}) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [message, setMessage] = useState<{ text: string; error: boolean } | null>(null)
  const invalidate = () => queryClient.invalidateQueries({ queryKey: reportsQuery.queryKey })
  const remove = useMutation({
    mutationFn: () => deleteReport(report.id),
    onMutate: () => setMessage(null),
    onError: (e) => {
      if (mounted()) setMessage({ text: errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.', error: true })
    },
    onSettled: invalidate,
  })
  const send = useMutation({
    mutationFn: () => sendReport(report.id),
    onMutate: () => setMessage(null),
    onSuccess: (result) => {
      if (mounted()) setMessage(sendMessage(result))
    },
    onError: (e) => {
      if (mounted()) setMessage({ text: sendFailed(e), error: true })
    },
    onSettled: invalidate,
  })
  const busy = remove.isPending || send.isPending

  return (
    <TableRow>
      <TableCell className="font-medium">
        <div className="flex items-center gap-2">
          {report.title}
          {!report.enabled && <Badge variant="outline">Disabled</Badge>}
          {needsOwner && (
            <Badge variant="destructive" title="It has no owner to read as, so it doesn't run until an Editor saves it (which makes them its owner).">
              Needs owner
            </Badge>
          )}
        </div>
        {report.ownerName && <div className="text-xs font-normal text-muted-foreground">Reads as {report.ownerName}</div>}
      </TableCell>
      <TableCell className="max-w-xs text-sm">
        {report.kind === 'dashboard' ? (
          <>
            {report.dashboardTitle ?? 'A deleted dashboard'} <span className="text-muted-foreground">({report.format.toUpperCase()})</span>
          </>
        ) : (
          <>
            <span className="block truncate font-mono text-xs" title={report.query ?? undefined}>
              {report.query || '(all events)'}
            </span>
            <span className="text-muted-foreground">CSV</span>
          </>
        )}
        <div className="text-xs text-muted-foreground">Covers {report.timeRange}</div>
      </TableCell>
      <TableCell className="max-w-xs text-sm">
        <div>{report.schedule}</div>
        {report.nextRunAt && <div className="text-xs text-muted-foreground">Next: {formatDateTime(report.nextRunAt)}</div>}
      </TableCell>
      <TableCell className="max-w-sm text-sm">
        <LatestRun report={report} />
      </TableCell>
      <TableCell className="text-right">
        <div className="flex justify-end gap-2">
          <Button variant="outline" size="xs" asChild aria-label={`Open what ${report.title} sends`}>
            {openLink(report)}
          </Button>
          {canEdit && (
            <>
              <Button variant="outline" size="xs" disabled={busy || editing} aria-label={`Edit ${report.title}`} onClick={onEdit}>
                Edit
              </Button>
              <Button variant="outline" size="xs" disabled={busy || report.sending} aria-label={`Send ${report.title} now`} onClick={() => send.mutate()}>
                {send.isPending ? 'Sending…' : 'Send now'}
              </Button>
              <Button
                variant="outline"
                size="xs"
                disabled={busy}
                aria-label={`Delete ${report.title}`}
                onClick={() => {
                  if (window.confirm(`Delete the report “${report.title}”?`)) remove.mutate()
                }}
              >
                Delete
              </Button>
            </>
          )}
        </div>
        {message && (
          <p role={message.error ? 'alert' : 'status'} className={`mt-1 text-xs ${message.error ? 'text-destructive' : 'text-muted-foreground'}`}>
            {message.text}
          </p>
        )}
      </TableCell>
    </TableRow>
  )
}

/**
 * A variable's value in the form: the dashboard's default, All, or chosen `values`. `text` is what the text box shows: a
 * text variable's text, or a query variable's values, one per line (they can hold commas).
 */
type VariableChoice = { mode: 'default' | 'all' | 'values'; values: string[]; text: string }

type FormState = {
  title: string
  kind: ReportKind
  dashboardId: string
  variables: Record<string, VariableChoice>
  query: string
  signals: number[]
  format: ReportFormat
  schedule: 'cron' | 'interval'
  cron: string
  intervalMinutes: string
  timeZone: string
  timeRange: string
  recipients: string
  channels: number[]
  enabled: boolean
}

/**
 * The form's choices for `dashboard`'s variables from saved or linked values (by name, ignoring case), as the variables
 * are now (see `resolveVariable`): an option since removed, a second value of one that takes one, or All where it is no
 * longer offered would be refused, and the form has no control to remove it. With nothing left, a run uses the default.
 */
function choicesFor(dashboard: Dashboard | undefined, values: Record<string, string[]> | undefined): Record<string, VariableChoice> {
  const choices: Record<string, VariableChoice> = {}
  for (const variable of dashboard?.variables ?? []) {
    const key = Object.keys(values ?? {}).find((k) => k.toLowerCase() === variable.name.toLowerCase())
    const given = key === undefined ? undefined : values![key]
    const known = variable.kind === 'list' ? given?.filter((v) => variable.options.includes(v)) : given
    const kept = variable.multi ? known : known?.slice(0, 1)
    choices[variable.name] = kept?.length
      ? { mode: 'values', values: kept, text: kept.join('\n') }
      : given?.length === 0 && offersAll(variable)
        ? { mode: 'all', values: [], text: '' }
        : { mode: 'default', values: [], text: '' }
  }
  return choices
}

const offersAll = (variable: DashboardVariable) => variable.includeAll || variable.kind === 'text'

function variablesInput(dashboard: Dashboard | undefined, choices: Record<string, VariableChoice>): Record<string, string[]> {
  const result: Record<string, string[]> = {}
  for (const variable of dashboard?.variables ?? []) {
    const choice = choices[variable.name]
    if (!choice || choice.mode === 'default') continue
    result[variable.name] = choice.mode === 'all' ? [] : variable.kind === 'text' ? [choice.text] : choice.values
  }
  return result
}

function validate(form: FormState, dashboard: Dashboard | undefined): Record<string, string> {
  const errors: Record<string, string> = {}
  if (form.kind === 'dashboard')
    for (const variable of dashboard?.variables ?? []) {
      const choice = form.variables[variable.name]
      if (choice?.mode === 'values' && variable.kind !== 'text' && choice.values.length === 0) errors[`variables.${variable.name}`] = 'Give a value.'
    }
  if (!form.title.trim()) errors.title = 'Enter a title.'
  if (form.kind === 'dashboard' && !form.dashboardId) errors.dashboardId = 'Choose a dashboard.'
  if (form.schedule === 'cron' && !form.cron.trim()) errors.cron = 'Enter a cron expression.'
  if (form.schedule === 'interval' && !/^\d+$/.test(form.intervalMinutes.trim())) errors.intervalMinutes = 'Enter a number of minutes.'
  if (!form.timeZone.trim()) errors.timeZone = 'Enter a time zone.'
  if (!form.timeRange.trim()) errors.timeRange = 'Enter a time range.'
  return errors
}

/**
 * The form once the dashboards are loaded, as they are now: a report's variable values are filled in from its dashboard's
 * variables, so a form made without them (or from an old copy) would save the report without its values.
 */
function ReportFormLoader({
  onDone,
  ...form
}: {
  report: Report | null
  link?: ReportsSearch
  onDone: () => void
  onReload: (latest: Report | undefined) => void
}) {
  const [opened] = useState(() => Date.now())
  const dashboards = useQuery({ ...dashboardsQuery, refetchOnMount: 'always' })
  if (dashboards.data && dashboards.dataUpdatedAt >= opened) return <ReportForm {...form} dashboards={dashboards.data} onDone={onDone} />
  if (!dashboards.isError || dashboards.isFetching) return <p className="text-sm text-muted-foreground">Loading dashboards…</p>
  return (
    <div className="flex max-w-3xl flex-col gap-3 rounded-md border p-4">
      <p role="alert" className="text-sm text-destructive">
        Couldn’t load the dashboards, which the report’s form needs. Try again.
      </p>
      <div className="flex gap-2">
        <Button type="button" size="sm" onClick={() => void dashboards.refetch()}>
          Try again
        </Button>
        <Button type="button" size="sm" variant="ghost" onClick={onDone}>
          Cancel
        </Button>
      </div>
    </div>
  )
}

function initialState(report: Report | null, link: ReportsSearch | undefined, dashboards: Dashboard[]): FormState {
  if (report) {
    const dashboard = dashboards.find((d) => d.id === report.dashboardId)
    return {
      title: report.title,
      kind: report.kind,
      dashboardId: report.dashboardId === null ? '' : String(report.dashboardId),
      variables: choicesFor(dashboard, report.variables),
      query: report.query ?? '',
      signals: report.signals,
      format: report.format,
      schedule: report.cron !== null ? 'cron' : 'interval',
      cron: report.cron ?? '0 8 * * 1-5',
      intervalMinutes: String(report.intervalMinutes ?? 60),
      timeZone: report.timeZone,
      timeRange: report.timeRange,
      recipients: report.recipients ?? '',
      channels: report.channels,
      enabled: report.enabled,
    }
  }

  const fromLink = link?.new === 'dashboard' ? dashboards.find((d) => d.id === link.dashboardId) : undefined
  return {
    title: fromLink?.title ?? '',
    kind: link?.new ?? 'dashboard',
    dashboardId: fromLink ? String(fromLink.id) : '',
    variables: choicesFor(fromLink, link?.vars),
    query: link?.new === 'query' ? (link.query ?? '') : '',
    signals: link?.new === 'query' ? signalIds(link.signals) : [],
    format: link?.new === 'query' ? 'csv' : 'pdf',
    schedule: 'cron',
    cron: '0 8 * * 1-5',
    intervalMinutes: '60',
    timeZone: browserZone(),
    timeRange: link?.range ?? fromLink?.timeRange ?? '24h',
    recipients: '',
    channels: [],
    enabled: true,
  }
}

function ReportForm({
  report,
  link,
  dashboards,
  onDone,
  onReload,
}: {
  report: Report | null
  link?: ReportsSearch
  dashboards: Dashboard[]
  onDone: () => void
  onReload: (latest: Report | undefined) => void
}) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState<FormState>(() => initialState(report, link, dashboards))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [preview, setPreview] = useState<ReportPreview | null>(null)
  // Saved by someone else since this edit started (a save over theirs is refused): offer to start again from theirs.
  const [conflict, setConflict] = useState(false)
  const { data: config } = useQuery(reportConfigQuery)
  const { data: channels } = useQuery(channelsQuery)
  const { data: signals } = useQuery(signalsQuery)
  const zones = useMemo(() => timeZones(), [])
  const emailChannels = (channels ?? []).filter((c) => c.kind === 'email' || form.channels.includes(c.id))
  const dashboard = dashboards.find((d) => String(d.id) === form.dashboardId)
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))

  const input = (): ReportInput => ({
    title: form.title.trim(),
    kind: form.kind,
    dashboardId: form.kind === 'dashboard' && form.dashboardId ? Number(form.dashboardId) : null,
    variables: form.kind === 'dashboard' ? variablesInput(dashboard, form.variables) : null,
    query: form.kind === 'query' ? form.query.trim() : null,
    signals: form.kind === 'query' ? form.signals : [],
    format: form.kind === 'query' ? 'csv' : form.format,
    cron: form.schedule === 'cron' ? form.cron.trim() : null,
    intervalMinutes: form.schedule === 'interval' ? Number(form.intervalMinutes) : null,
    timeZone: form.timeZone.trim(),
    timeRange: form.timeRange.trim(),
    recipients: form.recipients.trim() || null,
    channels: form.channels,
    enabled: form.enabled,
    version: report?.version,
  })

  const save = useMutation({
    mutationFn: (value: ReportInput) => (report ? updateReport(report.id, value) : createReport(value)),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: reportsQuery.queryKey })
      onDone()
    },
    onError: (error) => {
      if (!mounted()) return
      setErrors(errorsFrom(error, 'Couldn’t save the report. Try again.'))
      setConflict(report !== null && error instanceof ApiError && error.status === 409)
    },
  })
  const reload = useMutation({
    mutationFn: () => queryClient.fetchQuery({ ...reportsQuery, staleTime: 0 }),
    onSuccess: (reports) => onReload(reports.find((r) => r.id === report?.id)),
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t load their version. Try again.'))
    },
  })
  const makePreview = useMutation({
    mutationFn: previewReport,
    onMutate: () => setPreview(null),
    onSuccess: (result) => {
      if (mounted()) setPreview(result)
    },
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t make the preview. Try again.'))
    },
  })
  const busy = save.isPending || makePreview.isPending || reload.isPending

  function check(): boolean {
    const next = validate(form, dashboard)
    setErrors(next)
    return Object.keys(next).length === 0
  }

  function submit(event: FormEvent) {
    event.preventDefault()
    if (check()) save.mutate(input())
  }

  const errorId = (field: string) => `${id}-${field}-error`
  const describedBy = (field: string, hint = false) =>
    [hint ? `${id}-${field}-hint` : null, errors[field] ? errorId(field) : null].filter(Boolean).join(' ') || undefined
  const fieldError = (name: string) =>
    errors[name] && (
      <p id={errorId(name)} className="text-sm text-destructive">
        {errors[name]}
      </p>
    )
  const field = (name: string, label: string, control: ReactNode, hint?: ReactNode) => (
    <div className="flex flex-col gap-2">
      <Label htmlFor={`${id}-${name}`}>{label}</Label>
      {control}
      {hint && (
        <p id={`${id}-${name}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
      )}
      {fieldError(name)}
    </div>
  )

  return (
    <form
      aria-label={report ? `Edit ${report.title}` : 'New report'}
      onSubmit={submit}
      noValidate
      className="flex max-w-3xl flex-col gap-4 rounded-md border p-4"
    >
      {field(
        'title',
        'Title',
        <Input
          id={`${id}-title`}
          value={form.title}
          onChange={(e) => set('title', e.target.value)}
          placeholder="Daily ops summary"
          autoComplete="off"
          autoFocus
          aria-invalid={!!errors.title}
          aria-describedby={describedBy('title')}
        />,
      )}

      <fieldset className="flex flex-col gap-2">
        <legend className="mb-2 text-sm font-medium">Sends</legend>
        <div className="flex gap-4 text-sm">
          {(['dashboard', 'query'] as const).map((kind) => (
            <label key={kind} className="flex items-center gap-2">
              <input
                type="radio"
                name={`${id}-kind`}
                className="size-4"
                checked={form.kind === kind}
                onChange={() => setForm((f) => ({ ...f, kind, format: kind === 'query' ? 'csv' : f.format === 'csv' ? 'pdf' : f.format }))}
              />
              {kind === 'dashboard' ? 'A dashboard (PDF or PNG)' : 'A query’s results (CSV)'}
            </label>
          ))}
        </div>
        {fieldError('kind')}
      </fieldset>

      {form.kind === 'dashboard' ? (
        <>
          <div className="flex flex-wrap gap-3">
            {field(
              'dashboardId',
              'Dashboard',
              <select
                id={`${id}-dashboardId`}
                value={form.dashboardId}
                onChange={(e) => {
                  const next = dashboards.find((d) => String(d.id) === e.target.value)
                  setForm((f) => ({ ...f, dashboardId: e.target.value, variables: choicesFor(next, undefined) }))
                }}
                className={`${selectClass} min-w-64`}
                aria-invalid={!!errors.dashboardId}
                aria-describedby={describedBy('dashboardId')}
              >
                <option value="">Choose a dashboard…</option>
                {dashboards.map((d) => (
                  <option key={d.id} value={d.id}>
                    {d.title}
                  </option>
                ))}
              </select>,
            )}
            {field(
              'format',
              'Format',
              <select
                id={`${id}-format`}
                value={form.format}
                onChange={(e) => set('format', e.target.value as ReportFormat)}
                className={`${selectClass} min-w-32`}
                aria-invalid={!!errors.format}
                aria-describedby={describedBy('format')}
              >
                <option value="pdf">PDF</option>
                <option value="png">PNG</option>
              </select>,
            )}
          </div>
          {dashboard && (dashboard.variables ?? []).length > 0 && (
            <fieldset className="flex flex-col gap-3">
              <legend className="mb-1 text-sm font-medium">Variables</legend>
              {(dashboard.variables ?? []).map((variable) => (
                <VariableField
                  key={variable.name}
                  variable={variable}
                  choice={form.variables[variable.name] ?? { mode: 'default', values: [], text: '' }}
                  onChange={(choice) => set('variables', { ...form.variables, [variable.name]: choice })}
                  error={errors[`variables.${variable.name}`]}
                />
              ))}
            </fieldset>
          )}
        </>
      ) : (
        <>
          {field(
            'query',
            'Query',
            <Textarea
              id={`${id}-query`}
              value={form.query}
              onChange={(e) => set('query', e.target.value)}
              placeholder="select count(*) where @Level = 'Error' group by @Service"
              className="font-mono"
              rows={3}
              spellCheck={false}
              aria-invalid={!!errors.query}
              aria-describedby={describedBy('query', true)}
            />,
            <>
              A search (its matching events, newest first, up to {config?.maxRows.toLocaleString() ?? 'the server’s'} rows), or a{' '}
              <code>select</code>, piped or metric query (its result table). Empty: every event.
            </>,
          )}
          {signals && signals.length > 0 && (
            <fieldset className="flex flex-col gap-2" aria-describedby={describedBy('signals')}>
              <legend className="mb-1 text-sm font-medium">Signals</legend>
              <div className="max-h-48 overflow-y-auto rounded-md border p-2">
                <SignalChecklist signals={signals} selected={form.signals} onChange={(ids) => set('signals', ids)} label="Narrow the query by" />
              </div>
              {fieldError('signals')}
            </fieldset>
          )}
        </>
      )}

      <fieldset className="flex flex-col gap-3">
        <legend className="mb-1 text-sm font-medium">Schedule</legend>
        <div className="flex gap-4 text-sm">
          <label className="flex items-center gap-2">
            <input type="radio" name={`${id}-schedule`} className="size-4" checked={form.schedule === 'cron'} onChange={() => set('schedule', 'cron')} />
            Cron
          </label>
          <label className="flex items-center gap-2">
            <input
              type="radio"
              name={`${id}-schedule`}
              className="size-4"
              checked={form.schedule === 'interval'}
              onChange={() => set('schedule', 'interval')}
            />
            Every few minutes or hours
          </label>
        </div>
        <div className="flex flex-wrap gap-3">
          {form.schedule === 'cron'
            ? field(
                'cron',
                'Cron expression',
                <Input
                  id={`${id}-cron`}
                  value={form.cron}
                  onChange={(e) => set('cron', e.target.value)}
                  placeholder="0 8 * * 1-5"
                  className="w-56 font-mono"
                  autoComplete="off"
                  spellCheck={false}
                  aria-invalid={!!errors.cron}
                  aria-describedby={describedBy('cron', true)}
                />,
                <>Minute, hour, day of month, month, day of week, in the time zone: 0 8 * * 1-5 is 08:00 on weekdays.</>,
              )
            : field(
                'intervalMinutes',
                'Every (minutes)',
                <Input
                  id={`${id}-intervalMinutes`}
                  type="number"
                  min={config?.minIntervalMinutes ?? 5}
                  value={form.intervalMinutes}
                  onChange={(e) => set('intervalMinutes', e.target.value)}
                  className="w-40"
                  aria-invalid={!!errors.intervalMinutes}
                  aria-describedby={describedBy('intervalMinutes', true)}
                />,
                <>At least {config?.minIntervalMinutes ?? 5}; runs line up with midnight UTC (every 60: on the hour).</>,
              )}
          {field(
            'timeZone',
            'Time zone',
            <>
              <Input
                id={`${id}-timeZone`}
                value={form.timeZone}
                onChange={(e) => set('timeZone', e.target.value)}
                list={`${id}-zones`}
                className="w-64"
                autoComplete="off"
                spellCheck={false}
                aria-invalid={!!errors.timeZone}
                aria-describedby={describedBy('timeZone')}
              />
              <datalist id={`${id}-zones`}>
                {zones.map((zone) => (
                  <option key={zone} value={zone} />
                ))}
              </datalist>
            </>,
          )}
        </div>
      </fieldset>

      {field(
        'timeRange',
        'Time range',
        <>
          <Input
            id={`${id}-timeRange`}
            value={form.timeRange}
            onChange={(e) => set('timeRange', e.target.value)}
            list={`${id}-ranges`}
            className="w-56 font-mono"
            autoComplete="off"
            spellCheck={false}
            aria-invalid={!!errors.timeRange}
            aria-describedby={describedBy('timeRange', true)}
          />
          <datalist id={`${id}-ranges`}>
            {[...durations, ...(config?.periods ?? defaultPeriods)].map((range) => (
              <option key={range} value={range} />
            ))}
          </datalist>
        </>,
        <>
          What each run covers: a duration up to the run (15m, 24h, 7d, 2w), or a calendar period in the time zone (today,
          previous-day, this-week, previous-week, this-month, previous-month; weeks start on Monday).
        </>,
      )}

      {field(
        'recipients',
        'Recipients',
        <Textarea
          id={`${id}-recipients`}
          value={form.recipients}
          onChange={(e) => set('recipients', e.target.value)}
          placeholder={'ops@example.com, lead@example.com'}
          rows={2}
          spellCheck={false}
          aria-invalid={!!errors.recipients}
          aria-describedby={describedBy('recipients', true)}
        />,
        <>Email addresses, separated by commas or new lines. Anyone listed gets the report’s data.</>,
      )}

      <fieldset className="flex flex-col gap-2" aria-describedby={describedBy('channels', true)}>
        <legend className="mb-1 text-sm font-medium">Email channels</legend>
        <p id={`${id}-channels-hint`} className="text-sm text-muted-foreground">
          Also send it to the recipients of these alert channels.
        </p>
        {emailChannels.length === 0 ? (
          <p className="text-sm text-muted-foreground">No email channels yet (Alerts → Channels).</p>
        ) : (
          <ul className="flex flex-col gap-1">
            {emailChannels.map((channel) => (
              <li key={channel.id}>
                <label className="flex items-center gap-2 text-sm">
                  <input
                    type="checkbox"
                    className="size-4"
                    checked={form.channels.includes(channel.id)}
                    onChange={(e) =>
                      set('channels', e.target.checked ? [...form.channels, channel.id] : form.channels.filter((c) => c !== channel.id))
                    }
                  />
                  {channel.name}
                  {channel.kind !== 'email' && <span className="text-destructive">(not an email channel)</span>}
                </label>
              </li>
            ))}
          </ul>
        )}
        {fieldError('channels')}
      </fieldset>

      <label className="flex items-center gap-2 text-sm">
        <input type="checkbox" checked={form.enabled} onChange={(e) => set('enabled', e.target.checked)} className="size-4" />
        Enabled
      </label>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}
      {conflict && (
        <div>
          <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => reload.mutate()}>
            {reload.isPending ? 'Loading…' : 'Load their version (drops your changes)'}
          </Button>
        </div>
      )}

      {preview && <PreviewResult preview={preview} />}

      <div className="flex flex-wrap gap-2">
        <Button type="submit" disabled={busy}>
          {save.isPending ? 'Saving…' : report ? 'Save report' : 'Create report'}
        </Button>
        <Button
          type="button"
          variant="outline"
          disabled={busy}
          onClick={() => {
            if (check()) makePreview.mutate(input())
          }}
        >
          {makePreview.isPending ? 'Making preview…' : 'Preview'}
        </Button>
        <Button type="button" variant="ghost" onClick={onDone} disabled={save.isPending}>
          Cancel
        </Button>
      </div>
    </form>
  )
}

function VariableField({
  variable,
  choice,
  onChange,
  error,
}: {
  variable: DashboardVariable
  choice: VariableChoice
  onChange: (choice: VariableChoice) => void
  error?: string
}) {
  const id = useId()
  const label = variableLabel(variable)
  const defaultText = variable.default.length > 0 ? variable.default.join(', ') : variable.includeAll ? 'All' : 'first value'
  return (
    <div className="flex flex-col gap-2">
      <div className="flex flex-wrap items-center gap-3">
        <Label htmlFor={`${id}-mode`} className="min-w-28">
          {label}
        </Label>
        <select
          id={`${id}-mode`}
          value={choice.mode}
          onChange={(e) => onChange({ ...choice, mode: e.target.value as VariableChoice['mode'] })}
          className={`${selectClass} min-w-40`}
          aria-invalid={!!error}
          aria-describedby={error ? `${id}-error` : undefined}
        >
          <option value="default">Default ({defaultText})</option>
          {offersAll(variable) && <option value="all">All</option>}
          <option value="values">{variable.kind === 'text' ? 'Text' : 'Choose'}</option>
        </select>
        {choice.mode === 'values' &&
          (variable.kind === 'list' ? (
            variable.multi ? (
              <div role="group" aria-label={`${label} values`} className="flex flex-wrap gap-3">
                {variable.options.map((option) => (
                  <label key={option} className="flex items-center gap-1.5 text-sm">
                    <input
                      type="checkbox"
                      className="size-4"
                      checked={choice.values.includes(option)}
                      onChange={(e) =>
                        onChange({
                          ...choice,
                          values: e.target.checked ? [...choice.values, option] : choice.values.filter((v) => v !== option),
                        })
                      }
                    />
                    {option}
                  </label>
                ))}
              </div>
            ) : (
              <select
                aria-label={`${label} value`}
                value={choice.values[0] ?? ''}
                onChange={(e) => onChange({ ...choice, values: e.target.value ? [e.target.value] : [] })}
                className={`${selectClass} min-w-40`}
              >
                <option value="">Choose…</option>
                {variable.options.map((option) => (
                  <option key={option} value={option}>
                    {option}
                  </option>
                ))}
              </select>
            )
          ) : variable.kind === 'query' && variable.multi ? (
            <div className="flex flex-col gap-1">
              <Textarea
                aria-label={`${label} values`}
                aria-describedby={`${id}-values-hint`}
                value={choice.text}
                onChange={(e) =>
                  onChange({
                    ...choice,
                    text: e.target.value,
                    values: e.target.value
                      .split('\n')
                      .map((v) => v.trim())
                      .filter(Boolean),
                  })
                }
                rows={2}
                className="w-64"
                spellCheck={false}
              />
              <p id={`${id}-values-hint`} className="text-xs text-muted-foreground">
                One value per line.
              </p>
            </div>
          ) : (
            <Input
              aria-label={`${label} ${variable.kind === 'text' ? 'text' : 'value'}`}
              value={choice.text}
              onChange={(e) => onChange({ ...choice, text: e.target.value, values: e.target.value.trim() ? [e.target.value.trim()] : [] })}
              className="w-64"
              autoComplete="off"
              spellCheck={false}
            />
          ))}
      </div>
      {error && (
        <p id={`${id}-error`} className="text-sm text-destructive">
          {error}
        </p>
      )}
    </div>
  )
}

const bytesOf = (base64: string) => Uint8Array.from(atob(base64), (c) => c.charCodeAt(0))

/** The first lines of a CSV preview. */
function csvHead(base64: string, lines = 20): string {
  const text = new TextDecoder().decode(bytesOf(base64))
  const all = text.split(/\r?\n/)
  return all.slice(0, lines).join('\n') + (all.length > lines + 1 ? '\n…' : '')
}

function PreviewResult({ preview }: { preview: ReportPreview }) {
  const size = Math.floor((preview.content.length * 3) / 4)
  return (
    <section aria-label="Preview" className="flex flex-col gap-2 rounded-md border bg-muted/30 p-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <p className="text-sm">
          <span className="font-medium">{preview.fileName}</span>{' '}
          <span className="text-muted-foreground">
            ({formatBytes(size)}, {formatDateTime(preview.from)} to {formatDateTime(preview.to)})
          </span>
        </p>
        <Button
          type="button"
          variant="outline"
          size="xs"
          onClick={() => saveFile(new Blob([bytesOf(preview.content)], { type: preview.contentType }), preview.fileName)}
        >
          <Download aria-hidden />
          Download
        </Button>
      </div>
      {preview.notes.length > 0 && (
        <ul className="list-disc pl-5 text-sm text-muted-foreground">
          {preview.notes.map((note) => (
            <li key={note}>{note}</li>
          ))}
        </ul>
      )}
      {preview.contentType === 'image/png' ? (
        <img src={`data:image/png;base64,${preview.content}`} alt={`Preview of ${preview.fileName}`} className="max-h-[32rem] w-full rounded border bg-white object-contain object-top" />
      ) : preview.contentType.startsWith('text/csv') ? (
        <pre className="max-h-64 overflow-auto rounded border bg-background p-2 font-mono text-xs">{csvHead(preview.content)}</pre>
      ) : (
        <p className="text-sm text-muted-foreground">Download the PDF to see it as recipients will.</p>
      )}
    </section>
  )
}
