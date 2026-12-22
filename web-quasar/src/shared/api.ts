import type { HfsBootstrap } from './types'

export const API_PREFIX = '/~/api/'
const CSRF_HEADER = 'x-hfs-anti-csrf'
const CSRF_VALUE = '1'

export type ApiMethod = 'GET' | 'POST'

export interface ApiCallOptions {
  method?: ApiMethod
  signal?: AbortSignal
  csrf?: boolean
  onResponse?: (response: Response, body: unknown) => void | Promise<void>
}

interface ApiDefaults {
  onResponse?: (response: Response, body: unknown) => void | Promise<void>
  onUnauthorized?: (body: unknown) => void
}

const defaults: ApiDefaults = {}

/** Typed HFS API failure. `status` is 0 for a transport-level error. */
export class ApiError extends Error {
  readonly status: number
  readonly body: unknown

  constructor(status: number, body: unknown, message?: string) {
    super(message ?? apiErrorMessage(status, body))
    this.name = 'ApiError'
    this.status = status
    this.body = body
  }
}

export function setDefaultApiCallOptions(options: Partial<ApiDefaults>): void {
  Object.assign(defaults, options)
}

export function setUnauthorizedHandler(handler: ApiDefaults['onUnauthorized']): void {
  defaults.onUnauthorized = handler
}

export function getBootstrap(): HfsBootstrap | undefined {
  return (window as Window & { HFS_BOOTSTRAP?: HfsBootstrap }).HFS_BOOTSTRAP
}

/** Prefixes every API URL with the validated reverse-proxy prefix from the boot JSON. */
export function apiPrefix(): string {
  const prefix = getBootstrap()?.prefixUrl ?? ''
  return prefix ? prefix + API_PREFIX : API_PREFIX
}

/** Prefix a shared-file URI (not an API command) with the reverse-proxy base URL. */
export function resourceUrl(uri: string): string {
  const prefix = getBootstrap()?.prefixUrl ?? ''
  const path = uri.startsWith('/') ? uri : `/${uri}`
  return prefix ? prefix.replace(/\/$/, '') + path : path
}

/** Raw fetch against a shared-file URI; API JSON parsing and error mapping are skipped. */
export function resourceFetch(uri: string, init: RequestInit = {}): Promise<Response> {
  const headers = new Headers(init.headers)
  if (init.method && init.method !== 'GET' && !headers.has(CSRF_HEADER))
    headers.set(CSRF_HEADER, CSRF_VALUE)
  return fetch(resourceUrl(uri), { ...init, headers })
}

/** REST DELETE on a shared file/folder, used by file operations and upload rollback. */
export function deleteResource(uri: string, init: RequestInit = {}): Promise<Response> {
  return resourceFetch(uri, { ...init, method: 'DELETE' })
}

function isGetApi(name: string): boolean {
  return name.startsWith('get_')
}

function appendSearchParams(search: URLSearchParams, params: Record<string, unknown>): void {
  for (const [key, value] of Object.entries(params)) {
    if (value === undefined || value === null)
      continue
    search.append(key, queryValue(value))
  }
}

function queryValue(value: unknown): string {
  if (typeof value === 'string')
    return value
  if (typeof value === 'number' || typeof value === 'boolean')
    return String(value)
  const encoded = JSON.stringify(value)
  return encoded ?? ''
}

function buildUrl(name: string, params: Record<string, unknown>, method: ApiMethod): string {
  const url = apiPrefix() + name
  if (method !== 'GET')
    return url
  const search = new URLSearchParams()
  appendSearchParams(search, params)
  const query = search.toString()
  return query ? `${url}?${query}` : url
}

async function parseBody(response: Response): Promise<unknown> {
  const text = await response.text()
  if (!text)
    return undefined
  try {
    return JSON.parse(text) as unknown
  }
  catch {
    return text
  }
}

function apiErrorMessage(status: number, body: unknown): string {
  if (body && typeof body === 'object') {
    const record = body as { message?: unknown, error?: unknown }
    if (typeof record.message === 'string' && record.message)
      return record.message
    if (typeof record.error === 'string' && record.error)
      return record.error
  }
  if (typeof body === 'string' && body)
    return body
  return status > 0 ? `API request failed: ${status}` : 'Network error'
}

/**
 * HFS-compatible API caller. `get_*` commands are safe GET requests with query
 * parameters; every other command is a JSON POST carrying the anti-CSRF header.
 */
export async function apiCall<T = unknown>(
  name: string,
  params: Record<string, unknown> = {},
  options: ApiCallOptions = {},
): Promise<T> {
  const method = options.method ?? (isGetApi(name) ? 'GET' : 'POST')
  const headers: Record<string, string> = {}
  if (options.csrf ?? method === 'POST')
    headers[CSRF_HEADER] = CSRF_VALUE

  const init: RequestInit = { method, headers, signal: options.signal }
  if (method === 'POST') {
    headers['content-type'] = 'application/json'
    init.body = JSON.stringify(params)
  }

  let response: Response
  try {
    response = await fetch(buildUrl(name, params, method), init)
  }
  catch (error) {
    throw new ApiError(0, undefined, error instanceof Error ? error.message : 'Network error')
  }

  const body = await parseBody(response)
  const hook = options.onResponse ?? defaults.onResponse
  if (hook)
    await hook(response, body)

  if (!response.ok) {
    if (response.status === 401)
      defaults.onUnauthorized?.(body)
    throw new ApiError(response.status, body)
  }
  if (response.status === 204 || body === undefined)
    return undefined as T
  return body as T
}
