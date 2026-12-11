// Spreadsheet-style grid used by Scope match, Base requirements, Precon services and Project overheads.
// Built on RevoGrid (MIT): select a range with the mouse or Shift+arrows, Ctrl+C copies it as Excel-ready cells,
// Ctrl+V pastes a block copied from Excel, the fill handle drags a value down, frozen columns stay put while scrolling.
// The grid never keeps its own copy of the data: every edit, paste or fill comes back to the page as `onEdit`,
// which saves it and hands the grid fresh rows (so live updates from other people land the same way).
import { useEffect, useMemo, useRef, useState } from 'react'
import { RevoGrid } from '@revolist/react-datagrid'
import type { ColumnRegular, VNode } from '@revolist/revogrid'

type Kid = VNode | string | number | null | undefined | false
/** Stencil's hyperscript, as handed to cell templates: h('b', { class: 'x' }, ['text', h('i', {})]) */
export type H = (tag: string, data?: Record<string, unknown> | null, children?: Kid | Kid[]) => VNode
export interface GCol<R> {
  prop: string; name: string; size?: number; pin?: 'start' | 'end'; align?: 'r' | 'c'
  /** can the cell be typed into / pasted into */
  edit?: boolean | ((r: R) => boolean)
  /** the raw value copied to Excel and shown in the editor (defaults to row[prop]) */
  value?: (r: R) => string | number | null | undefined
  /** what the cell shows; a string, or hyperscript for chips and buttons */
  show?: (r: R, h: H) => Kid | Kid[]
  cls?: (r: R) => string | undefined
  tip?: (r: R) => string | undefined
  /** custom header (hyperscript) */
  head?: (h: H) => Kid | Kid[]
  headCls?: string
  /** rows can be dragged by this column's handle (see onRowMove) */
  drag?: (r: R) => boolean
  /** autoHeight: room (px) the cell uses besides its text (indent, icons, tags), so the wrap is worked out on the rest */
  pad?: (r: R) => number
}
export interface GridEdit<R> { row: R; prop: string; value: string }

