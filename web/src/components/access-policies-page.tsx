import { useId, useRef, useState, type FormEvent, type ReactNode } from 'react'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Plus, X } from 'lucide-react'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from '@/components/ui/table'
import { Textarea } from '@/components/ui/textarea'
import {
  ApiError,
  accessPoliciesQuery,
  apiKeysQuery,
  createAccessPolicy,
  deleteAccessPolicy,
  errorsFrom,
  updateAccessPolicy,
  usersQuery,
  type AccessPolicy,
  type AccessPolicyInput,
  type ApiKey,
  type Role,
  type User,
} from '@/lib/api'
import { parseHidden } from '@/lib/access-policies'
import { useMounted } from '@/lib/use-mounted'

const restrictableRoles: readonly Role[] = ['Viewer', 'Editor']

/** One opened form: its own object, so the page knows whether a save that finished is still the form shown. */
type Opening = { id: number; policy: AccessPolicy | null }

/**
 * Settings › Access policies (Admins): what some users and read API keys may read. A policy's filter narrows every read
 * of events and spans of the callers it applies to; its hidden attributes are kept from them. Admins are never
 * restricted.
 */
export function AccessPoliciesPage() {
  const { data, isPending, isError } = useQuery(accessPoliciesQuery)
  const { data: users } = useQuery(usersQuery)
  const { data: keys } = useQuery(apiKeysQuery)
  const mounted = useMounted()
  const openings = useRef(0)
  const current = useRef<Opening | null>(null)
  const [opening, setOpening] = useState<Opening | null>(null)
  const open = (policy: AccessPolicy | null) => {
    const next = { id: ++openings.current, policy }
    current.current = next
    setOpening(next)
  }
  const close = (from: Opening) => {
    // A save that finishes after its form closed (or the page went away) leaves the page as it is.
    if (!mounted() || current.current !== from) return
    current.current = null
    setOpening(null)
  }

  return (
    <section aria-labelledby="access-policies-heading" className="flex flex-col gap-4">
      <div className="flex items-start justify-between gap-4">
        <div>
          <h2 id="access-policies-heading" className="text-lg font-semibold tracking-tight">
            Access policies
          </h2>
          <p className="mt-1 max-w-prose text-sm text-muted-foreground">
            Limit what some users and read API keys can read: a filter every read of theirs goes through (events, queries,
            traces, live tail, exports, the alert rules they save), and attributes kept from them. A user several policies
            apply to gets all of them. Admins are never restricted. Changes apply at once.
          </p>
        </div>
        {opening === null && data && (
          <Button size="sm" onClick={() => open(null)}>
            <Plus aria-hidden />
            New policy
          </Button>
        )}
      </div>

      {opening !== null && (
        <PolicyForm key={opening.id} policy={opening.policy} users={users ?? []} keys={keys ?? []} onDone={() => close(opening)} />
      )}

      {isPending ? (
        <p className="text-sm text-muted-foreground">Loading access policies…</p>
      ) : isError ? (
        <p role="alert" className="text-sm text-destructive">
          Couldn’t load access policies. Check that the server is running, then reload.
        </p>
      ) : data.length === 0 ? (
        <p className="text-sm text-muted-foreground">No access policies: everyone reads every event and span their role allows.</p>
      ) : (
        <Table aria-label="Access policies">
          <TableHeader>
            <TableRow>
              <TableHead>Name</TableHead>
              <TableHead>Filter</TableHead>
              <TableHead>Hidden</TableHead>
              <TableHead>Applies to</TableHead>
              <TableHead>
                <span className="sr-only">Actions</span>
              </TableHead>
            </TableRow>
          </TableHeader>
          <TableBody>
            {data.map((policy) => (
              <PolicyRow
                key={policy.id}
                policy={policy}
                users={users ?? []}
                keys={keys ?? []}
                editing={opening !== null}
                onEdit={() => open(policy)}
              />
            ))}
          </TableBody>
        </Table>
      )}
    </section>
  )
}

