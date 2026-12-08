import { useMemo, type CSSProperties, type MouseEvent, type ReactNode } from 'react'
import { Link } from '@tanstack/react-router'
import { consume, useOpenDrill, type Drill, type DrillLink } from '@/components/drilldown'
import type { PanelOptions } from '@/lib/api'
import {
  cssColor,
  formatNumber,
  gaugeScale,
  minShade,
  seriesColor,
  thresholdFor,
  type Categories,
  type Category,
  type Heatmap,
  type HeatmapBucket,
} from '@/lib/panels'

/** A category's drilldown: none for "Other" (many groups). */
const categoryLink = (drill: Drill | undefined, c: Category) => (drill && !c.other ? drill(c.group ?? []) : null)

/** A drawn mark's tooltip: what it shows, then what a click opens (and how that is wider than the group), or why it doesn't. */
const markTitle = (text: string, link: DrillLink | null, several: boolean) =>
  link ? `${text} · ${link.title}` : several ? `${text} · ${otherNote}` : text

/** What an "Other" mark's tooltip adds when the rest open their events. */
const otherNote = 'many groups, so it doesn’t link to events'

/**
 * Wraps `children` in a link to `link` (a focusable, keyboard reachable drilldown), or a plain element with `title`;
 * with `several` (an "Other" mark among links), one whose clicks do nothing, saying why.
 */
function MaybeLink({
  link,
  title,
  className,
  children,
  several = false,
}: {
  link: DrillLink | null
  title: string
  className: string
  children: ReactNode
  several?: boolean
}) {
  if (!link)
    return several ? (
      <div className={className} title={`${title} · ${otherNote}`} onClick={consume}>
        {children}
      </div>
    ) : (
      <div className={className} title={title}>
        {children}
      </div>
    )
  return (
    <Link
      to={link.to}
      search={link.search}
      title={`${title} · ${link.title}`}
      className={`${className} rounded-sm outline-none hover:bg-accent/60 focus-visible:ring-[3px] focus-visible:ring-ring/50`}
    >
      {children}
    </Link>
  )
}

/**
 * A drawing's click (a slice, a cell): opens the link, handled so the panel doesn't open its query too; with no link,
 * handled all the same for a mark of `several` groups ("Other"), else left to the panel.
 */
function useClickDrill() {
  const open = useOpenDrill()
  return (link: DrillLink | null, several = false) =>
    link
      ? (event: MouseEvent) => {
          event.preventDefault()
          open(link, event)
        }
      : several
        ? consume
        : undefined
}

/**
 * A visualization's summary as hidden text, for the panel to be described by (`aria-describedby` reads hidden
 * text, where a drawing's own label isn't read reliably); hidden, so it isn't read twice.
 */
export function Summary({ id, text }: { id?: string; text: string }) {
  return id ? (
    <span id={id} hidden>
      {text}
    </span>
  ) : null
}

/** Gray for "Other": not a series of its own. */
const otherColor = 'var(--muted-foreground)'

/** A swatch beside a text label: identity is never colour alone. */
function Swatch({ color, className = '' }: { color: string; className?: string }) {
  return <span aria-hidden className={`inline-block size-2.5 shrink-0 rounded-sm ${className}`} style={{ background: color }} />
}

const percent = (part: number, total: number) =>
  total > 0 ? `${(part / total).toLocaleString(undefined, { style: 'percent', maximumFractionDigits: 1 })}` : ''

/** The point at `fraction` of a full turn (clockwise from 12 o'clock) on a circle of radius `r` around (50, 50). */
function onCircle(fraction: number, r: number) {
  const angle = fraction * 2 * Math.PI
  return `${(50 + r * Math.sin(angle)).toFixed(3)} ${(50 - r * Math.cos(angle)).toFixed(3)}`
}

/** A pie slice (or ring segment, with `inner` > 0) from `start` to `end`, as fractions of a turn. */
function slicePath(start: number, end: number, outer: number, inner: number) {
  const large = end - start > 0.5 ? 1 : 0
  if (inner <= 0)
    return `M50 50L${onCircle(start, outer)}A${outer} ${outer} 0 ${large} 1 ${onCircle(end, outer)}Z`
  return `M${onCircle(start, outer)}A${outer} ${outer} 0 ${large} 1 ${onCircle(end, outer)}L${onCircle(end, inner)}A${inner} ${inner} 0 ${large} 0 ${onCircle(start, inner)}Z`
}

