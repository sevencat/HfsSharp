<template>
  <q-page padding>
    <div class="text-h5 q-mb-md">{{ t('customHtml') }}</div>

    <q-banner rounded class="bg-blue-1 text-dark q-mb-md">
      <div>{{ t('customHtmlHelp') }}</div>
      <div>{{ t('customHtmlIconsHelp') }}</div>
    </q-banner>

    <template v-if="loaded">
      <div class="row items-center q-gutter-sm q-mb-md">
        <q-select
          outlined
          dense
          emit-value
          map-options
          :options="sectionOptions"
          :model-value="section"
          :label="t('section')"
          style="min-width: 220px"
          @update:model-value="onSectionChange"
        />
        <q-btn
          dense
          flat
          icon="refresh"
          :label="t('reload')"
          :loading="loading"
          @click="load"
        />
        <q-btn
          dense
          color="primary"
          icon="save"
          :label="t('save')"
          :loading="saving"
          :disable="!anyChange || saving"
          @click="save"
        />
        <VerticalSwitch
          :model-value="enabled"
          :disable="togglingEnabled"
          :label="t('enableAllSections')"
          @update:model-value="toggleEnabled"
        />
      </div>

      <q-input
        type="textarea"
        class="q-mb-md"
        :model-value="all[section] ?? ''"
        :input-style="editorStyle"
        :placeholder="editorLang"
        @update:model-value="onEditorInput"
      />
    </template>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue'
import { apiCall } from '../../shared/api'
import { t } from '../i18n'
import { alertDialog, errorMessage, notifyError } from '../ui'
import VerticalSwitch from '../components/VerticalSwitch.vue'

interface SectionOption {
  label: string
  value: string
}

const HTTP_MESSAGES: Record<string, string> = {
  401: 'Unauthorized',
  403: 'Forbidden',
  404: 'Not found',
  429: 'Too many requests',
  500: 'Server error',
}

const SECTION_I18N: Record<string, string> = {
  top: 'top_html_body',
  bottom: 'bottom_html_body',
}

const editorStyle = 'min-height: 60vh; font-family: ui-monospace, SFMono-Regular, Consolas, monospace; background: #8881'

function isNumeric(value: string): boolean {
  return /^\d+$/.test(value)
}

function sortedKeys(obj: Record<string, string>): string[] {
  return Object.keys(obj).sort((a, b) => {
    const na = isNumeric(a)
    const nb = isNumeric(b)
    if (na !== nb)
      return na ? 1 : -1
    return a < b ? -1 : a > b ? 1 : 0
  })
}

function startCase(value: string): string {
  return value
    .replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .split(/[\s_-]+/)
    .filter(Boolean)
    .map(word => word.charAt(0).toUpperCase() + word.slice(1))
    .join(' ')
}

function sectionLabel(name: string): string {
  const i18nKey = SECTION_I18N[name]
  if (i18nKey)
    return t(i18nKey)
  const http = HTTP_MESSAGES[name]
  if (http)
    return `HTTP ${http}`
  return startCase(name)
}

const loaded = ref(false)
const loading = ref(false)
const saving = ref(false)
const togglingEnabled = ref(false)
const enabled = ref(false)
const section = ref('')
const all = ref<Record<string, string>>({})
const saved = ref<Record<string, string>>({})

const sectionOptions = computed<SectionOption[]>(() =>
  sortedKeys(all.value).map(key => ({
    label: sectionLabel(key) + ((all.value[key] ?? '').trim() ? ' *' : ''),
    value: key,
  })))

const anyChange = computed<boolean>(() => {
  const keys = new Set<string>([...Object.keys(saved.value), ...Object.keys(all.value)])
  for (const key of keys) {
    const left = saved.value[key]
    const right = all.value[key]
    if (!left && !right)
      continue
    if (left !== right)
      return true
  }
  return false
})

const editorLang = computed<string>(() => {
  if (section.value === 'style')
    return 'css'
  if (section.value === 'script')
    return 'js'
  return 'html'
})

async function load(): Promise<void> {
  loading.value = true
  try {
    const data = await apiCall<{ enabled?: unknown, sections?: Record<string, unknown> }>('get_custom_html')
    const source = data?.sections !== null && typeof data?.sections === 'object'
      ? data.sections as Record<string, unknown>
      : {}
    const next: Record<string, string> = {}
    for (const key of Object.keys(source)) {
      const value = source[key]
      next[key] = typeof value === 'string' ? value : ''
    }
    saved.value = { ...next }
    all.value = { ...next }
    enabled.value = data?.enabled === true
    loaded.value = true
    const keys = sortedKeys(next)
    if (!keys.includes(section.value))
      section.value = keys.find(key => (next[key] ?? '').trim().length > 0) || keys[0] || ''
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    loading.value = false
  }
}

function onSectionChange(value: unknown): void {
  const next = String(value ?? '')
  if (next in all.value)
    section.value = next
}

function onEditorInput(value: unknown): void {
  all.value = { ...all.value, [section.value]: String(value ?? '') }
}

async function save(): Promise<void> {
  if (!loaded.value || loading.value || saving.value)
    return
  const pending = { ...all.value }
  saving.value = true
  try {
    await apiCall('set_custom_html', { sections: pending })
    saved.value = pending
  }
  catch (error) {
    await alertDialog(errorMessage(error), t('error'))
  }
  finally {
    saving.value = false
  }
}

async function toggleEnabled(value: boolean): Promise<void> {
  if (togglingEnabled.value)
    return
  togglingEnabled.value = true
  try {
    await apiCall('set_config', { values: { disable_custom_html: !value } })
    enabled.value = value
  }
  catch (error) {
    await alertDialog(errorMessage(error), t('error'))
  }
  finally {
    togglingEnabled.value = false
  }
}

function onKeydown(event: KeyboardEvent): void {
  if (!(event.ctrlKey || event.metaKey) || event.altKey)
    return
  const key = event.key.toLowerCase()
  if (key !== 's' && key !== 'enter')
    return
  event.preventDefault()
  if (!loaded.value || loading.value || saving.value)
    return
  void save()
}

onMounted(() => {
  window.addEventListener('keydown', onKeydown)
  void load()
})

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onKeydown)
})

defineExpose({ load })
</script>
