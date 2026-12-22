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
}

export interface PluginConfigFieldSchema {
  type?: 'string' | 'number' | 'boolean' | 'select'
  label?: string
  helperText?: string
  unit?: string
  defaultValue?: unknown
  min?: number
  max?: number
  xs?: number
  frontend?: boolean
  options?: Array<{ value: string, label: string }>
}

export interface PluginDescriptorSchema {
  id: string
  name: string
  version: string
  description?: string
  enabled: boolean
  state: string
  config?: Record<string, PluginConfigFieldSchema>
  configDialog?: { maxWidth?: string, sx?: { maxWidth?: string } }
}

export interface PluginSchemasResponse extends PluginStatus {
  list: PluginDescriptorSchema[]
}

export interface PortStatusInfo {
  listening?: boolean
  port?: number
  configuredPort?: number
}

export interface StatusInfo {
  started?: string
  build?: string
  version?: string
  apiVersion?: number
  compatibleApiVersion?: number
  http?: PortStatusInfo
  https?: PortStatusInfo
  platform?: string
  cwd?: string
  configFile?: string
  urls?: { http?: string[], https?: string[] }
  ips?: string[]
  connectionAddress?: string
  baseUrl?: string
  roots?: Record<string, string>
  anyAccountCanLoginAdmin?: boolean
  updatePossible?: boolean
  previousVersionAvailable?: boolean
  autoCheckUpdateResult?: unknown
  alerts?: string[]
  proxyDetected?: boolean
  cloudflareDetected?: boolean
  ram?: number
  acmeRenewError?: string | null
  blacklistedInstalledPlugins?: string[]
  frpDetected?: boolean
}

export interface VfsConfig {
  children?: unknown[]
  source?: string
  [key: string]: unknown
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
