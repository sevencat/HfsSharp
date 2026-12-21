<template>
  <q-page padding>
    <div class="browser-page">
      <q-breadcrumbs class="q-mb-md">
        <q-breadcrumbs-el
          icon="home"
          :label="t('home')"
          :to="routeForParts([])"
        />
        <q-breadcrumbs-el
          v-for="crumb in crumbs"
          :key="crumb.path"
          :label="crumb.label"
          :to="crumb.path"
        />
      </q-breadcrumbs>

      <div class="row items-center q-gutter-sm q-mb-md">
        <q-btn
          dense
          flat
          icon="arrow_upward"
          :label="t('parentFolder')"
          :disable="isRoot"
          :to="parentPath"
        />
        <div class="text-caption">{{ browsePath }}</div>
        <q-chip
          v-if="folderProps && !folderProps.can_upload"
          dense
          color="grey"
          text-color="white"
          :label="t('readOnly')"
        />
        <q-space />
        <UserPanel />
      </div>

      <q-card
        flat
        bordered
        class="q-mb-md"
      >
        <q-card-section class="row items-center q-gutter-sm">
          <q-btn-toggle
            dense
            no-caps
            :model-value="viewMode"
            :options="viewOptions"
            @update:model-value="setViewMode"
          />
          <q-select
            dense
            emit-value
            map-options
            :label="t('sortBy')"
            :model-value="sortKey"
            :options="sortOptions"
            style="min-width: 140px"
            @update:model-value="setSortKey"
          />
          <q-btn
            dense
            flat
            :icon="sortDesc ? 'sort_descending' : 'sort_ascending'"
            :label="sortDesc ? t('sortDescending') : t('sortAscending')"
            @click="sortDesc = !sortDesc"
          />
          <q-checkbox
            dense
            :label="t('showHiddenFiles')"
            :model-value="showHidden"
            @update:model-value="setShowHidden"
          />
          <q-space />
          <q-select
            dense
            :label="t('pageSize')"
            :model-value="pageSize"
            :options="pageSizeOptions"
            style="min-width: 110px"
            @update:model-value="setPageSize"
          />
          <q-input
            dense
            clearable
            :label="t('search')"
            :model-value="search"
            style="min-width: 180px"
            @update:model-value="setSearch"
          />
        </q-card-section>
      </q-card>

      <q-banner
        v-if="error"
        rounded
        class="bg-negative text-white"
      >
        {{ error }}
      </q-banner>
      <div
        v-else-if="loading"
        class="q-pa-md"
      >
        <q-spinner color="primary" size="32px" />
        <div class="text-caption q-mt-sm">{{ t('loading') }}</div>
      </div>
      <template v-else>
        <div
          v-if="filteredEntries.length === 0"
          class="text-caption text-grey"
        >
          {{ t('noData') }}
        </div>

        <q-list
          v-else-if="viewMode === 'list'"
          bordered
        >
          <q-item
            v-for="entry in pageEntries"
            :key="entry.uri"
            :clickable="entry.isFolder"
            :to="entry.isFolder ? entry.routePath : undefined"
          >
            <q-item-section avatar>
              <q-icon :name="entry.isFolder ? 'folder' : 'insert_drive_file'" />
            </q-item-section>
            <q-item-section>{{ entry.name }}</q-item-section>
            <q-item-section side>
              <div class="row items-center q-gutter-xs">
                <span class="text-caption">{{ entry.isFolder ? '' : formatSize(entry.raw.s) }}</span>
                <q-btn
                  v-if="!entry.isFolder"
                  dense
                  flat
                  round
                  icon="download"
                  :aria-label="t('download')"
                  :href="entry.downloadUrl"
                  :target="entry.target || '_self'"
                  :rel="entry.target ? 'noopener noreferrer' : undefined"
                  @click.stop
                />
                <q-btn
                  v-if="!entry.isFolder"
                  dense
                  flat
                  round
                  icon="share"
                  :aria-label="t('copyLink')"
                  @click.stop="copyLink(entry)"
                />
              </div>
            </q-item-section>
          </q-item>
        </q-list>

        <div
          v-else
          class="row q-col-gutter-sm"
        >
          <div
            v-for="entry in pageEntries"
            :key="entry.uri"
            class="col-xs-6 col-sm-4 col-md-3 col-lg-2"
          >
            <q-item
              class="q-pa-md"
              :clickable="entry.isFolder"
              :to="entry.isFolder ? entry.routePath : undefined"
            >
              <q-item-section avatar>
                <q-icon
                  size="40px"
                  :name="entry.isFolder ? 'folder' : 'insert_drive_file'"
                />
              </q-item-section>
              <q-item-section>
                <div class="ellipsis">{{ entry.name }}</div>
                <div class="text-caption text-grey">
                  {{ entry.isFolder ? t('folder') : formatSize(entry.raw.s) }}
                </div>
              </q-item-section>
              <q-item-section
                v-if="!entry.isFolder"
                side
              >
                <div class="column q-gutter-xs">
                  <q-btn
                    dense
                    flat
                    round
                    icon="download"
                    :aria-label="t('download')"
                    :href="entry.downloadUrl"
                    :target="entry.target || '_self'"
                    :rel="entry.target ? 'noopener noreferrer' : undefined"
                    @click.stop
                  />
                  <q-btn
                    dense
                    flat
                    round
                    icon="share"
                    :aria-label="t('copyLink')"
                    @click.stop="copyLink(entry)"
                  />
                </div>
              </q-item-section>
            </q-item>
          </div>
        </div>

        <div class="row items-center justify-center q-gutter-sm q-mt-md">
          <q-pagination
            :model-value="page"
            :max="pageCount"
            :max-pages="7"
            boundary-numbers
            direction-links
            @update:model-value="setPage"
          />
          <span class="text-caption">{{ pageEntries.length }} / {{ filteredEntries.length }}</span>
        </div>
      </template>
    </div>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onUnmounted, ref, watch } from 'vue'
