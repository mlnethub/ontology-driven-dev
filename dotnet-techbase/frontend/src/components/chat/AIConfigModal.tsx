import { useEffect, useState } from 'react'
import { Plug, Save } from 'lucide-react'
import { aiApi, type AiConfig, type AiConfigTestResult } from '../../api/ai'
import Modal from '../Modal'
import { toast } from '../toast'

interface Props {
  open: boolean
  onClose: () => void
}

export default function AIConfigModal({ open, onClose }: Props) {
  const [config, setConfig] = useState<AiConfig | null>(null)
  const [baseUrl, setBaseUrl] = useState('')
  const [apiKey, setApiKey] = useState('')
  const [modelId, setModelId] = useState('')
  const [maxTokens, setMaxTokens] = useState(2048)
  const [testing, setTesting] = useState(false)
  const [saving, setSaving] = useState(false)
  const [testResult, setTestResult] = useState<AiConfigTestResult | null>(null)

  useEffect(() => {
    if (!open) return
    setTestResult(null)
    setApiKey('')
    aiApi
      .config()
      .then((c) => {
        setConfig(c)
        setBaseUrl(c.base_url || '')
        setModelId(c.model_id || '')
        setMaxTokens(c.max_tokens || 2048)
      })
      .catch((err: any) => toast(err?.message || '读取大模型配置失败', 'error'))
  }, [open])

  const handleTest = async () => {
    setTesting(true)
    setTestResult(null)
    try {
      const res = await aiApi.testConfig()
      setTestResult(res)
    } catch (err: any) {
      setTestResult({ ok: false, latency_ms: 0, reply: null, error: err?.message || '测试失败' })
    } finally {
      setTesting(false)
    }
  }

  const handleSave = async () => {
    if (!baseUrl.trim()) {
      toast('请填写 Base URL', 'error')
      return
    }
    if (!modelId.trim()) {
      toast('请填写模型 ID', 'error')
      return
    }
    setSaving(true)
    try {
      const payload: { base_url: string; api_key?: string; model_id: string; max_tokens: number } = {
        base_url: baseUrl.trim(),
        model_id: modelId.trim(),
        max_tokens: Number(maxTokens) || 2048,
      }
      if (apiKey.trim()) payload.api_key = apiKey.trim()
      const next = await aiApi.saveConfig(payload)
      setConfig(next)
      setApiKey('')
      toast('大模型配置已保存')
      onClose()
    } catch (err: any) {
      toast(err?.message || '保存失败', 'error')
    } finally {
      setSaving(false)
    }
  }

  return (
    <Modal
      title="配置大模型"
      open={open}
      onClose={onClose}
      width={560}
      footer={
        <>
          <button type="button" className="btn btn-secondary" onClick={handleTest} disabled={testing}>
            <Plug size={14} /> {testing ? '测试中…' : '测试连接'}
          </button>
          <button type="button" className="btn btn-secondary" onClick={onClose}>
            取消
          </button>
          <button type="button" className="btn btn-primary" onClick={handleSave} disabled={saving}>
            <Save size={14} /> {saving ? '保存中…' : '保存'}
          </button>
        </>
      }
    >
      <div className="form-grid-2">
        <div className="form-item span-2">
          <label className="field-label required">Base URL</label>
          <div className="field-control">
            <input
              value={baseUrl}
              placeholder="https://api.example.com/v1"
              onChange={(e) => setBaseUrl(e.target.value)}
            />
          </div>
        </div>
        <div className="form-item span-2">
          <label className="field-label">API Key</label>
          <div className="field-control">
            <input
              type="password"
              value={apiKey}
              placeholder={config?.api_key_masked ? `已配置（${config.api_key_masked}）` : '未配置'}
              onChange={(e) => setApiKey(e.target.value)}
            />
          </div>
        </div>
        <div className="form-item">
          <label className="field-label required">模型 ID</label>
          <div className="field-control">
            <input value={modelId} placeholder="gpt-4o-mini" onChange={(e) => setModelId(e.target.value)} />
          </div>
        </div>
        <div className="form-item">
          <label className="field-label">max_tokens</label>
          <div className="field-control">
            <input
              type="number"
              min={1}
              value={maxTokens}
              onChange={(e) => setMaxTokens(Number(e.target.value))}
            />
          </div>
        </div>
      </div>

      {testResult && (
        <div className={`ai-test-result ${testResult.ok ? 'ok' : 'fail'}`} style={{ marginTop: 16 }}>
          {testResult.ok ? (
            <>
              <div>连接成功 · 耗时 {testResult.latency_ms} ms</div>
              {testResult.reply && <div className="ai-test-reply">{testResult.reply}</div>}
            </>
          ) : (
            <div>连接失败：{testResult.error || '未知错误'}</div>
          )}
        </div>
      )}
    </Modal>
  )
}
