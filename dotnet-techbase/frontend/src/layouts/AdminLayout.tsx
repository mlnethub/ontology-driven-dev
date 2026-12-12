import { useState } from 'react'
import { Outlet, useLocation, useNavigate } from 'react-router-dom'
import { ChevronDown, ChevronRight, LogOut, PanelLeftClose, PanelRightClose } from 'lucide-react'
import { useAuth } from '../stores/userStore'
import { MenuIcon } from '../utils/icons'
import type { MenuItem } from '../api/auth'
import ChatPanel from '../components/chat/ChatPanel'
import AIConfigModal from '../components/chat/AIConfigModal'
import UserMenu from '../components/UserMenu'

/** 右侧 AI 对话区宽度约束（px）。 */
const CHAT_MIN_WIDTH = 320
const CHAT_MAX_WIDTH = 640
const CHAT_DEFAULT_WIDTH = 400

export default function AdminLayout() {
  const { user, menus, logout } = useAuth()
  const navigate = useNavigate()
  const location = useLocation()
  const [sidebarCollapsed, setSidebarCollapsed] = useState(false)
  const [chatCollapsed, setChatCollapsed] = useState(false)
  const [chatWidth, setChatWidth] = useState(CHAT_DEFAULT_WIDTH)
  const [aiConfigOpen, setAiConfigOpen] = useState(false)
  const [collapsedGroups, setCollapsedGroups] = useState<Set<number>>(new Set())
  const [tabs, setTabs] = useState<{ path: string; title: string }[]>(() => {
    const t = findTabByPath(menus, location.pathname)
    return t ? [t] : []
  })

  const activePath = location.pathname

  const toggleGroup = (id: number) => {
    const next = new Set(collapsedGroups)
    if (next.has(id)) next.delete(id)
    else next.add(id)
    setCollapsedGroups(next)
  }

  const openTab = (path: string, title: string) => {
    navigate(path)
    setTabs((prev) => (prev.some((t) => t.path === path) ? prev : [...prev, { path, title }]))
  }

  const closeTab = (path: string) => {
    const idx = tabs.findIndex((t) => t.path === path)
    const next = tabs.filter((t) => t.path !== path)
    setTabs(next)
    if (activePath === path) {
      const target = next[idx] || next[idx - 1]
      navigate(target ? target.path : '/')
    }
  }

  const handleLogout = () => {
    logout()
    navigate('/login')
  }

  /** 拖拽分割条：实时调整右侧对话区宽度。 */
  const startResize = (e: React.MouseEvent) => {
    e.preventDefault()
    const startX = e.clientX
    const startWidth = chatWidth
    const onMove = (ev: MouseEvent) => {
      const next = startWidth + (startX - ev.clientX)
      setChatWidth(Math.min(CHAT_MAX_WIDTH, Math.max(CHAT_MIN_WIDTH, next)))
    }
    const onUp = () => {
      document.removeEventListener('mousemove', onMove)
      document.removeEventListener('mouseup', onUp)
      document.body.style.userSelect = ''
    }
    document.addEventListener('mousemove', onMove)
    document.addEventListener('mouseup', onUp)
    document.body.style.userSelect = 'none'
  }

  return (
    <div style={{ height: '100%', display: 'flex', flexDirection: 'column' }}>
      {/* 顶栏 */}
      <div className="app-header">
        <div className="header-left">
          <button className="header-icon" onClick={() => setSidebarCollapsed((v) => !v)}>
            <PanelLeftClose size={18} />
          </button>
          <span className="header-title">客户管理技术底座</span>
        </div>
        <div className="header-right">
          <UserMenu onOpenAiConfig={() => setAiConfigOpen(true)} />
          <span className="divider" />
          <button className="header-icon" onClick={() => setChatCollapsed((v) => !v)}>
            <PanelRightClose size={18} />
          </button>
          <button className="header-icon" onClick={handleLogout} title="退出登录">
            <LogOut size={18} />
          </button>
        </div>
      </div>

      <div className="app-body">
        {/* 左侧菜单 */}
        <aside className={`app-sidebar ${sidebarCollapsed ? 'collapsed' : ''}`}>
          {menus.map((group) => (
            <div className="menu-group" key={group.id}>
              <div className="menu-group-title" onClick={() => toggleGroup(group.id)}>
                <MenuIcon name={group.icon} size={18} />
                <span>{group.name}</span>
                <span className="chevron">
                  {collapsedGroups.has(group.id) ? <ChevronRight size={16} /> : <ChevronDown size={16} />}
                </span>
              </div>
              {!collapsedGroups.has(group.id) &&
                (group.children || []).map((child) => (
                  <div
                    key={child.id}
                    className={`menu-item ${activePath === child.path ? 'active' : ''}`}
                    onClick={() => child.path && openTab(child.path, child.name)}
                  >
                    <MenuIcon name={child.icon} size={16} />
                    <span>{child.name}</span>
                  </div>
                ))}
            </div>
          ))}
        </aside>

        {/* 中间工作区 */}
        <main className="app-main">
          <div className="tabs-bar">
            {tabs.map((tab) => (
              <div key={tab.path} className={`tab ${activePath === tab.path ? 'active' : ''}`}>
                <span onClick={() => navigate(tab.path)}>{tab.title}</span>
                <span className="tab-close" onClick={() => closeTab(tab.path)}>
                  ×
                </span>
              </div>
            ))}
          </div>
          <div className="app-content">
            <Outlet />
          </div>
        </main>

        {/* 中间与右侧之间的可拖拽分割条 */}
        {!chatCollapsed && (
          <div
            className="chat-resizer"
            title="拖拽调整宽度"
            onMouseDown={startResize}
            onDoubleClick={() => setChatWidth(CHAT_DEFAULT_WIDTH)}
          />
        )}

        {/* 右侧 AI 对话区 */}
        <aside
          className={`app-chat ${chatCollapsed ? 'collapsed' : ''}`}
          style={chatCollapsed ? undefined : { width: chatWidth }}
        >
          <ChatPanel />
        </aside>
      </div>

      <AIConfigModal open={aiConfigOpen} onClose={() => setAiConfigOpen(false)} />
    </div>
  )
}

function findTabByPath(menus: MenuItem[], path: string): { path: string; title: string } | null {
  for (const g of menus) {
    for (const c of g.children || []) {
      if (c.path === path) return { path: c.path!, title: c.name }
    }
  }
  return null
}
