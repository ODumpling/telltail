import { useId, useState, type ChangeEvent } from 'react'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { Download, Upload } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Label } from '@/components/ui/label'
import {
  ApiError,
  exportTemplates,
  importTemplates,
  templateKinds,
  type TemplateImportResult,
  type TemplateItem,
  type TemplateKind,
} from '@/lib/api'
import { exportFileName, saveFile } from '@/lib/export'
import { useMounted } from '@/lib/use-mounted'

/**
 * Settings › Templates (Editors): config as code. Export signals, dashboards, notification channels, alert rules and
 * rollups and scheduled reports as one JSON bundle (no secrets, references by name); import template files with a dry run first: the plan shows what
 * each object would get (create, update with the changed fields, unchanged, skip), then Apply saves it all at once.
 */
export function TemplatesPage() {
  return (
    <section aria-labelledby="templates-heading" className="flex flex-col gap-8">
      <div>
        <h2 id="templates-heading" className="text-lg font-semibold tracking-tight">
          Templates
        </h2>
        <p className="mt-1 max-w-prose text-sm text-muted-foreground">
          Move signals, dashboards, notification channels, alert rules, rollups and scheduled reports between servers as
          JSON templates. Objects are matched by name: an import creates what is missing and updates what differs.
          Secrets (tokens, signing secrets, webhook, Slack and Teams URLs) are never exported; imported channels keep the
          ones they have here. Reports you import read as you, as when you save one.
        </p>
      </div>
      <ExportSection />
      <ImportSection />
    </section>
  )
}

function ExportSection() {
  const id = useId()
  const [kinds, setKinds] = useState<TemplateKind[]>(templateKinds.map((k) => k.kind))
  const download = useMutation({
    mutationFn: () => exportTemplates(kinds),
    onSuccess: (text) => saveFile(new Blob([text], { type: 'application/json' }), exportFileName('telltail-templates', 'json')),
  })
  const toggle = (kind: TemplateKind, on: boolean) =>
    setKinds((current) => templateKinds.map((k) => k.kind).filter((k) => (k === kind ? on : current.includes(k))))

  return (
    <div className="flex max-w-2xl flex-col gap-3">
      <h3 className="font-medium">Export</h3>
      <fieldset className="flex flex-wrap gap-x-5 gap-y-2">
        <legend className="sr-only">What to export</legend>
        {templateKinds.map(({ kind, label }) => (
          <label key={kind} htmlFor={`${id}-${kind}`} className="flex items-center gap-2 text-sm">
            <input id={`${id}-${kind}`} type="checkbox" checked={kinds.includes(kind)} onChange={(e) => toggle(kind, e.target.checked)} />
            {label}
          </label>
        ))}
      </fieldset>
      <div>
        <Button type="button" variant="outline" disabled={kinds.length === 0 || download.isPending} onClick={() => download.mutate()}>
          <Download aria-hidden />
          {download.isPending ? 'Exporting…' : 'Download templates'}
        </Button>
      </div>
      {download.isError && (
        <p role="alert" className="text-sm text-destructive">
          {download.error instanceof ApiError && download.error.title
            ? `${download.error.title} ${download.error.message}`
            : 'Couldn’t export. Check that the server is running, then try again.'}
        </p>
      )}
      <p className="text-sm text-muted-foreground">
        For one file per object (to keep in git), use <code>telltail templates export --dir</code>.
      </p>
    </div>
  )
}

type LoadedFile = { name: string; document: unknown }