import { useRoute } from 'vue-router'
import { t } from '../../admin/i18n'
import { errorMessage, notifyError, notifySuccess } from '../../admin/ui'
import UserPanel from '../components/UserPanel.vue'
import { preferences } from '../preferences'
import { session } from '../session'
import {
  childUri,
  entryName,
  fetchFileList,
  fileUrl,
  isFolderEntry,
  routePathToUri,
  uriToRoutePath,
} from '../api'
import type { FileListEntry, FolderProps } from '../api'

interface BrowseEntry {
  uri: string
  name: string
  isFolder: boolean
  routePath: string
  downloadUrl: string
  target?: string
  raw: FileListEntry
}

type ViewMode = 'list' | 'grid'
type SortKey = 'name' | 'size' | 'modified' | 'type'

const route = useRoute()
const allEntries = ref<BrowseEntry[]>([])
const folderProps = ref<FolderProps | undefined>()
const loading = ref(false)
const error = ref('')
const viewMode = computed<ViewMode>({
  get: () => preferences.viewMode,
  set: value => { preferences.viewMode = value === 'grid' ? 'grid' : 'list' },
})
const sortKey = computed<SortKey>({
  get: () => preferences.sortKey,
  set: value => { preferences.sortKey = value },
})
const sortDesc = computed({
  get: () => preferences.sortDesc,
  set: value => { preferences.sortDesc = Boolean(value) },
})
const showHidden = computed({
  get: () => preferences.showHidden,
  set: value => { preferences.showHidden = Boolean(value) },
})
const pageSize = computed({
  get: () => preferences.pageSize,
  set: value => { preferences.pageSize = Number(value) > 0 ? Number(value) : 50 },
})
const search = ref('')
const page = ref(1)
let controller: AbortController | undefined

const viewOptions = computed(() => [
  { label: t('listView'), value: 'list' },
  { label: t('gridView'), value: 'grid' },
])

const sortOptions = computed(() => [
  { label: t('sortName'), value: 'name' },
  { label: t('sortSize'), value: 'size' },
  { label: t('sortModified'), value: 'modified' },
  { label: t('sortType'), value: 'type' },
])

const pageSizeOptions = [20, 50, 100, 200]

const browsePath = computed(() => {
  const raw = route.params.pathMatch
  const parts = Array.isArray(raw) ? raw : raw ? [raw] : []
  return `/${parts.map(String).join('/')}`
})

const browseParts = computed(() => browsePath.value.split('/').filter(Boolean))
const isRoot = computed(() => browseParts.value.length === 0)

function routeForParts(parts: string[]): string {
  return parts.length ? `/${parts.map(part => encodeURIComponent(part)).join('/')}/` : '/'
}

const crumbs = computed(() => browseParts.value.map((label, index) => {
  const path = routeForParts(browseParts.value.slice(0, index + 1))
  return { label, path }
}))

const parentPath = computed(() => routeForParts(browseParts.value.slice(0, -1)))

function toBrowseEntry(raw: FileListEntry, parentUri: string): BrowseEntry {
  const name = entryName(raw)
  const isFolder = isFolderEntry(raw)
  const uri = childUri(parentUri, name, isFolder)
  const downloadUrl = raw.url && raw.url.length > 0 ? raw.url : fileUrl(uri)
  return {
    uri,
    name,
    isFolder,
    routePath: uriToRoutePath(uri),
    downloadUrl,
    target: raw.target ?? undefined,
    raw,
  }
}

