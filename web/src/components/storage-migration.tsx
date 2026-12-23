import { useId, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import {
  ApiError,
  changeStorageMigration,
  errorsFrom,
  startStorageMigration,
  storageMigrationQuery,
  testClickHouseConnection,
  type ClickHouseConnection,
  type DayCount,
  type MigrationStatus,
  type StorageMigration,
} from '@/lib/api'
import { formatCount, formatDuration } from '@/lib/format'
import { useMounted } from '@/lib/use-mounted'

const busyPhases = new Set(['copying', 'pausing', 'cuttingOver'])

/** Settings › Storage: move events and spans from the embedded store to ClickHouse (Admins). */
export function StorageMigrationSection() {
  const { data, isPending, isError } = useQuery({
    ...storageMigrationQuery,
    refetchInterval: (query) => (query.state.data && busyPhases.has(query.state.data.status.phase) ? 1000 : false),
  })

  return (
    <section aria-labelledby="migration-heading" className="flex flex-col gap-3">
      <div>
        <h3 id="migration-heading" className="text-base font-semibold tracking-tight">
          Move to ClickHouse
        </h3>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Copies every event and span into a ClickHouse database while the server keeps running. New data goes to both
          stores until you cut over. The embedded files stay in the data folder until you delete them.
        </p>
      </div>
      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading migration status…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load the migration status. Refresh to try again.
        </p>
      ) : (
        <MigrationBody migration={data} />
      )}
    </section>
  )
}

function MigrationBody({ migration }: { migration: StorageMigration }) {
  const { status } = migration
  if (!migration.available) {
    return (
      <p className="text-sm text-muted-foreground">
        {migration.unavailable === 'scaled'
          ? 'Not available in scaled mode: every node already stores events in ClickHouse.'
          : migration.unavailable === 'tenant'
            ? 'Not available here: whoever runs this server chooses where events are stored.'
            : 'Events are already stored in ClickHouse, so there is nothing to migrate.'}
      </p>
    )
  }

  const override = migration.providerOverride
  const overrideWarning =
    override && override.toLowerCase() !== 'clickhouse' ? (
      <Notice tone="warning">
        <code>Storage:Provider</code> is set to <code>{override}</code> in the server configuration. It wins over the
        cutover: after a restart the server stays on the embedded store until you remove that setting.
      </Notice>
    ) : null

  if (status.phase === 'none') {
    return (
      <>
        <Steps current={1} />
        {overrideWarning}
        <ConnectForm />
      </>
    )
  }

  return (
    <>
      <Steps current={status.phase === 'cutOver' ? 4 : status.phase === 'ready' || status.phase === 'cuttingOver' ? 3 : 2} />
      {overrideWarning}
      <Progress status={status} />
      {status.verification && <Verification verification={status.verification} />}
      {status.phase === 'cutOver' ? <Done status={status} overridden={overrideWarning !== null} /> : <CutOver status={status} />}
      {status.recentSegments.length > 0 && <Segments status={status} />}
    </>
  )
}

function Steps({ current }: { current: number }) {
  const steps = ['Connect', 'Copy', 'Verify and cut over', 'Restart']
  return (
    <ol className="flex flex-wrap gap-x-4 gap-y-1 text-sm" aria-label="Migration steps">
      {steps.map((step, index) => (
        <li
          key={step}
          aria-current={index + 1 === current ? 'step' : undefined}
          className={index + 1 === current ? 'font-medium' : 'text-muted-foreground'}
        >
          {index + 1}. {step}
        </li>
      ))}
    </ol>
  )
}

function Notice({ tone, children }: { tone: 'warning' | 'error' | 'success'; children: ReactNode }) {
  const toneClass =
    tone === 'error'
      ? 'border-destructive/50 text-destructive'
      : tone === 'warning'
        ? 'border-amber-500/50 text-amber-700 dark:text-amber-300'
        : 'border-emerald-500/50 text-emerald-700 dark:text-emerald-300'
  return (
    <div role={tone === 'success' ? 'status' : 'alert'} className={`max-w-prose rounded-md border p-3 text-sm ${toneClass}`}>
      {children}
    </div>
  )
}

const emptyConnection: ClickHouseConnection = {
  host: '',
  port: 8123,
  secure: false,
  database: 'telltail',
  username: 'default',
  password: '',
}