/**
 * Pie or donut of the categories' shares, largest first, with a legend naming each slice, its value and share.
 * Values must be positive: zero and negative ones are left out (and listed as such). `id` goes on the labelled
 * drawing, so the panel can be described by it.
 */
export function PieChart({
  data,
  options,
  label,
  id,
  drill,
}: {
  data: Categories
  options?: PanelOptions | null
  label: string
  id?: string
  /** A click on a slice, or its legend entry (a link), opens its group's events. */
  drill?: Drill
}) {
  const click = useClickDrill()
  // Each category's colour by its place in the legend, so a slice and its legend entry always match.
  const colored: (Category & { color: string })[] = data.items.map((c, i) => ({ ...c, color: c.other ? otherColor : seriesColor(options, i) }))
  const slices = colored.filter((c) => c.value > 0)
  const total = slices.reduce((sum, c) => sum + c.value, 0)
  const inner = options?.donut ? 24 : 0
  // Each slice's start and end, as fractions of a turn.
  const ends = slices.map((_, i) => slices.slice(0, i + 1).reduce((sum, c) => sum + c.value, 0) / total)
  const summary = slices.map((c) => `${c.label} ${formatNumber(c.value)} (${percent(c.value, total)})`).join(', ')

  return (
    <div className="flex min-h-0 flex-1 items-center gap-3">
      <Summary id={id} text={`${label}: ${summary || 'no values'}`} />
      <svg viewBox="0 0 100 100" role="img" aria-label={`${label}: ${summary || 'no values'}`} className="h-full max-h-full min-h-0 shrink-0 aspect-square">
        {slices.length === 0 ? (
          <circle cx={50} cy={50} r={46} fill="none" stroke="var(--border)" strokeWidth={2} />
        ) : slices.length === 1 ? (
          <g>
            <circle
              cx={50}
              cy={50}
              r={inner ? (46 + inner) / 2 : 23}
              fill="none"
              stroke={slices[0].color}
              strokeWidth={inner ? 46 - inner : 46}
              data-slice={slices[0].label}
              className={categoryLink(drill, slices[0]) ? 'cursor-pointer' : undefined}
              onClick={click(categoryLink(drill, slices[0]), Boolean(drill && slices[0].other))}
            >
              <title>{markTitle(`${slices[0].label}: ${formatNumber(slices[0].value)} (100%)`, categoryLink(drill, slices[0]), Boolean(drill && slices[0].other))}</title>
            </circle>
          </g>
        ) : (
          slices.map((c, i) => (
            // A surface-coloured edge keeps neighbouring slices apart.
            <path
              key={i}
              d={slicePath(ends[i - 1] ?? 0, ends[i], 46, inner)}
              fill={c.color}
              stroke="var(--background)"
              strokeWidth={1}
              strokeLinejoin="round"
              data-slice={c.label}
              className={categoryLink(drill, c) ? 'cursor-pointer' : undefined}
              onClick={click(categoryLink(drill, c), Boolean(drill && c.other))}
            >
              <title>{markTitle(`${c.label}: ${formatNumber(c.value)} (${percent(c.value, total)})`, categoryLink(drill, c), Boolean(drill && c.other))}</title>
            </path>
          ))
        )}
        {inner > 0 && total > 0 && (
          <text x={50} y={50} textAnchor="middle" dominantBaseline="central" className="fill-foreground text-[11px] font-semibold tabular-nums">
            {formatNumber(total)}
          </text>
        )}
      </svg>
      <ul aria-label="Legend" className="flex min-h-0 min-w-0 flex-1 flex-col gap-1 overflow-auto text-xs">
        {colored.map((c, i) => (
          <li key={i} data-color={c.value > 0 ? c.color : undefined}>
            <MaybeLink link={categoryLink(drill, c)} several={Boolean(drill && c.other)} title={c.label} className={`flex min-w-0 items-center gap-1.5${drill ? ' min-h-6' : ''}`}>
              <Swatch color={c.value > 0 ? c.color : 'transparent'} className={c.value > 0 ? '' : 'border'} />
              <span className="min-w-0 flex-1 truncate">{c.label}</span>
              <span className="shrink-0 tabular-nums text-muted-foreground">
                {formatNumber(c.value)}
                {c.value > 0 ? ` · ${percent(c.value, total)}` : ''}
              </span>
            </MaybeLink>
          </li>
        ))}
        <Hidden count={data.hidden} />
      </ul>
    </div>
  )
}

