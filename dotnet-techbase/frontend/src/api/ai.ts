import { http } from './request'

/* ---------------- 动态渲染（render_payload） ---------------- */

export interface TextRender {
  type: 'text'
  payload: { text: string }
}

export interface TableColumn {
  key: string
  label: string
}

export interface TableRender {
  type: 'table'
  payload: {
    columns: TableColumn[]
    rows: Record<string, unknown>[]
    total: number
  }
}

export interface ChartSeries {
  name: string
  data: number[]
}

export interface ChartRender {
  type: 'chart'
  payload: {
    chart_type: 'bar' | 'line' | 'pie'
    title: string
    categories: string[]
    series: ChartSeries[]
  }
}

export interface ActionRender {
  type: 'action'
  payload: {
    label: string
    path: string | null
    behavior: string | null
    description: string | null
  }
}

export type AiRender = TextRender | TableRender | ChartRender | ActionRender

/* ---------------- 会话 / 消息 ---------------- */

export interface AiSession {
  id: string
  title: string
  created_at: string
}

export interface AiMessage {
  id: string
  role: 'user' | 'assistant'
  content: string
  renders: AiRender[]
  created_at: string
}

/* ---------------- 大模型配置 ---------------- */

export interface AiConfig {
  base_url: string
  api_key_masked: string
  model_id: string
  max_tokens: number
  enabled: boolean
}

export interface AiConfigPayload {
  base_url: string
  api_key?: string
  model_id: string
  max_tokens: number
}

export interface AiConfigTestResult {
  ok: boolean
  latency_ms: number
  reply: string | null
  error: string | null
}

export const aiApi = {
  /** 会话列表。 */
  sessions() {
    return http.get<AiSession[]>('/ai/sessions')
  },
  /** 指定会话的历史消息。 */
  messages(sessionId: string) {
    return http.get<AiMessage[]>(`/ai/sessions/${encodeURIComponent(sessionId)}/messages`)
  },
  /** 读取大模型配置。 */
  config() {
    return http.get<AiConfig>('/ai/config')
  },
  /** 保存大模型配置。 */
  saveConfig(payload: AiConfigPayload) {
    return http.put<AiConfig>('/ai/config', payload)
  },
  /** 测试大模型连通性。 */
  testConfig() {
    return http.post<AiConfigTestResult>('/ai/config/test')
  },
}
