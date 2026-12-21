<template>
  <q-page padding>
    <div class="row items-center justify-between q-mb-md">
      <div>
        <div class="text-h5">网络与证书</div>
        <div class="text-caption text-grey">网络状态、端口映射、自检、HTTPS 证书与动态 DNS</div>
      </div>
      <q-btn dense outline icon="refresh" label="刷新全部" :loading="loading" @click="loadAll" />
    </div>

    <q-banner v-if="loadError" dense class="bg-negative text-white q-mb-md">
      {{ loadError }}
    </q-banner>

    <!-- 网络拓扑 -->
    <q-card flat bordered class="q-pa-md q-mb-md">
      <div class="row items-center q-gutter-sm q-mb-sm">
        <q-icon name="earth" size="24px" />
        <div class="text-subtitle1">网络状态</div>
        <q-space />
        <q-btn dense outline icon="refresh" label="重新探测" :loading="mapping" @click="reloadNat" />
        <q-btn dense color="primary" icon="check" label="自检" :loading="checking" @click="verify()" />
      </div>

      <q-banner v-if="natError" dense class="bg-warning text-white q-mb-sm">
        NAT 信息获取失败：{{ natError }}
      </q-banner>

      <div class="row q-col-gutter-sm items-stretch">
        <div class="col-12 col-md-4">
          <q-card flat bordered class="q-pa-sm full-height">
            <div class="row items-center q-gutter-xs">
              <q-icon name="server" :color="serverColor" />
              <div class="text-subtitle2">本机服务器</div>
            </div>
            <div class="text-caption q-mt-xs">IP：{{ nat?.localIp || '未知' }}</div>
            <div class="text-caption">端口：{{ nat?.internalPort || '未知' }}</div>
            <div class="text-caption">协议：{{ nat?.proto || 'http' }}</div>
          </q-card>
        </div>

        <div class="col-12 col-md-4">
          <q-card flat bordered class="q-pa-sm full-height">
            <div class="row items-center q-gutter-xs">
              <q-icon name="router" :color="routerColor" />
              <div class="text-subtitle2">路由器 / 网关</div>
            </div>
            <div class="text-caption q-mt-xs">网关：{{ nat?.gatewayIp || '未知' }}</div>
            <div class="text-caption">
              UPnP：{{ nat?.upnp ? '可用' : '不可用' }}
              <span v-if="nat?.mapped"> · 已映射私有端口 {{ mappedPort ?? '?' }}</span>
            </div>
            <div class="text-caption">
              端口映射：{{ mappedPort ?? '无' }}
              <span v-if="wrongMap">（应为 {{ nat?.internalPort }}）</span>
            </div>
            <div class="q-mt-xs">
              <q-btn
                dense
                outline
                icon="link"
                label="配置端口映射"
                :disable="mapping"
                @click="configure"
              />
            </div>
          </q-card>
        </div>

        <div class="col-12 col-md-4">
          <q-card flat bordered class="q-pa-sm full-height">
            <div class="row items-center q-gutter-xs">
              <q-icon name="web" :color="internetColor" />
              <div class="text-subtitle2">互联网</div>
            </div>
            <div v-if="publicIpsError" class="text-caption text-negative q-mt-xs">
              公网 IP 获取失败：{{ publicIpsError }}
            </div>
            <div v-else class="text-caption q-mt-xs">
              公网 IP：
              <span v-if="publicIps && publicIps.length">{{ publicIps.join(', ') }}</span>
              <span v-else>未知</span>
            </div>
            <div class="text-caption">
              外部/路由器 IP：{{ nat?.externalIp || '未知' }}
            </div>
            <div v-if="doubleNat" class="text-caption text-warning">
              检测到双重 NAT：路由器外部 IP 与公网 IP 不一致。
            </div>
            <div v-if="checking" class="q-mt-xs">
              <q-linear-progress indeterminate color="primary" />
            </div>
            <div class="text-caption q-mt-xs">
              自检结果：
              <template v-if="checkResult === true">通过</template>
              <template v-else-if="checkResult === false">未通过</template>
              <template v-else>未检测</template>
            </div>
          </q-card>
        </div>
      </div>
    </q-card>

    <div class="row q-col-gutter-md">
      <!-- 地址与域名 roots -->
      <div class="col-12 col-lg-6">
        <q-card flat bordered class="q-pa-md">
          <div class="row items-center q-gutter-sm q-mb-sm">
            <q-icon name="link" size="24px" />
            <div class="text-subtitle1">主地址与域名</div>
          </div>

          <div class="row items-center q-gutter-sm q-mb-sm">
            <span class="text-body2">主地址：</span>
            <code>{{ configuredBaseUrl || '自动（未配置）' }}</code>
            <q-space />
            <q-btn dense outline label="修改" @click="changeBaseUrl" />
          </div>
          <div class="text-caption text-grey q-mb-sm">
            当前访问地址：{{ status?.baseUrl || configuredBaseUrl || '未知' }}
          </div>

          <q-separator class="q-my-sm" />

          <ArrayField
            :model-value="rootRows"
            label="域名根目录映射"
            add-label="添加域名"
            :create-value="() => ({ host: '', root: '' })"
            reorder
            @update:model-value="updateRootRows"
          >
            <template #item="{ value, update }">
              <div class="row q-col-gutter-sm full-width">
                <div class="col-12 col-sm-6">
                  <q-input
                    :model-value="rootRow(value).host"
                    label="域名 / 主机"
                    hint="支持通配符：*.domain.com|other.com"
                    :error="rootRow(value).host.includes('/')"
                    :error-message="rootRow(value).host.includes('/') ? '此处不要填写 URL 或路径！' : ''"
                    dense
                    @update:model-value="raw => update({ ...rootRow(value), host: String(raw ?? '') })"
                  />
                </div>
                <div class="col-12 col-sm-6">
                  <q-input
                    :model-value="rootRow(value).root"
                    label="根路径"
                    placeholder="默认"
                    hint="VFS 中的根路径"
                    dense
                    @update:model-value="raw => update({ ...rootRow(value), root: String(raw ?? '') })"
                  />
                </div>
              </div>
            </template>
          </ArrayField>

          <div class="q-mt-sm">
            <VerticalSwitch
              :model-value="forceAddress"
              label="只接受上面列出的域名"
              @update:model-value="value => forceAddress = value"
            />
          </div>

          <div class="row items-center q-gutter-sm q-mt-sm">
            <q-btn
              dense
              color="primary"
              icon="save"
              label="保存地址设置"
              :loading="savingAddress"
              :disable="!addressChanged"
              @click="saveAddress"
            />
            <span class="text-caption text-grey">{{ addressChanged ? '有未保存更改' : '已保存' }}</span>
          </div>
        </q-card>
      </div>

      <!-- HTTPS 与证书 -->
      <div class="col-12 col-lg-6">
        <q-card flat bordered class="q-pa-md">
          <div class="row items-center q-gutter-sm q-mb-sm">
            <q-icon name="lock" size="24px" :color="httpsListening ? 'positive' : 'warning'" />
            <div class="text-subtitle1">HTTPS</div>
            <q-space />
            <q-badge :color="httpsListening ? 'positive' : 'warning'" text-color="white">
              {{ httpsListening ? `监听 ${httpsInfo?.port ?? ''}` : '未监听' }}
            </q-badge>
          </div>

          <div v-if="httpsDisabled" class="row items-center q-gutter-sm q-mb-sm">
            <span class="text-body2">HTTPS 已禁用（https_port = {{ httpsInfo?.configuredPort ?? -1 }}）</span>
            <q-btn dense outline color="primary" label="启用 HTTPS" @click="enableHttps" />
          </div>

          <q-separator class="q-my-sm" />

          <div v-if="certLoading" class="text-grey">正在读取证书…</div>
          <template v-else-if="certInfo && certInfo.none">
            <div class="row items-center q-gutter-sm q-mb-sm">
              <q-icon name="certificate" color="warning" />
              <span class="text-body2">当前未配置证书</span>
            </div>
            <div class="row q-gutter-sm">
              <q-btn dense color="primary" icon="key" label="生成自签证书" :loading="makingCert" @click="makeSelfSigned" />
            </div>
            <div class="text-caption text-grey q-mt-sm">
              自签证书仅用于测试；公开站点建议使用下方 ACME 申请 Let's Encrypt 证书。
            </div>
          </template>
          <template v-else-if="certInfo">
            <div class="text-body2 q-mb-xs">当前证书</div>
            <div class="text-caption">域名：{{ certNames || '-' }}</div>
            <div class="text-caption">颁发者：{{ certIssuer }}</div>
            <div class="text-caption">
              有效期：{{ formatTimestamp(certInfo.validFrom) }} – {{ formatTimestamp(certInfo.validTo) }}
            </div>
            <div class="row q-gutter-sm q-mt-sm">
              <q-btn dense outline icon="key" label="重新生成自签证书" :loading="makingCert" @click="makeSelfSigned" />
            </div>
          </template>
          <div v-else-if="certError" class="text-negative text-caption">{{ certError }}</div>
        </q-card>
      </div>

      <!-- ACME -->
      <div class="col-12 col-lg-6">
        <q-card flat bordered class="q-pa-md">
          <div class="row items-center q-gutter-sm q-mb-sm">
            <q-icon name="certificate" size="24px" />
            <div class="text-subtitle1">ACME 自动证书（Let's Encrypt）</div>
          </div>

          <div v-if="!acmeValues" class="text-grey">
            {{ acmeError ? `ACME 设置加载失败：${acmeError}` : '正在加载 ACME 设置…' }}
          </div>
          <template v-else>
            <q-input
              :model-value="acmeDomainText"
              label="证书域名"
              hint="多个域名用换行或逗号分隔；通配符（*.example.com）只能使用 DNS 验证"
              type="textarea"
              autogrow
              dense
              :disable="acmeRunning"
              :error="acmeWildcard && acmeValues.challenge === 'http-01'"
              :error-message="acmeWildcard && acmeValues.challenge === 'http-01' ? 'HTTP 验证无法签发通配符证书，请选择 DNS 提供商。' : ''"
              @update:model-value="onAcmeDomainInput"
            />
            <q-banner v-if="acmeHasIp" dense class="bg-info text-white q-mt-xs">
              为 IP 地址签发的证书有效期很短，且需要公网可达。
            </q-banner>

            <q-select
              class="q-mt-sm"
              :model-value="acmeValues.challenge"
              :options="challengeOptions"
              label="验证方式"
              hint="HTTP 验证需要 80 端口可被公网访问；DNS 验证需要可用的 DNS 提供商"
              dense
              emit-value
              map-options
              :disable="acmeRunning"
              @update:model-value="onAcmeChallengeChange"
            />
            <div v-if="acmeValues.challenge === 'dns-01'" class="q-mt-xs">
              <q-banner dense class="bg-warning text-white">
                当前构建没有可用的 DNS 提供商，暂时无法使用 DNS 验证。
              </q-banner>
            </div>

            <div class="row items-center q-gutter-sm q-mt-sm">
              <VerticalSwitch
                :model-value="acmeValues.renew"
                label="到期前自动续期"
                :disable="acmeRunning || !acmeValues.domain"
                @update:model-value="value => updateAcme({ renew: value })"
              />
              <q-space />
              <q-btn
                dense
                color="primary"
                icon="send"
                label="申请证书"
                :loading="acmeRequesting"
                :disable="acmeRequestDisabled"
                @click="requestCertificate"
              />
            </div>

            <q-banner v-if="status?.acmeRenewError" dense class="bg-negative text-white q-mt-sm">
              {{ status?.acmeRenewError }}
            </q-banner>
            <q-banner v-if="acmeError" dense class="bg-negative text-white q-mt-sm">
              {{ acmeError }}
            </q-banner>
            <q-banner v-if="acmeStreamError" dense class="bg-warning text-white q-mt-sm">
              {{ acmeStreamError }}
            </q-banner>
            <q-banner
              v-if="acmeProgress && acmeProgress.state !== 'idle' && acmeProgress.message"
              dense
              class="q-mt-sm text-white"
              :class="acmeProgressClass"
            >
              {{ acmeProgress.message }}<span v-if="acmeProgress.domain"> · {{ acmeProgress.domain }}</span>
            </q-banner>
            <q-banner v-if="acmeProgress?.warning" dense class="bg-warning text-white q-mt-sm">
              {{ acmeProgress?.warning }}
            </q-banner>
            <q-linear-progress v-if="acmeRunning" indeterminate color="primary" class="q-mt-sm" />
            <div v-if="acmeSaving" class="text-caption text-grey q-mt-xs">正在保存 ACME 设置…</div>
          </template>
        </q-card>
      </div>

      <!-- 动态 DNS -->
      <div class="col-12 col-lg-6">
        <q-card flat bordered class="q-pa-md">
          <div class="row items-center q-gutter-sm q-mb-sm">
            <q-icon name="dns" size="24px" />
            <div class="text-subtitle1">动态 DNS 更新器</div>
          </div>

          <div v-if="ddns" class="row items-center q-gutter-xs q-mb-sm">
            <q-icon
              :name="ddns.error ? 'alert_circle' : 'check_circle'"
              :color="ddns.error ? 'negative' : 'positive'"
            />
            <span class="text-caption">{{ formatTimestamp(ddns.ts) }}</span>
            <span class="text-caption"> – </span>
            <span class="text-caption" :class="ddns.error ? 'text-negative' : ''">
              {{ ddns.error ? `错误：${stripTags(ddns.error).slice(0, 500)}` : '更新成功' }}
            </span>
          </div>
          <div v-else-if="ddnsStreamError" class="text-caption text-warning q-mb-sm">
            {{ ddnsStreamError }}
          </div>

          <div class="text-caption text-grey q-mb-sm">
            当公网 IP 变化时，HFS 会请求下面的 URL 来更新你的动态 DNS 记录。
          </div>
          <q-input
            v-model="ddnsUrlDraft"
            label="更新器 URL"
            hint="可使用 $username、$password、$domain、$token 等占位符"
            type="textarea"
            autogrow
            dense
          />
          <div class="row items-center q-gutter-sm q-mt-sm">
            <q-btn dense color="primary" icon="save" label="保存" :loading="savingDdns" @click="saveDdns" />
            <q-btn dense outline label="NoIP 向导" @click="runDdnsWizard('noip')" />
            <q-btn dense outline label="DuckDNS 向导" @click="runDdnsWizard('duckdns')" />
          </div>
        </q-card>
      </div>

      <!-- Geo IP -->
      <div class="col-12">
        <q-card flat bordered class="q-pa-md">
          <div class="row items-center q-gutter-sm q-mb-sm">
            <q-icon name="earth" size="24px" />
            <div class="text-subtitle1">Geo IP</div>
          </div>

          <div class="row q-col-gutter-md items-start">
            <div class="col-12 col-md-6">
              <VerticalSwitch
                :model-value="geoEnable"
                label="启用地理位置数据库"
                hint="需要 GeoIP 数据库"
                @update:model-value="value => geoEnable = value"
              />
            </div>
            <template v-if="geoEnable">
              <div class="col-12 col-md-6">
                <q-select
                  v-model="geoAllow"
                  :options="geoRuleOptions"
                  label="规则"
                  dense
                  emit-value
                  map-options
                />
              </div>
              <template v-if="geoAllow !== 'null'">
                <div class="col-12 col-md-6">
                  <q-select
                    v-model="geoList"
                    :options="geoList"
                    label="选定国家代码"
                    placeholder="无"
                    hint="例如 IT、US"
                    multiple
                    use-chips
                    use-input
                    new-value-mode="add-unique"
                    dense
                  />
                </div>
                <div class="col-12 col-md-6">
                  <q-select
                    v-model="geoAllowUnknown"
                    :options="geoUnknownOptions"
                    label="无法确定国家时"
                    hint="本地 IP 不受限制"
                    dense
                    emit-value
                    map-options
                  />
                </div>
                <div class="col-12 col-md-6">
                  <q-input
                    v-model="geoIgnoreNet"
                    label="忽略的 IP 地址"
                    placeholder="无"
                    hint="绕过地理筛选"
                    dense
                  />
                </div>
              </template>
            </template>
          </div>
          <div class="row items-center q-gutter-sm q-mt-sm">
            <q-btn dense color="primary" icon="save" label="保存 Geo IP 设置" :loading="savingGeo" @click="saveGeo" />
          </div>
        </q-card>
      </div>
    </div>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { apiCall, apiPrefix } from '../../shared/api'
