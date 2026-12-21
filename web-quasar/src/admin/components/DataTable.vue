<template>
  <q-table
    v-model:pagination="pagination"
    v-model:selected="selected"
    :rows="visibleRows"
    :columns="qColumns"
    :row-key="rowKeyResolver"
    :dense="dense"
    :loading="loading"
    :filter="filter"
    :selection="removable ? 'multiple' : 'none'"
    :rows-per-page-options="[5, 10, 25, 50, 0]"
    :no-data-label="t('noData')"
    :rows-per-page-label="t('rowsPerPage')"
    @row-click="onRowClick"
  >
    <template v-slot:top>
      <MultiFilter
        v-if="filterFields.length > 0"
        class="full-width q-mb-sm"
        :model-value="activeFilterModel"
        :fields="filterFields"
        @update:model-value="onFilterModelChange"
      />
      <div class="full-width row items-center justify-between q-gutter-sm">
        <div class="text-subtitle2">{{ title }}</div>
        <div class="row items-center q-gutter-sm">
          <q-input
            v-if="searchable"
            v-model="filter"
            dense
            clearable
            :placeholder="t('search')"
            style="min-width: 180px"
          />
          <q-btn
            v-if="addable"
            dense
            flat
            :label="t('add')"
            @click="emit('add')"
          />
          <q-btn
            v-if="removable"
            dense
            flat
            color="negative"
            :label="t('remove')"
            :disable="selected.length === 0"
            @click="removeSelected"
          />
        </div>
      </div>
    </template>

    <template
      v-for="column in columns"
      :key="column.name"
      #[`body-cell-${column.name}`]="cell"
    >
      <slot
        :name="`body-cell-${column.name}`"
        v-bind="cell"
      >
        {{ cell.value }}
      </slot>
    </template>
  </q-table>
</template>

<script lang="ts">
export interface DataTableRow {
  [key: string]: unknown
}

export interface DataTableColumn {
  name: string
  label: string
  field?: string
  align?: 'left' | 'center' | 'right'
  sortable?: boolean
  format?: (value: unknown, row: DataTableRow) => string
}
</script>

<script setup lang="ts">
import { computed, ref, watch } from 'vue'
import { t } from '../i18n'
import MultiFilter, { applyMultiFilter, createMultiFilterModel } from './MultiFilter.vue'
import type { MultiFilterField, MultiFilterModel } from './MultiFilter.vue'

const props = withDefaults(defineProps<{
  rows: DataTableRow[]
  columns: DataTableColumn[]
  title?: string
  rowKey?: string | ((row: DataTableRow) => string | number)
  dense?: boolean
  loading?: boolean
  addable?: boolean
  removable?: boolean
  searchable?: boolean
  rowsPerPage?: number
  filterFields?: MultiFilterField[]
  filterModel?: MultiFilterModel
}>(), {
  title: '',
  rowKey: 'id',
  dense: false,
  loading: false,
  addable: false,
  removable: false,
  searchable: true,
  rowsPerPage: 10,
  filterFields: () => [],
  filterModel: undefined,
})

const emit = defineEmits<{
  (event: 'add'): void
  (event: 'remove', rows: DataTableRow[]): void
  (event: 'update:rows', rows: DataTableRow[]): void
  (event: 'row-click', row: DataTableRow): void
  (event: 'update:filterModel', value: MultiFilterModel): void
}>()

const filter = ref('')
const selected = ref<DataTableRow[]>([])
const localRows = ref<DataTableRow[]>([...props.rows])
const pagination = ref({ page: 1, rowsPerPage: props.rowsPerPage })
const activeFilterModel = ref<MultiFilterModel>(props.filterModel ?? createMultiFilterModel())

watch(() => props.rows, rows => {
  localRows.value = [...rows]
}, { deep: true })

watch(() => props.filterModel, value => {
  if (value)
    activeFilterModel.value = value
})

const visibleRows = computed<DataTableRow[]>(() =>
  props.filterFields.length > 0
    ? applyMultiFilter(localRows.value, activeFilterModel.value, props.filterFields)
    : localRows.value)

function onFilterModelChange(value: MultiFilterModel): void {
  activeFilterModel.value = value
  emit('update:filterModel', value)
}

const qColumns = computed(() => props.columns.map(column => ({
  name: column.name,
  label: column.label,
  field: column.field ?? column.name,
  align: column.align ?? 'left',
  sortable: column.sortable ?? true,
  format: column.format
    ? (value: unknown, row: DataTableRow) => column.format!(value, row)
    : undefined,
})))

function rowKeyResolver(row: DataTableRow): string | number {
  if (typeof props.rowKey === 'function')
    return props.rowKey(row)
  const value = props.rowKey ? row[props.rowKey] : undefined
  if (value === undefined || value === null)
    return localRows.value.indexOf(row)
  return typeof value === 'number' || typeof value === 'string' ? value : String(value)
}

function onRowClick(_event: unknown, row: DataTableRow): void {
  emit('row-click', row)
}

function removeSelected(): void {
  if (selected.value.length === 0)
    return
  const removed = [...selected.value]
  const keys = new Set(removed.map(row => rowKeyResolver(row)))
  localRows.value = localRows.value.filter(row => !keys.has(rowKeyResolver(row)))
  selected.value = []
  emit('remove', removed)
  emit('update:rows', localRows.value)
}
</script>
