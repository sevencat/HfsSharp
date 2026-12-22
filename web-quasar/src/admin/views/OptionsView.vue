<template>
  <q-page padding>
    <div class="row items-center justify-between q-mb-md">
      <div>
        <div class="text-h5">选项配置</div>
        <div class="text-caption text-grey">
          {{ changedKeys.length ? `有 ${changedKeys.length} 项未保存更改` : '所有更改已保存' }}
          <span v-if="portStatus"> · {{ portStatus }}</span>
        </div>
      </div>
      <div class="row q-gutter-sm">
        <q-btn dense outline icon="edit_note" :label="t('configFile')" @click="router.push('/config')" />
        <q-btn dense color="primary" icon="save" label="保存" :disable="!hasChanges" :loading="saving" @click="save" />
        <q-btn dense outline icon="refresh" label="重新加载" @click="reload" />
      </div>
    </div>

    <q-banner dense class="bg-warning text-dark q-mb-md">
      {{ t('serverCodeUnsupported') }}
    </q-banner>

    <q-tabs v-model="activeGroup" dense align="left" class="text-primary">
      <q-tab v-for="group in groups" :key="group" :name="group" :label="group" />
    </q-tabs>

    <q-separator class="q-mb-md" />

    <div v-if="loading" class="text-grey">正在加载配置…</div>
    <div v-else class="row q-col-gutter-md items-start">
      <div v-for="field in activeFields" :key="field.key" class="col-12 col-md-6">
        <q-banner v-if="errors[field.key]" dense class="bg-negative text-white q-mb-xs">
          {{ errors[field.key] }}
        </q-banner>

        <VerticalSwitch
          v-if="field.type === 'bool'"
          :model-value="asBool(form[field.key])"
          :label="field.label"
          :hint="field.hint"
          :disable-undefined="false"
          dense
          @update:model-value="value => setField(field, value)"
        />

        <q-input
          v-else-if="field.type === 'number'"
          :model-value="viewValue(field)"
          :label="labelWithUnit(field)"
          :hint="field.hint"
          :error="!!errors[field.key]"
          dense
          type="number"
          :min="field.min"
          :max="field.max"
          :step="field.step ?? 1"
          @update:model-value="value => setView(field, value)"
        />

        <q-input
          v-else-if="field.type === 'text'"
          :model-value="asText(form[field.key])"
          :label="field.label"
          :hint="field.hint"
          :error="!!errors[field.key]"
          dense
          @update:model-value="value => setField(field, value)"
        />

        <q-select
          v-else-if="field.type === 'select'"
          :model-value="form[field.key]"
          :options="field.options ?? []"
          :label="field.label"
          :hint="field.hint"
          :error="!!errors[field.key]"
          dense emit-value map-options
          @update:model-value="value => setField(field, value)"
        />

        <WhoField
          v-else-if="field.type === 'who'"
          :model-value="asWho(form[field.key])"
          :label="field.label"
          :hint="field.hint"
          :other-perms="whoExtras(field)"
          :offer-inheritance="false"
          dense
          @update:model-value="value => setField(field, value)"
        />

        <FileField
          v-else-if="field.type === 'file'"
          :model-value="asText(form[field.key])"
          :label="field.label"
          :hint="field.hint"
          :error="!!errors[field.key]"
          dense
          @update:model-value="value => setField(field, value)"
        />

        <q-select
          v-else-if="field.type === 'tags'"
          :model-value="asStringArray(form[field.key])"
          :options="asStringArray(form[field.key])"
          :label="field.label"
          :hint="field.hint"
          multiple use-chips use-input new-value-mode="add-unique" dense
          @update:model-value="value => setField(field, asStringArray(value))"
        />

        <ArrayField
          v-else-if="field.type === 'blocks'"
          :model-value="asObjectArray(form[field.key])"
          :label="field.label"
          :create-value="() => ({ ip: '', expire: null, comment: '' })"
          reorder
          @update:model-value="value => setField(field, value)"
        >
          <template #item="{ value, update }">
            <div class="row q-col-gutter-sm full-width">
              <div class="col-12 col-sm-4">
                <q-input
                  :model-value="blockItem(value).ip"
                  label="IP / 掩码" dense
                  @update:model-value="raw => update({ ...blockItem(value), ip: String(raw ?? '') })"
                />
              </div>
              <div class="col-12 col-sm-4">
                <DateTimeField
                  :model-value="blockItem(value).expire"
                  label="过期时间" dense
                  @update:model-value="raw => update({ ...blockItem(value), expire: raw ? raw.toISOString() : null })"
                />
              </div>
              <div class="col-12 col-sm-4">
                <q-input
                  :model-value="blockItem(value).comment"
                  label="备注" dense
                  @update:model-value="raw => update({ ...blockItem(value), comment: String(raw ?? '') })"
                />
              </div>
            </div>
          </template>
        </ArrayField>

        <q-input
          v-else-if="field.type === 'json'"
          :model-value="jsonDraft(field.key)"
          :label="field.label"
          :hint="field.hint"
          :error="!!errors[field.key]"
          type="textarea"
          autogrow
          dense
          @update:model-value="value => onJsonInput(field, value)"
        />
      </div>
    </div>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { useRouter } from 'vue-router'