import { alertDialog, confirmDialog, errorMessage, notifyError, notifySuccess, promptDialog } from '../ui'
import ArrayField from '../components/ArrayField.vue'
import VerticalSwitch from '../components/VerticalSwitch.vue'

interface PortInfo {
  listening?: boolean
  port?: number
  configuredPort?: number
}

interface ServerStatus {
  http?: PortInfo
  https?: PortInfo
  urls?: { http?: string[], https?: string[] }
  baseUrl?: string
  acmeRenewError?: string | null
}

interface MappedInfo {
  private?: { port?: number }
  external?: { port?: number }
}

interface NatInfo {
  upnp?: boolean
  mapped80?: boolean
  proto?: string
  localIp?: string
  gatewayIp?: string
  externalIp?: string
  mapped?: MappedInfo | null
  internalPort?: number
  externalPort?: number
}

interface SelfCheckResult {
  success: boolean
  service: string
  url: string
}

interface CertInfo {
  none?: boolean
  subject?: Record<string, string>
  issuer?: Record<string, string>
  validFrom?: string
  validTo?: string
  altNames?: string[]
}

interface AcmeDns {
  id: string
  provider: string
  config_version: number
  credentials: Record<string, string>
}

interface AcmeProvider {
  id: string
  label?: string
  available?: boolean
  config_version?: number
  help_url?: string
  fields?: Array<{ key: string, label?: string, secret?: boolean }>
}

