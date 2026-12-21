// SVG-only icon mapping: no icon font and no CDN are loaded in the single-file page.
import {
  mdiAccount,
  mdiArrowUp,
  mdiCog,
  mdiContentCopy,
  mdiDownload,
  mdiFileOutline,
  mdiFolder,
  mdiHome,
  mdiInformationOutline,
  mdiLogin,
  mdiLogout,
  mdiMenu,
  mdiPuzzle,
  mdiRefresh,
  mdiShareVariant,
  mdiShieldAccount,
  mdiSortAscending,
  mdiSortDescending,
} from '@mdi/js'

export const customIcons: Record<string, string> = {
  account: mdiAccount,
  'admin_panel_settings': mdiShieldAccount,
  'arrow_upward': mdiArrowUp,
  cog: mdiCog,
  'content-copy': mdiContentCopy,
  download: mdiDownload,
  'insert_drive_file': mdiFileOutline,
  folder: mdiFolder,
  home: mdiHome,
  'information-outline': mdiInformationOutline,
  login: mdiLogin,
  logout: mdiLogout,
  menu: mdiMenu,
  person: mdiAccount,
  puzzle: mdiPuzzle,
  refresh: mdiRefresh,
  share: mdiShareVariant,
  'sort_ascending': mdiSortAscending,
  'sort_descending': mdiSortDescending,
}

export function iconMapFn(name: string): { icon: string } | undefined {
  const path = customIcons[name]
  if (path === undefined) {
    if (import.meta.env.DEV)
      console.warn(`[icons] 未登记的图标名：${name}`)
    return undefined
  }
  return { icon: path }
}
