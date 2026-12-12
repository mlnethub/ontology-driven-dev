import { useEffect, useState } from 'react'
import { Building2, Check } from 'lucide-react'
import { authApi, type TenantInfo } from '../api/auth'
import { getTenant, setTenant } from '../api/request'
import Modal from './Modal'
import { toast } from './toast'

interface Props {
  open: boolean
  onClose: () => void
}

/**
 * 租户切换（对应 Keycloak Organization）。
 * 选择后写入 localStorage（cp_tenant）并整页刷新，让所有请求带上新的 X-Tenant 头。
 */
export default function TenantModal({ open, onClose }: Props) {
  const [tenants, setTenants] = useState<TenantInfo[]>([])
  const [loading, setLoading] = useState(false)
  const current = getTenant()

  useEffect(() => {
    if (!open) return
    setLoading(true)
    authApi
      .tenants()
      .then(setTenants)
      .catch((err: any) => toast(err?.message || '获取租户列表失败', 'error'))
      .finally(() => setLoading(false))
  }, [open])

  const choose = (t: TenantInfo) => {
    setTenant(t.alias)
    onClose()
    // 整页刷新：菜单、权限、数据全部按新租户重新加载
    window.location.reload()
  }

  return (
    <Modal title="切换租户" open={open} onClose={onClose} width={480}>
      {loading && <div className="text-secondary">加载中…</div>}
      {!loading && tenants.length === 0 && (
        <div className="text-secondary">当前账号没有可用的租户</div>
      )}
      <div className="tenant-list">
        {tenants.map((t) => (
          <button
            key={t.id || t.alias}
            type="button"
            className={`tenant-item ${current === t.alias ? 'active' : ''}`}
            onClick={() => choose(t)}
          >
            <Building2 size={16} />
            <span className="tenant-name">{t.name || t.code}</span>
            <span className="tenant-alias">{t.alias}</span>
            {current === t.alias && <Check size={16} className="tenant-check" />}
          </button>
        ))}
      </div>
    </Modal>
  )
}
