<template>
  <q-page padding>
    <div class="row items-center justify-between q-mb-md">
      <div>
        <div class="text-h5">{{ t('dashboard') }}</div>
        <div class="text-caption text-grey">{{ t('dashboardSubtitle') }}</div>
      </div>
      <q-btn dense outline icon="refresh" :label="t('refresh')" :loading="loading" @click="load" />
    </div>

    <q-banner v-if="loadError" dense class="bg-negative text-white q-mb-md">
      {{ loadError }}
    </q-banner>

    <div v-if="loading && !status" class="text-grey">{{ t('loading') }}</div>

    <template v-else-if="status">
      <div class="column q-gutter-sm q-mb-lg">
        <div v-for="(alert, index) in alerts" :key="`alert-${index}`" class="row items-center no-wrap">
          <q-icon name="warning" size="24px" color="warning" class="q-mr-sm" />
          <span class="text-subtitle1">{{ alert }}</span>
        </div>

        <div class="row items-center no-wrap">
          <q-icon name="check_circle" size="24px" color="positive" class="q-mr-sm" />
          <span class="text-subtitle1">{{ t('serverWorking') }}</span>
        </div>

        <div v-if="noSharedFiles" class="row items-center no-wrap">
          <q-icon name="warning" size="24px" color="warning" class="q-mr-sm" />
          <span class="text-subtitle1">
            {{ t('noSharedFiles') }} —
            <a href="#/vfs" class="text-primary" @click.prevent="router.push('/vfs')">{{ t('addSome') }}</a>
          </span>
        </div>

        <div class="row items-center no-wrap">
          <q-icon name="information-outline" size="24px" color="primary" class="q-mr-sm" />
          <span class="text-subtitle1">
            <template v-if="account?.adminActualAccess">
              {{ t('welcomeUser', { username: session.username }) }}
            </template>
            <template v-else>
              {{ t('localhostAdminAccessNotice') }}
              <template v-if="status.anyAccountCanLoginAdmin === false">
                — {{ t('toAccessFromAnotherComputer') }}<a href="#/accounts" class="text-primary" @click.prevent="router.push('/accounts')">{{ t('createAdminAccount') }}</a>
              </template>
            </template>
          </span>
        </div>

        <div v-if="!href" class="row items-center no-wrap">
          <q-icon name="warning" size="24px" color="warning" class="q-mr-sm" />
          <span class="text-subtitle1">
            {{ t('frontendUnreachable') }} —
            <a href="#/options" class="text-primary" @click.prevent="router.push('/options')">{{ t('switchHttpOrHttps') }}</a>
          </span>
        </div>

        <div v-if="status.acmeRenewError" class="row items-center no-wrap">
          <q-icon name="warning" size="24px" color="warning" class="q-mr-sm" />
          <span class="text-subtitle1">{{ t('acmeRenewError', { error: status.acmeRenewError }) }}</span>
        </div>

        <div v-if="blacklistedPlugins.length" class="row items-center no-wrap">
          <q-icon name="warning" size="24px" color="warning" class="q-mr-sm" />
          <span class="text-subtitle1">{{ t('blacklistedPlugins', { list: blacklistedPlugins.join(', ') }) }}</span>
        </div>

        <div v-if="proxyWarning" class="row items-start no-wrap">
          <q-icon name="warning" size="24px" color="warning" class="q-mr-sm" />
          <div class="text-subtitle1">
            {{ proxyWarning }} —
            <a href="#/options" class="text-primary" @click.prevent="router.push('/options')">{{ t('setNumberOfProxies') }}</a>
            — {{ t('unlessYouAreSure') }}<q-btn
              dense flat size="sm" color="primary" :label="t('ignoreWarning')"
              :loading="ignoringProxyWarning" @click="ignoreProxyWarning"
            />
          </div>
        </div>

        <div v-if="status.frpDetected" class="row items-start no-wrap">
          <q-icon name="warning" size="24px" color="warning" class="q-mr-sm" />
          <div class="text-subtitle1">
            <div>{{ t('frpTcpWarning') }}</div>
            <ol class="q-pl-md q-my-xs">
              <li>{{ t('frpHttpSolution') }}</li>
              <li>{{ t('frpNonLocalhostSolution') }}</li>
              <li>{{ t('frpDisableLocalhostAdminSolution') }}</li>
            </ol>
          </div>
        </div>

        <div class="row items-center no-wrap">
          <q-icon name="information-outline" size="24px" color="primary" class="q-mr-sm" />
          <span class="text-subtitle1">
            {{ t('adminPanelIntro') }} —
            <a :href="frontendHref" target="_blank" rel="noopener" class="text-primary">{{ t('openFrontend') }}</a>
          </span>
        </div>
      </div>

      <div class="row q-col-gutter-md q-mb-md">
        <div class="col-6 col-md-3">
          <q-card flat bordered class="text-center q-pa-md full-height">
            <div class="text-subtitle1 text-weight-medium q-mb-xs">{{ status.version || '—' }}</div>
            <div class="text-caption text-grey">{{ t('version') }}</div>
          </q-card>
        </div>
        <div class="col-6 col-md-3">
          <q-card flat bordered class="text-center q-pa-md full-height">
            <div class="text-subtitle1 text-weight-medium q-mb-xs">{{ formatDate(status.started) }}</div>
            <div class="text-caption text-grey">{{ t('startedAt') }}</div>
          </q-card>
        </div>
        <div class="col-6 col-md-3">
          <q-card flat bordered class="text-center q-pa-md full-height">
            <div class="text-subtitle1 text-weight-medium q-mb-xs">{{ formatBytes(status.ram) }}</div>
            <div class="text-caption text-grey">{{ t('memoryUsage') }}</div>
          </q-card>
        </div>
        <div class="col-6 col-md-3">
          <q-card flat bordered class="text-center q-pa-md full-height">
            <div class="text-subtitle1 text-weight-medium q-mb-xs">{{ status.platform || '—' }}</div>
            <div class="text-caption text-grey">{{ t('platformLabel') }}</div>
          </q-card>
        </div>
        <div class="col-6 col-md-3">
          <q-card flat bordered class="text-center q-pa-md full-height">
            <div class="text-subtitle1 text-weight-medium q-mb-xs">{{ portValue(http) }}</div>
            <div class="text-caption text-grey">{{ t('httpPort') }}</div>
            <q-chip dense size="sm" class="q-mt-xs" :color="http?.listening ? 'positive' : 'grey'" text-color="white">
              {{ http?.listening ? t('listening') : t('notListening') }}
            </q-chip>
          </q-card>
        </div>
        <div class="col-6 col-md-3">
          <q-card flat bordered class="text-center q-pa-md full-height">
            <div class="text-subtitle1 text-weight-medium q-mb-xs">{{ portValue(https) }}</div>
            <div class="text-caption text-grey">{{ t('httpsPort') }}</div>
            <q-chip dense size="sm" class="q-mt-xs" :color="https?.listening ? 'positive' : 'grey'" text-color="white">
              {{ https?.listening ? t('listening') : t('notListening') }}
            </q-chip>
          </q-card>
        </div>
        <div class="col-6 col-md-3">
          <q-card flat bordered class="text-center q-pa-md full-height">
            <div class="text-subtitle1 text-weight-medium q-mb-xs">{{ status.apiVersion ?? '—' }}</div>
            <div class="text-caption text-grey">{{ t('apiVersionLabel') }}</div>
          </q-card>
        </div>
        <div class="col-6 col-md-3">
          <q-card flat bordered class="text-center q-pa-md full-height">
            <div class="text-subtitle1 text-weight-medium q-mb-xs">{{ formatDate(status.build) }}</div>
            <div class="text-caption text-grey">{{ t('buildTime') }}</div>
          </q-card>
        </div>
      </div>

      <div class="row q-col-gutter-md items-start">
        <div class="col-12 col-lg-6">
          <q-card flat bordered class="q-pa-md full-height">
            <div class="row items-center q-gutter-sm q-mb-sm">
              <q-icon name="earth" size="24px" />
              <div class="text-subtitle1">{{ t('addressInfo') }}</div>
            </div>
            <div class="row q-mb-sm">
              <div class="col-12 col-sm-4 text-caption text-grey">{{ t('serverUrls') }}</div>
              <div class="col-12 col-sm-8">
                <template v-if="serverUrls.length">
                  <div v-for="url in serverUrls" :key="url">
                    <a :href="url" target="_blank" rel="noopener" class="text-primary">{{ url }}</a>
                  </div>
                </template>
                <span v-else>—</span>
              </div>
            </div>
            <div class="row q-mb-sm">
              <div class="col-12 col-sm-4 text-caption text-grey">{{ t('localIps') }}</div>
              <div class="col-12 col-sm-8">{{ localIps.length ? localIps.join(', ') : '—' }}</div>
            </div>
            <div class="row q-mb-sm">
              <div class="col-12 col-sm-4 text-caption text-grey">{{ t('connectionAddress') }}</div>
              <div class="col-12 col-sm-8">{{ status.connectionAddress || '—' }}</div>
            </div>
            <div class="row">
              <div class="col-12 col-sm-4 text-caption text-grey">{{ t('baseUrl') }}</div>
              <div class="col-12 col-sm-8">{{ status.baseUrl || '—' }}</div>
            </div>
          </q-card>
        </div>

        <div class="col-12 col-lg-6">
          <q-card flat bordered class="q-pa-md full-height">
            <div class="row items-center q-gutter-sm q-mb-sm">
              <q-icon name="dns" size="24px" />
              <div class="text-subtitle1">{{ t('runtimeInfo') }}</div>
            </div>
            <div class="row q-mb-sm">
              <div class="col-12 col-sm-4 text-caption text-grey">{{ t('configFile') }}</div>
              <div class="col-12 col-sm-8 text-break">{{ status.configFile || '—' }}</div>
            </div>
            <div class="row q-mb-sm">
              <div class="col-12 col-sm-4 text-caption text-grey">{{ t('cwd') }}</div>
              <div class="col-12 col-sm-8 text-break">{{ status.cwd || '—' }}</div>
            </div>
            <div class="row q-mb-sm">
              <div class="col-12 col-sm-4 text-caption text-grey">{{ t('sharedRoots') }}</div>
              <div class="col-12 col-sm-8">
                <template v-if="roots.length">
                  <div v-for="[mask, source] in roots" :key="mask">
                    <code>{{ mask }}</code> → <code>{{ source }}</code>
                  </div>
                </template>
                <span v-else class="text-grey">{{ t('noRoots') }}</span>
              </div>
            </div>
            <div class="row">
              <div class="col-12 col-sm-4 text-caption text-grey">{{ t('pluginStatus') }}</div>
              <div class="col-12 col-sm-8">{{ pluginStatusText }}</div>
            </div>
          </q-card>
        </div>
      </div>
    </template>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import { apiCall, getBootstrap } from '../../shared/api'