import { apiCall } from '../../shared/api'
import { t } from '../i18n'
import { confirmDialog, notify, notifyError, notifySuccess } from '../ui'
import ArrayField from '../components/ArrayField.vue'
import DateTimeField from '../components/DateTimeField.vue'
import FileField from '../components/FileField.vue'
import VerticalSwitch from '../components/VerticalSwitch.vue'
import WhoField from '../components/WhoField.vue'

type GroupName = '网络与安全' | '前台界面' | '上传' | '其他'
type FieldType = 'bool' | 'number' | 'text' | 'select' | 'who' | 'file' | 'tags' | 'blocks' | 'json'
type WhoValue = boolean | string | string[] | { this?: WhoValue, children?: WhoValue } | null | undefined

interface FieldDef {
  key: string
  label: string
  group: GroupName
  type: FieldType
  hint?: string
  options?: Array<{ label: string, value: unknown }>
  min?: number
  max?: number
  step?: number
  unit?: string
  scale?: number
  integer?: boolean
  required?: boolean
}

interface PortStatus {
  http?: { listening?: boolean, port?: number, configuredPort?: number }
  https?: { listening?: boolean, port?: number, configuredPort?: number }
}

interface BlockItem {
  ip: string
  expire: string | null
  comment: string
}

const groups: GroupName[] = ['网络与安全', '前台界面', '上传', '其他']