interface AcmeSettings {
  domain: string
  renew: boolean
  challenge: string
  dns: AcmeDns[]
  providers?: AcmeProvider[]
}

interface AcmeStatus {
  id: number
  state: string
  message?: string
  domain?: string
  warning?: string
}

interface DynamicDnsResult {
  ts?: string
  error?: string
  url?: string
}

interface RootRow {
  host: string
  root: string
}

const HIGHER_PORT = 1080

const loading = ref(false)
const loadError = ref('')
const config = ref<Record<string, unknown>>({})
const status = ref<ServerStatus | null>(null)

const nat = ref<NatInfo | null>(null)
const natError = ref('')
const publicIps = ref<string[] | undefined>([])
const publicIpsError = ref('')
const checking = ref(false)
const checkResult = ref<boolean | undefined>(undefined)
const mapping = ref(false)

// 地址设置
const rootRows = ref<RootRow[]>([])
const loadedRoots = ref<Record<string, string>>({})
const forceAddress = ref(false)
const loadedForceAddress = ref(false)
const savingAddress = ref(false)

// HTTPS 与证书
const certInfo = ref<CertInfo | null>(null)
const certLoading = ref(false)
const certError = ref('')
const makingCert = ref(false)

// ACME
const acmeValues = ref<AcmeSettings | null>(null)
const acmeError = ref('')
const acmeSaving = ref(false)
const acmeRequesting = ref(false)
const acmeProgress = ref<AcmeStatus | null>(null)
const acmeStreamError = ref('')
let acmePending: Promise<void> = Promise.resolve()
let acmeCompleted = 0
let acmeSource: EventSource | null = null

