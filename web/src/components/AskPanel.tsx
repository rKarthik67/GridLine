// "Ask Preconic" chat drawer (plan doc 08 §13): streamed Q&A scoped to the project/page/trade the
// user has open, Markdown answers, clickable citations, chat history (open, pin, rename, delete),
// and thumbs up/down saved to ai.feedback. The conversation itself lives in ai/useChatStream's store,
// so it keeps going (and is still there) after the panel is closed or the user moves to another page.
import { Component, memo, useEffect, useRef, useState, type ReactNode } from 'react'
import { useNavigate } from 'react-router'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { Drawer } from './ui'
import { Icon } from './Icon'
import { Markdown } from './Markdown'
import { ErrorBoundary } from './ErrorBoundary'
import { useToast } from '../app/toast'
import { useChatStream, newChat, type ChatMessage } from '../ai/useChatStream'
import { chatHistory, type ChatContext, type ChatSessionSummary } from '../ai/client'
import { PROJECT_PAGES } from '../app/pages'

export interface AskProject { projectId: number; no: string; name: string; versionNo?: number }

/** Readable text for the "scoped to" chip, e.g. "Harborview Mixed-Use Tower · v1 · Scope match". */
function describeContext(ctx: ChatContext, project?: AskProject): string {
  const parts: string[] = []
  if (project) parts.push(project.name)
  if (ctx.versionNo != null) parts.push(`v${ctx.versionNo}`)
  if (ctx.page) parts.push(PROJECT_PAGES.find(p => p.key === ctx.page)?.label ?? ctx.page)
  if (ctx.tradeId != null) parts.push('selected trade')
  return parts.join(' \u00b7 ')
}

/** Starter questions for the page the user is on (HPM demo-style chips). */
function suggestions(page?: string, hasProject?: boolean): string[] {
  if (!hasProject) return ['Which projects are bidding right now?', 'What does Scope match do?', 'How is the carried value of a trade decided?']
  switch (page) {
    case 'price-roll-up': return ['What is the total for this version?', 'What drives the fee?', 'Which trades are over budget?']
    case 'bid-board': return ['Which trades are over budget?', 'Which trades have no carried bid yet?', 'Who is the low bidder on the biggest trade?']
    case 'scope-match': return ['Why is this trade carried at this bidder?', 'Which bidders excluded items in this trade?', 'Compare the bidders on this trade']
    case 'crew-plan': return ['Who is on the crew plan and what does it cost?', 'Is any crew member over the quoted amount?']
    case 'alternates': return ['List the alternates and their amounts', 'Which VE options save the most?']
    default: return ['How is this project doing?', 'What is the total for this version?', 'Which trades are over budget?']
  }
}

const ago = (iso: string) => {
  const d = Date.now() - Date.parse(iso); const m = Math.round(d / 60000)
  if (m < 1) return 'just now'; if (m < 60) return `${m} min ago`; const h = Math.round(m / 60); if (h < 24) return `${h} h ago`
  const days = Math.round(h / 24); return days < 7 ? `${days} d ago` : new Date(iso).toLocaleDateString()
}