function formatSize(size: number | undefined): string {
  if (typeof size !== 'number')
    return ''
  if (size < 1024)
    return `${size} B`
  if (size < 1024 * 1024)
    return `${(size / 1024).toFixed(1)} KB`
  if (size < 1024 * 1024 * 1024)
    return `${(size / 1024 / 1024).toFixed(1)} MB`
  return `${(size / 1024 / 1024 / 1024).toFixed(1)} GB`
}

function copyWithSelection(text: string): void {
  const area = document.createElement('textarea')
  area.value = text
  area.setAttribute('readonly', '')
  area.style.position = 'fixed'
  area.style.top = '0'
  area.style.left = '-9999px'
  document.body.appendChild(area)
  try {
    area.select()
    area.setSelectionRange(0, text.length)
    if (!document.execCommand('copy'))
      throw new Error('Copy command was rejected')
  }
  finally {
    area.remove()
  }
}

async function copyLink(entry: BrowseEntry): Promise<void> {
  try {
    try {
      await navigator.clipboard.writeText(entry.downloadUrl)
    }
    catch {
      copyWithSelection(entry.downloadUrl)
    }
    notifySuccess(t('linkCopied'))
  }
  catch (error) {
    notifyError(error)
  }
}

function extensionOf(entry: BrowseEntry): string {
  if (entry.isFolder)
    return ''
  const index = entry.name.lastIndexOf('.')
  return index > 0 ? entry.name.slice(index).toLowerCase() : ''
}

function timeOf(entry: BrowseEntry): number {
  const value = Date.parse(entry.raw.m ?? '')
  return Number.isNaN(value) ? 0 : value
}

const needle = computed(() => search.value.trim().toLowerCase())

const filteredEntries = computed(() => allEntries.value.filter(entry => {
  if (!showHidden.value && entry.name.startsWith('.'))
    return false
  return !needle.value || entry.name.toLowerCase().includes(needle.value)
}))

const sortedEntries = computed(() => {
  const direction = sortDesc.value ? -1 : 1
  const nameCompare = (a: BrowseEntry, b: BrowseEntry) =>
    a.name.localeCompare(b.name, undefined, { numeric: true, sensitivity: 'base' })
  return filteredEntries.value.slice().sort((a, b) => {
    if (a.isFolder !== b.isFolder)
      return a.isFolder ? -1 : 1
    let result = 0
    if (sortKey.value === 'size')
      result = (a.raw.s ?? 0) - (b.raw.s ?? 0)
    else if (sortKey.value === 'modified')
      result = timeOf(a) - timeOf(b)
    else if (sortKey.value === 'type')
      result = extensionOf(a).localeCompare(extensionOf(b))
    else
      result = nameCompare(a, b)
    return result === 0 ? nameCompare(a, b) * direction : result * direction
  })
})

const pageCount = computed(() => Math.max(1, Math.ceil(sortedEntries.value.length / pageSize.value)))

const pageEntries = computed(() => sortedEntries.value.slice(
  (page.value - 1) * pageSize.value,
  page.value * pageSize.value,
))

function setViewMode(value: unknown): void {
  viewMode.value = value === 'grid' ? 'grid' : 'list'
}

function setSortKey(value: unknown): void {
  if (value === 'size' || value === 'modified' || value === 'type')
    sortKey.value = value
  else
    sortKey.value = 'name'
}

function setShowHidden(value: unknown): void {
  showHidden.value = Boolean(value)
}

function setSearch(value: unknown): void {
  search.value = value === null || value === undefined ? '' : String(value)
}

function setPageSize(value: unknown): void {
  const size = Number(value)
  pageSize.value = Number.isFinite(size) && size > 0 ? size : 50
}

function setPage(value: unknown): void {
  const next = Number(value)
  page.value = Number.isFinite(next) ? Math.min(Math.max(1, next), pageCount.value) : 1
}

watch([search, showHidden, sortKey, sortDesc, pageSize], () => {
  page.value = 1
})

async function load(): Promise<void> {
  controller?.abort()
  controller = new AbortController()
  const signal = controller.signal
  loading.value = true
  error.value = ''
  allEntries.value = []
  folderProps.value = undefined
  page.value = 1
  try {
    const data = await fetchFileList(browsePath.value, {}, signal)
    if (signal.aborted)
      return
    const parentUri = routePathToUri(browsePath.value)
    folderProps.value = data
    allEntries.value = data.list.map(raw => toBrowseEntry(raw, parentUri))
  }
  catch (cause) {
    if (signal.aborted)
      return
    error.value = `${t('loadFailed')}: ${errorMessage(cause)}`
  }
  finally {
    if (!signal.aborted)
      loading.value = false
  }
}

watch(browsePath, () => { void load() }, { immediate: true })
watch(() => session.revision, () => { void load() })
onUnmounted(() => controller?.abort())
</script>