// DDNS
const ddns = ref<DynamicDnsResult | null>(null)
const ddnsStreamError = ref('')
const ddnsUrlDraft = ref('')
const savingDdns = ref(false)
let ddnsSource: EventSource | null = null

// Geo IP
const geoEnable = ref(false)
const geoAllow = ref<'null' | 'false' | 'true'>('null')
const geoAllowUnknown = ref<'true' | 'false'>('false')
const geoIgnoreNet = ref('')
const geoList = ref<string[]>([])
const savingGeo = ref(false)

const geoRuleOptions = [
  { label: '不限制', value: 'null' },
  { label: '阻止选定国家', value: 'false' },
  { label: '只允许选定国家', value: 'true' },
]
const geoUnknownOptions = [
  { label: '允许', value: 'true' },
  { label: '阻止', value: 'false' },
]

const challengeOptions = [
  { label: 'HTTP（http-01）', value: 'http-01' },
  { label: 'DNS（dns-01，需要 DNS 提供商）', value: 'dns-01' },
]

function asText(value: unknown): string {
  if (value === null || value === undefined)
    return ''
  return typeof value === 'string' ? value : String(value)
}

function wait(ms: number): Promise<void> {
  return new Promise(resolve => setTimeout(resolve, ms))
}

function formatTimestamp(value: unknown): string {
  if (!value)
    return ''
  const date = new Date(String(value))
  return Number.isNaN(date.getTime()) ? String(value) : date.toLocaleString()
}

function stripTags(html: string): string {
  return html
    .replace(/.+<body>(.+)<\/body>.+/is, (all, inner: string) => inner || all)
    .replace(/<[^>]+>/g, ' ')
}

// ---- 网络信息 ----

const mappedPort = computed(() => {
  const port = nat.value?.mapped?.private?.port
  return typeof port === 'number' ? port : undefined
})

const wrongMap = computed(() => {
  const mapped = mappedPort.value
  const port = nat.value?.internalPort
  return mapped && mapped !== port ? mapped : undefined
})

const doubleNat = computed(() => {
  const external = nat.value?.externalIp
  const ips = publicIps.value
  return Boolean(external && ips && ips.length && !ips.includes(external))
})

const serverColor = computed(() => {
  const httpOk = status.value?.http?.listening === true
  const httpsOk = status.value?.https?.listening === true
  if (httpOk || httpsOk)
    return 'positive'
  return 'warning'
})

const routerColor = computed(() => {
  if (checkResult.value === true)
    return 'positive'
  if (nat.value?.mapped)
    return wrongMap.value ? 'warning' : 'positive'
  return 'grey'
})

const internetColor = computed(() => {
  if (checkResult.value === true)
    return 'positive'
  if (checkResult.value === false)
    return 'negative'
  if (doubleNat.value)
    return 'warning'
  return 'grey'
})

async function loadNat(): Promise<void> {
  try {
    nat.value = await apiCall<NatInfo>('get_nat')
    natError.value = ''
  }
  catch (error) {
    nat.value = null
    natError.value = errorMessage(error)
  }
}

async function loadPublicIps(): Promise<void> {
  try {
    publicIps.value = await apiCall<string[]>('get_public_ips')
    publicIpsError.value = ''
  }
  catch (error) {
    publicIps.value = undefined
    publicIpsError.value = errorMessage(error)
  }
}

async function reloadNat(): Promise<void> {
  await Promise.all([loadNat(), loadPublicIps()])
}

function isIP(host: string): boolean {
  return /^\d{1,3}(\.\d{1,3}){3}$/.test(host) || host.includes(':')
}

