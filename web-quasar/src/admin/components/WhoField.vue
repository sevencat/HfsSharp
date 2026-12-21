<template>
  <div class="who-field q-gutter-sm">
    <q-select
      :model-value="currentMode"
      :options="modeOptions"
      :label="label"
      :hint="hint"
      :disable="disable"
      :dense="dense"
      :error="Boolean(error)"
      emit-value
      map-options
      @update:model-value="changeThis"
    />

    <q-select
      v-if="currentMode === 'accounts'"
      :model-value="accountSelection"
      :options="accountOptions"
      :label="t('selectAccounts')"
      :disable="disable"
      :dense="dense"
      multiple
      use-chips
      emit-value
      map-options
      @update:model-value="changeAccounts"
    />

    <q-btn
      v-if="isDir && !objectMode"
      flat
      dense
      :disable="disable"
      :label="t('differentForChildren')"
      @click="enableObjectMode"
    />

    <div v-if="objectMode" class="q-ml-md q-gutter-sm">
      <q-btn
        flat
        dense
        :disable="disable"
        :label="t('sameForChildren')"
        @click="disableObjectMode"
      />
      <q-select
        :model-value="childMode"
        :options="modeOptions"
        :label="childrenLabel"
        :disable="disable"
        :dense="dense"
        emit-value
        map-options
        @update:model-value="changeChild"
      />
      <q-select
        v-if="childMode === 'accounts'"
        :model-value="childAccountSelection"
        :options="accountOptions"
        :label="t('selectAccounts')"
        :disable="disable"
        :dense="dense"
        multiple
        use-chips
        emit-value
        map-options
        @update:model-value="changeChildAccounts"
      />
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, onMounted, ref } from 'vue'
import { apiCall } from '../../shared/api'
import { t } from '../i18n'

type WhoValue = boolean | string | string[] | WhoObject | null | undefined

interface WhoObject {
  this?: WhoValue
  children?: WhoValue
}

const props = withDefaults(defineProps<{
  modelValue: WhoValue
  accounts?: string[]
  label?: string
  hint?: string
  disable?: boolean
  dense?: boolean
  error?: boolean | string
  isDir?: boolean
  contentText?: string
  offerInheritance?: boolean
  otherPerms?: string[]
}>(), {
  label: '',
  hint: '',
  disable: false,
  dense: false,
  error: false,
  isDir: false,
  contentText: '',
  offerInheritance: true,
  otherPerms: () => [],
})

const emit = defineEmits<{
  (event: 'update:modelValue', value: WhoValue): void
  (event: 'change', value: WhoValue): void
}>()

const accountList = ref<string[]>(props.accounts ?? [])

onMounted(async () => {
  if (props.accounts)
    return
  try {
    const result = await apiCall<{ list?: Array<string | { username: string }> }>('get_usernames')
    accountList.value = (result.list ?? []).map(item =>
      typeof item === 'string' ? item : item.username)
  }
  catch {
    accountList.value = []
  }
})

function isWhoObject(value: WhoValue): value is WhoObject {
  return value !== null && typeof value === 'object' && !Array.isArray(value)
}

const objectMode = computed(() => isWhoObject(props.modelValue))
const thisValue = computed<WhoValue>(() =>
  isWhoObject(props.modelValue) ? props.modelValue.this : props.modelValue)
const childValue = computed<WhoValue>(() =>
  isWhoObject(props.modelValue) ? props.modelValue.children : undefined)

function toMode(value: WhoValue): string {
  if (value === null || value === undefined)
    return 'inherit'
  if (Array.isArray(value))
    return 'accounts'
  if (value === true)
    return 'anyone'
  if (value === false)
    return 'noOne'
  if (value === '*')
    return 'anyAccount'
  if (value === 'admin')
    return 'admin'
  if (isWhoObject(value))
    return toMode(value.this)
  return String(value)
}

function fromMode(mode: string): WhoValue {
  switch (mode) {
    case 'inherit': return null
    case 'noOne': return false
    case 'anyone': return true
    case 'anyAccount': return '*'
    case 'admin': return 'admin'
    case 'accounts': return []
    default: return mode
  }
}

function modeLabel(mode: string): string {
  switch (mode) {
    case 'inherit': return t('sameForChildren')
    case 'noOne': return t('noOne')
    case 'anyone': return t('anyone')
    case 'anyAccount': return t('anyAccount')
    case 'admin': return t('anyAdmin')
    case 'accounts': return t('selectAccounts')
    default: return mode
  }
}

const baseModes = computed(() => {
  const modes = ['noOne', 'anyAccount', 'admin', 'anyone', 'accounts']
  return props.offerInheritance ? ['inherit', ...modes] : modes
})

const modeOptions = computed(() => {
  const modes = [...new Set([...baseModes.value, ...props.otherPerms, toMode(thisValue.value)])]
  return modes.map(mode => ({ label: modeLabel(mode), value: mode }))
})

const currentMode = computed(() => toMode(thisValue.value))
const childMode = computed(() => toMode(childValue.value))
const childrenLabel = computed(() =>
  props.contentText ? `${props.contentText} - ${t('differentForChildren')}` : t('differentForChildren'))

const accountOptions = computed(() =>
  accountList.value.map(username => ({ label: username, value: username })))

const accountSelection = computed(() =>
  Array.isArray(thisValue.value) ? thisValue.value.map(String) : [])

const childAccountSelection = computed(() =>
  Array.isArray(childValue.value) ? childValue.value.map(String) : [])

function publish(value: WhoValue): void {
  emit('update:modelValue', value)
  emit('change', value)
}

function simplify(value: WhoObject): WhoValue {
  const same = JSON.stringify(value.this ?? null) === JSON.stringify(value.children ?? null)
  return same ? value.this : value
}

function updateThis(value: WhoValue): void {
  const current = isWhoObject(props.modelValue) ? props.modelValue : {}
  publish(objectMode.value ? simplify({ ...current, this: value }) : value)
}

function changeThis(raw: unknown): void {
  const mode = String(raw ?? '')
  const previous = Array.isArray(thisValue.value) ? thisValue.value : []
  updateThis(mode === 'accounts' && previous.length ? previous : fromMode(mode))
}

function changeAccounts(raw: unknown): void {
  const value = Array.isArray(raw) ? raw.map(String) : []
  updateThis(value)
}

function enableObjectMode(): void {
  publish({ this: thisValue.value, children: thisValue.value })
}

function disableObjectMode(): void {
  publish(thisValue.value)
}

function changeChild(raw: unknown): void {
  const mode = String(raw ?? '')
  const previous = Array.isArray(childValue.value) ? childValue.value : []
  const current = isWhoObject(props.modelValue) ? props.modelValue : {}
  publish(simplify({
    ...current,
    children: mode === 'accounts' && previous.length ? previous : fromMode(mode),
  }))
}

function changeChildAccounts(raw: unknown): void {
  const value = Array.isArray(raw) ? raw.map(String) : []
  const current = isWhoObject(props.modelValue) ? props.modelValue : {}
  publish(simplify({ ...current, children: value }))
}
</script>
