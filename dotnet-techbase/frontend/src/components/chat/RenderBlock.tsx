import { useMemo, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import ReactECharts from 'echarts-for-react'
import { ArrowRight, ExternalLink } from 'lucide-react'
import type { AiRender, ChartRender } from '../../api/ai'

/** 图表配色：以品牌蓝为主，辅以中性色（不改设计系统 token，仅图表调色板）。 */
const CHART_COLORS = ['#2266e3', '#16a34a', '#f59e0b', '#ef4444', '#8b5cf6', '#0ea5e9']

function buildChartOption(payload: ChartRender['payload']) {
  if (payload.chart_type === 'pie') {
    const first = payload.series[0]
    return {
      color: CHART_COLORS,
      title: { text: payload.title, left: 'center', top: 0, textStyle: { fontSize: 13 } },
      tooltip: { trigger: 'item', formatter: '{b}: {c} ({d}%)' },
      series: [
        {
          type: 'pie',
          radius: ['38%', '65%'],
          center: ['50%', '58%'],
          label: { fontSize: 11 },
          data: payload.categories.map((c, i) => ({ name: c, value: first?.data[i] ?? 0 })),
        },
      ],
    }
  }

  const hasLegend = payload.series.length > 1
  return {
    color: CHART_COLORS,
    title: { text: payload.title, left: 'center', top: 0, textStyle: { fontSize: 13 } },
    tooltip: { trigger: 'axis' },
    legend: hasLegend ? { bottom: 0, itemWidth: 10, itemHeight: 10, textStyle: { fontSize: 11 } } : undefined,
    grid: { left: 46, right: 16, top: 40, bottom: hasLegend ? 40 : 24 },
    xAxis: { type: 'category', data: payload.categories, axisLabel: { fontSize: 11 } },
    yAxis: { type: 'value', axisLabel: { fontSize: 11 }, splitLine: { lineStyle: { color: '#e4e7ec' } } },
    series: payload.series.map((s) => ({
      name: s.name,
      type: payload.chart_type === 'bar' ? 'bar' : 'line',
      data: s.data,
      smooth: payload.chart_type === 'line',
      barMaxWidth: 36,
    })),
  }
}

/** 结构化渲染块：text / table / chart / action。 */
export default function RenderBlock({ render }: { render: AiRender }) {
  const navigate = useNavigate()
  const [hint, setHint] = useState<string | null>(null)

  const option = useMemo(
    () => (render.type === 'chart' ? buildChartOption(render.payload) : null),
    [render],
  )

  if (render.type === 'text') {
    return <div className="ai-render-text">{render.payload.text}</div>
  }

  if (render.type === 'table') {
    const columns = render.payload?.columns ?? []
    const rows = render.payload?.rows ?? []
    const total = render.payload?.total ?? rows.length
    return (
      <div className="ai-render-table">
        <div className="table-container">
          <table>
            <thead>
              <tr>
                {columns.map((c) => (
                  <th key={c.key}>{c.label}</th>
                ))}
              </tr>
            </thead>
            <tbody>
              {rows.map((row, idx) => (
                <tr key={idx}>
                  {columns.map((c) => (
                    <td key={c.key}>{formatCell(row[c.key])}</td>
                  ))}
                </tr>
              ))}
              {rows.length === 0 && (
                <tr>
                  <td colSpan={Math.max(columns.length, 1)} style={{ color: 'var(--text-secondary)' }}>
                    暂无数据
                  </td>
                </tr>
              )}
            </tbody>
          </table>
        </div>
        <div className="ai-render-meta">共 {total} 条</div>
      </div>
    )
  }

  if (render.type === 'chart') {
    return (
      <div className="ai-render-chart">
        <ReactECharts option={option!} style={{ height: 220, width: '100%' }} notMerge lazyUpdate />
      </div>
    )
  }

  // action：有点 path 就跳转；点 behavior 只提示，不调用任何写接口
  const { label, path, behavior, description } = render.payload
  const handleClick = () => {
    if (behavior) setHint(`请在对应业务页面执行：${behavior}`)
    if (path) navigate(path)
  }

  return (
    <div className="ai-render-action">
      <button type="button" className="btn btn-primary btn-sm" onClick={handleClick}>
        {path ? <ExternalLink size={14} /> : <ArrowRight size={14} />} {label}
      </button>
      {description && <div className="ai-render-meta">{description}</div>}
      {hint && <div className="ai-render-hint">{hint}</div>}
    </div>
  )
}

function formatCell(value: unknown): string {
  if (value === null || value === undefined) return '-'
  if (typeof value === 'object') return JSON.stringify(value)
  return String(value)
}
