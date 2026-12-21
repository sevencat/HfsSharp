<template>
  <q-page padding>
    <div class="row items-center justify-between q-mb-md">
      <div class="text-h5">VFS 管理</div>
      <div class="row q-gutter-sm">
        <q-btn dense color="primary" icon="add" label="新增" @click="openAdd" />
        <q-btn dense outline icon="refresh" label="刷新" @click="load" />
        <q-btn dense outline label="路径解析" @click="openResolve" />
      </div>
    </div>

    <DataTable
      :rows="rows"
      :columns="columns"
      title="虚拟文件树"
      row-key="uri"
      :loading="loading"
      @row-click="onRowClick"
    >
      <template #body-cell-actions="cell">
        <q-td :props="cell">
          <q-btn dense flat size="sm" label="编辑" @click.stop="openEdit(cell.row as VfsRow)" />
          <q-btn dense flat size="sm" label="移动" :disable="cell.row.uri === '/'" @click.stop="openMove(cell.row as VfsRow)" />
          <q-btn dense flat size="sm" label="LS" @click.stop="openLs(cell.row as VfsRow)" />
          <q-btn dense flat size="sm" color="negative" label="删除" :disable="cell.row.uri === '/'" @click.stop="remove(cell.row as VfsRow)" />
        </q-td>
      </template>
    </DataTable>

    <q-dialog v-model="addDialog">
      <q-card style="min-width: 420px">
        <q-card-section class="text-h6">新增 VFS 节点</q-card-section>
        <q-card-section class="q-gutter-md">
          <q-select v-model="addForm.parent" :options="folderUris" label="父节点" dense emit-value map-options />
          <q-input v-model="addForm.name" label="名称" dense hint="与源路径至少填写一项" />
          <q-input v-model="addForm.source" label="源路径" dense />
          <q-checkbox v-model="addForm.skip" label="跳过源路径检查（UNC/脱机盘）" dense />
        </q-card-section>
        <q-card-actions align="right">
          <q-btn flat label="取消" v-close-popup />
          <q-btn flat color="primary" label="添加" :disable="!addForm.name && !addForm.source" @click="add" />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog v-model="editDialog">
      <q-card style="min-width: 420px">
        <q-card-section class="text-h6">编辑 {{ editForm.name || editForm.uri }}</q-card-section>
        <q-card-section class="q-gutter-md">
          <q-input v-model="editForm.name" label="名称" dense />
          <q-input v-model="editForm.source" label="源路径" dense />
          <q-input v-model="editForm.comment" label="注释" dense />
          <q-input v-model="editForm.order" label="排序值" type="number" dense />
        </q-card-section>
        <q-card-actions align="right">
          <q-btn flat label="取消" v-close-popup />
          <q-btn flat color="primary" label="保存" @click="saveEdit" />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog v-model="moveDialog">
      <q-card style="min-width: 420px">
        <q-card-section class="text-h6">移动节点</q-card-section>
        <q-card-section class="q-gutter-md">
          <q-input :model-value="moveForm.from" label="源节点" dense readonly />
          <q-select v-model="moveForm.parent" :options="folderUris" label="目标父节点" dense emit-value map-options />
        </q-card-section>
        <q-card-actions align="right">
          <q-btn flat label="取消" v-close-popup />
          <q-btn flat color="primary" label="移动" @click="move" />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog v-model="resolveDialog">
      <q-card style="min-width: 480px">
        <q-card-section class="text-h6">路径解析</q-card-section>
        <q-card-section class="q-gutter-md">
          <q-input v-model="resolveForm.path" label="本地路径" dense placeholder="C:\\share\\folder" />
          <q-checkbox v-model="resolveForm.closest" label="回退到最近存在的目录" dense />
          <q-banner v-if="resolveResult" rounded class="bg-blue-1 text-dark">{{ resolveResult }}</q-banner>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn flat label="关闭" v-close-popup />
          <q-btn flat color="primary" label="解析" @click="resolvePath" />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog v-model="lsDialog">
      <q-card style="min-width: 480px">
        <q-card-section class="text-h6">目录浏览（get_ls）</q-card-section>
        <q-card-section class="q-gutter-md">
          <q-input v-model="lsForm.path" label="本地目录" dense placeholder="C:\\share" />
          <q-btn dense color="primary" label="列出" @click="listPath" />
          <q-list v-if="lsEntries.length" dense separator>
            <q-item v-for="entry in lsEntries" :key="entry">
              <q-item-section>{{ entry }}</q-item-section>
            </q-item>
          </q-list>
          <div v-else class="text-caption text-grey">无条目</div>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn flat label="关闭" v-close-popup />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </q-page>
</template>

<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue'
import { apiCall } from '../../shared/api'
import { confirmDialog, notifyError, notifySuccess } from '../ui'
import DataTable from '../components/DataTable.vue'
import type { DataTableColumn, DataTableRow } from '../components/DataTable.vue'

interface VfsNode {
  name?: string
  source?: string
  url?: string
  type?: string
  size?: number
  comment?: string
  order?: number
  children?: VfsNode[]
  [key: string]: unknown
}

interface VfsRow extends DataTableRow {
  uri: string
  name: string
  type: string
  source: string
  size: number
  comment: string
  children: number
}

const columns: DataTableColumn[] = [
  { name: 'name', label: '名称', field: 'name', sortable: true },
  { name: 'type', label: '类型', field: 'type' },
  { name: 'uri', label: 'VFS 路径', field: 'uri' },
  { name: 'source', label: '源路径', field: 'source' },
  { name: 'size', label: '大小', field: 'size', align: 'right', format: value => typeof value === 'number' && value >= 0 ? String(value) : '—' },
  { name: 'children', label: '子项', field: 'children', align: 'right' },
  { name: 'actions', label: '操作', field: 'actions', sortable: false },
]