const schema: FieldDef[] = [
  { key: 'port', label: 'HTTP 端口', group: '网络与安全', type: 'number', min: -1, max: 65535, integer: true, hint: '-1 关闭，0 随机，1-65535 固定' },
  { key: 'listen_interface', label: '监听地址', group: '网络与安全', type: 'text', hint: '留空表示所有地址' },
  { key: 'admin_net', label: '管理后台可访问地址', group: '网络与安全', type: 'text', hint: 'IP / CIDR / 通配符，多个用 | 分隔' },
  { key: 'localhost_admin', label: '本机访问视为管理员', group: '网络与安全', type: 'bool' },
  { key: 'force_address', label: '强制使用配置的地址', group: '网络与安全', type: 'bool' },
  { key: 'authorization_header', label: '接受 Authorization 头登录', group: '网络与安全', type: 'bool' },
  { key: 'proxies', label: '前置代理数量', group: '网络与安全', type: 'number', min: 0, max: 9, integer: true, hint: '用于识别客户端 IP' },
  { key: 'ignore_proxies', label: '忽略代理头', group: '网络与安全', type: 'bool' },
  { key: 'max_kbps', label: '输出限速', group: '网络与安全', type: 'number', min: 0, unit: 'KB/s', hint: '留空恢复默认（不限速）' },
  { key: 'max_kbps_per_ip', label: '每 IP 输出限速', group: '网络与安全', type: 'number', min: 0, unit: 'KB/s' },
  { key: 'max_downloads', label: '最大并发下载', group: '网络与安全', type: 'number', min: 0, integer: true },
  { key: 'max_downloads_per_ip', label: '每 IP 并发下载', group: '网络与安全', type: 'number', min: 0, integer: true },
  { key: 'max_downloads_per_account', label: '每账号并发下载', group: '网络与安全', type: 'number', min: 0, integer: true },
  { key: 'block', label: '阻止列表', group: '网络与安全', type: 'blocks', hint: '按 IP/掩码阻止访问，可设置过期时间与备注' },
  { key: 'dont_log_net', label: '不记录日志的地址', group: '网络与安全', type: 'text' },
  { key: 'log_spam_regex', label: '垃圾请求过滤正则', group: '网络与安全', type: 'text', hint: '留空恢复默认' },

  { key: 'title', label: '站点标题', group: '前台界面', type: 'text', required: true },
  { key: 'theme', label: '主题', group: '前台界面', type: 'select', options: [
    { label: '跟随系统', value: '' }, { label: '浅色', value: 'light' }, { label: '深色', value: 'dark' },
  ] },
  { key: 'sort_by', label: '默认排序', group: '前台界面', type: 'select', options: [
    { label: '名称', value: 'name' }, { label: '修改时间', value: 'mtime' }, { label: '大小', value: 'size' }, { label: '随机', value: 'random' },
  ] },
  { key: 'folders_first', label: '文件夹优先', group: '前台界面', type: 'bool' },
  { key: 'invert_order', label: '反转排序', group: '前台界面', type: 'bool' },
  { key: 'sort_numerics', label: '按数字顺序排列名称', group: '前台界面', type: 'bool' },
  { key: 'title_with_path', label: '标题包含路径', group: '前台界面', type: 'bool' },
  { key: 'file_menu_on_link', label: '点击文件名打开菜单', group: '前台界面', type: 'select', options: [
    { label: '点击文件名', value: true }, { label: '专用按钮', value: false },
  ] },
  { key: 'menu_at_top', label: '菜单位于顶部', group: '前台界面', type: 'bool' },
  { key: 'page_size', label: '每页条目数', group: '前台界面', type: 'number', min: 1, integer: true, required: true },
  { key: 'tile_size', label: '默认瓦片大小', group: '前台界面', type: 'number', min: 0, integer: true },
  { key: 'auto_play_seconds', label: '自动播放延迟', group: '前台界面', type: 'number', min: 1, integer: true, unit: '秒' },
  { key: 'show_hidden_files', label: '显示隐藏文件', group: '前台界面', type: 'bool' },
  { key: 'show_uploader', label: '向谁显示上传者', group: '前台界面', type: 'who' },
  { key: 'favicon', label: '站点图标', group: '前台界面', type: 'file', hint: '留空使用默认图标' },
  { key: 'size_1024', label: '使用 1024 进制显示大小', group: '前台界面', type: 'bool' },
  { key: 'mime', label: '自定义 MIME 类型', group: '前台界面', type: 'json', hint: 'JSON 对象：文件掩码 → MIME 类型' },

  { key: 'dont_overwrite_uploading', label: '上传不覆盖同名文件', group: '上传', type: 'bool', hint: '自动重命名（仅前端）' },
  { key: 'split_uploads', label: '分片上传大小', group: '上传', type: 'number', min: 0.1, step: 0.1, unit: 'MB', scale: 1e6, hint: '留空禁用分片' },
  { key: 'delete_unfinished_uploads_after', label: '清理未完成上传', group: '上传', type: 'number', min: 0, integer: true, unit: '秒' },
  { key: 'min_available_mb', label: '最小可用磁盘空间', group: '上传', type: 'number', min: 0, integer: true, unit: 'MB' },
  { key: 'require_upload_approval_for_active_content', label: 'HTML/XML/SVG 需审批', group: '上传', type: 'bool' },
  { key: 'own_upload_delete_hours', label: '上传者可删除文件的时间', group: '上传', type: 'number', min: 0, integer: true, unit: '小时' },
  { key: 'comments_storage', label: '评论存储位置', group: '上传', type: 'select', options: [
    { label: 'DESCRIPT.ION 文件', value: '' }, { label: '文件属性', value: 'attr' }, { label: '文件属性 + DESCRIPT.ION', value: 'attr+ion' },
  ] },
  { key: 'descript_ion_encoding', label: 'DESCRIPT.ION 编码', group: '上传', type: 'text' },

  { key: 'session_duration', label: '会话有效期', group: '其他', type: 'number', min: 5, integer: true, required: true, unit: '秒' },
  { key: 'keep_session_alive', label: '保持会话活跃', group: '其他', type: 'bool' },
  { key: 'open_browser_at_start', label: '启动时打开管理后台', group: '其他', type: 'bool' },
  { key: 'zip_calculate_size_for_seconds', label: 'ZIP 大小计算时长', group: '其他', type: 'number', min: 0, integer: true, unit: '秒' },
  { key: 'file_timeout', label: '文件访问超时', group: '其他', type: 'number', min: 0, integer: true, unit: '秒' },
  { key: 'cache_control_disk_files', label: '磁盘文件缓存时间', group: '其他', type: 'number', min: 0, integer: true },
  { key: 'smart_unc_folder_detection', label: '智能检测 UNC 目录', group: '其他', type: 'bool' },
  { key: 'log', label: '访问日志路径', group: '其他', type: 'file' },
  { key: 'error_log', label: '错误日志路径', group: '其他', type: 'file' },
  { key: 'log_rotation', label: '日志轮转', group: '其他', type: 'select', options: [
    { label: '每周', value: 'weekly' }, { label: '每天', value: 'daily' }, { label: '每月', value: 'monthly' }, { label: '不轮转', value: '' },
  ] },
  { key: 'log_api', label: '记录 API 请求', group: '其他', type: 'bool' },
  { key: 'log_gui', label: '记录 GUI 请求', group: '其他', type: 'bool' },
  { key: 'log_host', label: '记录主机名', group: '其他', type: 'bool' },
  { key: 'log_ua', label: '记录 User-Agent', group: '其他', type: 'bool' },
  { key: 'log_spam', label: '记录被过滤的请求', group: '其他', type: 'bool' },
  { key: 'track_ips', label: '记录 IP 信息', group: '其他', type: 'bool' },
  { key: 'geo_enable', label: '启用地理位置数据库', group: '其他', type: 'bool' },
  { key: 'geo_allow', label: '允许国家（开启时）', group: '其他', type: 'bool' },
  { key: 'geo_allow_unknown', label: '允许未知国家', group: '其他', type: 'bool' },
  { key: 'geo_ignore_net', label: '忽略地理位置的地址', group: '其他', type: 'text' },
  { key: 'geo_list', label: '国家代码列表', group: '其他', type: 'tags', hint: '例如 IT,US，用于 allow/deny' },
  { key: 'auto_basic', label: '自动 Basic 认证', group: '其他', type: 'who' },
  { key: 'force_webdav_login', label: 'WebDAV 强制登录', group: '其他', type: 'who', hint: 'true 全部、false 关闭，或 User-Agent 正则' },
  { key: 'webdav_initial_auth', label: 'WebDAV 首次挑战', group: '其他', type: 'who', hint: '可填 User-Agent 正则' },
]

