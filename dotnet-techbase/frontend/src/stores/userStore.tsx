import { createContext, useCallback, useContext, useEffect, useState, type ReactNode } from 'react'
import type { AuthInfo, MenuItem, UserInfo } from '../api/auth'
import { getOidcUser, signoutRedirect } from '../config/oidc'

interface AuthState {
  /** 当前 access_token（来自 Keycloak），未登录为 null。 */
  token: string | null
  user: UserInfo | null
  permissions: string[]
  menus: MenuItem[]
  /** OIDC 静默恢复是否已完成（用于避免刷新时闪跳登录页）。 */
  ready: boolean
}

interface AuthContextValue extends AuthState {
  setInfo: (payload: AuthInfo) => void
  /** 清本地状态并跳转 Keycloak end-session。 */
  logout: () => void
  hasPerm: (code?: string) => boolean
}

const AuthContext = createContext<AuthContextValue | null>(null)

export function AuthProvider({ children }: { children: ReactNode }) {
  const [state, setState] = useState<AuthState>({
    token: null,
    user: null,
    permissions: [],
    menus: [],
    ready: false,
  })

  // 启动时静默恢复会话（getUser）
  useEffect(() => {
    let cancelled = false
    getOidcUser()
      .then((u) => {
        if (cancelled) return
        setState((s) => ({ ...s, token: u && !u.expired ? u.access_token : null, ready: true }))
      })
      .catch(() => {
        if (!cancelled) setState((s) => ({ ...s, ready: true }))
      })
    return () => {
      cancelled = true
    }
  }, [])

  const setInfo = useCallback((payload: AuthInfo) => {
    setState((s) => ({
      ...s,
      user: payload.user,
      permissions: payload.permissions,
      menus: payload.menus,
    }))
  }, [])

  const logout = useCallback(() => {
    setState({ token: null, user: null, permissions: [], menus: [], ready: true })
    void signoutRedirect()
  }, [])

  const hasPerm = useCallback(
    (code?: string) => {
      if (!code) return true
      if (state.permissions.includes('*')) return true
      return state.permissions.includes(code)
    },
    [state.permissions],
  )

  return (
    <AuthContext.Provider value={{ ...state, setInfo, logout, hasPerm }}>
      {children}
    </AuthContext.Provider>
  )
}

export function useAuth() {
  const ctx = useContext(AuthContext)
  if (!ctx) throw new Error('useAuth must be used within AuthProvider')
  return ctx
}

export function usePermission() {
  const { hasPerm } = useAuth()
  return hasPerm
}