function isNonPublicIp(address: string): boolean {
  const host = address.trim().replace(/^\[|\]$/g, '').toLowerCase()
  if (/^(10\.|192\.168\.|172\.(1[6-9]|2\d|3[01])\.|169\.254\.)/.test(host))
    return true
  if (host.includes(':'))
    return /^(::|::1|ff[\da-f]{2}:.*)$/.test(host)
  if (!/^\d+\.\d+\.\d+\.\d+$/.test(host))
    return false
  const [a, b] = host.split('.').map(Number)
  return a === 0 || a === 127 || a >= 224 || (a === 100 && b >= 64 && b <= 127)
}

async function checkDomain(domain: string): Promise<boolean> {
  if (!domain)
    return false
  try {
    await apiCall('check_domain', { domain })
    return false
  }
  catch (error) {
    const cont = await confirmDialog(errorMessage(error), {
      title: '域名检查失败',
      okLabel: '仍然继续',
      cancelLabel: '停止',
    })
    return !cont
  }
}

async function mapPort(external: number, msg = '', errMsg = '操作失败'): Promise<boolean> {
  mapping.value = true
  try {
    await apiCall('map_port', { external })
    await loadNat()
    if (msg)
      notifySuccess(msg)
    checkResult.value = undefined
    return true
  }
  catch (error) {
    const low = (external || nat.value?.internalPort || 0) < 1024
    const text = errMsg + '：' + errorMessage(error) + (low ? ' 路由器可能拒绝低端口映射。' : '')
    await alertDialog(text, 'error')
    return false
  }
  finally {
    mapping.value = false
  }
}

async function fixPort(): Promise<void> {
  const external = nat.value?.externalPort
  if (!external) {
    await alertDialog('未找到外部端口', 'error')
    return
  }
  await mapPort(external, '端口映射已修正')
}

async function configure(): Promise<void> {
  const data = nat.value
  if (!data)
    return
  if (wrongMap.value) {
    const fix = await confirmDialog(
      `路由器当前映射的私有端口是 ${wrongMap.value}，而服务器端口是 ${data.internalPort ?? '未知'}。是否修正？`,
      { title: '端口映射错误', okLabel: '修正' },
    )
    if (fix)
      await fixPort()
    return
  }
  if (!data.upnp) {
    await alertDialog(
      '当前环境没有可用的 UPnP。请参考 https://portforward.com/ 手动在路由器上配置端口转发。',
      '提示',
    )
    return
  }
  const initial = String(data.externalPort || data.internalPort || '')
  const res = await promptDialog(
    data.mapped
      ? '输入新的外部端口并确认；输入 0 或留空将移除现有映射。'
      : '输入要转发的公网端口并确认。',
    initial,
    { title: '端口映射' },
  )
  if (res === undefined)
    return
  const trimmed = res.trim()
  const port = trimmed === '' ? 0 : Number(trimmed)
  if (!Number.isInteger(port) || port < 0 || port > 65535) {
    await alertDialog('端口无效', 'error')
    return
  }
  await mapPort(port, port === 0 ? '端口映射已移除' : '端口映射已设置')
}

async function verify(again = false): Promise<void> {
  await loadNat()
  const data = nat.value
  if (!data)
    return
  checkResult.value = undefined
  if (!again) {
    const go = await confirmDialog(
      '自检会尝试从公网访问你的服务器，以确认端口映射与地址配置是否正确。',
      { title: '网络自检' },
    )
    if (!go)
      return
  }
  checking.value = true
  try {
    const rawBase = asText(status.value?.baseUrl || config.value.base_url)
    let hostname = ''
    if (rawBase) {
      try { hostname = new URL(rawBase).hostname }
      catch { hostname = '' }
    }
    if (hostname && isNonPublicIp(hostname)) {
      await alertDialog('主地址使用了非公网 IP，自检结果可能不准确。', 'warning')
      return
    }
    if (hostname && !isIP(hostname) && await checkDomain(hostname))
      return

    let urlResult: SelfCheckResult | null = null
    if (rawBase) {
      try {
        urlResult = await apiCall<SelfCheckResult>('self_check', { url: rawBase })
      }
      catch (error) {
        await alertDialog(errorMessage(error), 'error')
        return
      }
    }
    if (urlResult?.success) {
      checkResult.value = true
      await alertDialog('已确认服务器可通过互联网访问：' + urlResult.url, 'success')
    }
    else if (urlResult && urlResult.success === false) {
      await alertDialog(`配置的地址 ${rawBase} 未通过测试。`, 'warning')
    }

    let results: SelfCheckResult[]
    try {
      results = await apiCall<SelfCheckResult[]>('self_check', {})
    }
    catch (error) {
      await alertDialog(errorMessage(error), 'error')
      return
    }
    if (Array.isArray(results) && results.some(item => item.success)) {
      checkResult.value = true
      const urls = results.map(item => item.url).join('\n')
      const mild = urlResult?.success === false
      await alertDialog(
        (mild ? '服务器只能通过 IP 访问，配置的地址无法访问。\n' : '服务器可通过互联网访问：\n') + urls,
        mild ? 'warning' : 'success',
      )
      return
    }

    checkResult.value = false
    if (wrongMap.value) {
      const fix = await confirmDialog('检测到端口映射错误，是否自动修正并重新检测？', { title: '端口映射错误' })
      if (fix) {
        await fixPort()
        await verify(true)
      }
      return
    }
    if (doubleNat.value) {
      await alertDialog('检测到双重 NAT：请向网络服务商申请公网 IP，或调整光猫/路由器配置。', 'warning')
      return
    }
    if (data.upnp && !data.mapped && data.internalPort) {
      const fix = await confirmDialog('服务器当前不可达，是否尝试自动配置端口映射？', {
        title: '可尝试端口转发',
        okLabel: '修复',
      })
      if (fix) {
        const ok = await mapPort(data.internalPort, '端口已映射，正在重新验证…')
        if (!ok)
          await mapPort(HIGHER_PORT, '已尝试使用更高端口映射，正在重新验证…')
        await verify(true)
      }
      return
    }

    const causes: string[] = []
    const geoEnabled = config.value.geo_enable === true
    if (geoEnabled && config.value.geo_allow !== null && config.value.geo_allow !== undefined)
      causes.push('Geo IP 过滤可能阻止了访问。')
    if (!data.upnp)
      causes.push('路由器可能需要手动配置端口转发（https://portforward.com/）。')
    causes.push('防火墙或安全软件可能阻止了连接。')
    const publicPort = data.externalPort || data.internalPort || 0
    if (publicPort && publicPort <= 1024)
      causes.push('互联网服务商可能封锁了低位端口（<=1024）。')
    if (data.mapped)
      causes.push('部分路由器存在映射后需要重启才生效的问题。')
    causes.push('可能无法获取公网 IP。')
    await alertDialog('服务器无法通过互联网访问，可能原因：\n· ' + causes.join('\n· '), 'warning')
  }
  catch (error) {
    await alertDialog(errorMessage(error), 'error')
  }
  finally {
    checking.value = false
  }
}