import type { PluginStatus, PortStatusInfo, StatusInfo, VfsConfig } from '../../shared/types'
import { t } from '../i18n'
import { session } from '../session'
import { confirmDialog, errorMessage, notifyError, notifySuccess } from '../ui'

interface AccountInfo {
  adminActualAccess?: boolean
}

interface DashboardConfig {
  proxies?: number
  ignore_proxies?: boolean
  vfs?: VfsConfig
}

const DAY = 86_400_000

const router = useRouter()

const status = ref<StatusInfo>()
const pluginStatus = ref<PluginStatus>()
const config = ref<DashboardConfig>({})
const account = ref<AccountInfo>()
const loading = ref(false)
const ignoringProxyWarning = ref(false)
const loadError = ref('')

const alerts = computed(() => status.value?.alerts ?? [])
const blacklistedPlugins = computed(() => status.value?.blacklistedInstalledPlugins ?? [])
const localIps = computed(() => status.value?.ips ?? [])
const serverUrls = computed(() => [
  ...(status.value?.urls?.http ?? []),
  ...(status.value?.urls?.https ?? []),
])
const roots = computed(() => Object.entries(status.value?.roots ?? {}))

const http = computed(() => status.value?.http)
const https = computed(() => status.value?.https)

const goSecure = computed(() => (!http.value?.listening && https.value?.listening ? 's' : ''))
const srv = computed(() => goSecure.value ? https.value : (http.value?.listening ? http.value : undefined))
const href = computed(() => {
  const server = srv.value
  if (!server || typeof server.port !== 'number')
    return ''
  const protocol = goSecure.value ? 'https' : 'http'
  const defaultPort = goSecure.value ? 443 : 80
  const suffix = server.port === defaultPort ? '' : `:${server.port}`
  return `${protocol}://${window.location.hostname}${suffix}`
})

