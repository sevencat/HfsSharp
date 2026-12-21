import { reactive, watch } from 'vue'
import { getBootstrap } from '../shared/api'
import { i18n, loadTranslations, setLang } from '../admin/i18n'
import { theme, setTheme } from '../admin/theme'
import type { ThemeMode } from '../admin/theme'

const STORAGE_KEY = 'hfs_browser_prefs'

export type BrowserViewMode = 'list' | 'grid'
export type BrowserSortKey = 'name' | 'size' | 'modified' | 'type'

export interface BrowserPreferences {
  viewMode: BrowserViewMode
  sortKey: BrowserSortKey
  sortDesc: boolean
  showHidden: boolean
  pageSize: number
  theme: ThemeMode
  lang: string
}

export const preferences = reactive<BrowserPreferences>({
  viewMode: 'list',
  sortKey: 'name',
  sortDesc: false,
  showHidden: false,
  pageSize: 50,
  theme: 'auto',
  lang: 'en',
})

let initialized = false
let syncing = false

function normalizedLang(value: unknown): string {
  if (typeof value !== 'string')
    return ''
  const lower = value.toLowerCase()
  if (lower.startsWith('zh'))
    return 'zh'
  if (lower.startsWith('en'))
    return 'en'
  return lower
}

function sortKeyFrom(value: unknown): BrowserSortKey {
  if (value === 'size' || value === 'm' || value === 'time' || value === 'mtime')
    return value === 'size' ? 'size' : 'modified'
  if (value === 'type' || value === 'extension' || value === 'ext')
    return 'type'
  return 'name'
}

function applyThemeAndLang(): void {
  if (syncing)
    return
  syncing = true
  setTheme(preferences.theme)
  const lang = normalizedLang(preferences.lang)
  if (lang === 'en' || lang === 'zh')
    setLang(lang)
  syncing = false
}

function save(): void {
  try {
    localStorage.setItem(STORAGE_KEY, JSON.stringify({
      viewMode: preferences.viewMode,
      sortKey: preferences.sortKey,
      sortDesc: preferences.sortDesc,
      showHidden: preferences.showHidden,
      pageSize: preferences.pageSize,
      theme: preferences.theme,
      lang: preferences.lang,
    }))
  }
  catch {
    // Preferences still apply for this session when storage is unavailable.
  }
}

export function initBrowserPreferences(): void {
  if (initialized)
    return
  initialized = true

  const data = getBootstrap()
  const langData = data?.lang
  if (langData?.translate && typeof langData.translate === 'object') {
    const values: Record<string, string> = {}
    for (const [key, value] of Object.entries(langData.translate)) {
      if (typeof value === 'string')
        values[key] = value
    }
    loadTranslations(String(langData.name ?? 'en'), values)
  }

  const options = data?.frontendOptions ?? {}
  if (typeof options.page_size === 'number')
    preferences.pageSize = options.page_size
  if (typeof options.sort_by === 'string')
    preferences.sortKey = sortKeyFrom(options.sort_by)
  if (options.invert_order === true)
    preferences.sortDesc = true
  if (typeof options.theme === 'string'
    && (options.theme === 'auto' || options.theme === 'light' || options.theme === 'dark'))
    preferences.theme = options.theme
  preferences.lang = normalizedLang(i18n.lang) || normalizedLang(langData?.name) || 'en'

  try {
    const raw = localStorage.getItem(STORAGE_KEY)
    if (raw) {
      const stored = JSON.parse(raw) as Partial<BrowserPreferences>
      if (stored.viewMode === 'list' || stored.viewMode === 'grid')
        preferences.viewMode = stored.viewMode
      if (stored.sortKey === 'name' || stored.sortKey === 'size'
        || stored.sortKey === 'modified' || stored.sortKey === 'type')
        preferences.sortKey = stored.sortKey
      if (typeof stored.sortDesc === 'boolean')
        preferences.sortDesc = stored.sortDesc
      if (typeof stored.showHidden === 'boolean')
        preferences.showHidden = stored.showHidden
      if (typeof stored.pageSize === 'number' && stored.pageSize > 0)
        preferences.pageSize = stored.pageSize
      if (stored.theme === 'auto' || stored.theme === 'light' || stored.theme === 'dark')
        preferences.theme = stored.theme
      preferences.lang = normalizedLang(stored.lang) || preferences.lang
    }
  }
  catch {
    // Ignore malformed stored preferences and keep bootstrap defaults.
  }

  applyThemeAndLang()
  watch(preferences, save, { deep: true })
  watch(() => [preferences.theme, preferences.lang] as const, applyThemeAndLang)
  watch(() => theme.mode, mode => {
    if (syncing)
      return
    preferences.theme = mode
  })
  watch(() => i18n.lang, lang => {
    if (syncing)
      return
    preferences.lang = lang
  })
}

export function resetBrowserPreferences(): void {
  preferences.viewMode = 'list'
  preferences.sortKey = 'name'
  preferences.sortDesc = false
  preferences.showHidden = false
  preferences.pageSize = 50
  save()
}
