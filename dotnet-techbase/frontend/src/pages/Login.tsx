import { useEffect, useState } from 'react'
import { useNavigate } from 'react-router-dom'
import { KeyRound, ShieldCheck } from 'lucide-react'
import { oidcConfig, signinRedirect } from '../config/oidc'
import { useAuth } from '../stores/userStore'

export default function Login() {
  const navigate = useNavigate()
  const { token, ready } = useAuth()
  const [loading, setLoading] = useState(false)
  const [error, setError] = useState<string | null>(null)

  // 已登录直接进首页
  useEffect(() => {
    if (ready && token) navigate('/', { replace: true })
  }, [ready, token, navigate])

  const handleLogin = async () => {
    setLoading(true)
    setError(null)
    try {
      // 跳转 Keycloak 授权页（Authorization Code + PKCE）
      await signinRedirect()
    } catch (err: any) {
      setError(err?.message || '跳转统一认证失败，请稍后重试')
      setLoading(false)
    }
  }

  return (
    <div className="login-wrap">
      <div className="login-card">
        <div style={{ textAlign: 'center' }}>
          <div className="login-logo">
            <ShieldCheck size={32} />
          </div>
          <h1 className="login-title">客户管理技术底座</h1>
          <p className="login-subtitle">使用统一身份认证登录</p>
        </div>
        {error && (
          <div className="login-error" style={{ color: '#dc2626', textAlign: 'center' }}>
            {error}
          </div>
        )}
        <button
          type="button"
          className="btn btn-primary"
          style={{ width: '100%', height: '44px' }}
          disabled={loading}
          onClick={handleLogin}
        >
          <KeyRound size={16} /> {loading ? '跳转中…' : '使用 Keycloak 登录'}
        </button>
        <div className="login-hint">
          认证服务：{oidcConfig.authority} · 客户端：{oidcConfig.clientId}
        </div>
      </div>
    </div>
  )
}