function ConnectForm() {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [connection, setConnection] = useState(emptyConnection)
  const [errors, setErrors] = useState<Record<string, string>>({})
  const [tested, setTested] = useState<{ ok: boolean; message: string; for: ClickHouseConnection } | null>(null)

  const test = useMutation({
    mutationFn: testClickHouseConnection,
    onMutate: () => setErrors({}),
    onSuccess: (result, sent) => setTested({ ...result, for: sent }),
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t test the connection. Try again.'))
    },
  })
  const start = useMutation({
    mutationFn: startStorageMigration,
    onMutate: () => setErrors({}),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: storageMigrationQuery.queryKey }),
    onError: (error) => {
      if (mounted()) setErrors(errorsFrom(error, 'Couldn’t start the migration. Try again.'))
    },
  })

  const update = (change: Partial<ClickHouseConnection>) => {
    setConnection((current) => ({ ...current, ...change }))
    setTested(null)
  }
  const passed = tested?.ok === true && tested.for === connection

  function submit(event: FormEvent) {
    event.preventDefault()
    test.mutate(connection)
  }

  const field = (name: keyof ClickHouseConnection, label: string, input: ReactNode) => (
    <div className="flex flex-col gap-2">
      <Label htmlFor={`${id}-${name}`}>{label}</Label>
      {input}
      {errors[name] && (
        <p id={`${id}-${name}-error`} className="text-sm text-destructive">
          {errors[name]}
        </p>
      )}
    </div>
  )
  const text = (name: 'host' | 'database' | 'username', props: { placeholder?: string; autoComplete?: string } = {}) =>
    field(
      name,
      { host: 'Host', database: 'Database', username: 'User name' }[name],
      <Input
        id={`${id}-${name}`}
        value={connection[name]}
        onChange={(e) => update({ [name]: e.target.value })}
        aria-invalid={!!errors[name]}
        aria-describedby={errors[name] ? `${id}-${name}-error` : undefined}
        spellCheck={false}
        {...props}
      />,
    )

  return (
    <form aria-label="ClickHouse connection" onSubmit={submit} noValidate className="flex max-w-xl flex-col gap-4 rounded-md border p-4">
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-[1fr_8rem]">
        {text('host', { placeholder: 'clickhouse.internal', autoComplete: 'off' })}
        {field(
          'port',
          'Port',
          <Input
            id={`${id}-port`}
            inputMode="numeric"
            value={Number.isNaN(connection.port) ? '' : String(connection.port)}
            onChange={(e) => update({ port: e.target.value.trim() === '' ? Number.NaN : Number(e.target.value) })}
            aria-invalid={!!errors.port}
            aria-describedby={errors.port ? `${id}-port-error` : undefined}
            className="tabular-nums"
          />,
        )}
      </div>
      <label className="flex items-center gap-2 text-sm">
        <input
          type="checkbox"
          checked={connection.secure}
          onChange={(e) => update({ secure: e.target.checked, port: e.target.checked ? 8443 : 8123 })}
        />
        Use HTTPS
      </label>
      {text('database')}
      <div className="grid grid-cols-1 gap-4 sm:grid-cols-2">
        {text('username', { autoComplete: 'off' })}
        {field(
          'password',
          'Password',
          <Input
            id={`${id}-password`}
            type="password"
            autoComplete="new-password"
            value={connection.password}
            onChange={(e) => update({ password: e.target.value })}
          />,
        )}
      </div>
      <p className="text-sm text-muted-foreground">
        Use an empty database; it is created if missing. The connection details are saved in the data folder so the
        migration can resume after a restart.
      </p>

      {errors.form && <Notice tone="error">{errors.form}</Notice>}
      {tested && !test.isPending && <Notice tone={tested.ok ? 'success' : 'error'}>{tested.message}</Notice>}

      <div className="flex flex-wrap items-center gap-3">
        <Button type="submit" variant={passed ? 'outline' : 'default'} disabled={test.isPending || start.isPending}>
          {test.isPending ? 'Testing…' : 'Test connection'}
        </Button>
        <Button type="button" disabled={!passed || start.isPending} onClick={() => start.mutate(connection)}>
          {start.isPending ? 'Starting…' : 'Start migration'}
        </Button>
        {!passed && <span className="text-sm text-muted-foreground">Test the connection to continue.</span>}
      </div>
    </form>
  )
}

