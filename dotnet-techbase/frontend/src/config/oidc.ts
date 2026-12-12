/**
 * Keycloak OIDC（Authorization Code + PKCE）集中配置。
 *
 * 所有参数走 Vite 环境变量，禁止在组件里硬编码：
 *   VITE_OIDC_AUTHORITY              默认 http://localhost:8081/realms/techbase
 *   VITE_OIDC_CLIENT_ID              默认 techbase-spa
 *   VITE_OIDC_REDIRECT_URI            默认 window.location.origin + '/auth/callback'
 *   VITE_OIDC_POST_LOGOUT_REDIRECT_URI 默认 window.location.origin + '/login'
 *   VITE_OIDC_SCOPE                  默认 openid profile email organization
 */
import { UserManager, WebStorageStateStore, type User, type UserManagerSettings } from 'oidc-client-ts'

export interface OidcConfig {
  authority: string
  clientId: string
  redirectUri: string
  postLogoutRedirectUri: string
  scope: string
}

const env = import.meta.env

export const oidcConfig: OidcConfig = {
  authority: env.VITE_OIDC_AUTHORITY || 'http://localhost:8081/realms/techbase',
  clientId: env.VITE_OIDC_CLIENT_ID || 'techbase-spa',
  redirectUri: env.VITE_OIDC_REDIRECT_URI || `${window.location.origin}/auth/callback`,
  postLogoutRedirectUri: env.VITE_OIDC_POST_LOGOUT_REDIRECT_URI || `${window.location.origin}/login`,
  scope: env.VITE_OIDC_SCOPE || 'openid profile email organization',
}

const settings: UserManagerSettings = {
  authority: oidcConfig.authority,
  client_id: oidcConfig.clientId,
  redirect_uri: oidcConfig.redirectUri,
  post_logout_redirect_uri: oidcConfig.postLogoutRedirectUri,
  // 静默续期复用同一个回调地址（回调页会识别 iframe 场景）
  silent_redirect_uri: oidcConfig.redirectUri,
  scope: oidcConfig.scope,
  response_type: 'code',
  // 本项目自行控制续期时机，不开启库内置的自动续期
  automaticSilentRenew: false,
  monitorSession: false,
  loadUserInfo: false,
  userStore: new WebStorageStateStore({ store: window.localStorage }),
}

export const userManager = new UserManager(settings)

/** 读取当前登录用户（可能为 null）。 */
export async function getOidcUser(): Promise<User | null> {
  try {
    return await userManager.getUser()
  } catch {
    return null
  }
}

/** 当前 access_token（未登录或已过期返回 null）。 */
export async function getAccessToken(): Promise<string | null> {
  const user = await getOidcUser()
  if (!user || user.expired || !user.access_token) return null
  return user.access_token
}

/** 发起登录（跳转 Keycloak 授权页）。 */
export async function signinRedirect(): Promise<void> {
  await userManager.signinRedirect({ scope: oidcConfig.scope })
}

/**
 * 处理回调。oidc-client-ts 会按 state 里的 request_type 自动分流：
 *   si:r → 跳转登录（返回 User）；si:s → 静默续期 iframe（返回 undefined，仅通知父窗口）。
 */
export async function completeCallback(): Promise<User | undefined> {
  return userManager.signinCallback()
}

/** 退出登录：清本地会话并跳转 Keycloak end-session。 */
export async function signoutRedirect(): Promise<void> {
  const user = await getOidcUser()
  await userManager.removeUser()
  await userManager.signoutRedirect(user?.id_token ? { id_token_hint: user.id_token } : {})
}

/**
 * 静默续期。access_token 过期时先试一次 signinSilent，
 * 失败则返回 null（由调用方决定是否跳 /login）。
 */
export async function refreshAccessToken(): Promise<string | null> {
  try {
    const user = await userManager.signinSilent()
    if (user && !user.expired && user.access_token) return user.access_token
  } catch {
    // 静默续期失败（无会话 / iframe 被拦截），交给调用方处理
  }
  const user = await getOidcUser()
  if (user && !user.expired && user.access_token) return user.access_token
  return null
}