function ImportSection() {
  const id = useId()
  const queryClient = useQueryClient()
  const [files, setFiles] = useState<LoadedFile[]>([])
  const [fileErrors, setFileErrors] = useState<string[]>([])
  const [createOnly, setCreateOnly] = useState(false)
  const [plan, setPlan] = useState<TemplateImportResult | null>(null)
  const [outcome, setOutcome] = useState<TemplateImportResult | null>(null)
  const mounted = useMounted()

  const run = useMutation({
    mutationFn: (dryRun: boolean) =>
      importTemplates(
        files.map((f) => f.document),
        { dryRun, createOnly },
      ),
    onSuccess: (result) => {
      if (result.dryRun) {
        setPlan(result)
        setOutcome(null)
        return
      }

      setOutcome(result)
      setPlan(result.applied ? null : result)
      if (result.applied) {
        for (const key of [['signals'], ['dashboards'], ['alerts'], ['workspaces'], ['rollups'], ['reports']]) void queryClient.invalidateQueries({ queryKey: key })
      }
    },
  })

  async function choose(event: ChangeEvent<HTMLInputElement>) {
    const chosen = [...(event.target.files ?? [])]
    const loaded: LoadedFile[] = []
    const errors: string[] = []
    for (const file of chosen) {
      try {
        loaded.push({ name: file.name, document: JSON.parse(await file.text()) as unknown })
      } catch (error) {
        errors.push(`${file.name}: not valid JSON (${error instanceof Error ? error.message : 'unreadable'}).`)
      }
    }

    if (!mounted()) return
    setFiles(errors.length > 0 ? [] : loaded)
    setFileErrors(errors)
    setPlan(null)
    setOutcome(null)
    run.reset()
  }

  // A body the server refused: errors keyed by `[file index] path`, shown with the file's name.
  const requestErrors =
    run.error instanceof ApiError
      ? Object.entries(run.error.errors).flatMap(([key, messages]) => {
          const match = /^\[(\d+)\]\s*(.*)$/.exec(key)
          const where = match ? `${files[Number(match[1])]?.name ?? `File ${Number(match[1]) + 1}`} ${match[2]}` : key
          return messages.map((message) => `${where}: ${message}`)
        })
      : []

  return (
    <div className="flex flex-col gap-3">
      <h3 className="font-medium">Import</h3>
      <div className="flex max-w-2xl flex-col gap-2">
        <Label htmlFor={`${id}-files`}>Template files</Label>
        <input
          id={`${id}-files`}
          type="file"
          accept=".json,application/json"
          multiple
          onChange={(e) => void choose(e)}
          className="text-sm file:mr-3 file:rounded-md file:border file:border-input file:bg-transparent file:px-3 file:py-1.5 file:text-sm"
        />
        <p className="text-sm text-muted-foreground">
          A bundle from <strong>Download templates</strong>, or files of single objects, such as those written by{' '}
          <code>telltail templates export --dir</code>.
        </p>
        <label htmlFor={`${id}-create-only`} className="flex items-center gap-2 text-sm">
          <input
            id={`${id}-create-only`}
            type="checkbox"
            checked={createOnly}
            onChange={(e) => {
              setCreateOnly(e.target.checked)
              setPlan(null)
            }}
          />
          Only create what is missing (leave objects that exist as they are)
        </label>
      </div>
      {fileErrors.length > 0 && (
        <ul role="alert" className="text-sm text-destructive">
          {fileErrors.map((error) => (
            <li key={error}>{error}</li>
          ))}
        </ul>
      )}
      <div className="flex gap-2">
        <Button type="button" variant="outline" disabled={files.length === 0 || run.isPending} onClick={() => run.mutate(true)}>
          {run.isPending && run.variables ? 'Checking…' : 'Preview changes'}
        </Button>
        <Button type="button" disabled={!plan?.valid || !plan.dryRun || run.isPending} onClick={() => run.mutate(false)}>
          <Upload aria-hidden />
          {run.isPending && !run.variables ? 'Applying…' : 'Apply'}
        </Button>
      </div>
      {run.isError && (
        <div role="alert" className="text-sm text-destructive">
          {requestErrors.length > 0 ? (
            <>
              <p>{(run.error instanceof ApiError && run.error.title) || 'These aren’t valid templates.'}</p>
              <ul className="mt-1 list-disc pl-5">
                {requestErrors.map((error) => (
                  <li key={error}>{error}</li>
                ))}
              </ul>
            </>
          ) : (
            <p>{(run.error instanceof ApiError && run.error.title) || 'Couldn’t import. Check that the server is running, then try again.'}</p>
          )}
        </div>
      )}
      {outcome?.applied && (
        <p role="status" className="text-sm">
          Applied: {outcome.summary.create} created, {outcome.summary.update} updated, {outcome.summary.unchanged} unchanged
          {outcome.summary.skip > 0 && `, ${outcome.summary.skip} skipped`}.
        </p>
      )}
      {plan && <Plan result={plan} />}
      {outcome?.applied && outcome.items.some((i) => i.warnings.length > 0 && i.action !== 'skip') && (
        <Warnings items={outcome.items.filter((i) => i.action !== 'skip')} />
      )}
    </div>
  )
}

