import { CheckCircle2, Loader2, XCircle } from 'lucide-react'
import type { AiRender } from '../../api/ai'
import RenderBlock from './RenderBlock'
import { toolCallText, toolResultText } from './toolLabels'

export interface ChatToolState {
  id: string
  name: string
  status: 'running' | 'done' | 'failed'
  summary?: string
}

export interface ChatMessage {
  id: string
  role: 'user' | 'assistant'
  content: string
  renders: AiRender[]
  tools: ChatToolState[]
}

function ToolStatus({ tool }: { tool: ChatToolState }) {
  return (
    <div className={`ai-tool-status ${tool.status}`}>
      {tool.status === 'running' && <Loader2 size={13} className="ai-spin" />}
      {tool.status === 'done' && <CheckCircle2 size={13} />}
      {tool.status === 'failed' && <XCircle size={13} />}
      <span>
        {tool.status === 'running'
          ? toolCallText(tool.name)
          : toolResultText(tool.name, tool.status === 'done')}
      </span>
      {tool.summary && <span className="ai-tool-summary">· {tool.summary}</span>}
    </div>
  )
}

export default function ChatMessageView({ message }: { message: ChatMessage }) {
  if (message.role === 'user') {
    return (
      <div className="ai-msg ai-msg-user">
        <div className="ai-bubble">{message.content}</div>
      </div>
    )
  }

  return (
    <div className="ai-msg ai-msg-assistant">
      <div className="ai-bubble">
        {message.tools.map((t) => (
          <ToolStatus key={t.id} tool={t} />
        ))}
        {message.content && <div className="ai-text">{message.content}</div>}
        {message.renders.map((r, idx) => (
          <RenderBlock key={idx} render={r} />
        ))}
      </div>
    </div>
  )
}
