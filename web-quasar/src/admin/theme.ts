import { Dark } from 'quasar'
import { reactive } from 'vue'
import { getBootstrap } from '../shared/api'

export type ThemeMode = 'auto' | 'light' | 'dark'

const STORAGE_KEY = 'hfs_admin_theme'

export interface AdminThemeState {
  mode: ThemeMode
  dark: boolean
}

const media = typeof window.matchMedia === 'function'
  ? window.matchMedia('(prefers-color-scheme: dark)')
  : null

function readInitialMode(): ThemeMode {
  let stored = ''
  try {
    stored = localStorage.getItem(STORAGE_KEY) ?? ''
  }
  catch {
    stored = ''
  }
  if (stored === 'dark' || stored === 'light')
    return stored
  const configured = getBootstrap()?.frontendOptions?.theme
  if (configured === 'dark' || configured === 'light')
    return configured
  return 'auto'
}

function resolveDark(mode: ThemeMode): boolean {
  if (mode === 'dark')
    return true
  if (mode === 'light')
    return false
  return media?.matches ?? false
}

export const theme = reactive<AdminThemeState>({
  mode: readInitialMode(),
  dark: false,
})

function apply(): void {
  theme.dark = resolveDark(theme.mode)
  Dark.set(theme.dark)
  document.documentElement.dataset.theme = theme.dark ? 'dark' : 'light'
}

/** Idempotent: repeated installs must not register duplicate media listeners. */
let installed = false
export function installTheme(): void {
  apply()
  if (installed || !media)
    return
  installed = true
  media.addEventListener('change', apply)
}

export function setTheme(mode: ThemeMode): void {
  theme.mode = mode
  try {
    localStorage.setItem(STORAGE_KEY, mode)
  }
  catch {
    // Storage can be disabled; the in-memory theme still works for this session.
  }
  apply()
}

export function toggleTheme(): void {
  setTheme(theme.dark ? 'light' : 'dark')
}

export function useTheme() {
  return { theme, setTheme, toggleTheme }
}