export function AskPanel({ onClose, context, project }: { onClose(): void; context?: ChatContext; project?: AskProject }) {
  const chat = useChatStream()
  const [text, setText] = useState('')
  const [contextOn, setContextOn] = useState(true)
  const [view, setView] = useState<'chat' | 'history'>('chat')
  const listRef = useRef<HTMLDivElement>(null)
  // Follow new text only while the user is at (or near) the bottom; scrolling up to read stops the jump.
  const stickRef = useRef(true)
  const inputRef = useRef<HTMLTextAreaElement>(null)
  const qc = useQueryClient()
  const hasContext = !!context && context.projectId != null

  // Re-show the chip whenever the page context changes, even if dismissed for an earlier question.
  useEffect(() => { setContextOn(true) }, [context?.projectId, context?.versionId, context?.page, context?.tradeId])
  useEffect(() => { if (stickRef.current) listRef.current?.scrollTo({ top: listRef.current.scrollHeight }) }, [chat.messages, view])
  useEffect(() => { if (view === 'chat') inputRef.current?.focus() }, [view])
  // A finished answer changes the history list (new conversation, new title, updated time).
  useEffect(() => { if (!chat.isStreaming) void qc.invalidateQueries({ queryKey: ['ai-sessions'] }) }, [chat.isStreaming, qc])

  function ask(value: string) {
    if (!value.trim() || chat.isStreaming) return
    setText('')
    stickRef.current = true
    chat.sendMessage(value, hasContext && contextOn ? context : undefined)
    setContextOn(true) // "remove for this question" only — reappears for the next one
  }

  return <Drawer onClose={onClose} resize={{ key: 'ask', defaultWidth: 560, min: 380 }} head={<>
    <span className="mark" style={{ width: 28, height: 28, borderRadius: 8 }}><Icon name="bulb" size="s" /></span>
    <div><h3>Ask Preconic</h3><div className="muted" style={{ fontSize: 12 }}>{view === 'history' ? 'Your conversations' : 'Answers link back to where the numbers came from'}</div></div>
    <div style={{ display: 'flex', gap: 4, marginLeft: 8 }}>
      <button className="btn g ic sm" aria-pressed={view === 'history'} onClick={() => setView(v => v === 'history' ? 'chat' : 'history')} title={view === 'history' ? 'Back to the conversation' : 'Chat history'}><Icon name="clock" size="s" /></button>
      <button className="btn g sm" onClick={() => { chat.newChat(); setView('chat') }} title="Start a new conversation"><Icon name="plus" size="s" />New chat</button>
    </div>
  </>}>
    <div className="askwrap"><ErrorBoundary where="Ask Preconic">
      {view === 'history'
        ? <History project={project} activeId={chat.sessionId} onOpen={id => { void chat.openSession(id); setView('chat') }} />
        : <>
          <div className="askmsgs" ref={listRef} onScroll={e => { const el = e.currentTarget; stickRef.current = el.scrollHeight - el.scrollTop - el.clientHeight < 80 }}>
            {chat.loading && <div style={{ alignSelf: 'center' }}><Thinking text="Loading conversation…" /></div>}
            {!chat.loading && !chat.messages.length && <div className="askempty">
              <Icon name="chat" />
              <p>{hasContext ? <>Ask about <b>{project?.name ?? 'this project'}</b> — scope, bids, pricing, crew — and get answers with links back to the screens they came from.</>
                : <>Ask about any of your projects, or how PreconicAI works. Open a project to ask about it directly.</>}</p>
              <div className="asksugg">{suggestions(context?.page, hasContext).map(s => <button key={s} className="btn sm" onClick={() => ask(s)}>{s}</button>)}</div>
            </div>}
            {chat.messages.map(m => <Message key={m.id} message={m} />)}
          </div>

          {hasContext && contextOn && <div className="askctx">
            <Icon name="target" size="s" /><span title="The assistant answers about what you have open">{describeContext(context!, project)}</span>
            <button className="btn g ic sm" onClick={() => setContextOn(false)} title="Ask this question without the open project" aria-label="Remove context"><Icon name="x" size="s" /></button>
          </div>}

          <div className="askbar">
            <textarea ref={inputRef} className="inp" placeholder={hasContext && contextOn ? `Ask about ${project?.name ?? 'this project'}\u2026` : 'Ask a question\u2026'} rows={2} value={text}
              onChange={e => setText(e.target.value)}
              onKeyDown={e => { if (e.key === 'Enter' && !e.shiftKey) { e.preventDefault(); ask(text) } }} />
            {chat.isStreaming
              ? <button className="btn ic" onClick={chat.cancel} title="Stop"><Icon name="x" /></button>
              : <button className="btn p ic" onClick={() => ask(text)} disabled={!text.trim()} title="Send (Enter)"><Icon name="send" /></button>}
          </div>
        </>}
    </ErrorBoundary></div>
  </Drawer>
}

