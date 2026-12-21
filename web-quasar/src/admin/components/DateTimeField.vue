<template>
  <q-input
    :model-value="inputValue"
    :label="label"
    :hint="hint"
    :disable="disable"
    :dense="dense"
    :clearable="clearable"
    :error="hasError"
    :error-message="errorMessage"
    type="datetime-local"
    @update:model-value="onInput"
    @clear="onClear"
  />
</template>

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { t } from '../i18n'

const props = withDefaults(defineProps<{
  modelValue: Date | string | number | null
  label?: string
  hint?: string
  disable?: boolean
  dense?: boolean
  clearable?: boolean
  error?: boolean | string
}>(), {
  label: '',
  hint: '',
  disable: false,
  dense: false,
  clearable: true,
  error: false,
})

const emit = defineEmits<{
  (event: 'update:modelValue', value: Date | null): void
  (event: 'change', value: Date | null): void
}>()

const localError = ref('')

watch(() => props.modelValue, () => {
  localError.value = ''
})

function toDate(value: Date | string | number | null): Date | null {
  if (value === null || value === undefined || value === '')
    return null
  const date = value instanceof Date ? value : new Date(value)
  return Number.isNaN(date.getTime()) ? null : date
}

function toInputValue(value: Date | string | number | null): string {
  const date = toDate(value)
  if (!date)
    return ''
  const offset = date.getTimezoneOffset() * 60_000
  return new Date(date.getTime() - offset).toISOString().slice(0, 16)
}

const inputValue = computed(() => toInputValue(props.modelValue))
const hasError = computed(() => Boolean(props.error) || Boolean(localError.value))
const errorMessage = computed(() =>
  typeof props.error === 'string' && props.error
    ? props.error
    : localError.value)

function publish(value: Date | null): void {
  emit('update:modelValue', value)
  emit('change', value)
}

function onInput(raw: unknown): void {
  const text = typeof raw === 'string' ? raw : String(raw ?? '')
  if (!text) {
    localError.value = ''
    publish(null)
    return
  }
  const date = new Date(text)
  if (Number.isNaN(date.getTime())) {
    localError.value = t('invalidDate')
    publish(null)
    return
  }
  localError.value = ''
  publish(date)
}

function onClear(): void {
  localError.value = ''
  publish(null)
}
</script>
