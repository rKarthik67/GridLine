// Chat state for the "Ask Preconic" panel.
//
// The conversation lives in a small module-level store (not component state), so it survives
// closing the panel and moving between pages/projects — the Shell (and the panel inside it) is
// re-mounted on some navigations. The active conversation id is also kept in sessionStorage, so a
// page reload re-opens the same conversation from the server (GET /api/ai/sessions/{id}).
import { useCallback, useEffect, useSyncExternalStore } from 'react'
import { chatHistory, streamChat, type ChatContext, type StoredMessage } from './client'
import { dedupeCitations, type Citation } from './citations'

export interface ChatMessage {
  id: string
  role: 'user' | 'assistant'
  content: string
  citations?: Citation[]
  error?: string
  pending?: boolean
  /** Transient "Reading the Bid board…" line while a tool runs; cleared once tokens start. */
  status?: string
  /** Server-assigned id (from the `done` event, or from history) — used for feedback. */
  messageId?: number
  rating?: 1 | -1 | null
  /** Where the user was when they asked (user messages from history), e.g. "Harborview Tower · Bid board". */
  where?: string
}

interface State { sessionId: string; messages: ChatMessage[]; isStreaming: boolean; loading: boolean; error?: string }

const KEY = 'preconicai.ai.session'
// crypto.randomUUID only exists on secure pages (https or localhost); fall back so plain-http hosts still work.
const newId = (): string => typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function'
  ? crypto.randomUUID()
  : 'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g, c => { const r = Math.random() * 16 | 0; return (c === 'x' ? r : (r & 3) | 8).toString(16) })

/** No bytes at all (not even a server keepalive) for this long = the answer is stuck: stop waiting. */
const IDLE_MS = 90_000
/** Tokens are applied to the transcript at most this often, so a long answer re-renders ~16x a second, not per token. */
const FLUSH_MS = 60
const readStored = () => { try { return sessionStorage.getItem(KEY) } catch { return null } }
const writeStored = (id: string | null) => { try { if (id) sessionStorage.setItem(KEY, id); else sessionStorage.removeItem(KEY) } catch { /* private mode */ } }

const stored = readStored()
let state: State = { sessionId: stored ?? newId(), messages: [], isStreaming: false, loading: !!stored }
let restorePending = !!stored
let abort: AbortController | null = null
const listeners = new Set<() => void>()
const emit = () => listeners.forEach(l => l())
const set = (p: Partial<State>) => { state = { ...state, ...p }; emit() }
const patchMsg = (id: string, p: Partial<ChatMessage> | ((m: ChatMessage) => Partial<ChatMessage>)) =>
  set({ messages: state.messages.map(m => m.id === id ? { ...m, ...(typeof p === 'function' ? p(m) : p) } : m) })

function whereText(m: StoredMessage): string | undefined {
  const c = m.context; if (!c) return undefined
  const parts = [c.projectName, c.tradeName].filter(Boolean)
  return parts.length ? parts.join(' \u00b7 ') : undefined
}
const fromStored = (m: StoredMessage): ChatMessage => ({
  id: `m${m.messageId}`, role: m.role, content: m.content, citations: m.citations ?? [],
  messageId: m.role === 'assistant' ? m.messageId : undefined, rating: m.rating, where: m.role === 'user' ? whereText(m) : undefined,
})

/** Opens a saved conversation (from the history list, or the one remembered for this tab). */
export async function openSession(sessionId: string) {
  abort?.abort(); abort = null
  set({ sessionId, messages: [], isStreaming: false, loading: true, error: undefined })
  writeStored(sessionId)
  try {
    const s = await chatHistory.get(sessionId)
    if (state.sessionId !== sessionId) return // switched again meanwhile
    set({ messages: s.messages.map(fromStored), loading: false })
  } catch {
    if (state.sessionId !== sessionId) return
    // Gone (deleted, or another user's id): start fresh rather than showing an error forever.
    writeStored(null)
    set({ sessionId: newId(), messages: [], loading: false })
  }
}

/** Starts a brand-new conversation: fresh id, empty transcript, any in-flight answer cancelled. */
export function newChat() {
  abort?.abort(); abort = null
  writeStored(null)
  set({ sessionId: newId(), messages: [], isStreaming: false, loading: false, error: undefined })
}

export function cancel() { abort?.abort() }

