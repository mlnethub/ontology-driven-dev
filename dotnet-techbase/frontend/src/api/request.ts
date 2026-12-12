import { getAccessToken, refreshAccessToken } from '../config/oidc'

const TOKEN_KEY = 'cp_token'
const TENANT_KEY = 'cp_tenant'

/**
 * @deprecated 旧版本地 token 的兼容导出，仅为避免历史代码编译失败。
 * 鉴权已改为 Keycloak OIDC，请勿再使用这些函数做鉴权。
 */
export function getToken(): string | null {
  return localStorage.getItem(TOKEN_KEY)
}

/** @deprecated 同上，兼容导出。 */
export function setToken(token: string) {
  localStorage.setItem(TOKEN_KEY, token)
}

/** @deprecated 同上，兼容导出。 */
export function clearToken() {
  localStorage.removeItem(TOKEN_KEY)
}

/** 当前租户 alias（Keycloak Organization alias），空表示未选择。 */
export function getTenant(): string | null {
  return localStorage.getItem(TENANT_KEY)
}

/** 切换租户后写入 localStorage，页面整页刷新生效。 */
export function setTenant(alias: string) {
  localStorage.setItem(TENANT_KEY, alias)
}

/** 清除当前租户。 */
export function clearTenant() {
  localStorage.removeItem(TENANT_KEY)
}

export interface ApiResult<T> {
  success: boolean
  message: string
  data: T
  errorCode: string | null
}

export interface PageResult<T> {
  list: T[]
  total: number
  page: number
  size: number
}

/** 组装请求头：Bearer token（来自 OIDC）+ 租户头。 */
export async function buildHeaders(extra?: Record<string, string>): Promise<Record<string, string>> {
  const headers: Record<string, string> = {
    'Content-Type': 'application/json',
    ...(extra || {}),
  }
  const token = await getAccessToken()
  if (token) headers['Authorization'] = `Bearer ${token}`
  const tenant = getTenant()
  if (tenant) headers['X-Tenant'] = tenant
  return headers
}

export async function request<T = any>(path: string, options: RequestInit = {}, allowRetry = true): Promise<T> {
  const headers = await buildHeaders(options.headers as Record<string, string>)

  const res = await fetch(`/api${path}`, { ...options, headers })

  if (res.status === 401) {
    if (allowRetry) {
      // 先尝试一次静默续期，成功则重放原请求
      const renewed = await refreshAccessToken()
      if (renewed) return request<T>(path, options, false)
    }
    clearToken()
    window.location.href = '/login'
    throw new Error('登录已过期')
  }

  const body: ApiResult<T> = await res.json()
  if (!body.success) {
    throw new Error(body.message || '请求失败')
  }
  return body.data
}

export const http = {
  get<T = any>(path: string, params?: Record<string, any>): Promise<T> {
    let url = path
    if (params) {
      const qs = Object.entries(params)
        .filter(([, v]) => v !== undefined && v !== null && v !== '')
        .map(([k, v]) => `${encodeURIComponent(k)}=${encodeURIComponent(String(v))}`)
        .join('&')
      if (qs) url += `?${qs}`
    }
    return request<T>(url)
  },
  post<T = any>(path: string, data?: any): Promise<T> {
    return request<T>(path, { method: 'POST', body: JSON.stringify(data || {}) })
  },
  put<T = any>(path: string, data?: any): Promise<T> {
    return request<T>(path, { method: 'PUT', body: JSON.stringify(data || {}) })
  },
  del<T = any>(path: string): Promise<T> {
    return request<T>(path, { method: 'DELETE' })
  },
}