const router = useRouter()
const activeGroup = ref<GroupName>('网络与安全')
const activeFields = computed(() => schema.filter(field => field.group === activeGroup.value))
const loaded = ref<Record<string, unknown>>({})
const form = reactive<Record<string, unknown>>({})
const loading = ref(false)
const saving = ref(false)
const errors = reactive<Record<string, string>>({})
const jsonDrafts = reactive<Record<string, string>>({})
const jsonErrors = reactive<Record<string, string>>({})
const portStatus = ref('')

const changedKeys = computed(() => schema
  .filter(field => JSON.stringify(form[field.key]) !== JSON.stringify(loaded.value[field.key]))
  .map(field => field.key))
const hasChanges = computed(() => changedKeys.value.length > 0)

function resetErrors(target: Record<string, string>): void {
  for (const key of Object.keys(target))
    delete target[key]
}

async function load(): Promise<void> {
  loading.value = true
  try {
    const data = await apiCall<Record<string, unknown>>('get_config')
    loaded.value = { ...data }
    resetErrors(errors)
    resetErrors(jsonErrors)
    for (const key of Object.keys(form))
      delete form[key]
    for (const field of schema)
      form[field.key] = data[field.key]
    for (const key of Object.keys(jsonDrafts))
      delete jsonDrafts[key]
    portStatus.value = ''
  }
  catch (error) { notifyError(error) }
  finally { loading.value = false }
}