const phaseLabels: Record<MigrationStatus['phase'], string> = {
  none: '',
  copying: 'Copying segments',
  pausing: 'Pausing after the segment being copied…',
  paused: 'Paused',
  stopped: 'Stopped',
  failed: 'Copying failed',
  ready: 'Every sealed segment is copied',
  cuttingOver: 'Cutting over: ingest is paused',
  cutOver: 'Cut over',
}

function Progress({ status }: { status: MigrationStatus }) {
  const queryClient = useQueryClient()
  const change = useMutation({
    mutationFn: changeStorageMigration,
    onSettled: () => queryClient.invalidateQueries({ queryKey: storageMigrationQuery.queryKey }),
  })
  const progress = status.progress
  const percent = progress && progress.rowsTotal > 0 ? Math.floor((progress.rowsDone / progress.rowsTotal) * 100) : 100
  const target = status.target

  return (
    <div className="flex max-w-3xl flex-col gap-3 rounded-md border p-4">
      <div className="flex flex-wrap items-baseline justify-between gap-2">
        <p className="font-medium">
          {status.phase === 'failed' && status.cutOverStopped ? 'Cutover stopped' : phaseLabels[status.phase]}
        </p>
        {target && (
          <p className="text-sm text-muted-foreground">
            To {target.secure ? 'https' : 'http'}://{target.host}:{target.port}, database {target.database}
          </p>
        )}
      </div>
      {progress && (
        <>
          <div
            role="progressbar"
            aria-label="Rows copied"
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={percent}
            className="h-2 overflow-hidden rounded-full bg-muted"
          >
            <div className="h-full bg-primary transition-[width]" style={{ width: `${percent}%` }} />
          </div>
          <dl className="grid grid-cols-2 gap-3 text-sm sm:grid-cols-4">
            <Stat label="Segments">
              {formatCount(progress.segmentsDone)} of {formatCount(progress.segmentsTotal)}
            </Stat>
            <Stat label="Rows">
              {formatCount(progress.rowsDone)} of {formatCount(progress.rowsTotal)}
            </Stat>
            <Stat label="Rate">{progress.rowsPerSecond == null ? '—' : `${formatCount(Math.round(progress.rowsPerSecond))} rows/s`}</Stat>
            <Stat label="Time left">{progress.etaSeconds == null ? '—' : formatDuration(progress.etaSeconds)}</Stat>
          </dl>
          {progress.current && busyPhases.has(status.phase) && (
            <p className="truncate text-xs text-muted-foreground" title={progress.current}>
              Last copied: {progress.current}
            </p>
          )}
        </>
      )}
      <p className="text-sm text-muted-foreground">
        Counts cover sealed segments. Recent events still in the hot table are copied during the cutover.
      </p>
      {status.error && <Notice tone="error">{status.error}</Notice>}
      {change.error && <Notice tone="error">{errorsFrom(change.error, 'That didn’t work. Try again.').form}</Notice>}
      <div className="flex gap-3">
        {status.phase === 'copying' && (
          <Button variant="outline" disabled={change.isPending} onClick={() => change.mutate('pause')}>
            {change.isPending ? 'Pausing…' : 'Pause'}
          </Button>
        )}
        {(status.phase === 'paused' || status.phase === 'stopped' || status.phase === 'failed') && (
          <Button variant="outline" disabled={change.isPending} onClick={() => change.mutate('resume')}>
            {change.isPending && change.variables === 'resume' ? 'Resuming…' : 'Resume'}
          </Button>
        )}
        {status.phase === 'failed' && status.lostFrameNames && (
          <Button variant="outline" disabled={change.isPending} onClick={() => change.mutate('resume-placeholders')}>
            {change.isPending && change.variables === 'resume-placeholders' ? 'Resuming…' : 'Resume with placeholders'}
          </Button>
        )}
      </div>
      {status.phase === 'failed' && status.lostFrameNames && (
        <p className="max-w-prose text-sm text-muted-foreground">
          Resume with placeholders copies frames whose names are lost as &lt;unknown frame …&gt;, as profile reads show
          them now, for every lost frames file this run reaches
          {status.cutOverStopped ? ' and the cutovers that follow (until one switches, or a copy stops at lost names)' : ''}, not only the one named
          above; nothing else of those segments is lost. Restoring the frames files from a backup of the data folder, then
          resuming, keeps the names.
        </p>
      )}
    </div>
  )
}