const rows = ref<VfsRow[]>([])
const loading = ref(false)
const selectedUri = ref('/')

const addDialog = ref(false)
const addForm = reactive({ parent: '/', name: '', source: '', skip: false })
const editDialog = ref(false)
const editForm = reactive({ uri: '', name: '', source: '', comment: '', order: '' })
const moveDialog = ref(false)
const moveForm = reactive({ from: '', parent: '/' })
const resolveDialog = ref(false)
const resolveForm = reactive({ path: '', closest: true })
const resolveResult = ref('')
const lsDialog = ref(false)
const lsForm = reactive({ path: '' })
const lsEntries = ref<string[]>([])

const folderUris = computed(() => rows.value
  .filter(row => row.uri === '/' || row.type === 'folder')
  .map(row => row.uri))

function joinUri(parent: string, name: string): string {
  const encoded = encodeURIComponent(name)
  return parent === '/' ? '/' + encoded : parent + '/' + encoded
}

function flatten(node: VfsNode, uri: string, output: VfsRow[]): VfsRow[] {
  output.push({
    uri,
    name: node.name || '(root)',
    type: node.type || (node.children?.length ? 'folder' : 'file'),
    source: typeof node.source === 'string' ? node.source : '',
    size: typeof node.size === 'number' ? node.size : -1,
    comment: typeof node.comment === 'string' ? node.comment : '',
    children: node.children?.length ?? 0,
  })
  for (const child of node.children ?? [])
    flatten(child, joinUri(uri, child.name ?? ''), output)
  return output
}

async function load(): Promise<void> {
  loading.value = true
  try {
    const data = await apiCall<{ root: VfsNode }>('get_vfs')
    rows.value = flatten(data.root, '/', [])
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    loading.value = false
  }
}

onMounted(load)

function onRowClick(row: DataTableRow): void {
  selectedUri.value = (row as VfsRow).uri
}

function openAdd(): void {
  addForm.parent = folderUris.value.includes(selectedUri.value) ? selectedUri.value : '/'
  addForm.name = ''
  addForm.source = ''
  addForm.skip = false
  addDialog.value = true
}

async function add(): Promise<void> {
  try {
    await apiCall('add_vfs', {
      parent: addForm.parent,
      name: addForm.name || undefined,
      source: addForm.source || undefined,
      skip_source_check: addForm.skip,
    })
    addDialog.value = false
    notifySuccess('VFS 节点已添加')
    await load()
  }
  catch (error) { notifyError(error) }
}

function openEdit(row: VfsRow): void {
  editForm.uri = row.uri
  editForm.name = row.name === '(root)' ? '' : row.name
  editForm.source = row.source
  editForm.comment = row.comment
  editForm.order = ''
  editDialog.value = true
}

async function saveEdit(): Promise<void> {
  const props: Record<string, unknown> = {
    name: editForm.name,
    comment: editForm.comment,
  }
  if (editForm.source)
    props.source = editForm.source
  if (editForm.order !== '')
    props.order = Number(editForm.order)
  try {
    await apiCall('set_vfs', { uri: editForm.uri, props })
    editDialog.value = false
    notifySuccess('VFS 节点已保存')
    await load()
  }
  catch (error) { notifyError(error) }
}

function openMove(row: VfsRow): void {
  moveForm.from = row.uri
  moveForm.parent = '/'
  moveDialog.value = true
}

async function move(): Promise<void> {
  try {
    await apiCall('move_vfs', { from: moveForm.from, parent: moveForm.parent })
    moveDialog.value = false
    notifySuccess('VFS 节点已移动')
    await load()
  }
  catch (error) { notifyError(error) }
}

async function remove(row: VfsRow): Promise<void> {
  if (!await confirmDialog(`删除 VFS 节点 ${row.name}？不会删除磁盘文件。`, { title: '删除 VFS 节点' }))
    return
  try {
    await apiCall('del_vfs', { uris: [row.uri] })
    notifySuccess('VFS 节点已删除')
    await load()
  }
  catch (error) { notifyError(error) }
}

function openResolve(): void {
  resolveResult.value = ''
  resolveDialog.value = true
}

async function resolvePath(): Promise<void> {
  try {
    const result = await apiCall<{ path: string, isFolder: boolean }>('resolve_path', {
      path: resolveForm.path,
      closestFolder: resolveForm.closest,
    })
    resolveResult.value = `${result.path}（${result.isFolder ? '目录' : '文件'}）`
  }
  catch (error) { notifyError(error) }
}

function openLs(row?: VfsRow): void {
  lsForm.path = row?.source ?? ''
  lsEntries.value = []
  lsDialog.value = true
}

function parseLs(text: string): string[] {
  const entries: string[] = []
  for (const rawLine of text.split(/\r?\n/)) {
    const line = rawLine.startsWith('data:') ? rawLine.slice(5).trim() : rawLine.trim()
    if (!line)
      continue
    try {
      const parsed = JSON.parse(line) as unknown
      const candidates = Array.isArray(parsed) ? parsed : [parsed]
      for (const candidate of candidates) {
        if (candidate && typeof candidate === 'object') {
          const name = (candidate as { n?: unknown }).n
          if (typeof name === 'string')
            entries.push(name)
        }
      }
    }
    catch { /* ignore non-JSON SSE lines */ }
  }
  return entries
}

async function listPath(): Promise<void> {
  try {
    const text = await apiCall<string>('get_ls', { path: lsForm.path, files: false })
    lsEntries.value = parseLs(typeof text === 'string' ? text : String(text ?? ''))
  }
  catch (error) { notifyError(error) }
}

defineExpose({ openResolve })
</script>