function Hidden({ count }: { count: number }) {
  if (count === 0) return null
  return <li className="text-muted-foreground">{count === 1 ? '1 more group not shown' : `${count.toLocaleString()} more groups not shown`}</li>
}

/** Bars from zero, horizontal (labels beside) or vertical (labels below), each with its value; thresholds colour them. */
export function BarChart({
  data,
  options,
  label,
  id,
  drill,
}: {
  data: Categories
  options?: PanelOptions | null
  label: string
  id?: string
  /** Each bar links to its group's events. */
  drill?: Drill
}) {
  const values = data.items.map((c) => c.value)
  const low = Math.min(0, ...values)
  const high = Math.max(0, ...values)
  const span = high - low || 1
  const zero = ((0 - low) / span) * 100
  const colorOf = (c: Category) =>
    c.other ? otherColor : cssColor(thresholdFor(c.value, options?.thresholds)?.color ?? options?.colors?.[0], 'var(--series-1)')
  // Where the bar starts and how long it is, as percentages of the track.
  const extent = (value: number) => {
    const at = ((value - low) / span) * 100
    return { start: Math.min(at, zero), size: Math.max(Math.abs(at - zero), value === 0 ? 0 : 0.5) }
  }
  const vertical = options?.orientation === 'vertical'
  const summary = data.items.map((c) => `${c.label} ${formatNumber(c.value)}`).join(', ')

  if (vertical)
    return (
      // A group of links when its bars open events (an image's content isn't reachable).
      <div role={drill ? 'group' : 'img'} aria-label={`${label}: ${summary || 'no values'}`} className="flex min-h-0 flex-1 flex-col">
        <Summary id={id} text={`${label}: ${summary || 'no values'}`} />
        <div className="flex min-h-0 flex-1 items-stretch gap-1">
          {data.items.map((c, i) => {
            const { start, size } = extent(c.value)
            return (
              <MaybeLink
                key={i}
                link={categoryLink(drill, c)}
                several={Boolean(drill && c.other)}
                className="flex min-w-0 flex-1 flex-col items-center"
                title={`${c.label}: ${formatNumber(c.value)}`}
              >
                <span className="text-[10px] tabular-nums text-muted-foreground">{formatNumber(c.value)}</span>
                <div className="relative w-full flex-1">
                  <div
                    className="absolute inset-x-[15%] rounded-t-sm"
                    style={{ bottom: `${start}%`, height: `${size}%`, background: colorOf(c) } as CSSProperties}
                  />
                </div>
              </MaybeLink>
            )
          })}
        </div>
        <div className="flex gap-1 border-t pt-0.5">
          {data.items.map((c, i) => (
            <span key={i} className="min-w-0 flex-1 truncate text-center text-[10px]" title={c.label}>
              {c.label}
            </span>
          ))}
        </div>
        {data.hidden > 0 && <p className="text-xs text-muted-foreground">{data.hidden.toLocaleString()} more not shown</p>}
      </div>
    )

  return (
    <div
      role={drill ? 'group' : 'img'}
      aria-label={`${label}: ${summary || 'no values'}`}
      className="flex min-h-0 flex-1 flex-col justify-center gap-1 overflow-auto"
    >
      <Summary id={id} text={`${label}: ${summary || 'no values'}`} />
      {data.items.map((c, i) => {
        const { start, size } = extent(c.value)
        return (
          <MaybeLink
            key={i}
            link={categoryLink(drill, c)}
            several={Boolean(drill && c.other)}
            className={`grid grid-cols-[minmax(0,8rem)_1fr_auto] items-center gap-2 text-xs${drill ? ' min-h-6' : ''}`}
            title={`${c.label}: ${formatNumber(c.value)}`}
          >
            <span className="truncate">{c.label}</span>
            <div className="relative h-3">
              <div className="absolute inset-y-0 rounded-sm" style={{ left: `${start}%`, width: `${size}%`, background: colorOf(c) }} />
            </div>
            <span className="tabular-nums text-muted-foreground">{formatNumber(c.value)}</span>
          </MaybeLink>
        )
      })}
      {data.hidden > 0 && <p className="text-xs text-muted-foreground">{data.hidden.toLocaleString()} more not shown</p>}
    </div>
  )
}