function Stat({ label, children }: { label: string; children: ReactNode }) {
  return (
    <div className="flex flex-col gap-0.5">
      <dt className="text-muted-foreground">{label}</dt>
      <dd className="font-medium tabular-nums">{children}</dd>
    </div>
  )
}

function CutOver({ status }: { status: MigrationStatus }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [confirmed, setConfirmed] = useState(false)
  const cutOver = useMutation({
    mutationFn: () => changeStorageMigration('cutover'),
    onSettled: () => {
      if (mounted()) setConfirmed(false)
      return queryClient.invalidateQueries({ queryKey: storageMigrationQuery.queryKey })
    },
  })
  const ready = status.phase === 'ready'
  const running = status.phase === 'cuttingOver' || cutOver.isPending

  return (
    <div className="flex max-w-3xl flex-col gap-3 rounded-md border p-4">
      <p className="font-medium">Verify and cut over</p>
      <p className="max-w-prose text-sm text-muted-foreground">
        Ingest pauses while the server seals recent events, copies what is left and compares counts per segment and per
        day. Clients wait or retry, nothing is dropped. If every count matches, new events go to ClickHouse from then on,
        and searches read from it after you restart the server. If a count is off, nothing is switched and ingest resumes.
      </p>
      {!ready && !running && (
        <p className="text-sm text-muted-foreground">Available once every sealed segment is copied.</p>
      )}
      {status.cutOverPlaceholders && (
        <p className="max-w-prose text-sm text-muted-foreground">
          As chosen when a cutover stopped at lost profile frame names, the cutover copies frames whose names are lost
          since the copy as &lt;unknown frame …&gt;, until a cutover switches or a copy stops at lost names.
        </p>
      )}
      {cutOver.error && (
        // Retryable: nothing switched and nothing to fix; its text says what to wait out or end before cutting over again.
        <Notice tone={cutOver.error instanceof ApiError && cutOver.error.retryable ? 'warning' : 'error'}>
          {errorsFrom(cutOver.error, 'The cutover failed. Try again.').form}
        </Notice>
      )}
      <label htmlFor={`${id}-confirm`} className="flex items-center gap-2 text-sm">
        <input
          id={`${id}-confirm`}
          type="checkbox"
          checked={confirmed}
          disabled={!ready || running}
          onChange={(e) => setConfirmed(e.target.checked)}
        />
        I understand ingest pauses during the cutover and the server needs a restart afterwards.
      </label>
      <div>
        <Button variant="destructive" disabled={!ready || !confirmed || running} onClick={() => cutOver.mutate()}>
          {running ? 'Cutting over…' : 'Cut over to ClickHouse'}
        </Button>
      </div>
    </div>
  )
}

function Done({ status, overridden }: { status: MigrationStatus; overridden: boolean }) {
  const at = status.cutOverAt && ` at ${new Date(status.cutOverAt).toLocaleString()}`
  if (status.restartRequired) {
    return (
      <Notice tone="warning">
        <p className="font-medium">Cut over{at}. Restart the server to finish.</p>
        <p className="mt-1">
          New events and spans are written to ClickHouse now. Until the server restarts, searches, traces, dashboards and
          alerts still read the embedded store, which gets a best-effort copy of new data: anything it fails to store shows
          up only after the restart. Restart{overridden ? ' after removing the Storage:Provider setting' : ''} to read from
          ClickHouse.
        </p>
        <p className="mt-1">
          {overridden
            ? 'The server still uses the embedded files (hot.duckdb, segments/); keep them.'
            : 'Keep the embedded files (hot.duckdb, segments/) until the server runs on ClickHouse; after that it no longer uses them.'}
        </p>
      </Notice>
    )
  }

  return (
    <Notice tone="success">
      Cut over{at}.{' '}
      {overridden
        ? 'The server still uses the embedded files (hot.duckdb, segments/); keep them.'
        : 'Keep the embedded files (hot.duckdb, segments/) until the server runs on ClickHouse; after that it no longer uses them.'}
    </Notice>
  )
}

