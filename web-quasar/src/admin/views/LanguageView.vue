<template>
  <q-page padding>
    <div class="row items-center justify-between q-mb-md">
      <div class="text-h5">{{ t('languagePage') }}</div>
    </div>

    <div class="row q-col-gutter-md q-mb-lg">
      <div class="col-12 col-md-6">
        <q-select
          outlined
          dense
          emit-value
          map-options
          :options="frontendOptions"
          :model-value="frontendLang"
          :disable="loadingFrontend || savingFrontend"
          :label="t('frontendLanguage')"
          @update:model-value="onFrontendLangChange"
        />
      </div>
      <div class="col-12 col-md-6">
        <q-select
          outlined
          dense
          emit-value
          map-options
          :options="adminOptions"
          :model-value="adminLang"
          :disable="savingAdmin"
          :label="t('adminLanguage')"
          @update:model-value="onAdminLangChange"
        />
      </div>
    </div>

    <div class="text-subtitle1 q-mb-sm" role="heading" aria-level="2">
      {{ t('uploadedLanguages') }}
    </div>
    <div class="text-body2 text-grey-8 q-mb-md">
      {{ t('languageFilesHelp') }}
    </div>

    <input
      ref="fileInput"
      type="file"
      accept=".json"
      multiple
      style="display: none"
      @change="onFilesSelected"
    >

    <DataTable
      :rows="visibleRows"
      :columns="columns"
      :row-key="rowKey"
      :loading="connecting"
      :addable="true"
      :searchable="false"
      @add="pickFiles"
    >
      <template #body-cell-actions="cell">
        <q-td :props="cell">
          <q-btn
            dense
            flat
            size="sm"
            color="negative"
            :label="t('delete')"
            @click.stop="removeLang(cell.row as LangRow)"
          />
        </q-td>
      </template>
    </DataTable>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { apiCall, apiPrefix, getBootstrap } from '../../shared/api'
import { t } from '../i18n'
import { alertDialog, confirmDialog, errorMessage, notifyError, notifySuccess } from '../ui'
import DataTable, { type DataTableColumn, type DataTableRow } from '../components/DataTable.vue'

interface LangRow extends DataTableRow {
  code: string
  admin: boolean
  embedded: boolean
  language: string
  version: string
  author: string
  [key: string]: unknown
}

interface SelectOption {
  label: string
  value: string
}

function text(value: unknown): string {
  return value === undefined || value === null ? '' : String(value)
}

function object(value: unknown): Record<string, unknown> {
  return value !== null && typeof value === 'object' && !Array.isArray(value)
    ? value as Record<string, unknown>
    : {}
}

function languageName(code: string): string {
  if (!code)
    return ''
  try {
    const DisplayNamesCtor = (Intl as unknown as {
      DisplayNames?: new (locales: string[], options: { type: string }) => { of(code: string): string | undefined }
    }).DisplayNames
    if (DisplayNamesCtor) {
      const name = new DisplayNamesCtor([code], { type: 'language' }).of(code)
      if (name)
        return name.charAt(0).toUpperCase() + name.slice(1)
    }
  }
  catch {
    // Fall through to the raw uppercase code.
  }
  return code.toUpperCase()
}

function toRow(entry: Record<string, unknown>): LangRow {
  const code = text(entry.code)
  return {
    ...entry,
    code,
    admin: entry.admin === true,
    embedded: entry.embedded === true,
    language: languageName(code),
    version: text(entry.version),
    author: text(entry.author),
  }
}

function matches(row: LangRow, search: Record<string, unknown>): boolean {
  for (const [key, value] of Object.entries(search)) {
    if (value === undefined)
      continue
    if (row[key] !== value && String(row[key]) !== String(value))
      return false
  }
  return true
}

const rows = ref<LangRow[]>([])
const connecting = ref(false)
let source: EventSource | null = null
let gotReady = false

const visibleRows = computed<LangRow[]>(() =>
  rows.value
    .filter(row => !row.embedded)
    .slice()
    .sort((a, b) => a.code.localeCompare(b.code) || Number(a.admin) - Number(b.admin)))

const columns = computed<DataTableColumn[]>(() => [
  {
    name: 'interface',
    label: t('interfaceLabel'),
    field: 'admin',
    format: (_value, row) => row.admin === true ? t('adminLabel') : t('frontendLabel'),
  },
  {
    name: 'code',
    label: t('code'),
    field: 'code',
    format: value => text(value).toUpperCase(),
  },
  { name: 'language', label: t('language'), field: 'language' },
  { name: 'version', label: t('version'), field: 'version' },
  { name: 'author', label: t('author'), field: 'author' },
  { name: 'actions', label: t('actions'), field: 'actions', sortable: false },
])

function rowKey(row: DataTableRow): string {
  const item = row as LangRow
  return `${item.admin === true ? 'admin' : 'user'}:${item.code}`
}

