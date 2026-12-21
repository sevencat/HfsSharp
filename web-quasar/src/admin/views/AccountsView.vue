<template>
  <q-page padding>
    <div class="row items-center justify-between q-mb-md">
      <div class="text-h5">账号管理</div>
      <div class="row q-gutter-sm">
        <q-btn dense color="primary" icon="add" label="新增账号" @click="openAdd" />
        <q-btn dense outline icon="upload_file" label="CSV 导入" @click="openCsv" />
        <q-btn dense outline icon="refresh" label="刷新" @click="load" />
      </div>
    </div>

    <input ref="csvInput" type="file" accept=".csv,text/csv" style="display:none" @change="onCsvFile" />

    <DataTable
      :rows="rows"
      :columns="columns"
      title="账号列表"
      row-key="username"
      :loading="loading"
      @row-click="openEditFromRow"
    >
      <template #body-cell-role="cell">
        <q-td :props="cell">
          <q-chip dense :color="cell.value === '组' ? 'grey' : cell.value === '管理员' ? 'primary' : 'default'" text-color="white">
            {{ cell.value }}
          </q-chip>
        </q-td>
      </template>
      <template #body-cell-belongs="cell">
        <q-td :props="cell">
          {{ Array.isArray(cell.value) && cell.value.length ? cell.value.join(', ') : '—' }}
        </q-td>
      </template>
      <template #body-cell-status="cell">
        <q-td :props="cell">
          <q-chip dense :color="cell.value === '已禁用' ? 'negative' : 'positive'" text-color="white">
            {{ cell.value }}
          </q-chip>
        </q-td>
      </template>
      <template #body-cell-actions="cell">
        <q-td :props="cell">
          <q-btn dense flat size="sm" label="编辑" @click.stop="openEditFromRow(cell.row as AccountRow)" />
          <q-btn
            dense flat size="sm" label="会话"
            :disable="(cell.row as AccountRow).username === currentUsername"
            @click.stop="invalidate(cell.row as AccountRow)"
          />
          <q-btn
            dense flat size="sm" color="negative" label="删除"
            :disable="(cell.row as AccountRow).username === currentUsername"
            @click.stop="remove(cell.row as AccountRow)"
          />
        </q-td>
      </template>
    </DataTable>

    <q-dialog v-model="editDialog">
      <q-card style="min-width: 560px; max-width: 780px">
        <q-card-section class="text-h6">{{ isAdd ? '新增账号' : `编辑 ${form.originalUsername}` }}</q-card-section>
        <q-card-section class="q-gutter-md">
          <div class="row q-col-gutter-md">
            <div class="col-12 col-sm-6">
              <q-input
                v-model="form.username" label="用户名" dense
                :error="!!errors.username" :error-message="errors.username"
                hint="不区分大小写；不能与已有账号重复"
              />
            </div>
            <div class="col-12 col-sm-6">
              <q-select
                v-model="form.kind" :options="kindOptions" label="角色" dense emit-value map-options
                hint="组仅用于继承权限，不能登录"
              />
            </div>
          </div>

          <div v-if="form.kind === 'user'" class="row q-col-gutter-md">
            <div class="col-12 col-sm-6">
              <q-input
                v-model="form.password" :type="showPassword ? 'text' : 'password'"
                :label="isAdd ? '密码' : '新密码（留空表示不改）'" dense autocomplete="new-password"
                :error="!!errors.password" :error-message="errors.password"
              >
                <template #append>
                  <q-icon :name="showPassword ? 'visibility_off' : 'visibility'" class="cursor-pointer" @click="showPassword = !showPassword" />
                </template>
              </q-input>
            </div>
            <div class="col-12 col-sm-6">
              <q-input
                v-model="form.password2" type="password" label="重复密码" dense autocomplete="new-password"
                :error="!!errors.password2" :error-message="errors.password2"
              />
            </div>
          </div>

          <q-banner v-if="form.inheritedAdmin" rounded class="bg-warning text-dark">
            当前账号本身未标记为管理员，但通过继承组获得了管理后台访问权。
          </q-banner>

          <q-select
            v-model="form.belongs" :options="groupOptions" label="继承权限的组" dense
            multiple use-chips emit-value map-options
            :error="!!errors.belongs" :error-message="errors.belongs"
            hint="从其他组继承权限；不能继承自身"
          />

          <div class="text-subtitle2">权限与登录</div>
          <div class="row q-col-gutter-md">
            <div class="col-6 col-sm-4"><q-checkbox v-model="form.admin" label="管理员访问" dense /></div>
            <div class="col-6 col-sm-4"><q-checkbox v-model="form.disabled" label="禁用登录" dense /></div>
            <div class="col-6 col-sm-4"><q-checkbox v-model="form.ignoreLimits" label="忽略限速" dense /></div>
            <div v-if="form.kind === 'user'" class="col-6 col-sm-4">
              <q-checkbox v-model="form.requirePasswordChange" label="要求修改密码" dense />
            </div>
            <div class="col-6 col-sm-4">
              <q-select
                v-model="form.disablePasswordChange" :options="passwordChangeOptions"
                label="修改密码权限" dense emit-value map-options
              />
            </div>
          </div>

          <div class="row q-col-gutter-md">
            <div class="col-12 col-sm-6">
              <q-input
                v-model="form.allowNet" label="允许的网络地址" dense placeholder="任意地址"
                :error="!!errors.allowNet" :error-message="errors.allowNet"
                hint="IP / CIDR / 通配符，多个用 | 分隔"
              />
            </div>
            <div v-if="form.kind === 'user'" class="col-12 col-sm-6">
              <q-input
                v-model="form.autoLoginNet" label="按 IP 自动登录" dense placeholder="无"
                :error="!!errors.autoLoginNet" :error-message="errors.autoLoginNet"
              />
            </div>
          </div>

          <div class="row q-col-gutter-md">
            <div class="col-12 col-sm-6">
              <q-input
                v-model="form.expire" label="过期时间" dense type="datetime-local"
                :error="!!errors.expire" :error-message="errors.expire"
                hint="到期后禁止登录"
              />
            </div>
            <div class="col-12 col-sm-6">
              <q-input
                v-model="form.daysToLive" label="首次登录后的有效天数" dense type="number" min="1"
                :disable="!!form.expire"
                :error="!!errors.daysToLive" :error-message="errors.daysToLive"
              />
            </div>
          </div>

          <q-input v-model="form.redirect" label="重定向" dense placeholder="不重定向" />
          <q-input v-model="form.notes" label="备注" dense type="textarea" autogrow />
        </q-card-section>
        <q-card-actions align="right">
          <q-btn flat label="取消" v-close-popup />
          <q-btn flat color="primary" label="保存" :loading="saving" @click="save" />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog v-model="csvDialog">
      <q-card style="min-width: 620px; max-width: 840px">
        <q-card-section class="text-h6">从 CSV 导入账号</q-card-section>
        <q-card-section class="q-gutter-md">
          <q-banner rounded class="bg-blue-1 text-dark">
            总行数：{{ csvRows.length }}；列号从 1 开始，最大 9。
          </q-banner>
          <div class="row q-col-gutter-md">
            <div class="col-12 col-sm-6">
              <q-input
                v-model.number="csvForm.skipFirstLines" label="跳过前 N 行" dense type="number" min="0"
                :error="!!csvErrors.skipFirstLines" :error-message="csvErrors.skipFirstLines"
              />
            </div>
            <div class="col-12 col-sm-6">
              <q-checkbox v-model="csvForm.overwrite" label="覆盖已存在的账号" dense />
            </div>
            <div class="col-12 col-sm-6">
              <q-input
                v-model.number="csvForm.usernameColumn" label="用户名列" dense type="number" min="1" max="9"
                :error="!!csvErrors.usernameColumn" :error-message="csvErrors.usernameColumn"
              />
            </div>
            <div class="col-12 col-sm-6">
              <q-input
                v-model.number="csvForm.passwordColumn" label="密码列" dense type="number" min="1" max="9"
                :error="!!csvErrors.passwordColumn" :error-message="csvErrors.passwordColumn"
              />
            </div>
            <div class="col-12 col-sm-6">
              <q-input
                v-model.number="csvForm.groupColumn" label="组列" dense type="number" min="1" max="9"
                :error="!!csvErrors.groupColumn" :error-message="csvErrors.groupColumn"
              />
            </div>
            <div class="col-12 col-sm-6">
              <q-input
                v-model.number="csvForm.redirectColumn" label="重定向列" dense type="number" min="1" max="9"
                :error="!!csvErrors.redirectColumn" :error-message="csvErrors.redirectColumn"
              />
            </div>
          </div>
          <q-banner rounded class="bg-grey-2 text-dark">
            预览行：{{ csvPreview.line || '（空）' }}<br />
            用户名：{{ csvPreview.username || '—' }}；密码：{{ csvPreview.password ? '已填写' : '—' }}；
            组：{{ csvPreview.group || '—' }}；重定向：{{ csvPreview.redirect || '—' }}
          </q-banner>
          <q-banner v-if="importing" rounded class="bg-warning text-dark">正在导入：{{ importRecord }}</q-banner>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn flat label="取消" :disable="importing" v-close-popup />
          <q-btn flat color="primary" label="导入" :loading="importing" @click="runImport" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { apiCall, ApiError, getBootstrap } from '../../shared/api'