const noSharedFiles = computed(() => {
  const vfs = config.value.vfs
  if (!vfs)
    return false
  return !vfs.children?.length && !vfs.source
})

const proxyWarning = computed(() => {
  const cfg = config.value
  const st = status.value
  if (!st || cfg.ignore_proxies)
    return ''
  if (!cfg.proxies && st.proxyDetected)
    return t('proxyDetectedNoneConfigured')
  if (cfg.proxies && !st.proxyDetected) {
    const started = Number(new Date(st.started ?? ''))
    if (Date.now() - started > DAY)
      return t('configuredProxiesNotDetected', { proxyCount: cfg.proxies })
  }
  return ''
})

const pluginStatusText = computed(() => {
  const info = pluginStatus.value
  if (!info)
    return '—'
  const label = info.enabled ? t('pluginEnabled') : t('pluginDisabled')
  return info.message ? `${label} · ${info.message}` : label
})

const frontendHref = computed(() => {
  const boot = getBootstrap()
  return (boot?.prefixUrl ?? '') + (boot?.frontendUri ?? '/~/frontend/')
})

function portValue(port?: PortStatusInfo): string {
  if (!port)
    return '—'
  const value = port.listening ? port.port : port.configuredPort
  if (typeof value !== 'number' || value < 0)
    return '—'
  return String(value)
}

