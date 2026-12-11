// Template library (was: Templates — Trade Scope, General Scope, Clarifications, Expenses). Each company keeps its own,
// with any number of templates per type under different names. Same list as the original (type tabs with counts, search,
// business unit and author filters, rows per page) and an editor per template: name, business unit, description, the
// type's own settings, and its lines in a spreadsheet grid (paste from Excel, insert rows, header rows, indent, desired scope,
// excluded from adjustments, drag to reorder, select rows for bulk indent / delete, copy lines from another template).
import { useEffect, useMemo, useRef, useState } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { api } from '../../api/client'
import { Icon } from '../../components/Icon'
import { ContextMenu, Failed, Loading, Menu, Modal, Seg, Tabs, Toggle, useAction, type CtxItem } from '../../components/ui'
import { DataGrid, pasteNum, type GCol, type GridEdit, type H } from '../../components/DataGrid'
import { useLookups } from '../../app/hooks'
import { date, money } from '../../app/format'
import { useToast } from '../../app/toast'

export type TplKind = 'trade-scope' | 'general-scope' | 'clarifications' | 'expenses'
export const TPL_KINDS: [TplKind, string, string][] = [
  ['trade-scope', 'Trade scope', 'Scope lines a trade starts from (Scope match → Apply scope kit). One CSI code each.'],
  ['general-scope', 'General scope', 'Base requirements every trade partner answers. The default one is copied into new projects.'],
  ['clarifications', 'Clarifications', 'Assumptions, exclusions and qualifications added to a trade in one go (Scope match → Qualifications).'],
  ['expenses', 'Expenses', 'Expense items for Project overheads (general requirements) or Precon services.'],
]
const LABEL = Object.fromEntries(TPL_KINDS.map(([k, l]) => [k, l])) as Record<TplKind, string>
const BADGE: Record<TplKind, [string, string]> = { 'trade-scope': ['k', 'build'], 'general-scope': ['g', 'check'], clarifications: ['b', 'help'], expenses: ['o', 'receipt'] }
const AREA: Record<string, string> = { genreq: 'Project overheads', precon: 'Precon services' }

export interface TplRow {
  kind: TplKind; id: number; name: string; description: string | null; divisionId: number | null; divisionName: string | null
  csiCode: string | null; codeTitle: string | null; area: string | null; isActive: boolean | null; isDefault: boolean | null
  lines: number; used: number | null; changedAt: string; rowRev: number; author: string | null; changedByName: string | null
}
interface Lib { items: TplRow[]; divisions: { divisionId: number; divisionName: string; shortCode: string }[] }
export interface TLine {
  key: number; section?: string | null; text: string; isHeading?: boolean; desired?: string | null; skipInAdjustments?: boolean; indent?: number
  kind?: string | null; csiCode?: string | null; qty?: number | null; uom?: string | null; rate?: number | null; isBillable?: boolean
}
let seq = 1
const blank = (kind: TplKind, like?: TLine): TLine => ({ key: seq++, text: '', ...(kind === 'expenses' ? { section: like?.section ?? '', isBillable: true }
  : kind === 'clarifications' ? { kind: like?.kind ?? 'qualification' } : kind === 'general-scope' ? { section: like?.section ?? '', indent: like?.indent ?? 0 } : { indent: like?.indent ?? 0 }) })

