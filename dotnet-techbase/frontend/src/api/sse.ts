/**
 * SSE（text/event-stream）客户端：基于 fetch + ReadableStream 解析分帧。
 *
 * 约定：
 *   - 一帧以空行（\n\n 或 \r\n\r\n）结束；
 *   - `event:` 指定事件名，`data:` 为载荷（多行 data 用 \n 连接）；
 *   - 以 `:` 开头的行视为注释，忽略。
 */
import { buildHeaders } from './request'

export interface SseHandlers {
  /** 每收到一帧回调。 */
  onEvent?: (event: string, data: string) => void
  onError?: (err: Error) => void
  onClose?: () => void
}

export interface SseRequest {
  path: string
  body?: unknown
  method?: string
  signal?: AbortSignal
}

/** 解析一段 SSE 原始文本，返回若干帧。 */
export function parseSseFrames(buffer: string): { frames: { event: string; data: string }[]; rest: string } {
  const frames: { event: string; data: string }[] = []
  // 兼容 \n\n 与 \r\n\r\n 两种分隔
  const normalized = buffer.replace(/\r\n/g, '\n')
  const parts = normalized.split('\n\n')
  const rest = parts.pop() ?? ''
  for (const part of parts) {
    let event = 'message'
    const dataLines: string[] = []
    for (const rawLine of part.split('\n')) {
      const line = rawLine.replace(/\r$/, '')
      if (!line || line.startsWith(':')) continue
      const idx = line.indexOf(':')
      const field = idx === -1 ? line : line.slice(0, idx)
      let value = idx === -1 ? '' : line.slice(idx + 1)
      if (value.startsWith(' ')) value = value.slice(1)
      if (field === 'event') event = value
      else if (field === 'data') dataLines.push(value)
    }
    if (dataLines.length === 0 && event === 'message') continue
    frames.push({ event, data: dataLines.join('\n') })
  }
  return { frames, rest }
}

/**
 * 发起一次 SSE 请求并逐帧回调。返回的 Promise 在流结束或被 abort 时 resolve。
 */
export async function streamSse(req: SseRequest, handlers: SseHandlers = {}): Promise<void> {
  const method = req.method || 'POST'
  const headers = await buildHeaders({
    Accept: 'text/event-stream',
    'Content-Type': 'application/json',
  })

  try {
    const res = await fetch(`/api${req.path}`, {
      method,
      headers,
      body: req.body === undefined ? undefined : JSON.stringify(req.body),
      signal: req.signal,
    })

    if (!res.ok) {
      handlers.onError?.(new Error(`SSE 请求失败：${res.status}`))
      return
    }
    if (!res.body) {
      handlers.onError?.(new Error('SSE 响应无流内容'))
      return
    }

    const reader = res.body.getReader()
    const decoder = new TextDecoder('utf-8')
    let buffer = ''

    for (;;) {
      const { done, value } = await reader.read()
      if (done) break
      buffer += decoder.decode(value, { stream: true })
      const { frames, rest } = parseSseFrames(buffer)
      buffer = rest
      for (const frame of frames) {
        handlers.onEvent?.(frame.event, frame.data)
      }
    }

    // 收尾：处理最后一段没有以空行结束的内容
    if (buffer.trim()) {
      const { frames } = parseSseFrames(`${buffer}\n\n`)
      for (const frame of frames) handlers.onEvent?.(frame.event, frame.data)
    }

    handlers.onClose?.()
  } catch (err) {
    if (err instanceof DOMException && err.name === 'AbortError') {
      handlers.onClose?.()
      return
    }
    handlers.onError?.(err instanceof Error ? err : new Error(String(err)))
  }
}