// ---- 配置加载 ----

function applyConfig(data: Record<string, unknown>): void {
  config.value = { ...data }
  const roots = data.roots
  const rootMap: Record<string, string> = {}
  if (roots && typeof roots === 'object' && !Array.isArray(roots)) {
    for (const [host, value] of Object.entries(roots as Record<string, unknown>))
      rootMap[host] = asText(value)
  }
  loadedRoots.value = rootMap
  rootRows.value = Object.entries(rootMap).map(([host, root]) => ({ host, root }))
  loadedForceAddress.value = data.force_address === true
  forceAddress.value = loadedForceAddress.value

  ddnsUrlDraft.value = asText(data.dynamic_dns_url)

  geoEnable.value = data.geo_enable === true
  geoAllow.value = data.geo_allow === true ? 'true' : data.geo_allow === false ? 'false' : 'null'
  geoAllowUnknown.value = data.geo_allow_unknown === false ? 'false' : 'true'
  geoIgnoreNet.value = asText(data.geo_ignore_net)
  geoList.value = Array.isArray(data.geo_list) ? data.geo_list.map(item => String(item)) : []
}

async function loadConfig(): Promise<void> {
  const data = await apiCall<Record<string, unknown>>('get_config')
  applyConfig(data ?? {})
}

async function loadStatus(): Promise<void> {
  try {
    status.value = await apiCall<ServerStatus>('get_status')
  }
  catch (error) {
    notifyError(error)
  }
}

async function loadCert(): Promise<void> {
  certLoading.value = true
  try {
    certInfo.value = await apiCall<CertInfo>('get_cert')
    certError.value = ''
  }
  catch (error) {
    certInfo.value = null
    certError.value = errorMessage(error)
  }
  finally {
    certLoading.value = false
  }
}

async function loadAcme(): Promise<void> {
  try {
    const data = await apiCall<AcmeSettings>('get_acme')
    acmeValues.value = normalizeAcme(data)
    acmeError.value = ''
  }
  catch (error) {
    acmeValues.value = null
    acmeError.value = errorMessage(error)
  }
}

function normalizeAcme(data: AcmeSettings): AcmeSettings {
  return {
    domain: asText(data?.domain),
    renew: data?.renew === true,
    challenge: data?.challenge === 'dns-01' ? 'dns-01' : 'http-01',
    dns: Array.isArray(data?.dns) ? data.dns.map(item => ({
      id: asText(item?.id) || 'main',
      provider: asText(item?.provider),
      config_version: Number.isInteger(item?.config_version) ? Number(item.config_version) : 0,
      credentials: item?.credentials && typeof item.credentials === 'object'
        ? Object.fromEntries(Object.entries(item.credentials).map(([k, v]) => [k, asText(v)]))
        : {},
    })) : [],
    providers: Array.isArray(data?.providers) ? data.providers : [],
  }
}

async function loadAll(): Promise<void> {
  loading.value = true
  loadError.value = ''
  try {
    await loadConfig()
  }
  catch (error) {
    loadError.value = errorMessage(error)
  }
  await Promise.all([loadStatus(), loadCert(), loadAcme(), loadNat(), loadPublicIps()])
  loading.value = false
}

// ---- 地址设置 ----

const configuredBaseUrl = computed(() => asText(config.value.base_url))

const rootRow = (value: unknown): RootRow => {
  const record = value && typeof value === 'object' ? value as Record<string, unknown> : {}
  return { host: asText(record.host), root: asText(record.root) }
}

function updateRootRows(value: unknown[]): void {
  rootRows.value = value.map(rootRow)
}

function rootsObject(): Record<string, string> {
  const result: Record<string, string> = {}
  for (const row of rootRows.value) {
    const host = row.host.trim()
    if (host)
      result[host] = row.root.trim()
  }
  return result
}

const addressChanged = computed(() =>
  JSON.stringify(rootsObject()) !== JSON.stringify(loadedRoots.value) || forceAddress.value !== loadedForceAddress.value)

async function changeBaseUrl(): Promise<void> {
  const current = configuredBaseUrl.value || status.value?.baseUrl || ''
  const value = await promptDialog('输入主地址（base_url），留空表示自动。', current, { title: '修改主地址' })
  if (value === undefined)
    return
  try {
    await apiCall('set_config', { values: { base_url: value.trim() } })
    notifySuccess('主地址已保存')
    await Promise.all([loadConfig(), loadStatus()])
  }
  catch (error) {
    notifyError(error)
  }
}

async function saveAddress(): Promise<void> {
  const invalid = rootRows.value.find(row => row.host.includes('/'))
  if (invalid) {
    await alertDialog('域名/主机中不能包含 URL 或路径。', 'error')
    return
  }
  savingAddress.value = true
  try {
    await apiCall('set_config', {
      values: {
        roots: rootsObject(),
        force_address: forceAddress.value,
      },
    })
    notifySuccess('地址设置已保存')
    await Promise.all([loadConfig(), loadStatus()])
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    savingAddress.value = false
  }
}