/** A short, local date and time for axis labels. */
const timeLabel = (ms: number) =>
  new Date(ms).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })

/**
 * Time across, the bucket key up (largest at the top): each cell shaded from light to dark in one colour by its
 * value, with a tooltip; empty cells are left blank.
 */
export function HeatmapChart({
  data,
  options,
  label,
  id,
  drill,
}: {
  data: Heatmap
  options?: PanelOptions | null
  label: string
  id?: string
  /** A click on a cell opens the events of its bucket and key: the link for a time and a row. */
  drill?: (time: number, bucket: HeatmapBucket) => DrillLink | null
}) {
  const click = useClickDrill()
  const color = seriesColor(options, 0)
  const rows = [...data.buckets].reverse()
  const cells = [...data.cells].reverse()
  // About six labelled rows, whatever the count.
  const every = Math.max(1, Math.ceil(rows.length / 6))
  // How each row's cells open wider than their group (values that may include adjacent ones), for their tooltips: the
  // same in every time bucket, so worked out once a row (a heatmap has thousands of cells).
  const notes = useMemo(() => (drill ? [...data.buckets].reverse().map((b) => drill(data.times[0], b)?.note) : []), [drill, data])
  const middle = data.times[Math.floor((data.times.length - 1) / 2)]
  const last = data.times[data.times.length - 1]
  const summary = `${label}: ${data.aggregate} by ${data.bucket} over time, ${rows.length} buckets from ${data.buckets[0].label} to ${data.buckets[data.buckets.length - 1].label}, highest ${formatNumber(data.max)}`

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-1">
      <Summary id={id} text={summary} />
      <div className="flex min-h-0 flex-1 gap-1">
        <div aria-hidden className="flex w-14 shrink-0 flex-col text-right text-[10px] text-muted-foreground">
          {rows.map((b, i) => (
            <span key={b.key} className="flex min-h-0 flex-1 items-center justify-end truncate tabular-nums">
              {(rows.length - 1 - i) % every === 0 ? b.label : ''}
            </span>
          ))}
        </div>
        <svg
          viewBox={`0 0 ${data.times.length} ${rows.length}`}
          preserveAspectRatio="none"
          role="img"
          aria-label={summary}
          className="min-h-0 min-w-0 flex-1 rounded-sm bg-muted/40"
        >
          {cells.map((row, r) =>
            row.map((value, t) =>
              value === null || value <= 0 ? null : (
                <rect
                  key={`${r}-${t}`}
                  x={t}
                  y={r}
                  width={1}
                  height={1}
                  fill={color}
                  fillOpacity={minShade + (1 - minShade) * (data.max > 0 ? value / data.max : 0)}
                  className={drill ? 'cursor-pointer' : undefined}
                  // Worked out on click: a heatmap has thousands of cells.
                  onClick={drill ? (event) => click(drill(data.times[t], rows[r]))?.(event) : undefined}
                >
                  <title>{`${timeLabel(data.times[t])} · ${data.bucket} ${rows[r].label}: ${formatNumber(value)}${notes[r] ? ` · ${notes[r]}` : ''}`}</title>
                </rect>
              ),
            ),
          )}
        </svg>
      </div>
      <div aria-hidden className="ml-15 flex justify-between gap-2 text-[10px] text-muted-foreground tabular-nums">
        <span>{timeLabel(data.times[0])}</span>
        {data.times.length > 2 && <span>{timeLabel(middle)}</span>}
        {data.times.length > 1 && <span>{timeLabel(last)}</span>}
      </div>
      <div className="flex items-center gap-1.5 text-[10px] text-muted-foreground">
        <span className="font-mono">{data.aggregate}</span>
        <span className="tabular-nums">0</span>
        <span aria-hidden className="h-2 w-16 rounded-sm" style={{ background: `linear-gradient(to right, transparent, ${color})` }} />
        <span className="tabular-nums">{formatNumber(data.max)}</span>
      </div>
    </div>
  )
}

/** The point at `fraction` of the gauge's half-turn (left to right over the top), radius `r` around (50, 50). */
function onArc(fraction: number, r: number) {
  const angle = Math.PI * (1 - Math.min(1, Math.max(0, fraction)))
  return `${(50 + r * Math.cos(angle)).toFixed(3)} ${(50 - r * Math.sin(angle)).toFixed(3)}`
}