import { alertDialog, confirmDialog, notify, notifyError, notifySuccess } from '../ui'
import DataTable from '../components/DataTable.vue'
import type { DataTableColumn, DataTableRow } from '../components/DataTable.vue'

interface AccountRecord {
  username: string
  admin?: boolean
  adminActualAccess?: boolean
  belongs?: string[]
  directMembers?: string[]
  isGroup?: boolean
  hasPassword?: boolean
  canLogin?: boolean
  disabled?: boolean
  expire?: string
  days_to_live?: number
  allow_net?: string
  auto_login_net?: string
  require_password_change?: boolean
  disable_password_change?: boolean
  redirect?: string
  notes?: string
  [key: string]: unknown
}

interface AccountRow extends DataTableRow {
  username: string
  role: string
  belongs: string[]
  members: number
  expire: string
  status: string
}

type AccountKind = 'user' | 'group'
type PasswordChangeMode = 'default' | 'allowed' | 'disabled'

interface FormState {
  originalUsername: string
  username: string
  kind: AccountKind
  password: string
  password2: string
  admin: boolean
  inheritedAdmin: boolean
  disabled: boolean
  ignoreLimits: boolean
  belongs: string[]
  allowNet: string
  autoLoginNet: string
  redirect: string
  expire: string
  daysToLive: string
  requirePasswordChange: boolean
  disablePasswordChange: PasswordChangeMode
  notes: string
}