// ---- HTTPS 与证书 ----

const httpsInfo = computed(() => status.value?.https)
const httpsDisabled = computed(() => {
  const configured = httpsInfo.value?.configuredPort
  return typeof configured === 'number' && configured < 0
})
const httpsListening = computed(() => httpsInfo.value?.listening === true)

const certNames = computed(() => (certInfo.value?.altNames ?? []).join(' + '))

function attr(obj: Record<string, string> | undefined, name: string): string {
  if (!obj)
    return ''
  if (obj[name])
    return obj[name]
  const key = Object.keys(obj).find(k => k.toLowerCase() === name.toLowerCase())
  return key ? obj[key] : ''
}

const certIssuer = computed(() => {
  const issuer = certInfo.value?.issuer
  return attr(issuer, 'O') || attr(issuer, 'CN') || '自签名'
})

async function enableHttps(): Promise<void> {
  const ok = await confirmDialog('HTTPS 当前未启用，是否启用并监听 443 端口？', {
    title: '启用 HTTPS',
    okLabel: '启用',
  })
  if (!ok)
    return
  try {
    await apiCall('set_config', { values: { https_port: 443 } })
    notifySuccess('已启用 HTTPS')
    await wait(1000)
    await Promise.all([loadStatus(), loadConfig(), loadCert()])
  }
  catch (error) {
    notifyError(error)
  }
}

async function makeSelfSigned(): Promise<void> {
  makingCert.value = true
  try {
    await apiCall('make_self_signed_cert', { fileName: 'self' })
    notifySuccess('证书已保存')
    await Promise.all([loadCert(), loadStatus(), loadConfig()])
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    makingCert.value = false
  }
}

// ---- ACME ----

const acmeRunning = computed(() => acmeProgress.value?.state === 'running')
const acmeDomainText = computed(() => (acmeValues.value?.domain ?? '').replace(/,/g, '\n'))
const acmeHasIp = computed(() => (acmeValues.value?.domain ?? '').split(',').some(part => isIP(part.trim())))
const acmeWildcard = computed(() => (acmeValues.value?.domain ?? '').includes('*.'))

const acmeProvider = computed<AcmeProvider | undefined>(() => {
  const config0 = acmeValues.value?.dns?.[0]
  if (!config0)
    return undefined
  return (acmeValues.value?.providers ?? []).find(item => item.id === config0.provider)
})

const acmeIncompatible = computed(() => {
  const values = acmeValues.value
  const config0 = values?.dns?.[0]
  if (!values || values.challenge !== 'dns-01' || !config0)
    return false
  const provider = acmeProvider.value
  return !provider?.available || provider.config_version !== config0.config_version
})

const acmeRequestDisabled = computed(() => {
  const values = acmeValues.value
  if (!values || acmeRunning.value || acmeRequesting.value || !values.domain.trim())
    return true
  if (acmeWildcard.value && values.challenge === 'http-01')
    return true
  if (acmeIncompatible.value)
    return true
  if (values.challenge === 'dns-01' && !acmeProvider.value)
    return true
  return false
})

const acmeProgressClass = computed(() => {
  const state = acmeProgress.value?.state
  if (state === 'error')
    return 'bg-negative'
  if (state === 'done')
    return 'bg-positive'
  return 'bg-info'
})

function onAcmeDomainInput(raw: unknown): void {
  const text = String(raw ?? '').replace(/\r/g, '')
  const domain = text.replace(/\n/g, ',')
  const patch: Partial<AcmeSettings> = { domain }
  if (domain.includes('*.'))
    patch.challenge = 'dns-01'
  void updateAcme(patch)
}

function onAcmeChallengeChange(raw: unknown): void {
  const value = String(raw ?? '')
  const values = acmeValues.value
  if (!values)
    return
  if (value === 'http') {
    void updateAcme({ challenge: 'http-01' })
    return
  }
  if (value === 'http-01') {
    if (acmeWildcard.value) {
      void alertDialog('HTTP 验证无法签发通配符证书，请选择 DNS 提供商。', 'error')
      return
    }
    void updateAcme({ challenge: 'http-01' })
    return
  }
  if (value === 'dns-01')
    void updateAcme({ challenge: 'dns-01', dns: values.dns.slice(0, 1) })
}

function acmePayload(values: AcmeSettings): AcmeSettings {
  return {
    domain: values.domain,
    renew: values.renew,
    challenge: values.challenge === 'dns-01' ? 'dns-01' : 'http-01',
    dns: values.dns.slice(0, 1).map(item => ({
      id: item.id || 'main',
      provider: item.provider,
      config_version: Number.isInteger(item.config_version) ? item.config_version : 0,
      credentials: Object.fromEntries(Object.entries(item.credentials ?? {}).map(([k, v]) => [k, asText(v)])),
    })),
  }
}

function updateAcme(patch: Partial<AcmeSettings>): Promise<void> {
  const current = acmeValues.value
  if (!current)
    return Promise.resolve()
  const next: AcmeSettings = { ...current, ...patch }
  acmeValues.value = next
  acmeSaving.value = true
  acmeError.value = ''
  const save = acmePending.catch(() => undefined).then(async () => {
    try {
      await apiCall<AcmeSettings>('set_acme', { settings: acmePayload(next) })
    }
    catch (error) {
      acmeError.value = errorMessage(error)
    }
  }).finally(() => {
    if (acmePending === save)
      acmeSaving.value = false
  })
  acmePending = save
  return save
}