const arcPath = (from: number, to: number, r: number) => `M${onArc(from, r)}A${r} ${r} 0 0 1 ${onArc(to, r)}`

/**
 * A half-circle gauge from min to max: the value's arc in its threshold's colour (else the panel's first colour),
 * the threshold bands around it, and the value, its unit and the step it reached as text.
 */
export function Gauge({
  value,
  name,
  options,
  label,
  id,
}: {
  value: number | null
  name: string
  options?: PanelOptions | null
  label: string
  /** Of a hidden summary (the aggregate, its value and the step reached), for the panel to be described by. */
  id?: string
}) {
  const { min, max } = gaugeScale(value, options)
  const fraction = (v: number) => (v - min) / (max - min)
  const base = cssColor(options?.colors?.[0], 'var(--series-1)')
  const step = value === null ? undefined : thresholdFor(value, options?.thresholds)
  const color = step ? cssColor(step.color) : base
  const thresholds = (options?.thresholds ?? []).filter((t) => t.value < max)
  const text = value === null ? '—' : formatNumber(value, options?.unit)
  const stepText = step && formatNumber(step.value, options?.unit)
  const valueText = stepText ? `${text} (at or above ${stepText})` : text

  return (
    <div
      role="meter"
      aria-label={label}
      aria-valuemin={min}
      aria-valuemax={max}
      aria-valuenow={value === null ? undefined : Math.min(max, Math.max(min, value))}
      aria-valuetext={valueText}
      className="flex min-h-0 flex-1 flex-col items-center justify-center"
    >
      <Summary id={id} text={`${label}, ${name}: ${value === null ? 'no value' : valueText}`} />
      <svg viewBox="0 0 100 56" aria-hidden className="min-h-0 w-full max-w-64 flex-1">
        <path d={arcPath(0, 1, 38)} fill="none" stroke="var(--muted)" strokeWidth={10} />
        {thresholds.length > 0 &&
          [{ value: min, color: options?.colors?.[0] ?? '' }, ...thresholds].map((t, i, all) => (
            <path
              key={i}
              d={arcPath(fraction(Math.max(min, t.value)), fraction(all[i + 1]?.value ?? max), 46)}
              fill="none"
              stroke={i === 0 ? base : cssColor(t.color)}
              strokeWidth={2.5}
            />
          ))}
        {value !== null && value > min && <path d={arcPath(0, fraction(value), 38)} fill="none" stroke={color} strokeWidth={10} />}
      </svg>
      <p className="-mt-6 truncate text-2xl font-semibold tracking-tight tabular-nums" title={text}>
        {text}
      </p>
      <div className="flex w-full max-w-64 justify-between gap-2 text-[10px] text-muted-foreground tabular-nums">
        <span>{formatNumber(min)}</span>
        <span className="truncate font-mono" title={name}>
          {name}
          {stepText && ` · ≥ ${stepText}`}
        </span>
        <span>{formatNumber(max)}</span>
      </div>
    </div>
  )
}

/** One number, large, with its unit: a bar in its threshold's colour beside it, and the step it reached named. */
export function SingleValue({
  value,
  text,
  name,
  rows,
  options,
  id,
}: {
  value: number | null
  text: string
  name?: string
  rows: number
  options?: PanelOptions | null
  id?: string
}) {
  const step = value === null ? undefined : thresholdFor(value, options?.thresholds)
  const shown = value === null ? text : formatNumber(value, options?.unit)
  return (
    <div
      id={id}
      className={`flex flex-1 flex-col justify-center ${step ? 'border-l-4 pl-3' : ''}`}
      style={step ? { borderLeftColor: cssColor(step.color) } : undefined}
      data-threshold={step?.color}
    >
      <p className="flex min-w-0 items-baseline gap-2">
        <span className="truncate text-4xl font-semibold tracking-tight tabular-nums" title={shown}>
          {shown}
        </span>
        {step && <span className="shrink-0 text-xs text-muted-foreground tabular-nums">≥ {formatNumber(step.value, options?.unit)}</span>}
      </p>
      {name && (
        <p className="truncate font-mono text-xs text-muted-foreground">
          {name}
          {rows > 1 && ` (first of ${rows.toLocaleString()} rows)`}
        </p>
      )}
    </div>
  )
}
