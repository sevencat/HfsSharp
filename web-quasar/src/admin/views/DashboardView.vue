<template>
  <q-page padding>
    <div class="placeholder-page">
      <div class="text-h5 q-mb-md">管理后台骨架</div>
      <q-banner rounded class="bg-blue-1 text-dark">
        前端工程与构建链路已就绪；具体管理页面将在后续前端任务中逐步实现。
      </q-banner>
      <q-card flat bordered class="q-mt-md">
        <q-card-section>
          <div class="text-subtitle2">插件状态</div>
          <div class="q-mt-xs">{{ statusText }}</div>
        </q-card-section>
      </q-card>
    </div>
  </q-page>
</template>

<script setup lang="ts">
import { onMounted, ref } from 'vue'
import { apiCall } from '../../shared/api'
import type { PluginStatus } from '../../shared/types'

const statusText = ref('未连接后端')

onMounted(async () => {
  try {
    const status = await apiCall<PluginStatus>('get_plugin_status')
    statusText.value = status.enabled ? '插件体系已启用' : status.message
  } catch {
    statusText.value = '后端未连接（开发时请先启动 Kestrel）'
  }
})
</script>
