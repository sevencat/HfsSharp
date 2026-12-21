<template>
  <q-page padding>
    <div class="row items-center justify-between q-mb-md">
      <div>
        <div class="text-h5">日志与连接监控</div>
        <div class="text-caption text-grey">
          日志 {{ logReady ? '已连接' : '连接中/断开' }} · 连接 {{ connectionReady ? '已连接' : '连接中/断开' }}
          <span v-if="sseError"> · {{ sseError }}</span>
        </div>
      </div>
      <div class="row q-gutter-sm">
        <q-btn dense outline icon="refresh" label="刷新" @click="restartAll" />
        <q-btn dense outline icon="download" label="下载日志" :disable="logFile === 'console' || logFile === 'disconnections' || logFile === 'ips'" @click="downloadLog" />
        <q-btn dense outline color="negative" icon="delete_sweep" label="清空 IP 记录" @click="clearIps" />
      </div>
    </div>

    <div class="row q-col-gutter-md items-start">
      <div class="col-12 col-xl-7">
        <q-card flat bordered>
          <q-card-section class="row items-center q-gutter-sm">
            <q-select
              v-model="logFile" :options="logFiles" label="日志源" dense emit-value map-options
              style="min-width: 180px"
            />
            <q-checkbox v-model="logPaused" label="暂停滚动" dense />
            <q-btn dense flat label="清空当前视图" @click="logRows = []" />
          </q-card-section>
          <q-separator />
          <DataTable
            :rows="logRows"
            :columns="logColumns"
            title="实时日志"
            row-key="key"
            :loading="!logReady"
          >
            <template #body-cell-status="cell">
              <q-td :props="cell">
                <q-chip dense :color="Number(cell.value) >= 400 ? 'negative' : 'positive'" text-color="white">
                  {{ cell.value }}
                </q-chip>
              </q-td>
            </template>
            <template #body-cell-actions="cell">
              <q-td :props="cell">
                <q-btn
                  dense flat size="sm" color="negative" label="删除"
                  :disable="logFile !== 'ips'"
                  @click="deleteIp(cell.row as LogRow)"
                />
              </q-td>
            </template>
          </DataTable>
        </q-card>
      </div>

      <div class="col-12 col-xl-5">
        <div class="row q-col-gutter-md q-mb-md">
          <div class="col-6 col-sm-3">
            <q-card flat bordered class="text-center q-pa-md">
              <div class="text-h6">{{ stats.connections ?? 0 }}</div>
              <div class="text-caption text-grey">连接数</div>
            </q-card>
          </div>
          <div class="col-6 col-sm-3">
            <q-card flat bordered class="text-center q-pa-md">
              <div class="text-h6">{{ stats.ips ?? 0 }}</div>
              <div class="text-caption text-grey">IP 数</div>
            </q-card>
          </div>
          <div class="col-6 col-sm-3">
            <q-card flat bordered class="text-center q-pa-md">
              <div class="text-h6">{{ formatBytes(stats.sent_got?.[0]) }}</div>
              <div class="text-caption text-grey">累计发送</div>
            </q-card>
          </div>
          <div class="col-6 col-sm-3">
            <q-card flat bordered class="text-center q-pa-md">
              <div class="text-h6">{{ formatBytes(stats.sent_got?.[1]) }}</div>
              <div class="text-caption text-grey">累计接收</div>
            </q-card>
          </div>
        </div>

        <q-card flat bordered>
          <q-card-section class="row items-center justify-between">
            <div class="text-subtitle2">活动连接</div>
            <q-btn dense flat label="断开全部非本机" @click="disconnectAll" />
          </q-card-section>
          <q-separator />
          <DataTable
            :rows="connectionRows"
            :columns="connectionColumns"
            title="连接列表"
            row-key="id"
            :loading="!connectionReady"
          >
            <template #body-cell-secure="cell">
              <q-td :props="cell">
                <q-icon v-if="cell.value" name="lock" color="positive" size="xs" />
                <span v-else>—</span>
              </q-td>
            </template>
            <template #body-cell-actions="cell">
              <q-td :props="cell">
                <q-btn dense flat size="sm" color="negative" label="断开" @click="disconnect(cell.row as ConnectionRow)" />
              </q-td>
            </template>
          </DataTable>
        </q-card>
      </div>
    </div>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { apiCall, apiPrefix } from '../../shared/api'
import { confirmDialog, notifyError, notifySuccess } from '../ui'
import DataTable from '../components/DataTable.vue'
import type { DataTableColumn, DataTableRow } from '../components/DataTable.vue'