function formatDate(value?: string): string {
  if (!value)
    return '—'
  const date = new Date(value)
  return Number.isNaN(date.getTime()) ? t('invalidDate') : date.toLocaleString()
}

function formatBytes(value: unknown): string {
  const bytes = Number(value ?? 0)
  if (!Number.isFinite(bytes) || bytes <= 0)
    return '0 B'
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  let size = bytes
  let index = 0
  while (size >= 1024 && index < units.length - 1) {
    size /= 1024
    index++
  }
  return `${size.toFixed(index === 0 ? 0 : 1)} ${units[index]}`
}

async function load(): Promise<void> {
  loading.value = true
  loadError.value = ''
  try {
    const username = session.username
    const [statusRes, pluginRes, configRes, accountRes] = await Promise.all([
      apiCall<StatusInfo>('get_status'),
      apiCall<PluginStatus>('get_plugin_status'),
      apiCall<DashboardConfig>('get_config', { only: ['proxies', 'ignore_proxies', 'vfs'] }),
      username
        ? apiCall<AccountInfo>('get_account', { username })
        : Promise.resolve(undefined),
    ])
    status.value = statusRes
    pluginStatus.value = pluginRes
    config.value = configRes ?? {}
    account.value = accountRes
  }
  catch (error) {
    loadError.value = errorMessage(error)
    notifyError(error)
  }
  finally {
    loading.value = false
  }
}

async function ignoreProxyWarning(): Promise<void> {
  if (!await confirmDialog(t('ignoreWarningConfirm')))
    return
  ignoringProxyWarning.value = true
  try {
    await apiCall('set_config', { values: { ignore_proxies: true } })
    notifySuccess()
    await load()
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    ignoringProxyWarning.value = false
  }
}

onMounted(load)
</script>
