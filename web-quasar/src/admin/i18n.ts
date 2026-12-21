import { reactive } from 'vue'
import { getBootstrap } from '../shared/api'

export type TranslationParams = Record<string, string | number>

const STORAGE_KEY = 'hfs_admin_lang'

type MessageMap = Record<string, string>

const dictionaries: Record<string, MessageMap> = {
  en: {
    menu: 'Menu',
    about: 'About',
    aboutText: 'HfsSharp admin panel, built as a single-file Vue 3 + Quasar page.',
    theme: 'Theme',
    darkTheme: 'Dark theme',
    lightTheme: 'Light theme',
    language: 'Language',
    ok: 'OK',
    cancel: 'Cancel',
    confirm: 'Please confirm',
    info: 'Information',
    success: 'Saved',
    error: 'Error',
    close: 'Close',
    dashboard: 'Dashboard',
    plugins: 'Plugins',
    username: 'Username',
    password: 'Password',
    login: 'Sign in',
    logout: 'Sign out',
    pluginStatus: 'Plugin status',
    backendOffline: 'Backend is not connected',
    add: 'Add',
    remove: 'Remove',
    search: 'Search',
    noData: 'No entries',
    rowsPerPage: 'Rows per page',
    invalidJson: 'Invalid JSON value',
    invalidDate: 'Invalid date',
    browse: 'Browse',
    pickFile: 'Pick a file',
    pickFolder: 'Pick a folder',
    path: 'Path',
    cwd: 'Current folder',
    pathMissing: 'Path does not exist',
    anyAccount: 'Any logged-in account',
    anyAdmin: 'Any admin',
    anyone: 'Anyone',
    noOne: 'No one',
    selectAccounts: 'Select accounts',
    differentForChildren: 'Different permission for folder content',
    sameForChildren: 'Same permission for folder content',
    unknownValue: 'Unknown value',
    filters: 'Filters',
    filter: 'Filter',
    addFilter: 'Add filter',
    clearFilters: 'Clear filters',
    noFilters: 'No filters',
    noFields: 'No filterable fields',
    field: 'Field',
    operator: 'Operator',
    value: 'Value',
    noValueNeeded: 'No value needed',
    logicAnd: 'Match all',
    logicOr: 'Match any',
    contains: 'Contains',
    notContains: 'Does not contain',
    startsWith: 'Starts with',
    endsWith: 'Ends with',
    equals: 'Equals',
    notEquals: 'Does not equal',
    greaterThan: 'Greater than',
    lessThan: 'Less than',
    greaterThanOrEqual: 'Greater or equal',
    lessThanOrEqual: 'Less or equal',
    isEmpty: 'Is empty',
    isNotEmpty: 'Is not empty',
    anyOf: 'Is any of',
    trueValue: 'True',
    falseValue: 'False',
    files: 'Files',
    folder: 'Folder',
    browserPlaceholder: 'File browsing, upload, download and file operations will be implemented in later frontend tasks.',
    currentPath: 'Current path',
    home: 'Home',
    parentFolder: 'Parent folder',
    loading: 'Loading...',
    loadFailed: 'Could not load the folder',
    listView: 'List',
    gridView: 'Grid',
    sortBy: 'Sort by',
    sortName: 'Name',
    sortSize: 'Size',
    sortModified: 'Modified',
    sortType: 'Type',
    sortAscending: 'Ascending',
    sortDescending: 'Descending',
    showHiddenFiles: 'Show dot files',
    pageSize: 'Page size',
    userPanel: 'User panel',
    accountExpiration: 'Account expiration',
    adminPanel: 'Admin panel',
    passwordChangeRequired: 'Password change required',
    loggedIn: 'Signed in',
    loggedOut: 'Signed out',
    readOnly: 'Read-only',
    download: 'Download',
    copyLink: 'Copy link',
    linkCopied: 'Link copied',
    openLink: 'Open link',
  },
  zh: {
    menu: '菜单',
    about: '关于',
    aboutText: 'HfsSharp 管理后台，基于 Vue 3 + Quasar 单文件页面构建。',
    theme: '主题',
    darkTheme: '深色主题',
    lightTheme: '浅色主题',
    language: '语言',
    ok: '确定',
    cancel: '取消',
    confirm: '请确认',
    info: '提示',
    success: '已保存',
    error: '错误',
    close: '关闭',
    dashboard: '总览',
    plugins: '插件',
    username: '用户名',
    password: '密码',
    login: '登录',
    logout: '退出登录',
    pluginStatus: '插件状态',
    backendOffline: '后端未连接',
    add: '新增',
    remove: '删除',
    search: '搜索',
    noData: '暂无内容',
    rowsPerPage: '每页行数',
    invalidJson: 'JSON 格式无效',
    invalidDate: '日期无效',
    browse: '浏览',
    pickFile: '选择文件',
    pickFolder: '选择文件夹',
    path: '路径',
    cwd: '当前目录',
    pathMissing: '路径不存在',
    anyAccount: '任何已登录账号',
    anyAdmin: '任何管理员',
    anyone: '任何人',
    noOne: '无人',
    selectAccounts: '选择账号',
    differentForChildren: '文件夹内容使用不同权限',
    sameForChildren: '文件夹内容使用相同权限',
    unknownValue: '未知值',
    filters: '筛选',
    filter: '筛选条件',
    addFilter: '添加条件',
    clearFilters: '清空条件',
    noFilters: '暂无筛选条件',
    noFields: '没有可筛选字段',
    field: '字段',
    operator: '运算符',
    value: '值',
    noValueNeeded: '无需填写值',
    logicAnd: '满足全部',
    logicOr: '满足任一',
    contains: '包含',
    notContains: '不包含',
    startsWith: '开头为',
    endsWith: '结尾为',
    equals: '等于',
    notEquals: '不等于',
    greaterThan: '大于',
    lessThan: '小于',
    greaterThanOrEqual: '大于等于',
    lessThanOrEqual: '小于等于',
    isEmpty: '为空',
    isNotEmpty: '不为空',
    anyOf: '属于以下任一',
    trueValue: '是',
    falseValue: '否',
    files: '文件',
    folder: '文件夹',
    browserPlaceholder: '文件浏览、上传、下载与文件操作将在后续前端任务中实现。',
    currentPath: '当前路径',
    home: '根目录',
    parentFolder: '上级目录',
    loading: '加载中...',
    loadFailed: '无法加载目录',
    listView: '列表',
    gridView: '网格',
    sortBy: '排序',
    sortName: '名称',
    sortSize: '大小',
    sortModified: '修改时间',
    sortType: '类型',
    sortAscending: '升序',
    sortDescending: '降序',
    showHiddenFiles: '显示点文件',
    pageSize: '每页数量',
    userPanel: '用户面板',
    accountExpiration: '账号有效期',
    adminPanel: '管理后台',
    passwordChangeRequired: '需要修改密码',
    loggedIn: '已登录',
    loggedOut: '已退出登录',
    readOnly: '只读',
    download: '下载',
    copyLink: '复制链接',
    linkCopied: '链接已复制',
    openLink: '打开链接',
  },
}