onMounted(load)

function setField(field: FieldDef, value: unknown): void {
  form[field.key] = value
  delete errors[field.key]
}

function labelWithUnit(field: FieldDef): string {
  return field.unit ? `${field.label}（${field.unit}）` : field.label
}

function asText(value: unknown): string {
  if (value === null || value === undefined)
    return ''
  return typeof value === 'string' ? value : String(value)
}

function asBool(value: unknown): boolean | undefined {
  return typeof value === 'boolean' ? value : undefined
}

function asWho(value: unknown): WhoValue {
  if (value === null || value === undefined)
    return undefined
  if (typeof value === 'boolean' || typeof value === 'string')
    return value
  if (Array.isArray(value))
    return value.map(item => String(item))
  if (typeof value === 'object')
    return value as WhoValue
  return String(value)
}

function whoExtras(field: FieldDef): string[] {
  const value = form[field.key]
  if (field.key === 'force_webdav_login' || field.key === 'webdav_initial_auth') {
    const extras: string[] = []
    if (typeof value === 'string' && value && !['*', 'admin'].includes(value))
      extras.push(value)
    return extras
  }
  return []
}

function asStringArray(value: unknown): string[] {
  if (Array.isArray(value))
    return value.map(item => String(item))
  return []
}

function asObjectArray(value: unknown): unknown[] {
  return Array.isArray(value) ? value : []
}

function blockItem(value: unknown): BlockItem {
  const record = value && typeof value === 'object' ? value as Record<string, unknown> : {}
  return {
    ip: asText(record.ip),
    expire: record.expire ? asText(record.expire) : null,
    comment: asText(record.comment),
  }
}

function viewValue(field: FieldDef): string | number {
  const value = form[field.key]
  if (value === null || value === undefined || value === '')
    return ''
  const number = Number(value)
  if (!Number.isFinite(number))
    return ''
  return field.scale ? number / field.scale : number
}

function setView(field: FieldDef, raw: unknown): void {
  const text = typeof raw === 'string' ? raw : String(raw ?? '')
  if (!text) {
    form[field.key] = null
    delete errors[field.key]
    return
  }
  const number = Number(text)
  form[field.key] = field.scale ? number * field.scale : number
  delete errors[field.key]
}

function jsonDraft(key: string): string {
  const cached = jsonDrafts[key]
  if (cached !== undefined)
    return cached
  return JSON.stringify(form[key] ?? {}, null, 2)
}

function onJsonInput(field: FieldDef, raw: unknown): void {
  const text = typeof raw === 'string' ? raw : String(raw ?? '')
  jsonDrafts[field.key] = text
  try {
    const parsed = JSON.parse(text) as unknown
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed))
      throw new Error('object required')
    form[field.key] = parsed
    delete jsonErrors[field.key]
    delete errors[field.key]
  }
  catch {
    jsonErrors[field.key] = '请输入合法 JSON 对象'
    errors[field.key] = '请输入合法 JSON 对象'
  }
}

function isIpv4(value: string): boolean {
  const parts = value.split('.')
  return parts.length === 4 && parts.every(part => /^\d{1,3}$/.test(part) && Number(part) <= 255)
}

