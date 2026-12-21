import { reactive } from 'vue'
import { ApiError, apiCall, getBootstrap, setUnauthorizedHandler } from '../shared/api'
import type { SessionInfo } from '../shared/types'

export interface BrowserSessionState {
  username: string
  isAdmin: boolean
  adminUrl: string
  canChangePassword: boolean
  requireChangePassword: boolean
  exp: string
  accountExp: string
  loginRequired: boolean | number
  loading: boolean
  error: string
  revision: number
}

export interface LoginResponse extends SessionInfo {
  redirect?: string
}

export const session = reactive<BrowserSessionState>({
  username: '',
  isAdmin: false,
  adminUrl: '',
  canChangePassword: false,
  requireChangePassword: false,
  exp: '',
  accountExp: '',
  loginRequired: false,
  loading: false,
  error: '',
  revision: 0,
})

let initialized = false
let refreshPromise: Promise<BrowserSessionState> | null = null

function truthy(value: unknown): boolean {
  if (typeof value === 'string')
    return value.length > 0
  if (typeof value === 'number')
    return value !== 0 && !Number.isNaN(value)
  return Boolean(value)
}

function applySession(info: SessionInfo | null): void {
  if (!info) {
    session.username = ''
    session.isAdmin = false
    session.adminUrl = ''
    session.canChangePassword = false
    session.requireChangePassword = false
    session.exp = ''
    session.accountExp = ''
    return
  }
  const username = info.username ?? ''
  const keepLoginRequired = session.loginRequired === true && !username
  session.username = username
  session.isAdmin = truthy(info.isAdmin)
  session.adminUrl = info.adminUrl ?? ''
  session.canChangePassword = truthy(info.canChangePassword)
  session.requireChangePassword = truthy(info.requireChangePassword)
  session.exp = info.exp ?? ''
  session.accountExp = info.accountExp ?? ''
  if (!keepLoginRequired) {
    session.loginRequired = false
    session.error = ''
  }
}

function markLoginRequired(body: unknown): void {
  const possible = body && typeof body === 'object' && 'possible' in body
    ? truthy((body as { possible?: unknown }).possible)
    : true
  session.loginRequired = possible ? true : 403
  session.error = ''
}

export function installBrowserSessionGuards(): void {
  setUnauthorizedHandler(body => markLoginRequired(body))
}

export function initBrowserSession(): void {
  if (initialized)
    return
  initialized = true
  installBrowserSessionGuards()
  const initial = getBootstrap()?.session
  if (initial)
    applySession(initial)
  void refreshSession()
}

export async function refreshSession(force = false): Promise<BrowserSessionState> {
  if (!force && refreshPromise)
    return refreshPromise
  refreshPromise = (async () => {
    session.loading = true
    try {
      const info = await apiCall<SessionInfo>('refresh_session')
      applySession(info)
    }
    catch (error) {
      if (error instanceof ApiError && error.status === 401)
        markLoginRequired(error.body)
      else
        session.error = error instanceof Error ? error.message : String(error)
    }
    finally {
      session.loading = false
      refreshPromise = null
    }
    return session
  })()
  return refreshPromise
}

export async function login(username: string, password: string): Promise<LoginResponse> {
  const result = await apiCall<LoginResponse>('login', { username, password })
  applySession(result)
  session.revision++
  return result
}

export async function logout(): Promise<void> {
  try {
    await apiCall('logout')
  }
  catch (error) {
    if (!(error instanceof ApiError && error.status === 401))
      throw error
  }
  applySession(null)
  session.revision++
}

export function hasLogin(): boolean {
  return session.loginRequired === false && session.username.length > 0
}
