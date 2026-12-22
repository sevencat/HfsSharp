<template>
  <q-page padding>
    <div class="row items-center justify-between q-mb-md">
      <div>
        <div class="text-h5">{{ t('plugins') }}</div>
        <div class="text-caption text-grey">{{ t('pluginStatus') }}</div>
      </div>
      <q-btn dense outline icon="refresh" :label="t('refresh')" :loading="loading" @click="load" />
    </div>

    <q-banner v-if="loadError" dense class="bg-negative text-white q-mb-md">
      {{ loadError }}
    </q-banner>

    <q-banner dense class="bg-grey-2 text-dark q-mb-md">
      {{ t('onlinePluginsUnsupported') }}
    </q-banner>

    <div class="row q-col-gutter-md">
      <div
        v-for="plugin in plugins"
        :key="plugin.id"
        class="col-12 col-lg-6"
      >
        <q-card flat bordered>
          <q-card-section>
            <div class="row items-start justify-between q-gutter-sm">
              <div>
                <div class="text-h6">
                  {{ plugin.name }}
                  <span class="text-caption text-grey">v{{ plugin.version }}</span>
                </div>
                <div class="text-caption text-grey">{{ plugin.id }}</div>
                <div v-if="plugin.description" class="text-body2 q-mt-sm">{{ plugin.description }}</div>
              </div>
              <div class="column items-end q-gutter-xs">
                <q-chip
                  dense
                  :color="plugin.enabled ? 'positive' : 'grey'"
                  text-color="white"
                >
                  {{ t('pluginState') }}: {{ plugin.state }}
                </q-chip>
                <q-toggle
                  v-model="drafts[plugin.id].enabled"
                  :label="drafts[plugin.id].enabled ? t('pluginEnabled') : t('pluginDisabled')"
                />
              </div>
            </div>
          </q-card-section>

          <q-separator />

          <q-card-section>
            <div class="text-subtitle2 q-mb-sm">{{ t('pluginSettings') }}</div>
            <div v-if="!fieldKeys(plugin).length" class="text-caption text-grey">
              {{ t('pluginNoConfig') }}
            </div>
            <div
              v-for="key in fieldKeys(plugin)"
              :key="key"
              class="q-mb-md"
            >
              <div class="text-caption text-grey">{{ labelOf(plugin, key) }}</div>
              <q-select
                v-if="fieldOf(plugin, key).type === 'select'"
                v-model="drafts[plugin.id].config[key]"
                :options="fieldOf(plugin, key).options ?? []"
                option-value="value"
                option-label="label"
                emit-value
                map-options
                dense
                outlined
              />
              <q-toggle
                v-else-if="fieldOf(plugin, key).type === 'boolean'"
                v-model="drafts[plugin.id].config[key]"
              />
              <q-input
                v-else-if="fieldOf(plugin, key).type === 'number'"
                :model-value="numberValue(drafts[plugin.id], key)"
                type="number"
                dense
                outlined
                :min="fieldOf(plugin, key).min"
                :max="fieldOf(plugin, key).max"
                :suffix="fieldOf(plugin, key).unit"
                @update:model-value="value => setNumber(drafts[plugin.id], key, value)"
              />
              <q-input
                v-else
                :model-value="textValue(drafts[plugin.id], key)"
                dense
                outlined
                :suffix="fieldOf(plugin, key).unit"
                @update:model-value="value => setText(drafts[plugin.id], key, value)"
              />
              <div
                v-if="fieldOf(plugin, key).helperText"
                class="text-caption text-grey q-mt-xs"
              >
                {{ fieldOf(plugin, key).helperText }}
              </div>
            </div>
          </q-card-section>

          <q-card-actions align="right">
            <q-btn
              flat
              color="primary"
              :label="t('save')"
              :loading="saving[plugin.id]"
              @click="save(plugin)"
            />
          </q-card-actions>
        </q-card>
      </div>
    </div>
  </q-page>
</template>

<script setup lang="ts">
import { onMounted, reactive, ref } from 'vue'
import { apiCall, getBootstrap } from '../../shared/api'
import type {
  PluginConfigFieldSchema,
  PluginDescriptorSchema,
  PluginSchemasResponse,
} from '../../shared/types'
import { t } from '../i18n'
import { errorMessage, notifyError, notifySuccess } from '../ui'

interface PluginDraft {
  enabled: boolean
  config: Record<string, unknown>
}

const plugins = ref<PluginDescriptorSchema[]>([])
const drafts = reactive<Record<string, PluginDraft>>({})
const saving = reactive<Record<string, boolean>>({})
const loading = ref(false)
const loadError = ref('')

function fieldKeys(plugin: PluginDescriptorSchema): string[] {
  return Object.keys(plugin.config ?? {})
}

function fieldOf(plugin: PluginDescriptorSchema, key: string): PluginConfigFieldSchema {
  return plugin.config?.[key] ?? {}
}

function labelOf(plugin: PluginDescriptorSchema, key: string): string {
  return fieldOf(plugin, key).label || key
}

function defaultOf(field: PluginConfigFieldSchema): unknown {
  if (field.defaultValue !== undefined)
    return field.defaultValue
  if (field.type === 'boolean')
    return false
  if (field.type === 'number')
    return field.min ?? 0
  return ''
}

function textValue(draft: PluginDraft, key: string): string {
  const value = draft.config[key]
  return value === undefined || value === null ? '' : String(value)
}

function setText(draft: PluginDraft, key: string, value: string | number | null): void {
  draft.config[key] = value ?? ''
}

function numberValue(draft: PluginDraft, key: string): number {
  const value = draft.config[key]
  return typeof value === 'number' ? value : Number(value) || 0
}

function setNumber(draft: PluginDraft, key: string, value: string | number | null): void {
  draft.config[key] = Number(value) || 0
}

async function load(): Promise<void> {
  loading.value = true
  loadError.value = ''
  try {
    const lang = getBootstrap()?.adminLang || 'en'
    const response = await apiCall<PluginSchemasResponse>('get_plugin_schemas', { lang })
    plugins.value = response.list ?? []
    const bootstrapConfigs = getBootstrap()?.plugins as Record<string, Record<string, unknown>> | undefined
    for (const plugin of plugins.value) {
      const values = bootstrapConfigs?.[plugin.id] ?? {}
      const config: Record<string, unknown> = {}
      for (const key of fieldKeys(plugin))
        config[key] = values[key] ?? defaultOf(fieldOf(plugin, key))
      drafts[plugin.id] = { enabled: plugin.enabled, config }
    }
  }
  catch (error) {
    loadError.value = errorMessage(error)
    notifyError(error)
  }
  finally {
    loading.value = false
  }
}

async function save(plugin: PluginDescriptorSchema): Promise<void> {
  saving[plugin.id] = true
  try {
    await apiCall('set_plugin', {
      id: plugin.id,
      enabled: drafts[plugin.id].enabled,
      config: drafts[plugin.id].config,
    })
    const bootstrap = getBootstrap()
    if (bootstrap) {
      bootstrap.plugins = {
        ...bootstrap.plugins,
        [plugin.id]: { ...drafts[plugin.id].config },
      }
    }
    notifySuccess(t('pluginSaveDone'))
    await load()
  }
  catch (error) {
    notifyError(error)
  }
  finally {
    saving[plugin.id] = false
  }
}

onMounted(load)
</script>
