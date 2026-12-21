<template>
  <div class="multi-filter q-gutter-sm">
    <div class="row items-center justify-between q-gutter-sm">
      <div class="text-subtitle2">
        {{ label || t('filters') }}
        <q-badge
          v-if="activeCount > 0"
          color="primary"
          :label="String(activeCount)"
          class="q-ml-xs"
        />
      </div>
      <div class="row items-center q-gutter-sm">
        <q-btn-toggle
          v-if="model.items.length > 1"
          dense
          spread
          no-caps
          :model-value="model.logicOperator"
          :options="logicOptions"
          @update:model-value="changeLogic"
        />
        <q-btn
          dense
          flat
          :label="t('addFilter')"
          :disable="fields.length === 0 || model.items.length >= max"
          @click="add"
        />
        <q-btn
          dense
          flat
          color="negative"
          :label="t('clearFilters')"
          :disable="model.items.length === 0"
          @click="clear"
        />
      </div>
    </div>

    <div
      v-for="item in model.items"
      :key="item.id"
      class="row items-start q-gutter-sm"
    >
      <q-select
        class="col-12 col-sm-3"
        dense
        filled
        emit-value
        map-options
        :label="t('field')"
        :options="fieldOptions"
        :model-value="item.field"
        @update:model-value="value => changeField(item.id, value)"
      />

      <q-select
        class="col-12 col-sm-3"
        dense
        filled
        emit-value
        map-options
        :label="t('operator')"
        :options="operatorOptions(item.field)"
        :model-value="item.operator"
        @update:model-value="value => changeOperator(item.id, value)"
      />

      <q-select
        v-if="inputType(item.field) === 'boolean'"
        class="col-12 col-sm-3"
        dense
        filled
        emit-value
        map-options
        :label="t('value')"
        :options="booleanOptions"
        :model-value="booleanValue(item)"
        @update:model-value="value => changeValue(item.id, value)"
      />
      <q-input
        v-else-if="!isUnary(item.operator)"
        class="col"
        dense
        filled
        :label="t('value')"
        :type="textInputType(item.field)"
        :model-value="displayValue(item)"
        @update:model-value="value => changeValue(item.id, value)"
      />
      <div
        v-else
        class="col self-center text-caption text-grey"
      >
        {{ t('noValueNeeded') }}
      </div>

      <q-btn
        dense
        flat
        color="negative"
        :label="t('remove')"
        @click="remove(item.id)"
      />
    </div>

    <div
      v-if="model.items.length === 0"
      class="text-caption text-grey"
    >
      {{ fields.length === 0 ? t('noFields') : t('noFilters') }}
    </div>
  </div>
</template>

<script lang="ts">
export type MultiFilterLogic = 'and' | 'or'
export type MultiFilterFieldType = 'string' | 'number' | 'date' | 'boolean'

export interface MultiFilterOperator {
  value: string
  label?: string
  labelKey?: string
  unary?: boolean
}

export interface MultiFilterField {
  field: string
  label?: string
  type?: MultiFilterFieldType
  operators?: string[]
}

export interface MultiFilterItem {
  id: string
  field: string
  operator: string
  value?: string | number | boolean | null
}

export interface MultiFilterModel {
  items: MultiFilterItem[]
  logicOperator: MultiFilterLogic
}

export type MultiFilterReason =
  | 'add'
  | 'remove'
  | 'update'
  | 'clear'
  | 'changeLogic'

const OPERATOR_DEFS: Record<string, MultiFilterOperator> = {
  contains: { value: 'contains', labelKey: 'contains' },
  notContains: { value: 'notContains', labelKey: 'notContains' },
  startsWith: { value: 'startsWith', labelKey: 'startsWith' },
  endsWith: { value: 'endsWith', labelKey: 'endsWith' },
  equals: { value: 'equals', labelKey: 'equals' },
  notEquals: { value: 'notEquals', labelKey: 'notEquals' },
  greaterThan: { value: 'greaterThan', labelKey: 'greaterThan' },
  greaterThanOrEqual: { value: 'greaterThanOrEqual', labelKey: 'greaterThanOrEqual' },
  lessThan: { value: 'lessThan', labelKey: 'lessThan' },
  lessThanOrEqual: { value: 'lessThanOrEqual', labelKey: 'lessThanOrEqual' },
  anyOf: { value: 'anyOf', labelKey: 'anyOf' },
  isEmpty: { value: 'isEmpty', labelKey: 'isEmpty', unary: true },
  isNotEmpty: { value: 'isNotEmpty', labelKey: 'isNotEmpty', unary: true },
}