/** Whom a policy applies to, in words: its roles and groups, then users and keys by name (ids no longer listed by count). */
function appliesTo(policy: AccessPolicy, users: User[], keys: ApiKey[]): string {
  const parts: string[] = policy.roles.map((role) => `${role}s`)
  parts.push(...(policy.groups ?? []).map((group) => `group “${group}”`))
  const userNames = policy.userIds.map((id) => users.find((u) => u.id === id)?.userName).filter((n): n is string => !!n)
  const keyNames = policy.apiKeyIds.map((id) => keys.find((k) => k.id === id)?.title).filter((n): n is string => !!n)
  parts.push(...userNames, ...keyNames.map((title) => `key “${title}”`))
  const unknown = policy.userIds.length - userNames.length + policy.apiKeyIds.length - keyNames.length
  if (unknown > 0) parts.push(`${unknown} more`)
  return parts.length > 0 ? parts.join(', ') : 'Nobody yet'
}

function PolicyRow({
  policy,
  users,
  keys,
  editing,
  onEdit,
}: {
  policy: AccessPolicy
  users: User[]
  keys: ApiKey[]
  editing: boolean
  onEdit: () => void
}) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const [error, setError] = useState<string | null>(null)
  const remove = useMutation({
    mutationFn: () => deleteAccessPolicy(policy.id),
    onMutate: () => setError(null),
    onError: (e) => {
      if (mounted()) setError(errorsFrom(e, 'Couldn’t delete. Try again.').form ?? 'Couldn’t delete. Try again.')
    },
    onSettled: () => queryClient.invalidateQueries({ queryKey: accessPoliciesQuery.queryKey }),
  })

  return (
    <TableRow>
      <TableCell className="align-top">
        <span className="font-medium">{policy.name}</span>
        {policy.description && <p className="mt-1 max-w-xs text-sm whitespace-normal text-muted-foreground">{policy.description}</p>}
        {policy.problem && (
          <p role="alert" className="mt-1 max-w-sm text-sm whitespace-normal text-destructive">
            <Badge variant="destructive" className="mr-1">
              Can’t be applied
            </Badge>
            {policy.problem} Until it’s fixed, the users and keys it applies to read nothing.
          </p>
        )}
      </TableCell>
      <TableCell className="max-w-md align-top">
        {policy.filter ? (
          <code className="font-mono text-sm break-all whitespace-normal">{policy.filter}</code>
        ) : (
          <span className="text-sm text-muted-foreground">Every row</span>
        )}
        {policy.metricFilter && (
          <p className="mt-1 text-sm whitespace-normal">
            <span className="text-muted-foreground">Metrics: </span>
            <code className="font-mono break-all">{policy.metricFilter}</code>
          </p>
        )}
        {policy.metricsRefused && (
          <p className="mt-1 max-w-sm text-sm whitespace-normal text-muted-foreground">
            Metrics aren’t available to its users and keys: the filter reads more than service, environment and resource
            attributes. Add a metric filter to allow them, with any time condition of the filter that
            should still hold.
          </p>
        )}
      </TableCell>
      <TableCell className="max-w-xs align-top">
        {policy.hiddenAttributes.length > 0 ? (
          <code className="font-mono text-sm break-all whitespace-normal">{policy.hiddenAttributes.join(', ')}</code>
        ) : (
          <span className="text-sm text-muted-foreground">None</span>
        )}
      </TableCell>
      <TableCell className="max-w-xs align-top text-sm whitespace-normal">{appliesTo(policy, users, keys)}</TableCell>
      <TableCell className="text-right align-top">
        <div className="flex justify-end gap-2">
          <Button variant="outline" size="xs" disabled={editing || remove.isPending} aria-label={`Edit ${policy.name}`} onClick={onEdit}>
            Edit
          </Button>
          <Button
            variant="outline"
            size="xs"
            disabled={remove.isPending}
            aria-label={`Delete ${policy.name}`}
            onClick={() => {
              if (window.confirm(`Delete the access policy ${policy.name}? The users and keys it applies to read without it at once.`))
                remove.mutate()
            }}
          >
            Delete
          </Button>
        </div>
        {error && (
          <p role="alert" className="mt-1 max-w-sm text-left text-xs whitespace-normal text-destructive">
            {error}
          </p>
        )}
      </TableCell>
    </TableRow>
  )
}