interface CsvConfig {
  skipFirstLines: number | ''
  usernameColumn: number | ''
  passwordColumn: number | ''
  groupColumn: number | ''
  redirectColumn: number | ''
  overwrite: boolean
}

const columns: DataTableColumn[] = [
  { name: 'username', label: '用户名', field: 'username', sortable: true },
  { name: 'role', label: '角色', field: 'role' },
  { name: 'belongs', label: '继承', field: 'belongs' },
  { name: 'members', label: '成员', field: 'members', align: 'right' },
  { name: 'expire', label: '过期时间', field: 'expire', format: value => typeof value === 'string' && value ? value.slice(0, 10) : '—' },
  { name: 'status', label: '状态', field: 'status' },
  { name: 'actions', label: '操作', field: 'actions', sortable: false },
]

const kindOptions = [
  { label: '普通账号', value: 'user' as const },
  { label: '组（仅继承权限）', value: 'group' as const },
]

const passwordChangeOptions = [
  { label: '跟随默认', value: 'default' as const },
  { label: '允许修改', value: 'allowed' as const },
  { label: '禁止修改', value: 'disabled' as const },
]

const rows = ref<AccountRow[]>([])
const loading = ref(false)
const editDialog = ref(false)
const saving = ref(false)
const showPassword = ref(false)
const errors = reactive<Record<string, string>>({})

