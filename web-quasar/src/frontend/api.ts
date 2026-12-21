import { apiCall, getBootstrap } from '../shared/api'

/** HFS DirEntry wire format returned by get_file_list (short names are intentional). */
export interface FileListEntry {
  n: string
  s?: number
  m?: string
  c?: string
  p?: string
  comment?: string
  web?: boolean
  url?: string
  target?: string
  icon?: boolean | string
  order?: number
}

export interface FolderProps {
  can_archive?: boolean
  can_upload?: boolean
  can_delete?: boolean
  can_delete_children?: boolean
  can_overwrite?: boolean
  can_comment?: boolean
  comment?: string | null
  accept?: string | null
  icon?: boolean | string | null
}

export interface FileListResponse extends FolderProps {
  list: FileListEntry[]
}

export interface FileListQuery {
  search?: string
  searchComment?: string
  wild?: string
  offset?: number
  limit?: number
  onlyFolders?: boolean
  onlyFiles?: boolean
}

/** Convert a decoded router path into the encoded URI expected by get_file_list. */
export function routePathToUri(path: string): string {
  const parts = path.split('/').filter(Boolean)
  return parts.length ? `/${parts.map(part => encodeURIComponent(part)).join('/')}/` : '/'
}

/** Build a direct file URL, preserving the reverse-proxy prefix from bootstrap. */
export function fileUrl(uri: string): string {
  const prefix = getBootstrap()?.prefixUrl ?? ''
  const base = prefix && !prefix.endsWith('/') ? `${prefix}/` : prefix
  const path = uri.startsWith('/') ? uri.slice(1) : uri
  return base ? base + path : `/${path}`
}

/** Convert an encoded HFS URI into a decoded Vue Router path. */
export function uriToRoutePath(uri: string): string {
  const parts = uri.split('/').filter(Boolean).map(part => {
    try {
      return decodeURIComponent(part)
    }
    catch {
      return part
    }
  })
  return parts.length ? `/${parts.join('/')}${uri.endsWith('/') ? '/' : ''}` : '/'
}

export function childUri(parentUri: string, name: string, isFolder: boolean): string {
  const base = parentUri.endsWith('/') ? parentUri : `${parentUri}/`
  return `${base}${encodeURIComponent(name)}${isFolder ? '/' : ''}`
}

export function isFolderEntry(entry: FileListEntry): boolean {
  return entry.n.endsWith('/')
}

export function entryName(entry: FileListEntry): string {
  return isFolderEntry(entry) ? entry.n.slice(0, -1) : entry.n
}

export async function fetchFileList(
  path: string,
  query: FileListQuery = {},
  signal?: AbortSignal,
): Promise<FileListResponse> {
  const params: Record<string, unknown> = { uri: routePathToUri(path) }
  const keys: Array<keyof FileListQuery> = [
    'search', 'searchComment', 'wild', 'offset', 'limit', 'onlyFolders', 'onlyFiles',
  ]
  for (const key of keys) {
    const value = query[key]
    if (value !== undefined && value !== '')
      params[key] = value
  }
  return apiCall<FileListResponse>('get_file_list', params, { signal })
}
