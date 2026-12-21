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

    <q-card flat bordered class="q-pa-xl text-center">
      <q-icon name="puzzle" size="48px" color="grey-6" />
      <div class="text-h6 q-mt-sm">{{ t('pluginsPlaceholderTitle') }}</div>
      <div class="text-body2 text-grey q-mt-xs">{{ t('pluginsPlaceholderHint') }}</div>

      <div v-if="pluginStatus" class="q-mt-md">
        <q-chip dense :color="pluginStatus.enabled ? 'positive' : 'grey'" text-color="white">
          {{ pluginStatus.enabled ? t('pluginEnabled') : t('pluginDisabled') }}
        </q-chip>
        <div v-if="pluginStatus.message" class="text-caption text-grey q-mt-xs">
          {{ pluginStatus.message }}
        </div>
      </div>
      <div v-else-if="loading" class="text-caption text-grey q-mt-md">
        {{ t('loading') }}
      </div>
    </q-card>
  </q-page>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { apiCall } from '../../shared/api'
import type { PluginStatus } from '../../shared/types'
import { t } from '../i18n'
import { errorMessage, notifyError } from '../ui'

const pluginStatus = ref<PluginStatus>()
const loading = ref(false)
const loadError = ref('')

async function load(): Promise<void> {
  loading.value = true
  loadError.value = ''
  try {
    pluginStatus.value = await apiCall<PluginStatus>('get_plugin_status')
  }
  catch (error) {
    loadError.value = errorMessage(error)
    notifyError(error)
  }
  finally {
    loading.value = false
  }
}

onMounted(load)
</script>
