<template>
  <q-page padding>
    <div class="text-h5 q-mb-md">{{ t('configFile') }}</div>

    <template v-if="loaded">
      <div class="row items-center justify-between q-col-gutter-sm q-mb-md">
        <div class="col-auto row items-center q-gutter-sm">
          <q-btn
            dense
            flat
            icon="download"
            :label="t('exportWithoutPasswords')"
            :disable="!data"
            @click="exportConfig"
          />

          <template v-if="edit">
            <q-btn
              dense
              flat
              round
              icon="refresh"
              :aria-label="t('reload')"
              :title="t('reload')"
              :loading="loading"
              @click="reload"
            />
            <q-btn
              dense
              flat
              round
              icon="save"
              :color="modified ? 'primary' : undefined"
              :aria-label="t('save')"
              :title="t('configSaveShortcut')"
              :loading="saving"
              :disable="!modified || saving"
              @click="save"
            />
            <q-banner dense rounded class="bg-warning text-dark" style="min-width: 10em">
              {{ t('configEditWarning') }}
            </q-banner>
          </template>

          <q-btn
            v-else
            dense
            outline
            icon="edit"
            :label="t('edit')"
            @click="enterEdit"
          />
        </div>

        <div class="col-auto row items-center q-gutter-xs q-mr-sm">
          <span class="text-caption text-grey">{{ t('filePath') }}</span>
          <code class="text-caption">{{ data?.fullPath }}</code>
        </div>
      </div>

      <q-input
        type="textarea"
        class="q-mb-md"
        :model-value="text"
        :disable="!edit"
        :input-style="editorStyle"
        @update:model-value="value => text = String(value ?? '')"
      />
    </template>
  </q-page>
</template>

<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref } from 'vue'
import { apiCall } from '../../shared/api'
import { t } from '../i18n'
import { alertDialog, errorMessage, notifyError } from '../ui'

interface ConfigTextData {
  path?: string
  fullPath?: string
  text?: string
  customHtml?: string
}

const editorStyle = 'min-height: 60vh; font-family: ui-monospace, SFMono-Regular, Consolas, monospace; background: #8881; word-break: break-all'

const loaded = ref(false)
const loading = ref(false)
const saving = ref(false)
const edit = ref(false)
const data = ref<ConfigTextData | undefined>()
const text = ref('')
const saved = ref('')

const modified = computed<boolean>(() => text.value !== saved.value)

async function load(): Promise<void> {
  loading.value = true
  try {
    const response = await apiCall<ConfigTextData>('get_config_text')
    data.value = response
    const next = response?.text ?? ''
    saved.value = next
    text.value = next
    loaded.value = true
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    loading.value = false
  }
}

function reload(): void {
  void load()
}

async function enterEdit(): Promise<void> {
  edit.value = true
  await nextTick()
  setTimeout(() => {
    const area = document.querySelector('main textarea') as HTMLTextAreaElement | null
    area?.focus()
  }, 100)
}

async function save(): Promise<void> {
  if (!loaded.value || saving.value)
    return
  const pending = text.value
  saving.value = true
  try {
    await apiCall('set_config_text', { text: pending })
    saved.value = pending
  }
  catch (error) {
    await alertDialog(errorMessage(error), t('error'))
  }
  finally {
    saving.value = false
  }
}

function downloadTextFile(name: string, content: string): void {
  const blob = new Blob([content], { type: 'text/plain' })
  const url = URL.createObjectURL(blob)
  const anchor = document.createElement('a')
  anchor.href = url
  anchor.download = name
  anchor.style.display = 'none'
  document.body.appendChild(anchor)
  anchor.click()
  setTimeout(() => {
    anchor.remove()
    URL.revokeObjectURL(url)
  }, 100)
}

function exportConfig(): void {
  if (!loaded.value || !data.value)
    return
  let content = (text.value || '')
    .replace(/^(\s*(\w*password|_\w*|token|srp|dynamic_dns_url):\s*).+(?:\r?\n|$)/gim, '$1removed\n')
    .replace(/^(\s*"(\w*password|_\w*|token|srp|dynamic_dns_url)"\s*:\s*).+(,?)(\r?\n|$)/gim, '$1"removed"$3$4')
    .replace(/(:\/\/)[^/@\s]+@/g, '$1removed@')
  const customHtml = data.value.customHtml
  if (customHtml)
    content += 'custom_html: | # this is currently ignored by hfs, just here for reference\n' + customHtml.replace(/^/gm, '  ')
  if (!content)
    return
  downloadTextFile('config_no_passwords.yaml', content)
}

function onKeydown(event: KeyboardEvent): void {
  if (!(event.ctrlKey || event.metaKey) || event.altKey)
    return
  const key = event.key.toLowerCase()
  if (key !== 's' && key !== 'enter')
    return
  event.preventDefault()
  if (!loaded.value || !edit.value || saving.value)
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
