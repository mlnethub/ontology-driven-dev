import { useEffect, useRef, useState } from 'react'
import { Building2, ChevronDown, LogOut, Settings2, User } from 'lucide-react'
import { useAuth, usePermission } from '../stores/userStore'
import { getTenant } from '../api/request'
import TenantModal from './TenantModal'

interface Props {
  onOpenAiConfig: () => void
}

export default function UserMenu({ onOpenAiConfig }: Props) {
  const { user, logout } = useAuth()
  const hasPerm = usePermission()
  const [open, setOpen] = useState(false)
  const [tenantOpen, setTenantOpen] = useState(false)
  const ref = useRef<HTMLDivElement | null>(null)
  const tenant = getTenant()

  useEffect(() => {
    if (!open) return
    const onClick = (e: MouseEvent) => {
      if (ref.current && !ref.current.contains(e.target as Node)) setOpen(false)
    }
    document.addEventListener('mousedown', onClick)
    return () => document.removeEventListener('mousedown', onClick)
  }, [open])

  // 仅 system:manage 或 * 可见「配置大模型」（hasPerm 已把 * 视为全通过）
  const canManageAi = hasPerm('system:manage')

  return (
    <div className="user-menu" ref={ref}>
      <button type="button" className="user-menu-trigger" onClick={() => setOpen((v) => !v)}>
        <User size={16} />
        <span>{user?.real_name || user?.username || '用户'}</span>
        <ChevronDown size={14} />
      </button>

      {open && (
        <div className="user-menu-dropdown">
          <div className="user-menu-header">
            <div className="user-menu-name">{user?.real_name || user?.username}</div>
            <div className="user-menu-sub">{user?.roles?.join('、') || '—'}</div>
            {tenant && (
              <div className="user-menu-sub">
                <Building2 size={12} /> 当前租户：{tenant}
              </div>
            )}
          </div>
          <button
            type="button"
            className="user-menu-item"
            onClick={() => {
              setOpen(false)
              setTenantOpen(true)
            }}
          >
            <Building2 size={14} /> 切换租户
          </button>
          {canManageAi && (
            <button
              type="button"
              className="user-menu-item"
              onClick={() => {
                setOpen(false)
                onOpenAiConfig()
              }}
            >
              <Settings2 size={14} /> 配置大模型
            </button>
          )}
          <div className="user-menu-sep" />
          <button type="button" className="user-menu-item danger" onClick={logout}>
            <LogOut size={14} /> 退出登录
          </button>
        </div>
      )}

      <TenantModal open={tenantOpen} onClose={() => setTenantOpen(false)} />
    </div>
  )
}