const kindLabel: Record<TemplateItem['kind'], string> = {
  signal: 'Signal',
  dashboard: 'Dashboard',
  channel: 'Channel',
  alert: 'Alert rule',
  rollup: 'Rollup',
  report: 'Report',
}

const actionLabel: Record<TemplateItem['action'], string> = {
  create: 'Create',
  update: 'Update',
  unchanged: 'Unchanged',
  skip: 'Skip',
  delete: 'Delete',
}

/** The dry run's plan, or why an import was refused: one row per object. */
function Plan({ result }: { result: TemplateImportResult }) {
  const { summary } = result
  return (
    <div className="flex flex-col gap-3" aria-label="Import plan" role="region">
      <p className="text-sm" role={result.valid ? 'status' : 'alert'}>
        {result.valid
          ? `Preview: ${summary.create} to create, ${summary.update} to update, ${summary.unchanged} unchanged${summary.skip > 0 ? `, ${summary.skip} skipped` : ''}. Nothing is saved until you apply.`
          : `${summary.invalid} ${summary.invalid === 1 ? 'object has' : 'objects have'} errors: fix ${summary.invalid === 1 ? 'it' : 'them'} and choose the files again. Nothing was saved.`}
      </p>
      <table className="w-full max-w-4xl text-sm">
        <thead className="text-left text-muted-foreground">
          <tr>
            <th className="py-1 pr-3 font-medium">Action</th>
            <th className="py-1 pr-3 font-medium">Kind</th>
            <th className="py-1 pr-3 font-medium">Name</th>
            <th className="py-1 font-medium">Changes</th>
          </tr>
        </thead>
        <tbody>
          {result.items.map((item, index) => {
            const errors = Object.entries(item.errors)
            return (
              <tr key={`${index}-${item.kind}-${item.name}`} className="border-t align-top">
                <td className="py-1.5 pr-3">
                  <Badge variant={errors.length > 0 ? 'destructive' : item.action === 'unchanged' || item.action === 'skip' ? 'outline' : 'secondary'}>
                    {errors.length > 0 ? 'Invalid' : actionLabel[item.action]}
                  </Badge>
                </td>
                <td className="py-1.5 pr-3 text-muted-foreground">{kindLabel[item.kind]}</td>
                <td className="py-1.5 pr-3">{item.name}</td>
                <td className="py-1.5">
                  {errors.length > 0 && (
                    <ul className="text-destructive">
                      {errors.flatMap(([field, messages]) =>
                        messages.map((message) => (
                          <li key={`${field}-${message}`}>
                            <span className="font-mono">{field}</span>: {message}
                          </li>
                        )),
                      )}
                    </ul>
                  )}
                  {errors.length === 0 && item.action === 'update' && (
                    <ul>
                      {item.changes.map((change) => (
                        <li key={change.field} className="break-all">
                          <span className="font-mono">{change.field}</span>: <Value value={change.before} /> → <Value value={change.after} />
                        </li>
                      ))}
                    </ul>
                  )}
                  {errors.length === 0 && item.action === 'create' && (
                    <span className="text-muted-foreground">{item.changes.map((c) => c.field.split(/[.[]/)[0]).filter((f, i, all) => all.indexOf(f) === i).join(', ')}</span>
                  )}
                  {item.warnings.map((warning) => (
                    <p key={warning} className="text-amber-700 dark:text-amber-400">
                      {warning}
                    </p>
                  ))}
                </td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}

function Value({ value }: { value: string | null }) {
  return value === null ? <em className="text-muted-foreground">none</em> : <code className="rounded bg-muted px-1">{value}</code>
}

function Warnings({ items }: { items: TemplateItem[] }) {
  return (
    <div className="max-w-prose text-sm">
      <p className="font-medium">Still to do</p>
      <ul className="list-disc pl-5">
        {items.flatMap((item) =>
          item.warnings.map((warning) => (
            <li key={`${item.kind}-${item.name}-${warning}`}>
              {kindLabel[item.kind]} “{item.name}”: {warning}
            </li>
          )),
        )}
      </ul>
    </div>
  )
}