function emptyForm(): FormState {
  return {
    originalUsername: '',
    username: '',
    kind: 'user',
    password: '',
    password2: '',
    admin: false,
    inheritedAdmin: false,
    disabled: false,
    ignoreLimits: false,
    belongs: [],
    allowNet: '',
    autoLoginNet: '',
    redirect: '',
    expire: '',
    daysToLive: '',
    requirePasswordChange: false,
    disablePasswordChange: 'default',
    notes: '',
  }
}

const form = reactive<FormState>(emptyForm())
const isAdd = computed(() => form.originalUsername.length === 0)
const currentUsername = computed(() => (getBootstrap()?.session?.username ?? '').toLowerCase())
const groupOptions = computed(() => rows.value
  .filter(row => row.role === '组' && row.username !== form.originalUsername)
  .map(row => ({ label: row.username, value: row.username })))

const csvInput = ref<HTMLInputElement | null>(null)
const csvDialog = ref(false)
const csvRows = ref<string[][]>([])
const importing = ref(false)
const importRecord = ref('')
const csvErrors = reactive<Record<string, string>>({})
const csvForm = reactive<CsvConfig>({
  skipFirstLines: 0,
  usernameColumn: 1,
  passwordColumn: 2,
  groupColumn: 3,
  redirectColumn: 4,
  overwrite: false,
})

function resetErrors(target: Record<string, string>): void {
  for (const key of Object.keys(target))
    delete target[key]
}

function toRow(account: AccountRecord): AccountRow {
  const belongs = Array.isArray(account.belongs) ? account.belongs : []
  const isGroup = account.isGroup === true
  const role = isGroup ? '组' : account.adminActualAccess ? '管理员' : '用户'
  return {
    username: account.username,
    role,
    belongs,
    members: Array.isArray(account.directMembers) ? account.directMembers.length : 0,
    expire: typeof account.expire === 'string' ? account.expire : '',
    status: account.disabled ? '已禁用' : '正常',
  }
}