interface LogRow extends DataTableRow {
  key: string
  ts: string
  source: string
  method: string
  status: number
  text: string
  served?: number
  failed?: number
}

interface ConnectionRow extends DataTableRow {
  id: string
  ip: string
  port: number
  user: string
  country: string
  path: string
  op: string
  started: string
  secure: boolean
}

interface ConnectionStats {
  connections?: number
  ips?: number
  sent_got?: number[]
  outSpeedKb?: number
  inSpeedKb?: number
}

const logFiles = [
  { label: '访问日志', value: 'log' },
  { label: '错误日志', value: 'error_log' },
  { label: '控制台', value: 'console' },
  { label: '断开记录', value: 'disconnections' },
  { label: 'IP 记录', value: 'ips' },
]

const logColumns: DataTableColumn[] = [
  { name: 'ts', label: '时间', field: 'ts', sortable: true },
  { name: 'source', label: 'IP / 来源', field: 'source', sortable: true },
  { name: 'method', label: '方法', field: 'method' },
  { name: 'status', label: '状态', field: 'status' },
  { name: 'text', label: '内容', field: 'text' },
  { name: 'served', label: '成功', field: 'served', align: 'right' },
  { name: 'failed', label: '失败', field: 'failed', align: 'right' },
  { name: 'actions', label: '操作', field: 'actions', sortable: false },
]

const connectionColumns: DataTableColumn[] = [
  { name: 'ip', label: 'IP', field: 'ip', sortable: true },
  { name: 'port', label: '端口', field: 'port', align: 'right' },
  { name: 'user', label: '账号', field: 'user' },
  { name: 'country', label: '国家', field: 'country' },
  { name: 'path', label: '路径', field: 'path' },
  { name: 'op', label: '操作', field: 'op' },
  { name: 'secure', label: 'TLS', field: 'secure' },
  { name: 'started', label: '开始时间', field: 'started' },
  { name: 'actions', label: '操作', field: 'actions', sortable: false },
]

const logFile = ref('log')
const logPaused = ref(false)
const logRows = ref<LogRow[]>([])
const connectionRows = ref<ConnectionRow[]>([])
const stats = ref<ConnectionStats>({})
const logReady = ref(false)
const connectionReady = ref(false)
const sseError = ref('')

let logSource: EventSource | null = null
let connectionSource: EventSource | null = null
let statsSource: EventSource | null = null
let sequence = 0

function text(value: unknown): string {
  if (value === null || value === undefined)
    return ''
  return typeof value === 'string' ? value : String(value)
}

function object(value: unknown): Record<string, unknown> {
  return value && typeof value === 'object' && !Array.isArray(value)
    ? value as Record<string, unknown>
    : {}
}

function nextKey(prefix: string): string {
  sequence++
  return `${prefix}-${Date.now().toString(36)}-${sequence}`
}

function toLogRow(value: unknown): LogRow {
  const record = object(value)
  const method = text(record.method)
  const status = Number(record.status ?? 0)
  const msg = text(record.msg)
  const path = text(record.uri || record.path)
  return {
    key: text(record.key) || nextKey('log'),
    ts: text(record.ts),
    source: text(record.ip || record.k),
    method,
    status,
    text: [msg, path].filter(Boolean).join(' '),
    served: record.served === undefined ? undefined : Number(record.served),
    failed: record.failed === undefined ? undefined : Number(record.failed),
  }
}

function toConnectionRow(value: unknown): ConnectionRow {
  const record = object(value)
  return {
    id: text(record.id) || text(record.ip) + ':' + text(record.port),
    ip: text(record.ip),
    port: Number(record.port ?? 0),
    user: text(record.user),
    country: text(record.country),
    path: text(record.path),
    op: text(record.op),
    started: text(record.started),
    secure: record.secure === true,
  }
}

function sameAddress(row: { ip: string, port: number }, search: Record<string, unknown>): boolean {
  const ip = text(search.ip)
  const port = search.port === undefined ? undefined : Number(search.port)
  if (ip && row.ip !== ip)
    return false
  return port === undefined || row.port === port
}