export async function sendMessage(text: string, context?: ChatContext) {
  const message = text.trim()
  if (!message || state.isStreaming) return
  const assistantId = newId()
  set({ messages: [...state.messages, { id: newId(), role: 'user', content: message }, { id: assistantId, role: 'assistant', content: '', pending: true }], isStreaming: true })
  const ac = new AbortController(); abort = ac
  const sessionAtStart = state.sessionId
  // Token batching: collect streamed text and apply it in one update every FLUSH_MS.
  let queued = ''; let flushTimer: ReturnType<typeof setTimeout> | undefined
  const flush = () => {
    if (flushTimer !== undefined) { clearTimeout(flushTimer); flushTimer = undefined }
    if (!queued) return
    const t = queued; queued = ''
    patchMsg(assistantId, m => ({ content: m.content + t, status: undefined }))
  }
  // Idle watchdog: the server sends a keepalive every few seconds while the model thinks, so silence means stuck.
  let lastActivity = Date.now(); let timedOut = false; let gotDone = false; let gotError = false
  const watchdog = setInterval(() => { if (Date.now() - lastActivity > IDLE_MS) { timedOut = true; ac.abort() } }, 5000)
  try {
    await streamChat({
      message, context, sessionId: sessionAtStart, signal: ac.signal,
      onActivity: () => { lastActivity = Date.now() },
      onEvent: event => {
        if (event.type === 'token') { queued += event.t; if (flushTimer === undefined) flushTimer = setTimeout(flush, FLUSH_MS); return }
        flush()
        if (event.type === 'status') patchMsg(assistantId, { status: event.text })
        else if (event.type === 'citation') patchMsg(assistantId, m => ({ citations: dedupeCitations([...(m.citations ?? []), { label: event.label, url: event.url }]) }))
        else if (event.type === 'error') { gotError = true; patchMsg(assistantId, { error: event.message, status: undefined }) }
        else if (event.type === 'done') {
          gotDone = true
          patchMsg(assistantId, { pending: false, status: undefined, messageId: event.messageId || undefined })
          // The server may mint a new id (e.g. the old one was deleted elsewhere) — follow it.
          const sid = event.sessionId && state.sessionId === sessionAtStart ? event.sessionId : state.sessionId
          if (state.sessionId === sessionAtStart) { set({ sessionId: sid }); writeStored(sid) }
        }
      },
    })
    // The connection closed without a `done` (proxy timeout, server restart): say so instead of leaving a half answer.
    if (!gotDone && !gotError) { flush(); patchMsg(assistantId, { error: 'The answer was cut off before it finished. Please try again.' }) }
  } catch (e) {
    flush()
    // AbortError = cancelled (Stop, New chat, opened another conversation) — keep what streamed in.
    if (timedOut) patchMsg(assistantId, { error: 'The assistant stopped responding. Please try again.' })
    else if ((e as Error).name !== 'AbortError') patchMsg(assistantId, { error: 'Something went wrong \u2014 try again' })
  } finally {
    clearInterval(watchdog)
    flush()
    patchMsg(assistantId, m => m.pending ? { pending: false, status: undefined } : {})
    if (abort === ac) abort = null
    set({ isStreaming: false })
  }
}

export async function rate(messageId: number, rating: 1 | -1) {
  const prev = state.messages.find(m => m.messageId === messageId)?.rating ?? null
  set({ messages: state.messages.map(m => m.messageId === messageId ? { ...m, rating } : m) })
  try { await chatHistory.feedback(messageId, rating) }
  catch (e) { set({ messages: state.messages.map(m => m.messageId === messageId ? { ...m, rating: prev } : m) }); throw e }
}

const subscribe = (l: () => void) => { listeners.add(l); return () => { listeners.delete(l) } }
const snapshot = () => state

export function useChatStream() {
  const s = useSyncExternalStore(subscribe, snapshot, snapshot)
  // First mount after a reload: bring back the conversation this tab had open.
  useEffect(() => { if (restorePending) { restorePending = false; void openSession(state.sessionId) } }, [])
  return {
    messages: s.messages, isStreaming: s.isStreaming, loading: s.loading, sessionId: s.sessionId,
    sendMessage: useCallback((text: string, context?: ChatContext) => sendMessage(text, context), []),
    cancel, newChat, openSession, rate,
  }
}