type LibTab = 'all' | TplKind | 'precon'
/** preconTasks: the Precon tasks list (owned by Admin.tsx), shown on its own tab */
export function TemplateLibrary({ preconTasks }: { preconTasks?: React.ReactNode }) {
  const qc = useQueryClient(); const { run } = useAction()
  const { data, error } = useQuery({ queryKey: ['admin', 'template-library'], queryFn: () => api.get<Lib>('/admin/template-library') })
  const precon = useQuery({ queryKey: ['admin', 'templates'], queryFn: () => api.get<{ preconTasks: unknown[] }>('/admin/templates'), enabled: !!preconTasks })
  const [tab, setTab] = useState<LibTab>('all'); const [q, setQ] = useState(''); const [bu, setBu] = useState('all'); const [author, setAuthor] = useState('')
  const [per, setPer] = useState(15); const [page, setPage] = useState(0)
  const [open, setOpen] = useState<{ kind: TplKind; id: number | null } | null>(null)
  const [copyOf, setCopyOf] = useState<TplRow | null>(null); const [del, setDel] = useState<TplRow | null>(null)
  const reload = () => { qc.invalidateQueries({ queryKey: ['admin', 'template-library'] }); qc.invalidateQueries({ queryKey: ['lookups'] }) }
  const rows = useMemo(() => (data?.items ?? []).filter(r => (tab === 'all' || r.kind === tab)
    && (bu === 'all' || String(r.divisionId ?? '') === bu)
    && (!author || (r.author ?? '').toLowerCase().includes(author.toLowerCase()))
    && (!q || `${r.name} ${r.divisionName ?? ''} ${r.author ?? ''} ${r.csiCode ?? ''} ${r.codeTitle ?? ''} ${r.description ?? ''}`.toLowerCase().includes(q.toLowerCase()))), [data, tab, bu, author, q])
  useEffect(() => setPage(0), [tab, bu, author, q, per])
  if (error) return <Failed error={error} />
  if (!data) return <Loading what="templates" />
  if (open) return <TemplateEditor kind={open.kind} id={open.id} lib={data} onClose={() => { setOpen(null); reload() }} onOpen={(k, id) => setOpen({ kind: k, id })} />
  const pages = Math.max(1, Math.ceil(rows.length / per)); const cur = Math.min(page, pages - 1)
  const shown = rows.slice(cur * per, cur * per + per)
  const count = (k: 'all' | TplKind) => k === 'all' ? data.items.length : data.items.filter(r => r.kind === k).length
  const head = <div className="tb" style={{ border: 0, padding: '0 0 8px', flexWrap: 'wrap', gap: 8 }}>
      <Tabs<LibTab> value={tab} onChange={setTab} items={[['all', 'All', count('all')], ...TPL_KINDS.map(([k, l]) => [k, l, count(k)] as [LibTab, string, number]),
        ...(preconTasks ? [['precon', 'Precon tasks', precon.data?.preconTasks.length ?? null] as [LibTab, string, number | null]] : [])]} />
      <span className="sp" />
      <Menu cls="p" label="New template" icon="plus" items={TPL_KINDS.map(([k, l]) => ({ label: `${l} template`, icon: BADGE[k][1], onClick: () => setOpen({ kind: k, id: null }) }))} />
    </div>
  if (tab === 'precon') return <div className="tlib" data-was="Tasks">{head}{preconTasks}</div>
  return <div className="tlib" data-was="Templates">
    {head}
    {tab !== 'all' && <p className="muted" style={{ margin: '0 0 8px' }}>{TPL_KINDS.find(k => k[0] === tab)![2]}</p>}
    <div className="tb" style={{ flexWrap: 'wrap', gap: 8, padding: '0 0 10px', border: 0 }}>
      <label className="sbox srch3"><Icon name="search" size="s" /><input placeholder="Search template name, business unit or author" value={q} onChange={e => setQ(e.target.value)} /></label>
      <label className="check" style={{ fontSize: 12 }}>Business unit <select className="inp" value={bu} onChange={e => setBu(e.target.value)}><option value="all">All</option><option value="">Any (none set)</option>
        {data.divisions.map(d => <option key={d.divisionId} value={d.divisionId}>{d.divisionName}</option>)}</select></label>
      <label className="sbox" style={{ width: 200 }}><Icon name="team" size="s" /><input placeholder="Author" value={author} onChange={e => setAuthor(e.target.value)} /></label>
    </div>
    <div className="gw auto"><table className="dg tlist" style={{ width: '100%', minWidth: 1080 }}>
      <thead><tr><th style={{ width: 140 }}>Type</th><th style={{ width: 120 }}>Business unit</th><th style={{ width: 190 }}>Trade scope</th><th style={{ minWidth: 260 }}>Template name</th><th style={{ width: 120 }}>Author</th><th style={{ width: 150 }}>Updated</th><th style={{ width: 130 }} /></tr></thead>
      <tbody>{shown.map(r => <tr key={r.kind + r.id}>
        <td><span className={`tag ${BADGE[r.kind][0]}`}><Icon name={BADGE[r.kind][1]} size="s" />{LABEL[r.kind]}</span></td>
        <td>{r.divisionName ? <span className="tag n">{r.divisionName}</span> : <span className="mut">Any</span>}</td>
        <td className="mut">{r.kind === 'trade-scope' ? <><span className="code">{r.csiCode}</span> {r.codeTitle}</> : r.kind === 'expenses' ? AREA[r.area ?? ''] : ''}</td>
        <td style={{ whiteSpace: 'normal' }}><a className="lnk" onClick={() => setOpen({ kind: r.kind, id: r.id })}><b>{r.name}</b></a>
          {r.isDefault && <span className="tag g" style={{ marginLeft: 6 }} title={r.kind === 'general-scope' ? 'New projects start from this one' : 'Added to every new project'}>default</span>}
          {r.isActive === false && <span className="tag n" style={{ marginLeft: 6 }}>inactive</span>}
          <div className="muted" style={{ fontSize: 11.5 }}>{r.lines} {r.kind === 'expenses' ? 'item' : 'line'}{r.lines === 1 ? '' : 's'}{r.used ? ` · used by ${r.used} ${r.kind === 'trade-scope' ? 'trade' : 'version'}${r.used === 1 ? '' : 's'}` : ''}{r.description ? ` · ${r.description}` : ''}</div></td>
        <td className="mut">{r.author ?? '—'}</td>
        <td className="mut" style={{ fontSize: 12 }}>{date(r.changedAt.slice(0, 10))}{r.changedByName ? ` · ${r.changedByName}` : ''}</td>
        <td style={{ textAlign: 'right', whiteSpace: 'nowrap' }}>
          <button className="btn sm" onClick={() => setOpen({ kind: r.kind, id: r.id })}><Icon name="edit" size="s" />Open</button>
          <button className="btn sm g ic" title="Copy" aria-label={`Copy ${r.name}`} onClick={() => setCopyOf(r)}><Icon name="copy" size="s" /></button>
          <button className="btn sm g ic" title="Delete" aria-label={`Delete ${r.name}`} style={{ color: 'var(--bad)' }} onClick={() => setDel(r)}><Icon name="trash" size="s" /></button></td></tr>)}
        {!shown.length && <tr><td colSpan={7}><div className="empty">{data.items.length ? 'No templates match the filters.' : 'No templates yet. Use New template to add one.'}</div></td></tr>}</tbody></table></div>
    <div className="tb" style={{ border: 0, justifyContent: 'flex-end', gap: 8 }}>
      <span className="muted" style={{ fontSize: 12 }}>Rows per page</span>
      <select className="inp" value={per} onChange={e => setPer(+e.target.value)}>{[15, 30, 50, 100].map(n => <option key={n}>{n}</option>)}</select>
      <span className="muted num" style={{ fontSize: 12 }}>{rows.length ? `${cur * per + 1}–${Math.min(rows.length, cur * per + per)} of ${rows.length}` : '0 of 0'}</span>
      <button className="btn sm g ic" aria-label="Previous page" disabled={cur === 0} onClick={() => setPage(cur - 1)}><Icon name="chevl" size="s" /></button>
      <button className="btn sm g ic" aria-label="Next page" disabled={cur >= pages - 1} onClick={() => setPage(cur + 1)}><Icon name="chevr" size="s" /></button>
    </div>
    {copyOf && <CopyModal row={copyOf} names={data.items.filter(i => i.kind === copyOf.kind).map(i => i.name.toLowerCase())} onClose={() => setCopyOf(null)}
      onDone={(id) => { setCopyOf(null); reload(); setOpen({ kind: copyOf.kind, id }) }} />}
    {del && <Modal title={`Delete ${LABEL[del.kind].toLowerCase()} template`} onClose={() => setDel(null)} footer={<><button className="btn" onClick={() => setDel(null)}>Cancel</button>
      <button className="btn p" style={{ background: 'var(--bad)' }} onClick={async () => { if (await run(() => api.del(`/admin/template-library/${del.kind}/${del.id}`).then(() => true), 'Template deleted')) { setDel(null); reload() } }}><Icon name="trash" />Delete</button></>}>
      <p>Delete <b>{del.name}</b> and its {del.lines} {del.kind === 'expenses' ? 'items' : 'lines'}? Projects that already used it keep their own copy.{del.kind === 'general-scope' && del.isDefault ? ' New projects will start from your next general scope template.' : ''}</p></Modal>}
  </div>
}