type FormState = {
  name: string
  description: string
  filter: string
  metricFilter: string
  hidden: string
  roles: Role[]
  groups: string[]
  /** A group typed and not added yet: saving adds it. */
  groupText: string
  /** Look up the Windows `DOMAIN\Group` names again when saving, also those the policy holds already. */
  lookUpGroupsAgain: boolean
  userIds: string[]
  apiKeyIds: number[]
}

/** `groups` and those of `text` (one a line, trimmed) not listed yet. */
function withGroups(groups: string[], text: string): string[] {
  const added = text
    .split(/\r?\n/)
    .map((g) => g.trim())
    .filter((g) => g.length > 0 && !groups.includes(g))
  return added.length > 0 ? [...groups, ...new Set(added)] : groups
}

/** The SID a Windows `DOMAIN\Group` name was looked up as, ignoring case as Windows (and the server, keeping it) does. */
function sidOf(sids: Record<string, string>, group: string): string | undefined {
  const name = group.toLowerCase()
  return Object.entries(sids).find(([listed]) => listed.toLowerCase() === name)?.[1]
}

/** The distinct groups users were last recorded in, for suggestions. */
function knownGroups(users: User[]): string[] {
  return [...new Set(users.flatMap((u) => u.groups ?? []))].sort((a, b) => a.localeCompare(b))
}

/**
 * The groups a policy lists, as chips: typed (or picked from the groups users were last recorded in) and added with
 * Enter or the Add button, one per line when pasted. No commas split them: a DN holds commas. What is typed and not added
 * yet (`text`) is the form's, which adds it on save.
 */
function GroupsInput({
  id,
  groups,
  sids,
  text,
  suggestions,
  invalid,
  describedBy,
  onChange,
}: {
  id: string
  groups: string[]
  /** The SIDs Windows group names were looked up as, by name. */
  sids: Record<string, string>
  text: string
  suggestions: string[]
  invalid: boolean
  describedBy: string | undefined
  onChange: (groups: string[], text: string) => void
}) {
  const setText = (value: string) => onChange(groups, value)
  const add = (value: string) => onChange(withGroups(groups, value), '')
  const offered = suggestions.filter((g) => !groups.includes(g))
  return (
    <div className="flex flex-col gap-2">
      {groups.length > 0 && (
        <ul aria-label="Listed groups" className="flex flex-wrap gap-1">
          {groups.map((group) => (
            <li key={group}>
              <Badge variant="secondary" className="max-w-full gap-1 font-mono break-all whitespace-normal">
                {group}
                {sidOf(sids, group) && <span className="text-muted-foreground">{sidOf(sids, group)}</span>}
                <button
                  type="button"
                  className="rounded-sm opacity-70 hover:opacity-100"
                  aria-label={`Remove group ${group}`}
                  onClick={() => onChange(groups.filter((g) => g !== group), text)}
                >
                  <X className="size-3" aria-hidden />
                </button>
              </Badge>
            </li>
          ))}
        </ul>
      )}
      <div className="flex gap-2">
        <Input
          id={id}
          value={text}
          list={`${id}-suggestions`}
          onChange={(e) => setText(e.target.value)}
          onKeyDown={(e) => {
            if (e.key === 'Enter') {
              e.preventDefault()
              add(text)
            }
          }}
          onPaste={(e) => {
            const pasted = e.clipboardData.getData('text')
            if (/\r?\n/.test(pasted)) {
              // Several lines: each a group, with what was typed around the cursor kept as part of them.
              e.preventDefault()
              const input = e.currentTarget
              const start = input.selectionStart ?? text.length
              const end = input.selectionEnd ?? start
              add(text.slice(0, start) + pasted + text.slice(end))
            }
          }}
          placeholder="CN=Contractors,OU=Groups,DC=corp,DC=example,DC=com"
          className="font-mono"
          autoComplete="off"
          spellCheck={false}
          aria-invalid={invalid}
          aria-describedby={describedBy}
        />
        <Button type="button" variant="outline" size="sm" disabled={!text.trim()} onClick={() => add(text)}>
          Add
        </Button>
      </div>
      <datalist id={`${id}-suggestions`}>
        {offered.map((group) => (
          <option key={group} value={group} />
        ))}
      </datalist>
    </div>
  )
}