function toDatetimeLocal(value?: string): string {
  if (!value)
    return ''
  const date = new Date(value)
  if (Number.isNaN(date.getTime()))
    return ''
  const pad = (n: number) => String(n).padStart(2, '0')
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`
}

function toIso(local: string): string | undefined {
  if (!local)
    return undefined
  const date = new Date(local)
  return Number.isNaN(date.getTime()) ? undefined : date.toISOString()
}

async function load(): Promise<void> {
  loading.value = true
  try {
    const data = await apiCall<{ list?: AccountRecord[] }>('get_accounts')
    rows.value = (data.list ?? []).map(toRow)
  }
  catch (error) { notifyError(error) }
  finally { loading.value = false }
}

onMounted(load)

function openAdd(): void {
  Object.assign(form, emptyForm())
  resetErrors(errors)
  showPassword.value = false
  editDialog.value = true
}

function fillForm(account: AccountRecord): void {
  const mode = account.disable_password_change
  Object.assign(form, emptyForm(), {
    originalUsername: account.username,
    username: account.username,
    kind: account.isGroup ? 'group' : 'user',
    admin: account.admin === true,
    inheritedAdmin: account.adminActualAccess === true && account.admin !== true,
    disabled: account.disabled === true,
    ignoreLimits: account.ignore_limits === true,
    belongs: Array.isArray(account.belongs) ? [...account.belongs] : [],
    allowNet: account.allow_net ?? '',
    autoLoginNet: account.auto_login_net ?? '',
    redirect: account.redirect ?? '',
    expire: toDatetimeLocal(account.expire),
    daysToLive: account.days_to_live ? String(account.days_to_live) : '',
    requirePasswordChange: account.require_password_change === true,
    disablePasswordChange: mode === true ? 'disabled' : mode === false ? 'allowed' : 'default',
    notes: account.notes ?? '',
  })
  resetErrors(errors)
  showPassword.value = false
  editDialog.value = true
}

async function openEditFromRow(row: DataTableRow): Promise<void> {
  const target = row as AccountRow
  if (!target.username)
    return
  try {
    const account = await apiCall<AccountRecord>('get_account', { username: target.username })
    fillForm(account)
  }
  catch (error) { notifyError(error) }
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
    if (token.includes(':'))
      return prefix >= 0 && prefix <= 128
    return prefix >= 0 && prefix <= 32 && isIpv4(address)
  })
}

function validate(): boolean {
  resetErrors(errors)
  const username = form.username.trim()
  if (!username)
    errors.username = '请输入用户名'
  else if (/^(__proto__|constructor)$/i.test(username))
    errors.username = '该名称为保留字'
  else if (isAdd.value && rows.value.some(row => row.username.toLowerCase() === username.toLowerCase()))
    errors.username = '账号已存在'

  if (form.kind === 'user') {
    if (isAdd.value && !form.password)
      errors.password = '新增账号必须设置密码'
    if (form.password !== form.password2)
      errors.password2 = '两次输入的密码不一致'
  }

  if (form.belongs.some(name => name.toLowerCase() === form.originalUsername.toLowerCase()))
    errors.belongs = '不能从自身继承权限'
  if (form.expire && Number.isNaN(new Date(form.expire).getTime()))
    errors.expire = '日期格式无效'
  if (form.daysToLive !== '') {
    const days = Number(form.daysToLive)
    if (!Number.isFinite(days) || days <= 0)
      errors.daysToLive = '必须大于 0'
  }
  if (!validNetmask(form.allowNet))
    errors.allowNet = '网络地址格式无效'
  if (form.kind === 'user' && !validNetmask(form.autoLoginNet))
    errors.autoLoginNet = '网络地址格式无效'
  return Object.keys(errors).length === 0
}

function buildPayload(): Record<string, unknown> {
  const payload: Record<string, unknown> = {
    username: form.username.trim(),
    admin: form.admin,
    disabled: form.disabled,
    ignore_limits: form.ignoreLimits,
    belongs: [...form.belongs],
    allow_net: form.allowNet.trim(),
    redirect: form.redirect.trim(),
    notes: form.notes,
    expire: toIso(form.expire) ?? null,
    days_to_live: form.expire || form.daysToLive === '' ? null : Number(form.daysToLive),
  }
  if (form.disablePasswordChange !== 'default')
    payload.disable_password_change = form.disablePasswordChange === 'disabled'
  if (form.kind === 'user') {
    if (form.password)
      payload.password = form.password
    payload.auto_login_net = form.autoLoginNet.trim()
    payload.require_password_change = form.requirePasswordChange
  }
  return payload
}

async function save(): Promise<void> {
  if (!validate())
    return
  saving.value = true
  try {
    if (isAdd.value) {
      await apiCall('add_account', buildPayload())
      notifySuccess('账号已添加')
    }
    else {
      await apiCall('set_account', { username: form.originalUsername, changes: buildPayload() })
      notifySuccess('账号已保存')
    }
    editDialog.value = false
    await load()
  }
  catch (error) { notifyError(error) }
  finally { saving.value = false }
}

async function remove(row: AccountRow): Promise<void> {
  if (!await confirmDialog(`删除账号 ${row.username}？`, { title: '删除账号' }))
    return
  try {
    await apiCall('del_account', { username: row.username })
    notifySuccess('账号已删除')
    await load()
  }
  catch (error) { notifyError(error) }
}

async function invalidate(row: AccountRow): Promise<void> {
  try {
    await apiCall('invalidate_sessions', { username: row.username })
    notifySuccess('历史会话已失效')
  }
  catch (error) { notifyError(error) }
}

function openCsv(): void {
  Object.assign(csvForm, {
    skipFirstLines: 0,
    usernameColumn: 1,
    passwordColumn: 2,
    groupColumn: 3,
    redirectColumn: 4,
    overwrite: false,
  })
  resetErrors(csvErrors)
  csvRows.value = []
  importRecord.value = ''
  if (csvInput.value)
    csvInput.value.value = ''
  csvDialog.value = true
}

async function onCsvFile(event: Event): Promise<void> {
  const input = event.target as HTMLInputElement
  const file = input.files?.[0]
  if (!file)
    return
  const text = await file.text()
  csvRows.value = parseCsv(text)
  csvDialog.value = true
  input.value = ''
}

function parseCsv(text: string): string[][] {
  const rows: string[][] = []
  let row: string[] = []
  let field = ''
  let quoted = false
  const source = text.replace(/^\uFEFF/, '')
  for (let i = 0; i < source.length; i++) {
    const char = source[i]
    if (quoted) {
      if (char === '"') {
        if (source[i + 1] === '"') {
          field += '"'
          i++
        }
        else quoted = false
      }
      else field += char
      continue
    }
    if (char === '"')
      quoted = true
    else if (char === ',') {
      row.push(field)
      field = ''
    }
    else if (char === '\n') {
      row.push(field)
      rows.push(row)
      row = []
      field = ''
    }
    else if (char !== '\r')
      field += char
  }
  if (field || row.length) {
    row.push(field)
    rows.push(row)
  }
  return rows.filter(entry => entry.some(cell => cell.trim() !== ''))
}

function cellValue(row: string[], column: number | ''): string {
  const index = Number(column) - 1
  return index >= 0 ? row[index] ?? '' : ''
}

const csvPreview = computed(() => {
  const index = Number(csvForm.skipFirstLines) || 0
  const row = csvRows.value[index] ?? []
  return {
    line: row.join(', '),
    username: cellValue(row, csvForm.usernameColumn),
    password: cellValue(row, csvForm.passwordColumn),
    group: cellValue(row, csvForm.groupColumn),
    redirect: cellValue(row, csvForm.redirectColumn),
  }
})

function validateCsv(): boolean {
  resetErrors(csvErrors)
  const columnsToCheck: Array<[keyof CsvConfig, number, number]> = [
    ['skipFirstLines', 0, Number.MAX_SAFE_INTEGER],
    ['usernameColumn', 1, 9],
    ['passwordColumn', 1, 9],
    ['groupColumn', 1, 9],
    ['redirectColumn', 1, 9],
  ]
  for (const [key, min, max] of columnsToCheck) {
    const raw = csvForm[key]
    const value = Number(raw)
    if (raw === '' || !Number.isInteger(value) || value < min || value > max)
      csvErrors[key] = min === 0 ? '请输入非负整数' : '请输入 1 到 9 的整数'
  }
  return Object.keys(csvErrors).length === 0
}

async function runImport(): Promise<void> {
  if (!validateCsv())
    return
  importing.value = true
  let succeeded = 0
  let failed = 0
  let already = 0
  const skip = Number(csvForm.skipFirstLines) || 0
  try {
    for (let index = skip; index < csvRows.value.length; index++) {
      const row = csvRows.value[index]
      const username = cellValue(row, csvForm.usernameColumn).trim()
      if (!username) {
        failed++
        continue
      }
      importRecord.value = username
      const payload: Record<string, unknown> = { username, overwrite: csvForm.overwrite }
      const password = cellValue(row, csvForm.passwordColumn).trim()
      if (password)
        payload.password = password
      const groups = cellValue(row, csvForm.groupColumn).split(',').map(name => name.trim()).filter(Boolean)
      if (groups.length)
        payload.belongs = groups
      const redirect = cellValue(row, csvForm.redirectColumn).trim()
      if (redirect)
        payload.redirect = redirect
      try {
        await apiCall('add_account', payload)
        succeeded++
      }
      catch (error) {
        if (error instanceof ApiError && error.status === 409)
          already++
        else failed++
      }
    }
    csvDialog.value = false
    await load()
    await alertDialog(`导入完成：成功 ${succeeded}，失败 ${failed}，跳过已存在 ${already}。`, 'CSV 导入结果')
  }
  catch (error) { notifyError(error) }
  finally {
    importing.value = false
    importRecord.value = ''
  }
}

defineExpose({ load })
</script>
