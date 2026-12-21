<template>
  <div class="array-field q-gutter-sm">
    <div class="row items-center justify-between">
      <div class="text-subtitle2">{{ label }}</div>
      <q-btn
        dense
        flat
        :label="addLabel || t('add')"
        :disable="values.length >= max"
        @click="add"
      />
    </div>

    <div
      v-for="(item, index) in values"
      :key="index"
      class="row items-start q-gutter-sm"
    >
      <div class="col">
        <slot
          name="item"
          :value="item"
          :index="index"
          :update="value => updateAt(index, value)"
          :remove="() => remove(index)"
        >
          <q-input
            v-if="!isObject(item)"
            :model-value="String(item ?? '')"
            dense
            @update:model-value="value => updateAt(index, value)"
          />
          <div v-else>
            <q-input
              type="textarea"
              :model-value="jsonText(item)"
              dense
              @update:model-value="value => updateJson(index, value)"
            />
            <div v-if="errors[index]" class="text-negative text-caption">
              {{ errors[index] }}
            </div>
          </div>
        </slot>
      </div>

      <q-btn
        v-if="reorder"
        dense
        flat
        label="↑"
        :disable="index === 0"
        @click="move(index, -1)"
      />
      <q-btn
        v-if="reorder"
        dense
        flat
        label="↓"
        :disable="index === values.length - 1"
        @click="move(index, 1)"
      />
      <q-btn
        dense
        flat
        color="negative"
        :label="t('remove')"
        :disable="values.length <= min"
        @click="remove(index)"
      />
    </div>

    <div v-if="values.length === 0" class="text-caption text-grey">
      {{ t('noData') }}
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue'
import { t } from '../i18n'

const props = withDefaults(defineProps<{
  modelValue: unknown[]
  label?: string
  addLabel?: string
  createValue?: () => unknown
  min?: number
  max?: number
  reorder?: boolean
}>(), {
  label: '',
  addLabel: '',
  min: 0,
  max: Number.POSITIVE_INFINITY,
  reorder: false,
})

const emit = defineEmits<{
  (event: 'update:modelValue', value: unknown[]): void
  (event: 'add', value: unknown): void
  (event: 'remove', payload: { index: number, value: unknown }): void
}>()

const errors = ref<Record<number, string>>({})
const values = computed(() => props.modelValue ?? [])

function isObject(value: unknown): boolean {
  return typeof value === 'object' && value !== null
}

function jsonText(value: unknown): string {
  return JSON.stringify(value, null, 2) ?? 'null'
}

function emitUpdate(next: unknown[]): void {
  emit('update:modelValue', next.slice())
}

function updateAt(index: number, value: unknown): void {
  const next = values.value.slice()
  next[index] = value
  emitUpdate(next)
}

function updateJson(index: number, raw: unknown): void {
  const text = typeof raw === 'string' ? raw : String(raw ?? '')
  try {
    const parsed = JSON.parse(text) as unknown
    delete errors.value[index]
    updateAt(index, parsed)
  }
  catch {
    errors.value[index] = t('invalidJson')
  }
}

function add(): void {
  if (values.value.length >= props.max)
    return
  const value = props.createValue ? props.createValue() : ''
  emit('add', value)
  emitUpdate([...values.value, value])
}

function remove(index: number): void {
  if (values.value.length <= props.min)
    return
  const value = values.value[index]
  emit('remove', { index, value })
  emitUpdate(values.value.filter((_, i) => i !== index))
}

function move(index: number, offset: number): void {
  const target = index + offset
  if (target < 0 || target >= values.value.length)
    return
  const next = values.value.slice()
  const [item] = next.splice(index, 1)
  next.splice(target, 0, item)
  emitUpdate(next)
}
</script>