function PolicyForm({ policy, users, keys, onDone }: { policy: AccessPolicy | null; users: User[]; keys: ApiKey[]; onDone: () => void }) {
  const mounted = useMounted()
  const queryClient = useQueryClient()
  const id = useId()
  const [form, setForm] = useState<FormState>(() => ({
    name: policy?.name ?? '',
    description: policy?.description ?? '',
    filter: policy?.filter ?? '',
    metricFilter: policy?.metricFilter ?? '',
    hidden: policy?.hiddenAttributes.join('\n') ?? '',
    roles: policy?.roles ?? [],
    groups: policy?.groups ?? [],
    groupText: '',
    lookUpGroupsAgain: false,
    userIds: policy?.userIds ?? [],
    apiKeyIds: policy?.apiKeyIds ?? [],
  }))
  const [errors, setErrors] = useState<Record<string, string>>({})
  const set = <K extends keyof FormState>(key: K, value: FormState[K]) => setForm((f) => ({ ...f, [key]: value }))
  const toggle = <T,>(list: T[], value: T, on: boolean) => (on ? [...list, value] : list.filter((v) => v !== value))

  // Admins are never restricted, so only others are offered (and whoever the policy lists already).
  const userChoices = users.filter((u) => u.role !== 'Admin' || form.userIds.includes(u.id))
  // Keys that can read: secret, not revoked, with the read permission (and whatever the policy lists already).
  const keyChoices = keys.filter((k) => (!k.public && !k.revokedAt && k.permissions.includes('read')) || form.apiKeyIds.includes(k.id))

  const save = useMutation({
    mutationFn: (input: AccessPolicyInput) => (policy ? updateAccessPolicy(policy.id, input) : createAccessPolicy(input)),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: accessPoliciesQuery.queryKey })
      onDone()
    },
    onError: (error) => {
      if (!mounted()) return
      setErrors(
        error instanceof ApiError && error.status === 409
          ? { form: 'Someone changed this policy meanwhile. Cancel and open it again to see their change.' }
          : errorsFrom(error, 'Couldn’t save the policy. Try again.'),
      )
    },
  })

  function submit(event: FormEvent) {
    event.preventDefault()
    const next: Record<string, string> = {}
    if (!form.name.trim()) next.name = 'Enter a name.'
    setErrors(next)
    if (Object.keys(next).length > 0) return
    save.mutate({
      name: form.name.trim(),
      description: form.description.trim() || null,
      filter: form.filter.trim() || null,
      metricFilter: form.metricFilter.trim() || null,
      hiddenAttributes: parseHidden(form.hidden),
      roles: form.roles,
      groups: withGroups(form.groups, form.groupText),
      userIds: form.userIds,
      apiKeyIds: form.apiKeyIds,
      ...(form.lookUpGroupsAgain ? { lookUpGroupsAgain: true } : {}),
      ...(policy ? { version: policy.version } : {}),
    })
  }

  const errorId = (name: string) => `${id}-${name}-error`
  const describedBy = (name: string, hint = false) =>
    [hint ? `${id}-${name}-hint` : null, errors[name] ? errorId(name) : null].filter(Boolean).join(' ') || undefined
  const field = (name: string, label: string, input: ReactNode, hint?: ReactNode) => (
    <div className="flex flex-col gap-2">
      <Label htmlFor={`${id}-${name}`}>{label}</Label>
      {input}
      {hint && (
        <p id={`${id}-${name}-hint`} className="text-sm text-muted-foreground">
          {hint}
        </p>
      )}
      {errors[name] && (
        <p id={errorId(name)} className="text-sm whitespace-pre-line text-destructive">
          {errors[name]}
        </p>
      )}
    </div>
  )
  const checks = (name: string, legend: string, items: { key: string; label: ReactNode; checked: boolean; onChange: (on: boolean) => void }[], empty: string) => (
    <fieldset className="flex flex-col gap-2" aria-describedby={errors[name] ? errorId(name) : undefined}>
      <legend className="text-sm font-medium">{legend}</legend>
      {items.length === 0 ? (
        <p className="text-sm text-muted-foreground">{empty}</p>
      ) : (
        <div className="flex max-h-40 flex-col gap-1 overflow-y-auto">
          {items.map((item) => (
            <label key={item.key} className="flex items-center gap-2 text-sm">
              <input type="checkbox" checked={item.checked} onChange={(e) => item.onChange(e.target.checked)} />
              {item.label}
            </label>
          ))}
        </div>
      )}
      {errors[name] && (
        <p id={errorId(name)} className="text-sm text-destructive">
          {errors[name]}
        </p>
      )}
    </fieldset>
  )

  return (
    <form
      aria-label={policy ? `Edit ${policy.name}` : 'New access policy'}
      onSubmit={submit}
      noValidate
      className="flex max-w-3xl flex-col gap-4 rounded-md border p-4"
    >
      {field(
        'name',
        'Name',
        <Input
          id={`${id}-name`}
          value={form.name}
          onChange={(e) => set('name', e.target.value)}
          placeholder="Tenant A"
          autoComplete="off"
          aria-invalid={!!errors.name}
          aria-describedby={describedBy('name')}
        />,
      )}
      {field(
        'description',
        'Description (optional)',
        <Input
          id={`${id}-description`}
          value={form.description}
          onChange={(e) => set('description', e.target.value)}
          placeholder="Support staff for tenant A"
          autoComplete="off"
          aria-invalid={!!errors.description}
          aria-describedby={describedBy('description')}
        />,
      )}
      {field(
        'filter',
        'Filter (optional)',
        <Input
          id={`${id}-filter`}
          value={form.filter}
          onChange={(e) => set('filter', e.target.value)}
          placeholder="Tenant = 'a'"
          className="font-mono"
          autoComplete="off"
          spellCheck={false}
          aria-invalid={!!errors.filter}
          aria-describedby={describedBy('filter', true)}
        />,
        <>
          A TQL filter on events and spans alike, so it can use attributes, <code className="font-mono">@Service</code>,{' '}
          <code className="font-mono">@Environment</code> and <code className="font-mono">@Resource.key</code>. Empty: every row.
        </>,
      )}
      {field(
        'metricFilter',
        'Metric filter (optional)',
        <Input
          id={`${id}-metricFilter`}
          value={form.metricFilter}
          onChange={(e) => set('metricFilter', e.target.value)}
          placeholder="tenant = 'a'"
          className="font-mono"
          autoComplete="off"
          spellCheck={false}
          aria-invalid={!!errors.metricFilter}
          aria-describedby={describedBy('metricFilter', true)}
        />,
        <>
          A TQL filter on metric data points: their attributes, <code className="font-mono">@Name</code>,{' '}
          <code className="font-mono">@Service</code>, <code className="font-mono">@Environment</code>,{' '}
          <code className="font-mono">@Resource.key</code> and the time (<code className="font-mono">@Timestamp</code> compared with a
          time, <code className="font-mono">hour_of_day</code>, <code className="font-mono">day_of_week</code>). With the time, it lets
          through gauges at allowed times and delta sums and histograms whose whole interval it allows; cumulative ones only when it
          lets their whole series through whatever the time. Empty: the filter applies to metrics when it reads only{' '}
          <code className="font-mono">@Service</code>, <code className="font-mono">@Environment</code> and{' '}
          <code className="font-mono">@Resource.key</code>; otherwise metrics aren’t available to those it applies to. A metric filter replaces
          the filter for metrics, so it can let through series the filter alone would keep out, and a time condition of the
          filter doesn’t limit metrics then: repeat it in the metric filter.
        </>,
      )}
      {field(
        'hiddenAttributes',
        'Hidden attributes (optional)',
        <Textarea
          id={`${id}-hiddenAttributes`}
          value={form.hidden}
          onChange={(e) => set('hidden', e.target.value)}
          placeholder={'Email\n`user.email`\n@Resource.host.name'}
          className="min-h-20 font-mono"
          spellCheck={false}
          aria-invalid={!!errors.hiddenAttributes}
          aria-describedby={describedBy('hiddenAttributes', true)}
        />,
        <>
          One a line, as TQL names them: <code className="font-mono">Email</code> hides that attribute and all it holds; quote a
          name with dots in it (<code className="font-mono">`user.email`</code>). Messages rendered from them aren’t rewritten.
        </>,
      )}

      {field(
        'groups',
        'Groups (optional)',
        <GroupsInput
          id={`${id}-groups`}
          groups={form.groups}
          sids={policy?.groupSids ?? {}}
          text={form.groupText}
          suggestions={knownGroups(users)}
          invalid={!!errors.groups}
          describedBy={describedBy('groups', true)}
          onChange={(groups, groupText) => setForm((f) => ({ ...f, groups, groupText }))}
        />,
        <>
          Single sign-on and directory groups: the policy applies to Viewers and Editors their last sign-in found in one. An
          OIDC claim or SAML attribute value, an LDAP group’s DN or name, or a Windows group’s SID or{' '}
          <code className="font-mono">DOMAIN\Group</code> name (looked up as its SID when saved, with Windows sign-in on a
          server on Windows; Windows sign-ins match the SID). Suggestions are the groups users were last seen in.
        </>,
      )}
      {Object.keys(policy?.groupSids ?? {}).length > 0 && (
        <label className="flex items-center gap-2 text-sm">
          <input
            type="checkbox"
            checked={form.lookUpGroupsAgain}
            onChange={(e) => set('lookUpGroupsAgain', e.target.checked)}
          />
          Look up the Windows group names again when saving (after a group was deleted and created again)
        </label>
      )}

      <div className="grid gap-4 sm:grid-cols-3">
        {checks(
          'roles',
          'Roles',
          restrictableRoles.map((role) => ({
            key: role,
            label: `Every ${role}`,
            checked: form.roles.includes(role),
            onChange: (on) => set('roles', toggle(form.roles, role, on)),
          })),
          '',
        )}
        {checks(
          'userIds',
          'Users',
          userChoices.map((user) => ({
            key: user.id,
            label: (
              <span>
                {user.userName}
                {user.role === 'Admin' && <span className="text-muted-foreground"> (Admin: never restricted)</span>}
              </span>
            ),
            checked: form.userIds.includes(user.id),
            onChange: (on) => set('userIds', toggle(form.userIds, user.id, on)),
          })),
          'No Viewers or Editors yet.',
        )}
        {checks(
          'apiKeyIds',
          'Read API keys',
          keyChoices.map((key) => ({
            key: String(key.id),
            label: key.title,
            checked: form.apiKeyIds.includes(key.id),
            onChange: (on) => set('apiKeyIds', toggle(form.apiKeyIds, key.id, on)),
          })),
          'No API keys that can read.',
        )}
      </div>

      {errors.form && (
        <p role="alert" className="text-sm text-destructive">
          {errors.form}
        </p>
      )}

      <div className="flex gap-2">
        <Button type="submit" size="sm" disabled={save.isPending}>
          {save.isPending ? 'Saving…' : policy ? 'Save' : 'Create'}
        </Button>
        {/* Not while saving: the page closes the form once the save is in. */}
        <Button type="button" variant="ghost" size="sm" disabled={save.isPending} onClick={onDone}>
          Cancel
        </Button>
      </div>
    </form>
  )
}
