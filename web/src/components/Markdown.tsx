// Small Markdown renderer for assistant answers: headings, paragraphs, **bold**, *italic*, `code`,
// fenced code blocks, bullet/numbered lists, tables and [n] source markers.
// Builds React elements only (no innerHTML), so text from the model can never inject markup.
import { Fragment, type ReactNode } from 'react'

const INLINE = /(\*\*[^*]+\*\*|`[^`]+`|\*[^*\s][^*]*\*|_[^_\s][^_]*_|\[\d{1,2}\])/g

function inline(text: string, key: string): ReactNode[] {
  const out: ReactNode[] = []
  let last = 0; let i = 0
  for (const m of text.matchAll(INLINE)) {
    const t = m[0]; const at = m.index ?? 0
    if (at > last) out.push(text.slice(last, at))
    const k = `${key}-${i++}`
    if (t.startsWith('**')) out.push(<strong key={k}>{t.slice(2, -2)}</strong>)
    else if (t.startsWith('`')) out.push(<code key={k}>{t.slice(1, -1)}</code>)
    else if (t.startsWith('[')) out.push(<sup key={k} className="mdref">{t.slice(1, -1)}</sup>)
    else out.push(<em key={k}>{t.slice(1, -1)}</em>)
    last = at + t.length
  }
  if (last < text.length) out.push(text.slice(last))
  return out
}

const isTableRow = (l: string) => /^\s*\|.*\|\s*$/.test(l)
const isDivider = (l: string) => /^\s*\|?\s*:?-{2,}:?\s*(\|\s*:?-{2,}:?\s*)*\|?\s*$/.test(l)
const cells = (l: string) => l.trim().replace(/^\|/, '').replace(/\|$/, '').split('|').map(c => c.trim())
const numeric = (c: string) => /^[-+(]?\$?[\d,]+(\.\d+)?%?\)?$/.test(c.replace(/\*\*/g, ''))

export function Markdown({ text }: { text: string }) {
  const lines = text.replace(/\r/g, '').split('\n')
  const blocks: ReactNode[] = []
  let i = 0; let n = 0
  while (i < lines.length) {
    const line = lines[i]
    const key = `b${n++}`
    if (!line.trim()) { i++; continue }

    if (line.trim().startsWith('```')) {                       // fenced code
      const body: string[] = []; i++
      while (i < lines.length && !lines[i].trim().startsWith('```')) body.push(lines[i++])
      i++
      blocks.push(<pre key={key}><code>{body.join('\n')}</code></pre>); continue
    }
    const h = /^(#{1,4})\s+(.*)$/.exec(line)                    // heading
    if (h) { const level = Math.min(h[1].length + 2, 6); const Tag = `h${level}` as 'h3'; blocks.push(<Tag key={key}>{inline(h[2], key)}</Tag>); i++; continue }

    if (isTableRow(line) && i + 1 < lines.length && isDivider(lines[i + 1])) {   // table
      const head = cells(line); i += 2
      const rows: string[][] = []
      while (i < lines.length && isTableRow(lines[i])) rows.push(cells(lines[i++]))
      blocks.push(<div className="mdtable" key={key}><table>
        <thead><tr>{head.map((c, j) => <th key={j}>{inline(c, `${key}h${j}`)}</th>)}</tr></thead>
        <tbody>{rows.map((r, ri) => <tr key={ri}>{head.map((_, j) => <td key={j} className={numeric(r[j] ?? '') ? 'n' : undefined}>{inline(r[j] ?? '', `${key}r${ri}c${j}`)}</td>)}</tr>)}</tbody>
      </table></div>); continue
    }
    if (/^\s*([-*•]|\d+[.)])\s+/.test(line)) {                // list (bullets or numbers)
      const ordered = /^\s*\d+[.)]\s+/.test(line)
      const items: string[] = []
      while (i < lines.length && /^\s*([-*•]|\d+[.)])\s+/.test(lines[i])) {
        let item = lines[i++].replace(/^\s*([-*•]|\d+[.)])\s+/, '')
        while (i < lines.length && /^\s{2,}\S/.test(lines[i]) && !/^\s*([-*•]|\d+[.)])\s+/.test(lines[i])) item += ' ' + lines[i++].trim()
        items.push(item)
      }
      const List = ordered ? 'ol' : 'ul'
      blocks.push(<List key={key}>{items.map((it, j) => <li key={j}>{inline(it, `${key}i${j}`)}</li>)}</List>); continue
    }
    // paragraph: always takes the current line, so a line no rule above claimed (e.g. a table header row
    // whose |---| divider hasn't streamed in yet) can never stall this loop
    const para: string[] = [lines[i++]]
    while (i < lines.length && lines[i].trim() && !isTableRow(lines[i]) && !/^(#{1,4})\s/.test(lines[i]) && !lines[i].trim().startsWith('```') && !/^\s*([-*•]|\d+[.)])\s+/.test(lines[i])) para.push(lines[i++])
    blocks.push(<p key={key}>{para.map((l, j) => <Fragment key={j}>{j > 0 && <br />}{inline(l, `${key}p${j}`)}</Fragment>)}</p>)
  }
  return <div className="md">{blocks}</div>
}