// What the check found on a day. The server says whether it failed, and whether ClickHouse holds rows deleted here
// since their copy (a warning).
function dayResult(day: DayCount) {
  const notes = [
    day.missing > 0
      ? `${formatCount(day.missing)} missing`
      : day.clickHouse < day.embedded
        ? `${formatCount(day.embedded - day.clickHouse)} missing`
        : null,
    day.changed > 0 ? `${formatCount(day.changed)} stored differently` : null,
    day.duplicates > 0 ? `${formatCount(day.duplicates)} stored twice` : null,
    day.inserted > 0 ? `${formatCount(day.inserted)} copied by the check` : null,
    day.moreInClickHouse ? `${formatCount(day.deleted)} more in ClickHouse (deleted here since)` : null,
  ].filter(Boolean)
  return notes.length > 0 ? notes.join('; ') : 'Match'
}

// A passed check's summary: days where ClickHouse also holds rows deleted here since their copy don't match, though
// nothing is missing.
function passedSummary(days: DayCount[]) {
  const more = days.filter((d) => d.moreInClickHouse).length
  return more === 0
    ? 'Every segment and every day matches.'
    : `Every row of the embedded store is in ClickHouse, as often as here; ${formatCount(more)} ${more === 1 ? 'day also holds' : 'days also hold'} rows deleted here since their copy.`
}

function Verification({ verification }: { verification: NonNullable<MigrationStatus['verification']> }) {
  const failed = verification.days.filter((d) => d.failed)
  return (
    <div className="flex max-w-3xl flex-col gap-2">
      <h4 className="text-sm font-semibold">Verification, {new Date(verification.at).toLocaleString()}</h4>
      {verification.passed ? (
        <p className="text-sm text-muted-foreground">{passedSummary(verification.days)}</p>
      ) : (
        <Notice tone="error">
          {verification.message} {failed.length} {failed.length === 1 ? 'day differs' : 'days differ'}: listed first below.
          {verification.recovery ? ` ${verification.recovery}` : null}
        </Notice>
      )}
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead>Day (UTC)</TableHead>
            <TableHead>Signal</TableHead>
            <TableHead className="text-right">Embedded</TableHead>
            <TableHead className="text-right">ClickHouse</TableHead>
            <TableHead>Result</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {[...failed, ...verification.days.filter((d) => !failed.includes(d))].map((day) => (
            <TableRow key={`${day.signal}-${day.day}`}>
              <TableCell className="tabular-nums">{day.day}</TableCell>
              <TableCell>{day.signal}</TableCell>
              <TableCell className="text-right tabular-nums">{formatCount(day.embedded)}</TableCell>
              <TableCell className="text-right tabular-nums">{formatCount(day.clickHouse)}</TableCell>
              <TableCell className={failed.includes(day) ? 'text-destructive' : 'text-muted-foreground'}>
                <span>{dayResult(day)}</span>
                {day.samples && day.samples.length > 0 && (failed.includes(day) || day.inserted > 0) ? (
                  <ul className="mt-1 text-xs break-all">
                    {day.samples.map((sample, i) => (
                      <li key={`${i} ${sample}`}>e.g. {sample}</li>
                    ))}
                  </ul>
                ) : null}
              </TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </div>
  )
}

function Segments({ status }: { status: MigrationStatus }) {
  return (
    <details className="max-w-3xl text-sm">
      <summary className="cursor-pointer">Recently copied segments</summary>
      <p className="mt-2 text-muted-foreground">Each segment’s rows were checked present in ClickHouse before it counted as copied.</p>
      <Table>
        <TableHeader>
          <TableRow>
            <TableHead>Segment</TableHead>
            <TableHead className="text-right">Rows</TableHead>
            <TableHead className="text-right">Already there</TableHead>
            <TableHead>Copied</TableHead>
          </TableRow>
        </TableHeader>
        <TableBody>
          {status.recentSegments.map((segment) => (
            <TableRow key={segment.path}>
              <TableCell className="max-w-64 truncate text-xs" title={segment.path}>
                {segment.signal} · {segment.path.split('/').pop()}
              </TableCell>
              <TableCell className="text-right tabular-nums">{formatCount(segment.rows)}</TableCell>
              <TableCell className="text-right tabular-nums">{formatCount(segment.rows - segment.inserted)}</TableCell>
              <TableCell className="text-xs tabular-nums">{new Date(segment.copiedAt).toLocaleString()}</TableCell>
            </TableRow>
          ))}
        </TableBody>
      </Table>
    </details>
  )
}