function applyBatch(batch: unknown, kind: 'log' | 'connections'): void {
  if (!Array.isArray(batch))
    return
  for (const entry of batch) {
    if (!Array.isArray(entry))
      continue
    const op = text(entry[0])
    if (op === '+') {
      const record = entry[1]
      if (kind === 'log') {
        const row = toLogRow(record)
        logRows.value = [...logRows.value.filter(item => item.key !== row.key), row].slice(-500)
      }
      else {
        const row = toConnectionRow(record)
        connectionRows.value = [...connectionRows.value.filter(item => item.id !== row.id), row].slice(-500)
      }
      continue
    }
    if (op === '-') {
      const search = object(entry[1])
      if (kind === 'connections')
        connectionRows.value = connectionRows.value.filter(row => !sameAddress(row, search))
      else
        logRows.value = logRows.value.filter(row => text(object(entry[1]).ip) !== row.source)
      continue
    }
    if (op === '=') {
      const search = object(entry[1])
      const changes = object(entry[2])
      if (kind === 'log') {
        const key = text(changes.key || search.key)
        logRows.value = logRows.value.map(row => row.key === key ? { ...row, ...toLogRow({ ...object(row), ...changes }) } : row)
      }
      else {
        connectionRows.value = connectionRows.value.map(row =>
          sameAddress(row, search) ? { ...row, ...toConnectionRow({ ...object(row), ...changes }) } : row)
      }
    }
  }
}

function startLog(): void {
  logSource?.close()
  logRows.value = []
  logReady.value = false
  const url = apiPrefix() + 'get_log?file=' + encodeURIComponent(logFile.value)
  logSource = new EventSource(url)
  logSource.onmessage = event => {
    if (!event.data || logPaused.value)
      return
    try { applyBatch(JSON.parse(event.data) as unknown, 'log') }
    catch { sseError.value = '日志数据解析失败' }
  }
  logSource.onerror = () => { logReady.value = false }
  logSource.addEventListener('open', () => { logReady.value = true })
}

function startConnections(): void {
  connectionSource?.close()
  connectionRows.value = []
  connectionReady.value = false
  connectionSource = new EventSource(apiPrefix() + 'get_connections')
  connectionSource.onmessage = event => {
    if (!event.data)
      return
    try { applyBatch(JSON.parse(event.data) as unknown, 'connections') }
    catch { sseError.value = '连接数据解析失败' }
  }
  connectionSource.onerror = () => { connectionReady.value = false }
  connectionSource.addEventListener('open', () => { connectionReady.value = true })
}

function startStats(): void {
  statsSource?.close()
  statsSource = new EventSource(apiPrefix() + 'get_connection_stats')
  statsSource.onmessage = event => {
    if (!event.data)
      return
    try { stats.value = JSON.parse(event.data) as ConnectionStats }
    catch { /* ignore malformed stats frame */ }
  }
}

function restartAll(): void {
  sseError.value = ''
  startLog()
  startConnections()
  startStats()
}

watch(logFile, startLog)
onMounted(restartAll)
onBeforeUnmount(() => {
  logSource?.close()
  connectionSource?.close()
  statsSource?.close()
})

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

async function downloadLog(): Promise<void> {
  const url = apiPrefix() + 'get_log_file?file=' + encodeURIComponent(logFile.value)
  try {
    const response = await fetch(url)
    if (!response.ok)
      throw new Error(`下载失败：${response.status}`)
    const blob = await response.blob()
    const link = document.createElement('a')
    link.href = URL.createObjectURL(blob)
    link.download = logFile.value + '.log'
    link.click()
    URL.revokeObjectURL(link.href)
  }
  catch (error) { notifyError(error) }
}

async function clearIps(): Promise<void> {
  if (!await confirmDialog('清空所有 IP 访问记录？', { title: '清空 IP 记录' }))
    return
  try {
    await apiCall('reset_ips', {})
    notifySuccess('IP 记录已清空')
    if (logFile.value === 'ips')
      startLog()
  }
  catch (error) { notifyError(error) }
}

async function deleteIp(row: LogRow): Promise<void> {
  try {
    await apiCall('delete_ips', { ip: row.source })
    logRows.value = logRows.value.filter(item => item.key !== row.key)
    notifySuccess('IP 记录已删除')
  }
  catch (error) { notifyError(error) }
}

async function disconnect(row: ConnectionRow): Promise<void> {
  try {
    await apiCall('disconnect', { ip: row.ip, port: row.port })
    notifySuccess('连接已断开')
  }
  catch (error) { notifyError(error) }
}

async function disconnectAll(): Promise<void> {
  if (!await confirmDialog('断开除本机之外的所有连接？', { title: '断开连接' }))
    return
  try {
    await apiCall('disconnect', { allButLocalhost: true })
    notifySuccess('已发送断开指令')
  }
  catch (error) { notifyError(error) }
}

defineExpose({ restartAll })
</script>