function freshCertificate(domain: string): boolean {
  const cert = certInfo.value
  if (!cert || cert.none || !domain)
    return false
  const validFrom = new Date(String(cert.validFrom ?? '')).getTime()
  const validTo = new Date(String(cert.validTo ?? '')).getTime()
  if (!Number.isFinite(validFrom) || !Number.isFinite(validTo))
    return false
  const renewBefore = (validTo - validFrom) / 3
  return Boolean((cert.altNames ?? []).includes(domain) && validTo - Date.now() >= renewBefore)
}

async function requestCertificate(): Promise<void> {
  const values = acmeValues.value
  if (!values)
    return
  try {
    if (acmeWildcard.value && values.challenge === 'http-01')
      throw new Error('HTTP 验证无法签发通配符证书，请选择 DNS 提供商。')
    await acmePending.catch(() => undefined)
    const parts = values.domain.split(',').map(part => part.trim()).filter(Boolean)
    if (!parts.length)
      throw new Error('请填写证书域名')
    const [domain, ...altNames] = parts
    if (freshCertificate(domain)) {
      const again = await confirmDialog('当前证书仍然有效，是否仍要重新申请？', {
        title: '证书有效',
        okLabel: '仍然重新申请',
      })
      if (!again)
        return
    }
    if (values.challenge === 'http-01') {
      const ok = await confirmDialog(
        'HTTP 验证要求域名解析到本机，且 80 端口能被公网访问。是否继续？',
        { title: 'ACME HTTP 验证' },
      )
      if (!ok)
        return
      if (!isIP(domain) && await checkDomain(domain))
        return
    }
    acmeRequesting.value = true
    await apiCall('make_cert', { domain, altNames, background: true })
  }
  catch (error) {
    await alertDialog(errorMessage(error), 'error')
  }
  finally {
    acmeRequesting.value = false
  }
}

function startAcmeStream(): void {
  acmeSource?.close()
  acmeSource = new EventSource(apiPrefix() + 'get_acme_status')
  acmeSource.onmessage = event => {
    if (!event.data)
      return
    try {
      const progress = JSON.parse(event.data) as AcmeStatus
      acmeProgress.value = progress
      acmeStreamError.value = ''
      if (progress.state === 'done' && progress.id !== acmeCompleted) {
        acmeCompleted = progress.id
        void onAcmeComplete()
      }
    }
    catch {
      acmeStreamError.value = 'ACME 状态数据解析失败'
    }
  }
  acmeSource.onerror = () => {
    acmeStreamError.value = '连接中断；请重新打开此页面以检查证书申请状态。'
  }
  acmeSource.addEventListener('open', () => {
    acmeStreamError.value = ''
  })
}

async function onAcmeComplete(): Promise<void> {
  await Promise.all([loadCert(), loadStatus()])
  if (httpsDisabled.value)
    await enableHttps()
}

// ---- DDNS ----

async function saveDdns(): Promise<void> {
  savingDdns.value = true
  try {
    await apiCall('set_config', { values: { dynamic_dns_url: ddnsUrlDraft.value.trim() } })
    notifySuccess('动态 DNS 设置已保存')
    await loadConfig()
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    savingDdns.value = false
  }
}

async function runDdnsWizard(kind: 'noip' | 'duckdns'): Promise<void> {
  const values: Record<string, string> = {}
  const fields = kind === 'noip'
    ? [
        { key: 'username', label: '用户名', secret: false },
        { key: 'password', label: '密码', secret: true },
        { key: 'domain', label: '域名', secret: false },
      ]
    : [
        { key: 'domain', label: '域名（不要包含 .duckdns.org）', secret: false },
        { key: 'token', label: 'Token', secret: true },
      ]
  for (const field of fields) {
    const value = await promptDialog(
      `以下信息将以未加密方式保存。\n\n${field.label}`,
      '',
      { title: kind === 'noip' ? 'NoIP 向导' : 'DuckDNS 向导', inputType: field.secret ? 'password' : 'text' },
    )
    if (value === undefined)
      return
    if (!value.trim()) {
      await alertDialog(`${field.label} 不能为空`, 'error')
      return
    }
    values[field.key] = value.trim()
  }
  const generated = kind === 'noip'
    ? `https://${encodeURIComponent(values.username)}:${encodeURIComponent(values.password)}@dynupdate.no-ip.com/nic/update?hostname=${encodeURIComponent(values.domain)}`
    : `https://www.duckdns.org/update/${encodeURIComponent(values.domain)}/${encodeURIComponent(values.token)}>OK`
  ddnsUrlDraft.value = generated
  await saveDdns()
}

function startDdnsStream(): void {
  ddnsSource?.close()
  ddnsSource = new EventSource(apiPrefix() + 'get_dynamic_dns_error')
  ddnsSource.onmessage = event => {
    if (!event.data)
      return
    try {
      ddns.value = JSON.parse(event.data) as DynamicDnsResult
      ddnsStreamError.value = ''
    }
    catch {
      ddnsStreamError.value = '动态 DNS 状态数据解析失败'
    }
  }
  ddnsSource.onerror = () => {
    ddnsStreamError.value = '动态 DNS 状态连接中断'
  }
  ddnsSource.addEventListener('open', () => {
    ddnsStreamError.value = ''
  })
}

// ---- Geo IP ----

async function saveGeo(): Promise<void> {
  savingGeo.value = true
  try {
    const allowValue = geoAllow.value === 'true' ? true : geoAllow.value === 'false' ? false : null
    await apiCall('set_config', {
      values: {
        geo_enable: geoEnable.value,
        geo_allow: allowValue,
        geo_allow_unknown: geoAllowUnknown.value === 'true',
        geo_ignore_net: geoIgnoreNet.value.trim(),
        geo_list: geoList.value.slice(),
      },
    })
    notifySuccess('Geo IP 设置已保存')
    await loadConfig()
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    savingGeo.value = false
  }
}

onMounted(() => {
  void loadAll()
  startAcmeStream()
  startDdnsStream()
})

onBeforeUnmount(() => {
  acmeSource?.close()
  ddnsSource?.close()
})
</script>
