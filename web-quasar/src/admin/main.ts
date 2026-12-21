import { bootstrap } from '../shared/bootstrap'
import router from './router'

bootstrap(router, {
  title: 'HFS 管理后台',
  subtitle: '单文件构建骨架',
  authGuard: true,
  groups: ['dashboard', 'vfs', 'accounts', 'options', 'logs', 'network', 'language', 'html', 'plugins'],
  nav: [
    { path: '/dashboard', label: '总览', labelKey: 'dashboard', group: 'dashboard', icon: 'home' },
    { path: '/vfs', label: 'VFS', labelKey: 'vfs', group: 'vfs', icon: 'folder' },
    { path: '/accounts', label: '账号', labelKey: 'accounts', group: 'accounts', icon: 'people' },
    { path: '/options', label: '选项', labelKey: 'options', group: 'options', icon: 'tune' },
    { path: '/logs', label: '日志监控', labelKey: 'logs', group: 'logs', icon: 'monitor' },
    { path: '/network', label: '网络与证书', labelKey: 'network', group: 'network', icon: 'earth' },
    { path: '/language', label: '语言', labelKey: 'languagePage', group: 'language', icon: 'translate' },
    { path: '/html', label: '自定义 HTML', labelKey: 'customHtml', group: 'html', icon: 'code' },
    { path: '/plugins', label: '插件', labelKey: 'plugins', group: 'plugins', icon: 'puzzle' },
  ],
})
