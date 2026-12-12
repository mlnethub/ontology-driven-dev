import { useCallback, useEffect, useRef, useState } from 'react'
import { MessageSquarePlus, Send, Sparkles, Square } from 'lucide-react'
import { aiApi, type AiRender, type AiSession } from '../../api/ai'
import { streamSse } from '../../api/sse'
import { toast } from '../toast'
import ChatMessageView, { type ChatMessage, type ChatToolState } from './ChatMessage'

const EXAMPLE_QUESTIONS = [
  '帮我统计一下各客户等级的数量分布',
  '当前有多少条待办流程任务？按流程名称分组看看',
  '查询最近录入的客户，列出来源和状态',
]

let localId = 0
function nextLocalId(prefix: string) {
  localId += 1
  return `${prefix}-${Date.now()}-${localId}`
}

export default function ChatPanel() {
  const [sessions, setSessions] = useState<AiSession[]>([])
  const [sessionId, setSessionId] = useState<string | null>(null)
  const [messages, setMessages] = useState<ChatMessage[]>([])
  const [input, setInput] = useState('')
  const [streaming, setStreaming] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const abortRef = useRef<AbortController | null>(null)
  const bodyRef = useRef<HTMLDivElement | null>(null)

  const scrollToBottom = useCallback(() => {
    const el = bodyRef.current
    if (el) el.scrollTop = el.scrollHeight
  }, [])

  const loadSessions = useCallback(async () => {
    try {
      const list = await aiApi.sessions()
      setSessions(list || [])
      return list || []
    } catch {
      return []
    }
  }, [])

  // 初始化：拉会话列表，默认选中最近一个
  useEffect(() => {
    let cancelled = false
    void (async () => {
      const list = await loadSessions()
      if (cancelled) return
      if (list.length > 0) {
        setSessionId(list[0].id)
        try {
          const history = await aiApi.messages(list[0].id)
          if (cancelled) return
          setMessages(
            (history || []).map((m) => ({
              id: m.id,
              role: m.role,
              content: m.content,
              renders: (m.renders || []) as AiRender[],
              tools: [],
            })),
          )
        } catch {
          setMessages([])
        }
      }
    })()
    return () => {
      cancelled = true
    }
  }, [loadSessions])

  useEffect(() => {
    scrollToBottom()
  }, [messages, scrollToBottom])

  useEffect(() => () => abortRef.current?.abort(), [])

  const selectSession = async (id: string) => {
    setSessionId(id)
    setError(null)
    try {
      const history = await aiApi.messages(id)
      setMessages(
        (history || []).map((m) => ({
          id: m.id,
          role: m.role,
          content: m.content,
          renders: (m.renders || []) as AiRender[],
          tools: [],
        })),
      )
    } catch (err: any) {
      toast(err?.message || '加载会话失败', 'error')
      setMessages([])
    }
  }

  const newSession = () => {
    setSessionId(null)
    setMessages([])
    setError(null)
  }

  /** 更新最后一条助手消息（流式过程中增量写）。 */
  const patchAssistant = (patch: (m: ChatMessage) => ChatMessage) => {
    setMessages((prev) => {
      if (prev.length === 0) return prev
      const next = [...prev]
      next[next.length - 1] = patch(next[next.length - 1])
      return next
    })
  }

  const send = async (text: string) => {
    const content = text.trim()
    if (!content || streaming) return

    setError(null)
    setInput('')
    setStreaming(true)

    const assistantId = nextLocalId('assistant')
    setMessages((prev) => [
      ...prev,
      { id: nextLocalId('user'), role: 'user', content, renders: [], tools: [] },
      { id: assistantId, role: 'assistant', content: '', renders: [], tools: [] },
    ])

    const controller = new AbortController()
    abortRef.current = controller

    try {
      await streamSse(
        { path: '/ai/chat', body: { session_id: sessionId, message: content }, signal: controller.signal },
        {
          onEvent: (event, raw) => {
            let data: any = {}
            try {
              data = raw ? JSON.parse(raw) : {}
            } catch {
              data = { text: raw }
            }

            switch (event) {
              case 'message_start': {
                const sid = data?.session_id
                if (sid && sid !== sessionId) {
                  setSessionId(sid)
                  void loadSessions()
                }
                patchAssistant((m) => ({ ...m, id: data?.message_id || m.id }))
                break
              }
              case 'delta': {
                const text2 = data?.text ?? ''
                patchAssistant((m) => ({ ...m, content: m.content + text2 }))
                break
              }
              case 'tool_call': {
                const tool: ChatToolState = {
                  id: data?.id || nextLocalId('tool'),
                  name: data?.name || 'tool',
                  status: 'running',
                }
                patchAssistant((m) => ({ ...m, tools: [...m.tools, tool] }))
                break
              }
              case 'tool_result': {
                const id = data?.id
                patchAssistant((m) => ({
                  ...m,
                  tools: m.tools.map((t) =>
                    t.id === id
                      ? { ...t, status: data?.ok ? 'done' : 'failed', summary: data?.summary || t.summary }
                      : t,
                  ),
                }))
                break
              }
              case 'render_payload': {
                if (data?.type) {
                  const render = data as AiRender
                  patchAssistant((m) => ({ ...m, renders: [...m.renders, render] }))
                }
                break
              }
              case 'message_end': {
                break
              }
              default:
                break
            }
          },
          onError: (err) => {
            setError(err.message || '对话失败')
          },
        },
      )
    } catch (err: any) {
      setError(err?.message || '对话失败')
    } finally {
      abortRef.current = null
      setStreaming(false)
    }
  }

  const stop = () => {
    abortRef.current?.abort()
    abortRef.current = null
    setStreaming(false)
  }

  const isEmpty = messages.length === 0

  return (
    <>
      <div className="chat-header">
        <div className="chat-logo">
          <Sparkles size={16} />
        </div>
        <span className="chat-title">AI 智能助理</span>
        <span className="chat-header-spacer" />
        <select
          className="chat-session-select"
          value={sessionId || ''}
          onChange={(e) => {
            const v = e.target.value
            if (v) void selectSession(v)
            else newSession()
          }}
        >
          <option value="">新会话</option>
          {sessions.map((s) => (
            <option key={s.id} value={s.id}>
              {s.title || s.id}
            </option>
          ))}
        </select>
        <button type="button" className="chat-header-btn" title="新建会话" onClick={newSession}>
          <MessageSquarePlus size={16} />
        </button>
      </div>

      <div className="chat-body" ref={bodyRef}>
        {isEmpty && (
          <div className="ai-empty">
            <div className="ai-empty-title">我可以帮你做这些</div>
            {EXAMPLE_QUESTIONS.map((q) => (
              <button key={q} type="button" className="ai-example" onClick={() => void send(q)}>
                {q}
              </button>
            ))}
          </div>
        )}

        {messages.map((m) => (
          <ChatMessageView key={m.id} message={m} />
        ))}

        {error && <div className="ai-error">{error}</div>}
      </div>

      <div className="chat-input">
        <textarea
          className="chat-textarea"
          rows={3}
          placeholder="输入问题，Ctrl/⌘ + Enter 发送"
          value={input}
          onChange={(e) => setInput(e.target.value)}
          onKeyDown={(e) => {
            if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') {
              e.preventDefault()
              void send(input)
            }
          }}
        />
        <div className="chat-input-actions">
          <span className="chat-hint">AI 结果仅供参考，关键操作请人工确认</span>
          {streaming ? (
            <button type="button" className="btn btn-secondary btn-sm" onClick={stop}>
              <Square size={12} /> 停止
            </button>
          ) : (
            <button
              type="button"
              className="btn btn-primary btn-sm"
              disabled={!input.trim()}
              onClick={() => void send(input)}
            >
              <Send size={14} /> 发送
            </button>
          )}
        </div>
      </div>
    </>
  )
}