function CopyModal({ row, names, onClose, onDone }: { row: TplRow; names: string[]; onClose(): void; onDone(id: number): void }) {
  const { run, busy } = useAction()
  let n = 2, guess = `${row.name} (copy)`; while (names.includes(guess.toLowerCase())) guess = `${row.name} (copy ${n++})`
  const [name, setName] = useState(guess)
  async function save() {
    const d = await run(() => api.post<{ template: TplRow }>(`/admin/template-library/${row.kind}`, { name, copyFromId: row.id, csiCode: row.csiCode, area: row.area, divisionId: row.divisionId ?? 0, description: row.description ?? '' }), 'Template copied')
    if (d) onDone(d.template.id)
  }
  return <Modal title={`Copy "${row.name}"`} onClose={onClose} footer={<><button className="btn" onClick={onClose}>Cancel</button><button className="btn p" disabled={busy || !name.trim()} onClick={save}><Icon name="copy" />Copy</button></>}>
    <div className="field"><label>New template name</label><input className="inp" autoFocus value={name} onChange={e => setName(e.target.value)} onKeyDown={e => e.key === 'Enter' && save()} /></div>
  </Modal>
}

// ------------------------------------------------------------------ editor
interface Detail { template: TplRow; lines: Omit<TLine, 'key'>[] }
const DES: Record<string, [string, string]> = { included: ['✓ Included', 'in'], excluded: ['✕ Excluded', 'ex'], price: ['$ Price', 'pr'], text: ['Text', 'tx'] }
const QK: Record<string, string> = { assumption: 'Assumption', exclusion: 'Exclusion', qualification: 'Qualification' }
const yes = (v: string) => /^(y|yes|true|1|x|✓|on|billable|excluded)$/i.test(v.trim())

