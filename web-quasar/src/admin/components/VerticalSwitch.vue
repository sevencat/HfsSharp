<template>
  <div class="vertical-field row items-center q-gutter-sm">
    <div
      class="vertical-switch column flex-center"
      :class="{
        'vertical-switch--checked': checked,
        'vertical-switch--disabled': isDisabled,
        'vertical-switch--error': hasError,
        'vertical-switch--small': size === 'small',
      }"
      role="switch"
      :aria-checked="checked"
      :aria-disabled="isDisabled"
      :tabindex="isDisabled ? -1 : 0"
      @click="toggle"
      @keydown.enter.prevent="toggle"
      @keydown.space.prevent="toggle"
    >
      <div class="vertical-switch-track">
        <div class="vertical-switch-thumb" />
      </div>
    </div>
    <div v-if="label || hint" class="column">
      <span class="text-caption">{{ label }}</span>
      <span v-if="hint" class="text-caption text-grey">{{ hint }}</span>
    </div>
  </div>
</template>

<script setup lang="ts">
import { computed } from 'vue'

const props = withDefaults(defineProps<{
  modelValue?: boolean
  label?: string
  hint?: string
  disable?: boolean
  disableUndefined?: boolean
  error?: boolean | string
  size?: 'small' | 'normal'
}>(), {
  label: '',
  hint: '',
  disable: false,
  disableUndefined: true,
  error: false,
  size: 'normal',
})

const emit = defineEmits<{
  (event: 'update:modelValue', value: boolean): void
  (event: 'change', value: boolean): void
}>()

const checked = computed(() => props.modelValue === true)
const hasError = computed(() => Boolean(props.error))
const isDisabled = computed(() =>
  props.disable || (props.disableUndefined && props.modelValue === undefined))

function toggle(): void {
  if (isDisabled.value)
    return
  const next = !checked.value
  emit('update:modelValue', next)
  emit('change', next)
}
</script>

<style scoped>
.vertical-switch {
  width: 28px;
  height: 52px;
  border-radius: 14px;
  background: #bdbdbd;
  cursor: pointer;
  transition: background 0.18s ease;
}

.vertical-switch--small {
  width: 20px;
  height: 38px;
  border-radius: 10px;
}

.vertical-switch--checked {
  background: #1976d2;
}

.vertical-switch--disabled {
  opacity: 0.45;
  cursor: not-allowed;
}

.vertical-switch--error {
  outline: 2px solid #c62828;
  outline-offset: 2px;
}

.vertical-switch-track {
  width: 100%;
  height: 100%;
  display: flex;
  align-items: flex-end;
  justify-content: center;
  padding: 3px;
}

.vertical-switch-thumb {
  width: 22px;
  height: 22px;
  border-radius: 50%;
  background: #fff;
  box-shadow: 0 1px 3px rgba(0, 0, 0, 0.35);
  transition: transform 0.18s ease;
}

.vertical-switch--small .vertical-switch-thumb {
  width: 16px;
  height: 16px;
}

.vertical-switch--checked .vertical-switch-thumb {
  transform: translateY(-24px);
}

.vertical-switch--small.vertical-switch--checked .vertical-switch-thumb {
  transform: translateY(-17px);
}
</style>
