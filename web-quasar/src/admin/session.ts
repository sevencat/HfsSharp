import { reactive } from 'vue'
import { ApiError, apiCall, setUnauthorizedHandler } from '../shared/api'
import type { SessionInfo } from '../shared/types'

export interface AdminSessionState {
  username: string
  expandedUsername: string
  isAdmin: boolean
  adminUrl: string
  loginRequired: boolean | number
  loading: boolean
  error: string
}

export const session = reactive<AdminSessionState>({
  username: '',
  expandedUsername: '',
  isAdmin: false,
  adminUrl: '',
  loginRequired: false,
  loading: false,
  error: '',
})

let guardsInstalled = false
let refreshPromise: Promise<AdminSessionState> | null = null

function truthy(value: unknown): boolean {
  if (typeof value === 'string')
    return value.length > 0
  if (typeof value === 'number')
    return value !== 0 && !Number.isNaN(value)
  return Boolean(value)
}

function bodyPossible(body: unknown): boolean {
  if (body && typeof body === 'object') {
    const record = body as { possible?: unknown }
    if ('possible' in record)
      return truthy(record.possible)
  }
  return true
}

/** Mirrors HFS state.loginRequired: `true` shows login, 403 means no admin account. */
export function markLoginRequired(body: unknown): void {
  session.loginRequired = bodyPossible(body) ? true : 403
  session.error = ''
}

function applySession(info: SessionInfo | null): void {
  if (!info) {
    session.username = ''
    session.expandedUsername = ''
    session.isAdmin = false
    session.adminUrl = ''
    return
  }
  session.username = info.username ?? ''
  session.expandedUsername = info.expandedUsername ?? session.username
  session.isAdmin = truthy(info.isAdmin)
  session.adminUrl = info.adminUrl ?? ''
  session.loginRequired = false
}

export function installSessionGuards(): void {
  if (guardsInstalled)
    return
  guardsInstalled = true
  setUnauthorizedHandler(body => markLoginRequired(body))
}

export async function refreshSession(force = false): Promise<AdminSessionState> {
  installSessionGuards()
  if (!force && refreshPromise)
    return refreshPromise

  refreshPromise = (async () => {
    session.loading = true
    session.error = ''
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

/** Clear-text login mirrors the admin login form; SRP can reuse the same state updates. */
export async function login(
  username: string,
  password: string,
  extra: Record<string, unknown> = {},
): Promise<AdminSessionState> {
  installSessionGuards()
  await apiCall('login', { username, password, ...extra })
  const refreshed = await refreshSession(true)
  if (!refreshed.isAdmin) {
    await logout().catch(() => undefined)
    throw new Error('This account has no Admin access')
  }
  return refreshed
}

export async function logout(): Promise<void> {
  try {
    await apiCall('logout')
  }
  catch (error) {
    // HFS treats 401 from logout as success because the session is already gone.
    if (!(error instanceof ApiError && error.status === 401))
      throw error
  }
  applySession(null)
}

/** Localhost admin access needs no account; otherwise an authenticated admin is required. */
export function hasAdminAccess(): boolean {
  if (session.loginRequired !== false)
    return false
  return session.isAdmin || !session.username
}
