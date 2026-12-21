export interface ShellNavItem {
  path: string
  label: string
  labelKey?: string
  group?: string
  icon: string
}

export interface ShellOptions {
  title: string
  subtitle?: string
  nav: ShellNavItem[]
  groups?: string[]
  authGuard?: boolean
}

export interface PluginStatus {
  enabled: boolean
  message: string
  installed: number
  updates: number
}

export interface FileEntry {
  name: string
  path: string
  size: number
  isDir: boolean
}

export interface SessionInfo {
  username: string
  expandedUsername?: string
  isAdmin?: boolean
  adminUrl?: string
  canChangePassword?: boolean
  requireChangePassword?: boolean
  exp?: string
  accountExp?: string
}

export interface HfsBootstrap {
  version: string
  apiVersion: number
  compatibleApiVersion?: number
  specialUri: string
  apiUri: string
  frontendUri?: string
  adminUri?: string
  pluginsPubUri?: string
  pathSeparator: string
  platform?: string | null
  title: string
  favicon: string
  prefixUrl: string
  proxyDetected: boolean
  root?: string | null
  kb: number
  splitUploads: number
  dontOverwriteUploading: boolean
  session: SessionInfo
  plugins: Record<string, unknown>
  loadScripts: unknown[]
  pluginMessage?: string
  customHtml: Record<string, string>
  frontendOptions: Record<string, unknown>
  lang?: { name?: string, translate?: Record<string, string>, [key: string]: unknown }
  adminLangs?: Array<{ code: string, name: string }>
  adminLang?: string
  [key: string]: unknown
}

declare global {
  interface Window {
    HFS_BOOTSTRAP?: HfsBootstrap
  }
}
