// SSE-over-fetch client for POST /api/ai/chat. The browser's native EventSource can't send a
// POST body or a custom Authorization header, so we hand-roll SSE parsing over a fetch()
// ReadableStream — same shape of problem as api/client.ts's request(), reusing its auth token.
import { api, tabId, tokenStore } from '../api/client'
import { debugLog, nextCallId } from '../api/debug'

/** What the user has open. Ids are hints — the AI service re-checks the project through the API as the user. */
export interface ChatContext { projectId?: number; versionId?: number; versionNo?: number; versionLabel?: string; page?: string; tradeId?: number }

export type ChatEvent =
  | { type: 'status'; text: string }
  | { type: 'token'; t: string }
  | { type: 'citation'; label: string; url: string }
  | { type: 'done'; messageId: number; sessionId?: string; usage?: { in: number; out: number }; total_ms?: number }
  | { type: 'error'; message: string }

export interface StreamChatArgs {
  message: string
  context?: ChatContext
  /** Client-generated (crypto.randomUUID()) — omit only to let the server mint a brand new one. */
  sessionId?: string
  onEvent(event: ChatEvent): void
  /** Called whenever any bytes arrive (keepalive comments included) — feeds the caller's idle check. */
  onActivity?(): void
  signal?: AbortSignal
}

/** Parses one `event:\ndata:\n...` SSE block (already split on the blank-line separator).
 *  Returns null for keepalive/comment-only blocks (lines starting with ":", no `event:` line)
 *  or anything we can't make sense of — callers should just ignore those, not throw. */
function parseBlock(block: string): ChatEvent | null {
  let eventName: string | null = null
  const dataLines: string[] = []
  for (const rawLine of block.split('\n')) {
    const line = rawLine.trimEnd()
    if (!line || line.startsWith(':')) continue // blank line inside the block, or a bare ": keepalive" comment
    if (line.startsWith('event:')) eventName = line.slice(6).trim()
    else if (line.startsWith('data:')) dataLines.push(line.slice(5).trim())
    // id:, retry:, and anything else: not used by this server, safely ignored
  }
  if (!eventName || !dataLines.length) return null
  let payload: Record<string, unknown>
  try { payload = JSON.parse(dataLines.join('\n')) } catch { return null }
  switch (eventName) {
    case 'status': return { type: 'status', text: String(payload.text ?? '') }
    case 'token': return { type: 'token', t: String(payload.t ?? '') }
    case 'citation': return { type: 'citation', label: String(payload.label ?? ''), url: String(payload.url ?? '') }
    case 'done': return { type: 'done', messageId: Number(payload.messageId ?? 0), sessionId: payload.sessionId ? String(payload.sessionId) : undefined, usage: payload.usage as { in: number; out: number } | undefined, total_ms: payload.total_ms as number | undefined }
    case 'error': return { type: 'error', message: String(payload.message ?? 'Something went wrong') }
    default: return null // forward-compatible: unknown event types are ignored, not fatal
  }
}

/** Streams one turn of /api/ai/chat. Resolves once the stream ends (after `done`/`error`, or the
 *  connection closes); never throws for server-reported errors — those arrive as an `error` event.
 *  Throws (AbortError) only if `signal` aborts the request — callers should treat that as a silent
 *  cancel, not a message-level error. */
export async function streamChat({ message, context, sessionId, onEvent, onActivity, signal }: StreamChatArgs): Promise<void> {
  const headers: Record<string, string> = { 'Content-Type': 'application/json', 'X-Tab-Id': tabId }
  const token = tokenStore.get(); if (token) headers.Authorization = `Bearer ${token}`

  // Same console logging as every other API call (api/debug.ts): the request, each stream event, then a summary.
  const id = nextCallId(), started = performance.now()
  const body = { message, context, sessionId }
  debugLog.request(id, 'POST', '/api/ai/chat', body)
  let answerChars = 0; const citations: string[] = []
  const emit = (event: ChatEvent) => {
    if (event.type === 'token') answerChars += event.t.length
    else if (event.type === 'citation') { citations.push(event.label); debugLog.stream(id, 'citation', event) }
    else if (event.type === 'done') debugLog.response(id, 'POST', '/api/ai/chat', 200, { ...event, answerChars, citations }, performance.now() - started)
    else debugLog.stream(id, event.type, event)
    onEvent(event)
  }

  let res: Response
  try {
    res = await fetch('/api/ai/chat', { method: 'POST', headers, signal, body: JSON.stringify(body) })
  } catch (e) {
    if ((e as Error).name === 'AbortError') { debugLog.stream(id, 'cancelled'); throw e }
    debugLog.failed(id, 'POST', '/api/ai/chat', e, performance.now() - started)
    onEvent({ type: 'error', message: 'Can\u2019t reach the Preconic Assistant. Is it running?' })
    onEvent({ type: 'done', messageId: 0 })
    return
  }
  if (!res.ok || !res.body) {
    const text = await res.text().catch(() => '')
    debugLog.response(id, 'POST', '/api/ai/chat', res.status, text, performance.now() - started)
    onEvent({ type: 'error', message: text || `Request failed (${res.status})` })
    onEvent({ type: 'done', messageId: 0 })
    return
  }

  const reader = res.body.getReader()
  const decoder = new TextDecoder()
  let buffer = ''
  try {
    for (;;) {
      const { value, done } = await reader.read()
      if (done) break
      onActivity?.()
      buffer += decoder.decode(value, { stream: true })
      // SSE events are separated by a blank line; tolerate \r\n line endings.
      let idx: number
      while ((idx = buffer.indexOf('\n\n')) !== -1) {
        const block = buffer.slice(0, idx).replace(/\r/g, '')
        buffer = buffer.slice(idx + 2)
        const event = parseBlock(block)
        if (event) emit(event)
      }
    }
  } finally {
    reader.releaseLock()
  }
  // Flush a trailing partial block left over if the server closed the stream without a final blank line.
  const rest = buffer.replace(/\r/g, '').trim()
  if (rest) { const event = parseBlock(rest); if (event) emit(event) }
}

// ---------------------------------------------------------------- chat history (GET/PATCH/DELETE /api/ai/sessions…)
export interface ChatSessionSummary { sessionId: string; title: string; pinned: boolean; projectId: number | null; createdAt: string; updatedAt: string; messageCount: number }
export interface StoredMessage {
  messageId: number; role: 'user' | 'assistant'; content: string; citations: { label: string; url: string }[]
  context: (ChatContext & { projectNo?: string; projectName?: string; tradeName?: string }) | null; createdAt: string; rating: 1 | -1 | null
}
export interface ChatSessionDetail extends Omit<ChatSessionSummary, 'messageCount'> { messages: StoredMessage[] }

export const chatHistory = {
  list: (projectId?: number) => api.get<{ sessions: ChatSessionSummary[] }>(`/ai/sessions${projectId ? `?projectId=${projectId}` : ''}`).then(r => r.sessions),
  get: (sessionId: string) => api.get<ChatSessionDetail>(`/ai/sessions/${sessionId}`),
  rename: (sessionId: string, title: string) => api.patch(`/ai/sessions/${sessionId}`, { title }),
  pin: (sessionId: string, pinned: boolean) => api.patch(`/ai/sessions/${sessionId}`, { pinned }),
  remove: (sessionId: string) => api.del(`/ai/sessions/${sessionId}`),
  feedback: (messageId: number, rating: 1 | -1) => api.post('/ai/feedback', { messageId, rating }),
}