function applyBatch(batch: unknown): void {
  if (!Array.isArray(batch))
    return
  for (const item of batch) {
    if (!Array.isArray(item) || item.length === 0)
      continue
    const kind = item[0]
    if (kind === '+') {
      const row = toRow(object(item[1]))
      rows.value = [
        ...rows.value.filter(existing => !(existing.code === row.code && existing.admin === row.admin)),
        row,
      ]
    }
    else if (kind === '-') {
      const search = object(item[1])
      rows.value = rows.value.filter(existing => !matches(existing, search))
    }
    else if (kind === '=') {
      const search = object(item[1])
      const changes = object(item[2])
      rows.value = rows.value.map(existing =>
        matches(existing, search) ? toRow({ ...existing, ...changes }) : existing)
    }
    else if (kind === 'ready') {
      gotReady = true
      connecting.value = false
    }
    else if (kind === 'closed') {
      gotReady = true
      source?.close()
      source = null
      connecting.value = false
    }
    else if (kind === 'e') {
      connecting.value = false
    }
  }
}

function connect(): void {
  source?.close()
  source = null
  gotReady = false
  connecting.value = true
  rows.value = []
  const es = new EventSource(`${apiPrefix()}get_langs`)
  source = es
  es.onmessage = event => {
    if (!event.data || source !== es)
      return
    try {
      applyBatch(JSON.parse(event.data) as unknown)
    }
    catch {
      // Ignore malformed batches.
    }
  }
  es.onerror = () => {
    if (source !== es)
      return
    if (gotReady) {
      es.close()
      source = null
    }
    connecting.value = false
  }
}

const fileInput = ref<HTMLInputElement | null>(null)

const frontendLang = ref('')
const loadingFrontend = ref(false)
const savingFrontend = ref(false)

const frontendCodes = computed<string[]>(() => {
  const set = new Set<string>(['en'])
  for (const row of rows.value) {
    if (!row.admin && !row.embedded && row.code)
      set.add(row.code)
  }
  return Array.from(set).sort()
})

const frontendOptions = computed<SelectOption[]>(() => [
  { label: t('respectBrowserLanguage'), value: '' },
  ...frontendCodes.value.map(code => ({
    label: `${code.toUpperCase()} — ${languageName(code)}`,
    value: code,
  })),
])

async function loadFrontendLang(): Promise<void> {
  loadingFrontend.value = true
  try {
    const data = await apiCall<Record<string, unknown>>('get_config')
    const value = data?.force_lang
    frontendLang.value = typeof value === 'string' ? value : ''
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    loadingFrontend.value = false
  }
}

async function onFrontendLangChange(value: unknown): Promise<void> {
  const next = String(value ?? '')
  if (next === frontendLang.value)
    return
  savingFrontend.value = true
  try {
    frontendLang.value = next
    try {
      await apiCall('set_config', { values: { force_lang: next } })
    }
    catch (error) {
      await alertDialog(errorMessage(error), t('error'))
    }
    await loadFrontendLang()
  }
  finally {
    savingFrontend.value = false
  }
}

const boot = getBootstrap()
const initialAdminLangs = (boot?.adminLangs ?? [])
  .map(item => typeof item === 'string' ? item : item?.code)
  .filter((code): code is string => typeof code === 'string' && code.length > 0)
const adminCodes = ref<string[]>(initialAdminLangs)
const currentAdminLang = boot?.adminLang ?? ''
const adminLang = ref(adminCodes.value.includes(currentAdminLang) ? currentAdminLang : '')
const savingAdmin = ref(false)

const adminOptions = computed<SelectOption[]>(() => [
  { label: t('respectBrowserLanguage'), value: '' },
  ...adminCodes.value.slice().sort().map(code => ({
    label: `${code.toUpperCase()} — ${languageName(code)}`,
    value: code,
  })),
])

async function onAdminLangChange(value: unknown): Promise<void> {
  const next = String(value ?? '')
  if (next === adminLang.value)
    return
  savingAdmin.value = true
  try {
    adminLang.value = next
    try {
      await apiCall('set_config', { values: { admin_lang: next } })
      window.location.reload()
    }
    catch (error) {
      adminLang.value = currentAdminLang
      notifyError(error)
    }
  }
  finally {
    savingAdmin.value = false
  }
}

function pickFiles(): void {
  fileInput.value?.click()
}

async function onFilesSelected(event: Event): Promise<void> {
  const input = event.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  input.value = ''
  if (files.length === 0)
    return
  const errors = await Promise.all(files.map(async file => {
    try {
      const content = await file.text()
      await apiCall('add_langs', { langs: { [file.name]: content } })
      return ''
    }
    catch (error) {
      return `${file.name}: ${errorMessage(error)}`
    }
  }))
  connect()
  const failed = errors.filter(Boolean)
  if (failed.length > 0)
    await alertDialog(failed.join('.\n'), 'error')
  else
    notifySuccess(t('loaded'))
  if (files.some(file => file.name.toLowerCase().startsWith('hfs-admin-lang-')))
    window.location.reload()
}

async function removeLang(row: LangRow): Promise<void> {
  const ok = await confirmDialog(
    t('deleteLangConfirm', { code: row.code }),
    { title: t('delete') },
  )
  if (!ok)
    return
  try {
    await apiCall('del_lang', { code: row.code, admin: row.admin === true })
    notifySuccess(t('deleted'))
    if (row.admin)
      window.location.reload()
    else
      connect()
  }
  catch (error) {
    notifyError(error)
  }
}

onMounted(() => {
  connect()
  void loadFrontendLang()
})

onBeforeUnmount(() => {
  source?.close()
  source = null
})

defineExpose({ connect })
</script>
