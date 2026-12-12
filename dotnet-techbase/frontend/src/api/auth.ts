import { http } from './request'

export interface UserInfo {
  id: number
  username: string
  real_name: string
  actor_type: string
  roles: string[]
}

export interface MenuItem {
  id: number
  name: string
  code: string
  icon: string | null
  path: string | null
  permission_code?: string | null
  children?: MenuItem[]
}

/** 登录后由后端下发的身份信息（不再有 token 字段，token 来自 Keycloak）。 */
export interface AuthInfo {
  user: UserInfo
  permissions: string[]
  menus: MenuItem[]
}

/** 可选租户（对应 Keycloak Organization）。 */
export interface TenantInfo {
  id: string
  code: string
  name: string
  alias: string
}

export const authApi = {
  /** 登录成功后拉取用户信息、权限码与菜单树。 */
  info() {
    return http.get<AuthInfo>('/auth/info')
  },
  /** 当前用户可选租户列表。 */
  tenants() {
    return http.get<TenantInfo[]>('/auth/tenants')
  },
}