const DEFAULT_OPERATOR_KEYS: Record<MultiFilterFieldType, string[]> = {
  string: ['contains', 'notContains', 'equals', 'notEquals', 'startsWith', 'endsWith', 'anyOf', 'isEmpty', 'isNotEmpty'],
  number: ['equals', 'notEquals', 'greaterThan', 'greaterThanOrEqual', 'lessThan', 'lessThanOrEqual', 'isEmpty', 'isNotEmpty'],
  date: ['equals', 'notEquals', 'greaterThan', 'greaterThanOrEqual', 'lessThan', 'lessThanOrEqual', 'isEmpty', 'isNotEmpty'],
  boolean: ['equals', 'notEquals', 'isEmpty', 'isNotEmpty'],
}

export function multiFilterOperators(field: MultiFilterField): MultiFilterOperator[] {
  const keys = field.operators ?? DEFAULT_OPERATOR_KEYS[field.type ?? 'string']
  return keys
    .map(key => OPERATOR_DEFS[key])
    .filter((operator): operator is MultiFilterOperator => Boolean(operator))
}

export function createMultiFilterModel(): MultiFilterModel {
  return { items: [], logicOperator: 'and' }
}

function newId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function')
    return crypto.randomUUID()
  return `mf-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 10)}`
}

export function createMultiFilterItem(field: MultiFilterField): MultiFilterItem {
  return {
    id: newId(),
    field: field.field,
    operator: multiFilterOperators(field)[0]?.value ?? 'contains',
    value: '',
  }
}

function isEmptyValue(value: unknown): boolean {
  return value === null || value === undefined || String(value).trim() === ''
}

function asText(value: unknown): string {
  return value === null || value === undefined ? '' : String(value)
}

function asBoolean(value: unknown): boolean {
  if (typeof value === 'boolean')
    return value
  const text = asText(value).trim().toLowerCase()
  return text === 'true' || text === '1' || text === 'yes'
}

function compareValues(actual: unknown, expected: unknown, type?: MultiFilterFieldType): number {
  if (type === 'date')
    return Date.parse(asText(actual)) - Date.parse(asText(expected))
  if (type === 'number')
    return Number(actual) - Number(expected)
  return asText(actual).localeCompare(asText(expected))
}

function matchValue(actual: unknown, expected: unknown, operator: string, type?: MultiFilterFieldType): boolean {
  switch (operator) {
    case 'isEmpty':
      return isEmptyValue(actual)
    case 'isNotEmpty':
      return !isEmptyValue(actual)
    case 'contains':
      return asText(actual).toLowerCase().includes(asText(expected).toLowerCase())
    case 'notContains':
      return !asText(actual).toLowerCase().includes(asText(expected).toLowerCase())
    case 'startsWith':
      return asText(actual).toLowerCase().startsWith(asText(expected).toLowerCase())
    case 'endsWith':
      return asText(actual).toLowerCase().endsWith(asText(expected).toLowerCase())
    case 'anyOf': {
      const choices = Array.isArray(expected)
        ? expected
        : asText(expected).split(',')
      const target = asText(actual).toLowerCase()
      return choices.some(choice => asText(choice).trim().toLowerCase() === target)
    }
    case 'equals':
      if (type === 'boolean')
        return asBoolean(actual) === asBoolean(expected)
      if (type === 'number')
        return Number(actual) === Number(expected)
      if (type === 'date')
        return Date.parse(asText(actual)) === Date.parse(asText(expected))
      return asText(actual).toLowerCase() === asText(expected).toLowerCase()
    case 'notEquals':
      return !matchValue(actual, expected, 'equals', type)
    case 'greaterThan':
      return compareValues(actual, expected, type) > 0
    case 'greaterThanOrEqual':
      return compareValues(actual, expected, type) >= 0
    case 'lessThan':
      return compareValues(actual, expected, type) < 0
    case 'lessThanOrEqual':
      return compareValues(actual, expected, type) <= 0
    default:
      return true
  }
}

export function countActiveMultiFilters(
  model: MultiFilterModel | undefined,
  fields: readonly MultiFilterField[],
): number {
  return (model?.items ?? []).filter(item => {
    const field = fields.find(candidate => candidate.field === item.field)
    if (!field)
      return false
    const operator = multiFilterOperators(field).find(candidate => candidate.value === item.operator)
    return operator?.unary === true || !isEmptyValue(item.value)
  }).length
}

export function applyMultiFilter<T extends Record<string, unknown>>(
  rows: readonly T[],
  model: MultiFilterModel | undefined,
  fields: readonly MultiFilterField[],
): T[] {
  const active = (model?.items ?? []).flatMap(item => {
    const field = fields.find(candidate => candidate.field === item.field)
    if (!field)
      return []
    const operator = multiFilterOperators(field).find(candidate => candidate.value === item.operator)
    if (!operator || (!operator.unary && isEmptyValue(item.value)))
      return []
    return [{ item, field, operator }]
  })
  if (active.length === 0)
    return [...rows]

  return rows.filter(row => {
    const results = active.map(({ item, field, operator }) =>
      matchValue(row[field.field], item.value, operator.value, field.type))
    return model?.logicOperator === 'or' ? results.some(Boolean) : results.every(Boolean)
  })
}
</script>