function validNetmask(value: string): boolean {
  if (!value.trim())
    return true
  return value.split('|').every(raw => {
    const token = raw.trim()
    if (!token)
      return false
    if (token.includes('*'))
      return true
    if (!token.includes('/'))
      return isIpv4(token) || token.includes(':') || /^[A-Za-z0-9._-]+$/.test(token)
    const [address, bits] = token.split('/')
    if (!/^\d+$/.test(bits))
      return false
    const prefix = Number(bits)
    return token.includes(':')
      ? prefix >= 0 && prefix <= 128
      : prefix >= 0 && prefix <= 32 && isIpv4(address)
  })
}

function validate(): boolean {
  resetErrors(errors)
  for (const field of schema) {
    if (!changedKeys.value.includes(field.key))
      continue
    const value = form[field.key]
    if (field.type === 'number') {
      const text = String(viewValue(field))
      if (!text) {
        if (field.required)
          errors[field.key] = '此项必填'
        continue
      }
      const number = Number(text)
      if (!Number.isFinite(number)) {
        errors[field.key] = '请输入数字'
        continue
      }
      if (field.min !== undefined && number < field.min) {
        errors[field.key] = `不能小于 ${field.min}`
        continue
      }
      if (field.max !== undefined && number > field.max) {
        errors[field.key] = `不能大于 ${field.max}`
        continue
      }
      if (field.integer && !Number.isInteger(number))
        errors[field.key] = '请输入整数'
    }
    else if (field.type === 'text' && field.required && !asText(value).trim())
      errors[field.key] = '此项必填'
  }

  for (const key of ['log_spam_regex'])
    if (changedKeys.value.includes(key)) {
      try { new RegExp(asText(form[key])) }
      catch { errors[key] = '正则表达式无效' }
    }

  for (const key of ['admin_net', 'dont_log_net', 'geo_ignore_net'])
    if (changedKeys.value.includes(key) && !validNetmask(asText(form[key])))
      errors[key] = '网络地址格式无效'

  if (changedKeys.value.includes('block')) {
    const invalid = asObjectArray(form.block).some(item => {
      const block = blockItem(item)
      if (!block.ip.trim() || !validNetmask(block.ip))
        return true
      return !!block.expire && Number.isNaN(new Date(block.expire).getTime())
    })
    if (invalid)
      errors.block = '阻止项需要有效 IP/掩码与过期时间'
  }

  if (changedKeys.value.includes('mime')) {
    const mime = form.mime
    if (!mime || typeof mime !== 'object' || Array.isArray(mime))
      errors.mime = '请输入合法 JSON 对象'
    else if (Object.values(mime as Record<string, unknown>).some(value => typeof value !== 'string'))
      errors.mime = 'MIME 类型必须为字符串'
  }

  return Object.keys(errors).length === 0
}

async function save(): Promise<void> {
  if (!validate()) {
    notify('请先修正表单错误', 'warning')
    return
  }
  const values: Record<string, unknown> = {}
  for (const key of changedKeys.value)
    values[key] = form[key]

  if ('port' in values && [0, -1].includes(Number(values.port)))
    if (!await confirmDialog('修改端口可能导致当前连接中断，确定继续？', { title: '修改端口' }))
      return

  saving.value = true
  try {
    const result = await apiCall<PortStatus | undefined>('set_config', { values })
    const status = result as PortStatus | undefined
    if (status?.http || status?.https) {
      const http = status.http?.listening ? `HTTP ${status.http.port}` : 'HTTP 未监听'
      const https = status.https?.listening ? `HTTPS ${status.https.port}` : 'HTTPS 未监听'
      portStatus.value = `${http}；${https}`
    }
    notifySuccess('配置已保存')
    await load()
  }
  catch (error) { notifyError(error) }
  finally { saving.value = false }
}

async function reload(): Promise<void> {
  if (hasChanges.value && !await confirmDialog('放弃未保存的更改并重新加载？', { title: '重新加载配置' }))
    return
  await load()
}

defineExpose({ load })
</script>
