import { useEffect, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { ShieldCheck } from 'lucide-react'
import { completeCallback } from '../config/oidc'

/**
 * OIDC 授权回调页。
 *
 * - 顶层窗口：处理 Authorization Code 回调，成功后进入首页；
 * - 静默续期 iframe：signinCallback 会自动识别 request_type=si:s，
 *   只需把结果通知父窗口，不做任何跳转。
 */
export default function AuthCallback() {
  const navigate = useNavigate()
  const [error, setError] = useState<string | null>(null)

  useEffect(() => {
    let cancelled = false
    const run = async () => {
      try {
        const result = await completeCallback()
        if (cancelled) return
        // si:r（跳转登录）返回 User；si:s（静默续期）返回 undefined
        if (result) navigate('/', { replace: true })
      } catch (err: any) {
        if (cancelled) return
        setError(err?.message || '认证回调处理失败')
      }
    }
    void run()
    return () => {
      cancelled = true
    }
  }, [navigate])

  return (
    <div className="login-wrap">
      <div className="login-card" style={{ alignItems: 'center', textAlign: 'center' }}>
        {error ? (
          <>
            <h1 className="login-title">登录失败</h1>
            <p className="login-subtitle" style={{ color: '#dc2626' }}>{error}</p>
            <button type="button" className="btn btn-primary" onClick={() => navigate('/login', { replace: true })}>
              返回登录
            </button>
          </>
        ) : (
          <>
            <div className="login-logo">
              <ShieldCheck size={32} />
            </div>
            <h1 className="login-title">正在登录…</h1>
            <p className="login-subtitle">正在与统一身份认证服务交换凭据</p>
          </>
        )}
      </div>
    </div>
  )
}