<script setup lang="ts">
import { computed } from 'vue'
import { t } from '../i18n'

const props = withDefaults(defineProps<{
  modelValue: MultiFilterModel
  fields: MultiFilterField[]
  label?: string
  max?: number
}>(), {
  label: '',
  max: 10,
})

const emit = defineEmits<{
  (event: 'update:modelValue', value: MultiFilterModel): void
  (event: 'change', value: MultiFilterModel, reason: MultiFilterReason): void
}>()

const model = computed<MultiFilterModel>(() =>
  props.modelValue ?? { items: [], logicOperator: 'and' })

const fieldOptions = computed(() => props.fields.map(field => ({
  label: field.label ?? field.field,
  value: field.field,
})))

const logicOptions = computed(() => [
  { label: t('logicAnd'), value: 'and' },
  { label: t('logicOr'), value: 'or' },
])

const booleanOptions = computed(() => [
  { label: t('trueValue'), value: true },
  { label: t('falseValue'), value: false },
])

const activeCount = computed(() => countActiveMultiFilters(model.value, props.fields))

function fieldBy(name: string): MultiFilterField | undefined {
  return props.fields.find(field => field.field === name)
}

function operatorOptions(fieldName: string): Array<{ label: string, value: string }> {
  const field = fieldBy(fieldName)
  if (!field)
    return []
  return multiFilterOperators(field).map(operator => ({
    label: operator.label ?? t(operator.labelKey ?? operator.value),
    value: operator.value,
  }))
}

function inputType(fieldName: string): 'text' | 'number' | 'date' | 'boolean' {
  const type = fieldBy(fieldName)?.type ?? 'string'
  if (type === 'number' || type === 'date' || type === 'boolean')
    return type
  return 'text'
}

function textInputType(fieldName: string): 'text' | 'number' | 'date' {
  const type = inputType(fieldName)
  return type === 'boolean' ? 'text' : type
}

function isUnary(operator: string): boolean {
  return operator === 'isEmpty' || operator === 'isNotEmpty'
}

function displayValue(item: MultiFilterItem): string | number | null {
  if (item.value === null || item.value === undefined)
    return null
  if (inputType(item.field) === 'number')
    return Number(item.value)
  return String(item.value)
}

function booleanValue(item: MultiFilterItem): boolean | null {
  if (item.value === true || item.value === false)
    return item.value
  return null
}

function publish(next: MultiFilterModel, reason: MultiFilterReason): void {
  emit('update:modelValue', next)
  emit('change', next, reason)
}

function add(): void {
  if (props.fields.length === 0 || model.value.items.length >= props.max)
    return
  publish({
    ...model.value,
    items: [...model.value.items, createMultiFilterItem(props.fields[0])],
  }, 'add')
}

function remove(id: string): void {
  publish({
    ...model.value,
    items: model.value.items.filter(item => item.id !== id),
  }, 'remove')
}

function clear(): void {
  publish(createMultiFilterModel(), 'clear')
}

function changeLogic(value: unknown): void {
  const logicOperator = value === 'or' ? 'or' : 'and'
  if (logicOperator === model.value.logicOperator)
    return
  publish({ ...model.value, logicOperator }, 'changeLogic')
}

function changeField(id: string, value: unknown): void {
  const fieldName = String(value ?? '')
  const field = fieldBy(fieldName)
  if (!field)
    return
  const operator = multiFilterOperators(field)[0]?.value ?? 'contains'
  publish({
    ...model.value,
    items: model.value.items.map(item =>
      item.id === id ? { ...item, field: fieldName, operator, value: '' } : item),
  }, 'update')
}

function changeOperator(id: string, value: unknown): void {
  const operator = String(value ?? '')
  publish({
    ...model.value,
    items: model.value.items.map(item =>
      item.id === id
        ? { ...item, operator, value: isUnary(operator) ? undefined : item.value }
        : item),
  }, 'update')
}

function changeValue(id: string, value: unknown): void {
  const item = model.value.items.find(candidate => candidate.id === id)
  if (!item)
    return
  const type = inputType(item.field)
  let next: MultiFilterItem['value']
  if (type === 'boolean')
    next = value === null || value === undefined ? undefined : Boolean(value)
  else if (type === 'number')
    next = value === '' || value === null || value === undefined ? undefined : Number(value)
  else
    next = value === null || value === undefined ? '' : String(value)

  publish({
    ...model.value,
    items: model.value.items.map(candidate =>
      candidate.id === id ? { ...candidate, value: next } : candidate),
  }, 'update')
}
</script>
