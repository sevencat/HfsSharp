<template>
  <q-input
    v-model="draft"
    :label="label"
    :hint="hint"
    :disable="disable"
    :dense="dense"
    :error="hasError"
    :error-message="errorMessage"
    @update:model-value="onInput"
  >
    <template v-slot:append>
      <q-btn
        v-if="!disable"
        flat
        dense
        :label="t('browse')"
        @click="openPicker"
      />
    </template>
  </q-input>

  <q-dialog v-model="pickerOpen">
    <q-card style="min-width: 420px; max-width: 90vw">
      <q-card-section class="text-h6">
        {{ folders ? t('pickFolder') : t('pickFile') }}
      </q-card-section>
      <q-card-section class="q-gutter-sm">
        <q-input
          v-model="pickerPath"
          :label="t('path')"
          autofocus
          dense
          @update:model-value="checkPickerPath"
        />
        <q-btn
          flat
          dense
          :label="t('cwd')"
          @click="useCwd"
        />
        <div v-if="pickerMessage" class="text-caption text-warning">
          {{ pickerMessage }}
        </div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat :label="t('cancel')" v-close-popup />
        <q-btn
          color="primary"
          :label="t('ok')"
          :disable="!pickerPath"
          @click="choose"
        />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<script setup lang="ts">
import { computed, onBeforeUnmount, ref, watch } from 'vue'
import { apiCall } from '../../shared/api'
import { t } from '../i18n'

interface PathInfo {
  path: string
  isFolder?: boolean
}

const props = withDefaults(defineProps<{
  modelValue: string
  label?: string
  hint?: string
  disable?: boolean
  dense?: boolean
  error?: boolean | string
  files?: boolean
  folders?: boolean
  fileMask?: string
  defaultPath?: string
  checkPath?: boolean
}>(), {
  label: '',
  hint: '',
  disable: false,
  dense: false,
  error: false,
  files: true,
  folders: false,
  fileMask: '',
  defaultPath: '',
  checkPath: true,
})

const emit = defineEmits<{
  (event: 'update:modelValue', value: string): void
  (event: 'change', value: string): void
}>()

const draft = ref(props.modelValue ?? '')
const pickerOpen = ref(false)
const pickerPath = ref(props.modelValue || props.defaultPath || '')
const missing = ref('')
const pickerWarning = ref('')
let timer: ReturnType<typeof setTimeout> | undefined

watch(() => props.modelValue, value => {
  draft.value = value ?? ''
})

onBeforeUnmount(() => {
  if (timer)
    clearTimeout(timer)
})

const hasError = computed(() => Boolean(props.error) || Boolean(missing.value))
const errorMessage = computed(() =>
  typeof props.error === 'string' && props.error
    ? props.error
    : missing.value)

const pickerMessage = computed(() => {
  if (props.fileMask && props.files)
    return `${t('pickFile')}: ${props.fileMask}`
  return pickerWarning.value
})

function publish(value: string): void {
  draft.value = value
  emit('update:modelValue', value)
  emit('change', value)
}

function onInput(raw: unknown): void {
  const value = typeof raw === 'string' ? raw : String(raw ?? '')
  publish(value)
  scheduleCheck(value)
}

function scheduleCheck(path: string): void {
  if (timer)
    clearTimeout(timer)
  if (!props.checkPath || !path) {
    missing.value = ''
    return
  }
  timer = setTimeout(async () => {
    try {
      const info = await apiCall<PathInfo>('resolve_path', { path })
      if (draft.value !== path)
        return
      missing.value = props.folders && info.isFolder !== true ? path : ''
    }
    catch {
      missing.value = ''
    }
  }, 400)
}

async function useCwd(): Promise<void> {
  try {
    const info = await apiCall<PathInfo>('get_cwd')
    pickerPath.value = info.path
    pickerWarning.value = ''
  }
  catch {
    pickerWarning.value = ''
  }
}

async function checkPickerPath(raw: unknown): Promise<void> {
  const path = typeof raw === 'string' ? raw : String(raw ?? '')
  pickerWarning.value = ''
  if (!props.folders || !path)
    return
  try {
    const info = await apiCall<PathInfo>('resolve_path', { path })
    if (info.isFolder !== true)
      pickerWarning.value = t('pathMissing')
  }
  catch {
    pickerWarning.value = t('pathMissing')
  }
}

function openPicker(): void {
  pickerPath.value = draft.value || props.defaultPath || ''
  pickerWarning.value = ''
  pickerOpen.value = true
}

function choose(): void {
  publish(pickerPath.value)
  pickerOpen.value = false
}
</script>