function History({ project, activeId, onOpen }: { project?: AskProject; activeId: string; onOpen(id: string): void }) {
  const [scope, setScope] = useState<'project' | 'all'>(project ? 'project' : 'all')
  const pid = scope === 'project' ? project?.projectId : undefined
  const q = useQuery({ queryKey: ['ai-sessions', pid ?? 'all'], queryFn: () => chatHistory.list(pid) })
  const qc = useQueryClient(); const toast = useToast()
  const [editing, setEditing] = useState<string | null>(null); const [title, setTitle] = useState('')
  const refresh = () => qc.invalidateQueries({ queryKey: ['ai-sessions'] })
  const act = async (p: Promise<unknown>, msg?: string) => { try { await p; if (msg) toast(msg, 'check'); await refresh() } catch { toast('Couldn\u2019t update that conversation', 'alert') } }

  return <div className="askhist">
    {project && <div className="seg" style={{ margin: '0 0 10px' }}>
      <button aria-pressed={scope === 'project'} onClick={() => setScope('project')}>This project</button>
      <button aria-pressed={scope === 'all'} onClick={() => setScope('all')}>All conversations</button>
    </div>}
    {q.isLoading && <div className="muted">Loading…</div>}
    {q.isError && <div className="tag r">Couldn’t load your conversations.</div>}
    {q.data && !q.data.length && <div className="empty" style={{ padding: '24px 6px' }}><Icon name="clock" /><p>No conversations yet{scope === 'project' ? ' on this project' : ''}.</p></div>}
    {q.data?.map((s: ChatSessionSummary) => <div key={s.sessionId} className={`askhrow ${s.sessionId === activeId ? 'on' : ''}`}>
      {editing === s.sessionId
        ? <input className="inp sm" autoFocus value={title} onChange={e => setTitle(e.target.value)}
            onKeyDown={e => { if (e.key === 'Enter' && title.trim()) { setEditing(null); void act(chatHistory.rename(s.sessionId, title.trim())) } if (e.key === 'Escape') setEditing(null) }}
            onBlur={() => setEditing(null)} />
        : <button className="askhopen" onClick={() => onOpen(s.sessionId)} title="Open this conversation">
            <b>{s.pinned && <Icon name="pin" size="s" />}{s.title}</b>
            <span className="muted">{ago(s.updatedAt)} · {Math.ceil(s.messageCount / 2)} question{s.messageCount > 2 ? 's' : ''}</span>
          </button>}
      <div className="askhact">
        <button className="btn g ic sm" title="Rename" onClick={() => { setEditing(s.sessionId); setTitle(s.title) }}><Icon name="edit" size="s" /></button>
        <button className="btn g ic sm" aria-pressed={s.pinned} title={s.pinned ? 'Unpin' : 'Pin to the top'} onClick={() => act(chatHistory.pin(s.sessionId, !s.pinned))}><Icon name="pin" size="s" /></button>
        <button className="btn g ic sm" title="Delete" onClick={() => act(chatHistory.remove(s.sessionId).then(() => { if (s.sessionId === activeId) newChat() }), 'Conversation deleted')}><Icon name="trash" size="s" /></button>
      </div>
    </div>)}
  </div>
}

/** Animated "the assistant is working" line: bouncing dots + a shimmering status ("Thinking…", "Reading the Bid board…"). */
function Thinking({ text }: { text: string }) {
  return <div className="askthink" role="status" aria-live="polite">
    <span className="askdots" aria-hidden="true"><i /><i /><i /></span>
    <span className="askshimmer">{text}</span>
  </div>
}

/** Renders the answer as Markdown; if that ever throws on odd model output, shows the plain text instead of crashing the panel. */
class SafeMarkdown extends Component<{ text: string }, { failed: boolean }> {
  state = { failed: false }
  static getDerivedStateFromError() { return { failed: true } }
  componentDidCatch(error: Error) { console.error('[preconicai] answer could not be formatted; showing plain text', error) }
  render(): ReactNode { return this.state.failed ? <div style={{ whiteSpace: 'pre-wrap' }}>{this.props.text}</div> : <Markdown text={this.props.text} /> }
}

// memo: while an answer streams only that one message re-renders, not the whole conversation.
const Message = memo(function Message({ message }: { message: ChatMessage }) {
  const nav = useNavigate()
  const isUser = message.role === 'user'
  const working = !isUser && !!message.pending
  const cls = ['askmsg', isUser ? 'user' : 'assistant', working && !message.content ? 'thinking' : '', working && message.content ? 'streaming' : ''].filter(Boolean).join(' ')
  return <div className={cls}>
    {isUser && message.where && <div className="askwhere"><Icon name="target" size="s" />{message.where}</div>}
    <div className="bubble">
      {isUser ? message.content : message.content ? <SafeMarkdown text={message.content} /> : null}
      {working && (!message.content || message.status) && <Thinking text={message.status || 'Thinking\u2026'} />}
      {message.error && <div className="tag r" style={{ marginTop: 6 }}>{message.error}</div>}
    </div>
    {!!message.citations?.length && <div className="askcites">
      {message.citations.map(c => c.url.startsWith('/')
        ? <button key={c.url} className="askcite" onClick={() => nav(c.url)} title="Open this screen"><Icon name="link" size="s" />{c.label}</button>
        : <span key={c.url} className="askcite doc" title="From the PreconicAI documentation"><Icon name="book" size="s" />{c.label}</span>)}
    </div>}
    {!isUser && !message.pending && message.messageId && <FeedbackButtons messageId={message.messageId} rating={message.rating ?? null} />}
  </div>
})

function FeedbackButtons({ messageId, rating }: { messageId: number; rating: 1 | -1 | null }) {
  const toast = useToast(); const { rate } = useChatStream()
  async function pick(v: 1 | -1) {
    try { await rate(messageId, v); toast('Thanks for the feedback', v === 1 ? 'check' : 'note') }
    catch { toast('Couldn\u2019t save your feedback', 'alert') }
  }
  return <div className="askfb">
    <button className="btn g ic sm" aria-pressed={rating === 1} title="Good answer" onClick={() => pick(1)}><Icon name="up" size="s" /></button>
    <button className="btn g ic sm" aria-pressed={rating === -1} title="Not helpful" onClick={() => pick(-1)}><Icon name="down" size="s" /></button>
  </div>
}