export function DataGrid<R>({ rows, rowKey, cols, onEdit, onMenu, onCellClick, onRowMove, focusKey, rowCls, top, bottom, height = 'calc(100vh - 300px)', readOnly, rowSize = 34, className, autoHeight }: {
  rows: R[]; rowKey(r: R): string | number; cols: GCol<R>[]
  onEdit?(changes: GridEdit<R>[]): void; onMenu?(e: MouseEvent, row: R | null, prop: string | null): void; onCellClick?(row: R, prop: string): void
  rowCls?(r: R): string | undefined; top?: R[]; bottom?: R[]; height?: string; readOnly?: boolean; rowSize?: number; className?: string
  /** a row was dragged onto another row's place */
  onRowMove?(row: R, before: R): void
  /** scroll this row into view when it changes */
  focusKey?: string | number | null
  /** rows grow so every cell shows all of its text (wrapped); the tallest cell sets the row height */
  autoHeight?: boolean
}) {
  const wrap = useRef<HTMLDivElement>(null); const grid = useRef<HTMLRevoGridElement>(null)
  const byKey = useRef(new Map<string, R>())
  const toSource = (list: R[] | undefined, kind: string) => (list ?? []).map((r, i) => {
    const k = `${kind}:${rowKey(r)}:${i}`; byKey.current.set(k, r)
    const o: Record<string, unknown> = { __k: k, __cls: rowCls?.(r) ?? '' }
    for (const c of cols) { const v = c.value ? c.value(r) : (r as Record<string, unknown>)[c.prop]; o[c.prop] = v ?? '' }
    return o
  })
  const source = useMemo(() => { byKey.current = new Map(); return toSource(rows, 'r') }, [rows, cols]) // eslint-disable-line react-hooks/exhaustive-deps
  const pinTop = useMemo(() => toSource(top, 't'), [top, cols]) // eslint-disable-line react-hooks/exhaustive-deps
  const pinBottom = useMemo(() => toSource(bottom, 'b'), [bottom, cols]) // eslint-disable-line react-hooks/exhaustive-deps
  const rowOf = (m: Record<string, unknown> | undefined) => m ? byKey.current.get(m.__k as string) : undefined
  const canEdit = (c: GCol<R> | undefined, r: R | undefined) => !!c && !!r && !readOnly && (typeof c.edit === 'function' ? c.edit(r) : !!c.edit)

  // ---- auto row height: wrap each cell's text at its column width (canvas text metrics, cached per word)
  const [widths, setWidths] = useState<Record<string, number>>({})
  const [fontTick, setFontTick] = useState(0)
  const lastDefs = useRef<{ sig: string; defs: { type: 'rgRow'; index: number; size: number }[] }>({ sig: '[]', defs: [] })
  useEffect(() => { if (!autoHeight) return; let live = true; document.fonts?.ready.then(() => live && setFontTick(t => t + 1)); return () => { live = false } }, [autoHeight])
  const rowDefinitions = useMemo(() => {
    if (!autoHeight) return []
    const fam = (wrap.current ? getComputedStyle(wrap.current).fontFamily : '') || getComputedStyle(document.body).fontFamily || 'sans-serif'
    const ctx = document.createElement('canvas').getContext('2d'); if (!ctx) return []
    ctx.font = `12.5px ${fam}`; const cache = new Map<string, number>()
    const w = (t: string) => { let v = cache.get(t); if (v == null) { v = ctx.measureText(t).width; cache.set(t, v) } return v }
    const space = w(' ')
    const linesOf = (text: string, max: number) => {
      if (max < 20) return 1; let n = 0
      for (const para of text.split(/\r?\n/)) {
        let cur = 0, lines = 1
        for (const word of para.split(/\s+/)) { if (!word) continue
          const ww = w(word)
          if (cur === 0) cur = ww; else if (cur + space + ww <= max) cur += space + ww; else { lines++; cur = ww }
          while (cur > max) { lines++; cur -= max }
        }
        n += lines
      }
      return Math.max(1, n)
    }
    const defs: { type: 'rgRow'; index: number; size: number }[] = []
    source.forEach((o, i) => {
      const r = rowOf(o); let tallest = 1
      for (const c of cols) {
        const v = o[c.prop]; if (v == null || v === '') continue
        const text = String(v); const width = ((widths[c.prop] ?? c.size ?? 120) - 30 - (r && c.pad ? c.pad(r) : 0)) * 0.94   // 6% slack: real glyphs run a little wider than canvas metrics
        if (w(text) <= width && !text.includes('\n')) continue
        tallest = Math.max(tallest, linesOf(text, width))
      }
      const size = Math.max(rowSize, tallest * 18 + 14)
      if (size > rowSize) defs.push({ type: 'rgRow', index: i, size })
    })
    // same sizes → same array, so the grid doesn't re-apply row sizes (and drop an editor just opened) on every edit
    const sig = JSON.stringify(defs)
    if (sig === lastDefs.current.sig) return lastDefs.current.defs
    lastDefs.current = { sig, defs }; return defs
  }, [autoHeight, source, cols, widths, rowSize, fontTick]) // eslint-disable-line react-hooks/exhaustive-deps
  function resized(e: CustomEvent<Record<number, ColumnRegular>>) {
    if (!autoHeight) return
    setWidths(cur => { const n = { ...cur }; for (const c of Object.values(e.detail ?? {})) if (c?.prop != null && c.size) n[String(c.prop)] = c.size; return n })
  }

  const columns = useMemo<ColumnRegular[]>(() => cols.map(c => ({
    prop: c.prop, name: c.name, size: c.size ?? 120, pin: c.pin === 'start' ? 'colPinStart' : c.pin === 'end' ? 'colPinEnd' : undefined,
    readonly: ({ model }: { model: Record<string, unknown> }) => !canEdit(c, rowOf(model)),
    rowDrag: c.drag && !readOnly ? (({ model }: { model: Record<string, unknown> }) => { const r = rowOf(model); return !!r && c.drag!(r) }) as never : undefined,
    columnProperties: () => ({ class: `gh ${c.align ? 'a-' + c.align : ''} ${c.headCls ?? ''}` }),
    columnTemplate: c.head ? ((h: H) => c.head!(h)) as never : undefined,
    cellProperties: ({ model }: { model: Record<string, unknown> }) => { const r = rowOf(model); if (!r) return {}
      return { class: `gc ${c.align ? 'a-' + c.align : ''} ${canEdit(c, r) ? 'ed' : 'ro'} ${c.cls?.(r) ?? ''}`, 'data-k': model.__k as string, 'data-p': c.prop, title: c.tip?.(r) } },
    cellTemplate: c.show ? ((h: H, p: { model: Record<string, unknown> }) => { const r = rowOf(p.model); if (!r) return ''; const v = c.show!(r, h); return v == null || v === false ? '' : typeof v === 'object' ? v : String(v) }) as never : undefined,
  }) as ColumnRegular), [cols, readOnly]) // eslint-disable-line react-hooks/exhaustive-deps

  const colOf = (p: string) => cols.find(c => c.prop === p)
  function single(e: CustomEvent<{ model: Record<string, unknown>; prop: string | number; val?: unknown }>) {
    e.preventDefault(); const r = rowOf(e.detail.model), c = colOf(String(e.detail.prop))
    if (r && canEdit(c, r)) onEdit?.([{ row: r, prop: c!.prop, value: e.detail.val == null ? '' : String(e.detail.val) }])
  }
  function range(e: CustomEvent<{ data: Record<number, Record<string, unknown>>; models: Record<number, Record<string, unknown> | undefined> }>) {
    e.preventDefault(); const out: GridEdit<R>[] = []
    for (const [i, changed] of Object.entries(e.detail.data)) {
      const r = rowOf(e.detail.models[+i]); if (!r) continue
      for (const [p, v] of Object.entries(changed)) { const c = colOf(p); if (c && !p.startsWith('__') && canEdit(c, r)) out.push({ row: r, prop: p, value: v == null ? '' : String(v) }) }
    }
    if (out.length) onEdit?.(out)
  }
  useEffect(() => { if (focusKey == null) return; const i = rows.findIndex(r => rowKey(r) === focusKey); if (i >= 0) grid.current?.scrollToRow(Math.max(0, i - 3)) }, [focusKey]) // eslint-disable-line react-hooks/exhaustive-deps
  function moved(e: CustomEvent<{ from: number; to: number }>) {
    e.preventDefault(); const r = rows[e.detail.from], t = rows[e.detail.to > e.detail.from ? e.detail.to + 1 : e.detail.to]
    if (r && onRowMove) onRowMove(r, t ?? rows[e.detail.to])
  }
  const target = (e: Event) => { const el = (e.target as HTMLElement).closest('[data-k]') as HTMLElement | null
    return el ? { r: byKey.current.get(el.dataset.k!) ?? null, p: el.dataset.p ?? null } : { r: null, p: null } }

  return <div ref={wrap} className={`xgrid ${autoHeight ? 'autoh' : ''} ${className ?? ''}`} style={{ height }}
    onContextMenu={e => { if (!onMenu) return; const t = target(e.nativeEvent); if (!t.r) return; e.preventDefault(); onMenu(e.nativeEvent, t.r, t.p) }}
    onClick={e => { if (!onCellClick) return; const t = target(e.nativeEvent); if (t.r && t.p) onCellClick(t.r, t.p) }}>
    <RevoGrid ref={grid} columns={columns} source={source} pinnedTopSource={pinTop} pinnedBottomSource={pinBottom} rowClass="__cls" theme="compact" rowSize={rowSize} rowDefinitions={rowDefinitions}
      range resize canFocus useClipboard readonly={readOnly} hideAttribution
      onBeforeedit={single as never} onBeforerangeedit={range as never} onRoworderchanged={moved as never} onAftercolumnresize={resized as never} />
  </div>
}

/** Numbers typed or pasted from Excel: "$1,234.50", "(200)", "12%" → number (null when it isn't one). */
export function pasteNum(v: string): number | null {
  let s = v.trim().replace(/[$,\s]/g, ''); if (!s) return null
  const neg = /^\(.*\)$/.test(s); if (neg) s = s.slice(1, -1)
  if (s.endsWith('%')) s = s.slice(0, -1)
  const n = Number(s); return isNaN(n) ? null : neg ? -n : n
}