function normalize(code: string): string {
  const lower = (code || '').toLowerCase()
  if (lower.startsWith('zh'))
    return 'zh'
  return lower.startsWith('en') ? 'en' : ''
}

function detectLang(): string {
  let stored = ''
  try {
    stored = localStorage.getItem(STORAGE_KEY) ?? ''
  }
  catch {
    stored = ''
  }
  const fromStorage = normalize(stored)
  if (fromStorage)
    return fromStorage

  const name = String(getBootstrap()?.lang?.name ?? '')
  const fromBootstrap = normalize(name)
  if (fromBootstrap)
    return fromBootstrap

  const fromBrowser = normalize(navigator.language)
  return fromBrowser || 'en'
}

export interface AdminI18nState {
  lang: string
  available: string[]
}

export const i18n = reactive<AdminI18nState>({
  lang: detectLang(),
  available: Object.keys(dictionaries),
})

export function t(key: string, params: TranslationParams = {}): string {
  const template = dictionaries[i18n.lang]?.[key] ?? dictionaries.en[key] ?? key
  return template.replace(/\{(\w+)\}/g, (_, name: string) =>
    name in params ? String(params[name]) : `{${name}}`)
}

/** Merge incremental translations, e.g. from uploaded hfs-admin-lang packs. */
export function loadTranslations(lang: string, values: MessageMap): void {
  const code = normalize(lang) || lang.toLowerCase()
  dictionaries[code] = { ...(dictionaries[code] ?? {}), ...values }
  if (!i18n.available.includes(code))
    i18n.available.push(code)
}

export function registerLanguage(lang: string, values: MessageMap): void {
  loadTranslations(lang, values)
}

export function setLang(lang: string): void {
  const code = normalize(lang) || lang.toLowerCase()
  if (!(code in dictionaries))
    return
  i18n.lang = code
  document.documentElement.lang = code
  try {
    localStorage.setItem(STORAGE_KEY, code)
  }
  catch {
    // Storage can be disabled; the selected language still applies this session.
  }
}

export function installI18n(): void {
  const code = i18n.lang in dictionaries ? i18n.lang : 'en'
  i18n.lang = code
  document.documentElement.lang = code
}

export function useI18n() {
  return { i18n, t, setLang, loadTranslations }
}