function TemplateEditor({ kind, id, lib, onClose, onOpen }: { kind: TplKind; id: number | null; lib: Lib; onClose(): void; onOpen(kind: TplKind, id: number): void }) {
  const { run, busy } = useAction(); const toast = useToast(); const lk = useLookups()
  const { data, error } = useQuery({ queryKey: ['admin', 'template', kind, id], queryFn: () => api.get<Detail>(`/admin/template-library/${kind}/${id}`), enabled: id != null, staleTime: 0, gcTime: 0 })
  const [head, setHead] = useState<{ name: string; description: string; divisionId: number; csiCode: string; area: string; isActive: boolean; isDefault: boolean } | null>(null)
  const [lines, setLines] = useState<TLine[] | null>(null); const [rev, setRev] = useState(0); const [dirty, setDirty] = useState(false)
  const [sel, setSel] = useState<Set<number>>(new Set()); const [q, setQ] = useState(''); const [ctx, setCtx] = useState<{ x: number; y: number; items: CtxItem[] } | null>(null)
  const [pickFrom, setPickFrom] = useState(false); const [confirmDel, setConfirmDel] = useState(false); const [leave, setLeave] = useState(false)
  const loaded = useRef(false)
  useEffect(() => {
    if (id == null && !loaded.current) {
      loaded.current = true
      setHead({ name: '', description: '', divisionId: 0, csiCode: '', area: '', isActive: true, isDefault: false })
      setLines(Array.from({ length: 10 }, () => blank(kind)))
    } else if (data && !loaded.current) {
      loaded.current = true; const t = data.template
      setHead({ name: t.name, description: t.description ?? '', divisionId: t.divisionId ?? 0, csiCode: t.csiCode ?? '', area: t.area ?? '', isActive: t.isActive !== false, isDefault: !!t.isDefault })
      setLines(data.lines.map(l => ({ ...l, key: seq++ }))); setRev(t.rowRev)
    }
  }, [data, id, kind])
  // columns stay the same object while typing (rebuilding them mid-edit makes the grid drop the next keystrokes);
  // what changes per edit (row numbers, ticked rows, known units) is read through refs
  const numRef = useRef(new Map<number, number>()); const selRef = useRef(sel); selRef.current = sel
  const unitsRef = useRef(new Set<string>()); unitsRef.current = new Set((lk.data?.units ?? []).map(u => u.uomCode.toLowerCase()))
  const unitsKey = (lk.data?.units ?? []).length
  const scopeLike = kind === 'trade-scope' || kind === 'general-scope'
  const cell = (h: H, v: string) => h('span', { class: 'tx' }, v)
  const cols = useMemo<GCol<TLine>[]>(() => [
    { prop: 'sel', name: '', size: 34, pin: 'start', value: () => '', show: (r, h) => h('input', { type: 'checkbox', checked: selRef.current.has(r.key), 'aria-label': 'Select row' }) },
    { prop: 'no', name: '#', size: 50, pin: 'start', drag: () => true, value: r => r.isHeading ? '' : numRef.current.get(r.key) ?? '', cls: () => 'code' },
    ...(kind === 'general-scope' || kind === 'expenses' ? [{ prop: 'section', name: kind === 'expenses' ? 'Category' : 'Section', size: 170, edit: true, value: (r: TLine) => r.section ?? '' } as GCol<TLine>] : []),
    ...(kind === 'clarifications' ? [{ prop: 'kind', name: 'Type', size: 130, edit: true, value: (r: TLine) => QK[r.kind ?? 'qualification'], show: (r: TLine, h: H) => h('span', { class: `tag ${r.kind === 'exclusion' ? 'r' : r.kind === 'assumption' ? 'b' : 'n'}` }, QK[r.kind ?? 'qualification']) } as GCol<TLine>] : []),
    { prop: 'text', name: kind === 'trade-scope' ? 'Item' : kind === 'general-scope' ? 'Description' : kind === 'clarifications' ? 'Clarification' : 'Expense', size: kind === 'expenses' ? 300 : 520, edit: true,
      cls: r => `itm ind${Math.min(6, r.indent ?? 0)}`, show: (r, h) => [r.indent ? h('span', { class: 'indm' }, '↳') : null, r.text ? cell(h, r.text) : h('span', { class: 'mut' }, r.isHeading ? 'Header text' : 'Type here or paste from Excel')] },
    ...(scopeLike ? [
      { prop: 'desired', name: 'Desired scope', size: 130, edit: (r: TLine) => !r.isHeading, value: (r: TLine) => r.desired ? DES[r.desired][0].replace(/^[✓✕$] /, '') : '',
        show: (r: TLine, h: H) => r.isHeading ? '' : r.desired ? h('span', { class: `ch ${DES[r.desired][1]}` }, DES[r.desired][0]) : h('span', { class: 'mut' }, '–') },
      { prop: 'skip', name: 'Excluded from adj.', size: 140, align: 'c', edit: (r: TLine) => !r.isHeading, value: (r: TLine) => r.skipInAdjustments ? 'Yes' : '',
        show: (r: TLine, h: H) => r.isHeading ? '' : h('input', { type: 'checkbox', checked: !!r.skipInAdjustments, 'aria-label': 'Excluded from adjustments' }) },
    ] as GCol<TLine>[] : []),
    ...(kind === 'expenses' ? [
      { prop: 'csiCode', name: 'CSI code', size: 110, edit: true, value: (r: TLine) => r.csiCode ?? '', cls: () => 'code' },
      { prop: 'qty', name: 'Qty', size: 80, align: 'r', edit: true, value: (r: TLine) => r.qty ?? '' },
      { prop: 'uom', name: 'Unit', size: 80, edit: true, value: (r: TLine) => r.uom ?? '', cls: (r: TLine) => r.uom && !unitsRef.current.has(r.uom.toLowerCase()) ? 'miss' : undefined, tip: (r: TLine) => r.uom && !unitsRef.current.has(r.uom.toLowerCase()) ? 'Unknown unit' : undefined },
      { prop: 'rate', name: 'Rate', size: 110, align: 'r', edit: true, value: (r: TLine) => r.rate ?? '' },
      { prop: 'total', name: 'Total', size: 120, align: 'r', value: (r: TLine) => r.qty != null && r.rate != null ? money(r.qty * r.rate, 2) : '' },
      { prop: 'billable', name: 'Billable', size: 80, align: 'c', edit: true, value: (r: TLine) => r.isBillable === false ? 'No' : 'Yes',
        show: (r: TLine, h: H) => h('input', { type: 'checkbox', checked: r.isBillable !== false, 'aria-label': 'Billable' }) },
    ] as GCol<TLine>[] : []),
  ], [kind, unitsKey]) // eslint-disable-line react-hooks/exhaustive-deps
  if (error) return <Failed error={error} />
  if (!head || !lines) return <Loading what="the template" />

  const set = (f: (ls: TLine[]) => TLine[]) => { setLines(ls => f(ls!)); setDirty(true) }
  const setH = (p: Partial<typeof head>) => { setHead({ ...head, ...p }); setDirty(true) }
  // a new array whenever lines, search or ticked rows change, so the grid redraws (checkboxes, row numbers)
  const shown = q ? lines.filter(l => l.isHeading || `${l.section ?? ''} ${l.text} ${l.csiCode ?? ''}`.toLowerCase().includes(q.toLowerCase())) : lines
  const selView = selCache(shown, sel)
  const numbered = lines.filter(l => !l.isHeading); numRef.current = new Map(numbered.map((l, i) => [l.key, i + 1]))
  const filled = lines.filter(l => l.text.trim()).length

  function insertAt(row: TLine | null, n: number, after = true, heading = false) {
    set(ls => { const i = row ? ls.indexOf(row) : ls.length - 1; const at = after ? i + 1 : Math.max(0, i)
      const add = Array.from({ length: n }, () => ({ ...blank(kind, row ?? ls[ls.length - 1]), isHeading: heading || undefined, text: heading ? 'New heading' : '' }))
      return [...ls.slice(0, at), ...add, ...ls.slice(at)] })
  }
  const patch = (keys: number[], p: Partial<TLine> | ((l: TLine) => Partial<TLine>)) => set(ls => ls.map(l => keys.includes(l.key) ? { ...l, ...(typeof p === 'function' ? p(l) : p) } : l))
  const remove = (keys: number[]) => { set(ls => ls.filter(l => !keys.includes(l.key))); setSel(new Set()) }
  const move = (r: TLine, dir: -1 | 1) => set(ls => { const i = ls.indexOf(r), j = i + dir; if (j < 0 || j >= ls.length) return ls; const n = [...ls]; [n[i], n[j]] = [n[j], n[i]]; return n })

  function edit(changes: GridEdit<TLine>[]) {
    const byKey = new Map<number, Partial<TLine>>()
    for (const c of changes) {
      const p = byKey.get(c.row.key) ?? {}; const v = c.value
      if (c.prop === 'text') p.text = v
      else if (c.prop === 'section') p.section = v
      else if (c.prop === 'csiCode') p.csiCode = v.trim() || null
      else if (c.prop === 'qty') p.qty = pasteNum(v)
      else if (c.prop === 'rate') p.rate = pasteNum(v)
      else if (c.prop === 'uom') { const u = v.trim(); const m = (lk.data?.units ?? []).find(x => x.uomCode.toLowerCase() === u.toLowerCase() || x.uomName.toLowerCase() === u.toLowerCase()); p.uom = u ? (m?.uomCode ?? u) : null; if (u && !m) toast(`"${u}" isn't one of your units. Pick one like ${(lk.data?.units ?? []).slice(0, 4).map(x => x.uomCode).join(', ')}.`, 'alert') }
      else if (c.prop === 'desired') { const d = Object.keys(DES).find(k => k === v.trim().toLowerCase().replace(/^[✓✕$]\s*/, '')); if (v.trim() && !d) toast(`Desired scope "${v}" should be Included, Excluded, Price or Text`, 'alert'); else p.desired = d ?? null }
      else if (c.prop === 'skip') p.skipInAdjustments = yes(v)
      else if (c.prop === 'billable') p.isBillable = !v.trim() ? true : yes(v)
      else if (c.prop === 'kind') { const k = Object.keys(QK).find(x => x.startsWith(v.trim().toLowerCase().slice(0, 4))); if (v.trim() && !k) toast(`Type "${v}" should be Assumption, Exclusion or Qualification`, 'alert'); else p.kind = k ?? 'qualification' }
      byKey.set(c.row.key, p)
    }
    set(ls => ls.map(l => byKey.has(l.key) ? { ...l, ...byKey.get(l.key) } : l))
  }


  function menu(e: MouseEvent, r: TLine | null) {
    if (!r) return
    const keys = sel.has(r.key) && sel.size > 1 ? [...sel] : [r.key]
    const items: CtxItem[] = [
      { label: 'Insert row', icon: 'plus', onClick: () => insertAt(r, 1) }, { label: 'Insert 10 rows', icon: 'plus', onClick: () => insertAt(r, 10) }, { label: 'Insert 50 rows', icon: 'plus', onClick: () => insertAt(r, 50) },
      { label: 'Insert row above', onClick: () => insertAt(r, 1, false) },
      ...(scopeLike ? [{ label: 'Insert header row', icon: 'list', onClick: () => insertAt(r, 1, true, true) },
        { label: 'Change to header row', onClick: () => patch(keys, { isHeading: true, desired: null }), disabled: !!r.isHeading }, { label: 'Change to normal row', onClick: () => patch(keys, { isHeading: false }), disabled: !r.isHeading }] : []),
      null,
      { label: 'Move up', icon: 'up', onClick: () => move(r, -1), disabled: lines!.indexOf(r) === 0 }, { label: 'Move down', icon: 'down', onClick: () => move(r, 1), disabled: lines!.indexOf(r) === lines!.length - 1 },
      ...(scopeLike ? [null,
        { label: 'Indent Right', icon: 'indent', onClick: () => patch(keys, l => ({ indent: Math.min(6, (l.indent ?? 0) + 1) })), disabled: (r.indent ?? 0) >= 6 },
        { label: 'Indent Left', icon: 'outdent', onClick: () => patch(keys, l => ({ indent: Math.max(0, (l.indent ?? 0) - 1) })), disabled: !r.indent },
        { label: 'Exclude from Adjustments', onClick: () => patch(keys, { skipInAdjustments: true }), disabled: !!r.skipInAdjustments || !!r.isHeading },
        { label: 'Include in Adjustments', onClick: () => patch(keys, { skipInAdjustments: false }), disabled: !r.skipInAdjustments },
        ...Object.entries(DES).map(([k, [l]]) => ({ label: `Desired: ${l.replace(/^[✓✕$] /, '')}`, onClick: () => patch(keys, { desired: k }), disabled: !!r.isHeading }))] as CtxItem[] : []),
      ...(kind === 'clarifications' ? [null, ...Object.entries(QK).map(([k, l]) => ({ label: `Type: ${l}`, onClick: () => patch(keys, { kind: k }) }))] as CtxItem[] : []),
      null, { label: keys.length > 1 ? `Delete ${keys.length} rows` : 'Delete', icon: 'x', danger: true, onClick: () => remove(keys) }]
    setCtx({ x: e.clientX, y: e.clientY, items })
  }
  function click(r: TLine, prop: string) {
    if (prop === 'sel') setSel(s => { const n = new Set(s); n.has(r.key) ? n.delete(r.key) : n.add(r.key); return n })
    else if (prop === 'skip' && !r.isHeading) patch([r.key], { skipInAdjustments: !r.skipInAdjustments })
    else if (prop === 'billable') patch([r.key], { isBillable: r.isBillable === false })
  }

  async function save() {
    if (!head!.name.trim()) { toast('Template name is required.', 'alert'); return }
    if (kind === 'trade-scope' && !head!.csiCode.trim()) { toast('Pick the CSI code this trade scope template is for.', 'alert'); return }
    if (kind === 'expenses' && !head!.area) { toast('Pick the bid section: Project overheads or Precon services.', 'alert'); return }
    const body = { name: head!.name, description: head!.description, divisionId: head!.divisionId, csiCode: head!.csiCode || undefined, area: head!.area || undefined,
      isActive: head!.isActive, isDefault: head!.isDefault, rowRev: rev, lines: lines!.map(({ key: _k, ...l }) => l) }
    const d = id == null ? await run(() => api.post<Detail>(`/admin/template-library/${kind}`, body), 'Template created')
                         : await run(() => api.put<Detail>(`/admin/template-library/${kind}/${id}`, body), 'Template saved')
    if (!d) return
    setDirty(false); setRev(d.template.rowRev); setLines(d.lines.map(l => ({ ...l, key: seq++ })))
    if (id == null) onOpen(kind, d.template.id)
  }
  async function removeTemplate() {
    if (id == null) { onClose(); return }
    if (await run(() => api.del(`/admin/template-library/${kind}/${id}`).then(() => true), 'Template deleted')) onClose()
  }
  const csi = lk.data?.csiCodes ?? []
  const csiTitle = csi.find(c => c.csiCode === head.csiCode.trim())?.codeTitle

  return <div className="tedit" data-was={`${LABEL[kind]} template`}>
    <div className="tb" style={{ border: 0, padding: '0 0 10px' }}>
      <button className="btn sm g" onClick={() => dirty ? setLeave(true) : onClose()}><Icon name="chevl" size="s" />Templates</button>
      <h3 style={{ margin: 0 }}>{id == null ? `New ${LABEL[kind].toLowerCase()} template` : head.name || 'Template'}</h3>
      <span className={`tag ${BADGE[kind][0]}`}><Icon name={BADGE[kind][1]} size="s" />{LABEL[kind]}</span>
      {dirty && <span className="tag y">Unsaved changes</span>}
      <span className="sp" />
      {id != null && <button className="btn sm" style={{ color: 'var(--bad)' }} onClick={() => setConfirmDel(true)}><Icon name="trash" size="s" />Delete</button>}
      <button className="btn sm" onClick={() => dirty ? setLeave(true) : onClose()}>Cancel</button>
      <button className="btn p sm" disabled={busy || (!dirty && id != null)} onClick={save}><Icon name="check" size="s" />Save</button>
    </div>
    <div className="card tform"><div className="tgrid">
      <div className="field"><label>Template name *</label><input className="inp" autoFocus={id == null} value={head.name} maxLength={200} onChange={e => setH({ name: e.target.value })} /></div>
      <div className="field"><label>Business unit</label><select className="inp" value={head.divisionId} onChange={e => setH({ divisionId: +e.target.value })}><option value={0}>Any</option>
        {lib.divisions.map(d => <option key={d.divisionId} value={d.divisionId}>{d.divisionName}</option>)}</select></div>
      {kind === 'trade-scope' && <div className="field"><label>CSI code *</label><input className="inp code" list="tpl-csi" placeholder="e.g. 08 44 00" value={head.csiCode} onChange={e => setH({ csiCode: e.target.value })} />
        <datalist id="tpl-csi">{csi.map(c => <option key={c.codeId} value={c.csiCode}>{c.codeTitle}</option>)}</datalist><small>{csiTitle ?? (head.csiCode ? 'Not a known CSI code' : '')}</small></div>}
      {kind === 'expenses' && <div className="field"><label>Bid section *</label><Seg value={head.area} onChange={area => setH({ area })} items={[['genreq', 'Project overheads'], ['precon', 'Precon services']]} /></div>}
      <div className="field wide"><label>Description</label><textarea className="inp" rows={2} value={head.description} onChange={e => setH({ description: e.target.value })} /></div>
      <div className="field">{(kind === 'trade-scope' || kind === 'clarifications') && <Toggle label={head.isActive ? 'Active: offered on projects' : 'Inactive: hidden on projects'} on={head.isActive} onChange={isActive => setH({ isActive })} />}
        {kind === 'general-scope' && <label className="check" style={{ fontSize: 12 }}><input type="checkbox" checked={head.isDefault} disabled={head.isDefault && id != null && !!data?.template.isDefault} onChange={e => setH({ isDefault: e.target.checked })} />New projects start from this one</label>}
        {kind === 'expenses' && <label className="check" style={{ fontSize: 12 }}><input type="checkbox" checked={head.isDefault} onChange={e => setH({ isDefault: e.target.checked })} />Add to every new project</label>}</div>
    </div></div>
    <div className="card" style={{ marginTop: 12 }}>
      <div className="tb" style={{ flexWrap: 'wrap', gap: 8 }}>
        <b>{kind === 'expenses' ? 'Expense items' : kind === 'clarifications' ? 'Clarifications' : 'Scope items'}</b><span className="muted" style={{ fontSize: 12 }}>{filled} {kind === 'expenses' ? 'item' : 'line'}{filled === 1 ? '' : 's'} · right-click a row for more · paste straight from Excel</span>
        <span className="sp" />
        <label className="sbox srch3" style={{ width: 220 }}><Icon name="search" size="s" /><input placeholder="Search" value={q} onChange={e => setQ(e.target.value)} /></label>
        <button className="btn sm" onClick={() => setPickFrom(true)} data-was={kind === 'expenses' ? 'Copy Items From Template' : 'Template'}><Icon name="copy" size="s" />Copy from template</button>
        <button className="btn sm" onClick={() => insertAt(null, 1)}><Icon name="plus" size="s" />Add row</button>
        <button className="btn sm" onClick={() => insertAt(null, 10)}>+10</button>
      </div>
      {sel.size > 0 && <div className="tb bulkbar" style={{ margin: '0 12px 8px' }}><b>{sel.size} selected</b>
        <button className="btn sm" onClick={() => setSel(new Set())}>Deselect</button>
        {scopeLike && <><button className="btn sm" onClick={() => patch([...sel], l => ({ indent: Math.max(0, (l.indent ?? 0) - 1) }))}><Icon name="outdent" size="s" />Indent left</button>
          <button className="btn sm" onClick={() => patch([...sel], l => ({ indent: Math.min(6, (l.indent ?? 0) + 1) }))}><Icon name="indent" size="s" />Indent right</button></>}
        <button className="btn sm" style={{ color: 'var(--bad)' }} onClick={() => remove([...sel])}><Icon name="trash" size="s" />Delete</button></div>}
      <DataGrid<TLine> className="tpl" rows={selView} rowKey={r => r.key} cols={cols} onEdit={edit} onMenu={menu} onCellClick={click} height="calc(100vh - 420px)" autoHeight
        rowCls={r => [r.isHeading ? 'grp' : '', sel.has(r.key) ? 'on' : '', r.skipInAdjustments ? 'exrow' : ''].join(' ')}
        onRowMove={(r, before) => set(ls => { const n = ls.filter(x => x !== r); const i = before ? n.indexOf(before) : n.length; n.splice(i < 0 ? n.length : i, 0, r); return n })} />
    </div>
    {ctx && <ContextMenu x={ctx.x} y={ctx.y} items={ctx.items} onClose={() => setCtx(null)} />}
    {pickFrom && <CopyFrom kind={kind} lib={lib} exclude={id} onClose={() => setPickFrom(false)} onPick={(ls, mode) => {
      setPickFrom(false); const add = ls.map(l => ({ ...l, key: seq++ }))
      set(cur => mode === 'replace' ? add : [...cur.filter(l => l.text.trim() || l.isHeading), ...add]); toast(`${ls.length} line${ls.length === 1 ? '' : 's'} ${mode === 'replace' ? 'copied in (replaced)' : 'added'} · Save to keep them`)
    }} />}
    {confirmDel && <Modal title="Delete template" onClose={() => setConfirmDel(false)} footer={<><button className="btn" onClick={() => setConfirmDel(false)}>Cancel</button>
      <button className="btn p" style={{ background: 'var(--bad)' }} disabled={busy} onClick={removeTemplate}><Icon name="trash" />Delete</button></>}>
      <p>Delete <b>{head.name}</b>? Projects that already used it keep their own copy.</p></Modal>}
    {leave && <Modal title="Leave without saving?" onClose={() => setLeave(false)} footer={<><button className="btn" onClick={() => setLeave(false)}>Keep editing</button>
      <button className="btn" onClick={onClose}>Discard changes</button><button className="btn p" disabled={busy} onClick={async () => { await save(); setLeave(false) }}><Icon name="check" />Save</button></>}>
      <p>You have changes to this template that aren't saved yet.</p></Modal>}
  </div>
}

// the grid only redraws when it gets a new rows array: hand it a new one when ticked rows change, the same one otherwise
const selMemo = new WeakMap<TLine[], { sel: Set<number>; arr: TLine[] }>()
function selCache(rows: TLine[], sel: Set<number>) {
  const hit = selMemo.get(rows); if (hit && hit.sel === sel) return hit.arr
  const arr = rows.slice(); selMemo.set(rows, { sel, arr }); return arr
}

function CopyFrom({ kind, lib, exclude, onClose, onPick }: { kind: TplKind; lib: Lib; exclude: number | null; onClose(): void; onPick(lines: Omit<TLine, 'key'>[], mode: 'append' | 'replace'): void }) {
  const opts = lib.items.filter(i => i.kind === kind && i.id !== exclude)
  const [pick, setPick] = useState<number | null>(opts[0]?.id ?? null)
  const { data } = useQuery({ queryKey: ['admin', 'template', kind, pick, 'preview'], queryFn: () => api.get<Detail>(`/admin/template-library/${kind}/${pick}`), enabled: pick != null })
  return <Modal wide title={`Copy lines from another ${LABEL[kind].toLowerCase()} template`} onClose={onClose} footer={<><button className="btn" onClick={onClose}>Cancel</button>
    <button className="btn" disabled={!data?.lines.length} onClick={() => onPick(data!.lines, 'replace')}>Replace all lines</button>
    <button className="btn p" disabled={!data?.lines.length} onClick={() => onPick(data!.lines, 'append')}><Icon name="plus" />Add to the end</button></>}>
    {!opts.length ? <p className="muted">There's no other {LABEL[kind].toLowerCase()} template yet.</p> : <>
      <div className="field"><label>Template</label><select className="inp" value={pick ?? ''} onChange={e => setPick(+e.target.value)}>{opts.map(o => <option key={o.id} value={o.id}>{o.name}{o.csiCode ? ` · ${o.csiCode}` : ''}{o.area ? ` · ${AREA[o.area]}` : ''} ({o.lines})</option>)}</select></div>
      <div className="gw" style={{ maxHeight: 360, overflow: 'auto', marginTop: 10 }}><table className="dg" style={{ width: '100%' }}><tbody>
        {!data ? <tr><td className="mut">Loading…</td></tr> : data.lines.map((l, i) => <tr key={i} className={l.isHeading ? 'grp' : ''}>
          <td className="mut" style={{ width: 140 }}>{l.section ?? (l.kind ? QK[l.kind] : '')}</td><td style={{ whiteSpace: 'normal', paddingLeft: 8 + (l.indent ?? 0) * 16 }}>{l.text}</td>
          <td style={{ width: 110 }}>{l.desired ? DES[l.desired][0] : kind === 'expenses' ? [l.qty, l.uom, l.rate != null ? money(l.rate, 2) : ''].filter(x => x != null && x !== '').join(' ') : ''}</td></tr>)}
      </tbody></table></div></>}
  </Modal>
}

