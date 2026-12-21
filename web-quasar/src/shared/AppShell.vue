<template>
  <div v-if="loginBlocked" class="flex flex-center full-height q-pa-md">
    <q-card v-if="forbidden" style="max-width: 420px; width: 100%">
      <q-card-section>
        <div class="text-h6">{{ shell.title }}</div>
        <div class="q-mt-sm">Admin access requires an admin account configured on localhost.</div>
      </q-card-section>
    </q-card>

    <q-card v-else style="max-width: 360px; width: 100%">
      <q-card-section>
        <div class="text-h6">{{ shell.title }}</div>
        <div class="text-caption q-mt-xs">{{ t('login') }}</div>
      </q-card-section>
      <q-form @submit.prevent="submitLogin">
        <q-card-section class="q-gutter-md">
          <q-input
            v-model.trim="username"
            :label="t('username')"
            autocomplete="username"
            autofocus
            dense
          />
          <q-input
            v-model="password"
            :label="t('password')"
            type="password"
            autocomplete="current-password"
            dense
          />
          <q-banner v-if="loginError" rounded class="bg-negative text-white">{{ loginError }}</q-banner>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn unelevated color="primary" type="submit" :label="t('login')" :loading="busy" />
        </q-card-actions>
      </q-form>
    </q-card>
  </div>

  <q-layout v-else view="hHh Lpr fFf">
    <q-header elevated>
      <q-toolbar>
        <q-btn flat dense round icon="menu" :aria-label="t('menu')" @click="drawer = !drawer" />
        <q-toolbar-title>
          {{ shell.title }}
          <div v-if="shell.subtitle" class="shell-subtitle text-caption">{{ shell.subtitle }}</div>
        </q-toolbar-title>
        <q-badge v-if="session.username" outline color="primary">{{ session.username }}</q-badge>
        <q-btn
          v-if="shell.authGuard && session.username"
          flat
          dense
          :label="t('logout')"
          @click="submitLogout"
        />
        <q-btn flat dense :label="theme.dark ? t('lightTheme') : t('darkTheme')" @click="toggleTheme" />
        <q-btn flat dense :label="i18n.lang === 'zh' ? 'EN' : '中文'" :aria-label="t('language')" @click="toggleLang" />
        <q-btn flat dense round icon="information-outline" :aria-label="t('about')" @click="about = true" />
      </q-toolbar>
    </q-header>

    <q-drawer v-model="drawer" show-if-above bordered>
      <q-list padding>
        <template v-for="group in navGroups" :key="group.id">
          <q-item-label header>{{ groupLabel(group.id) }}</q-item-label>
          <q-item v-for="item in group.items" :key="item.path" clickable :to="item.path">
            <q-item-section avatar>
              <q-icon :name="item.icon" />
            </q-item-section>
            <q-item-section>{{ navLabel(item) }}</q-item-section>
          </q-item>
          <q-separator />
        </template>
      </q-list>
    </q-drawer>

    <q-page-container>
      <router-view />
    </q-page-container>

    <q-dialog v-model="about">
      <q-card style="min-width: 320px">
        <q-card-section>
          <div class="text-h6">HfsSharp</div>
          <div class="q-mt-sm">{{ t('aboutText') }}</div>
        </q-card-section>
      </q-card>
    </q-dialog>
  </q-layout>
</template>

<script setup lang="ts">
import { computed, inject, ref } from 'vue'
import { useRouter } from 'vue-router'
import { installI18n, setLang, t, useI18n } from '../admin/i18n'
import {
  hasAdminAccess,
  login,
  logout,
  refreshSession,
  session,
} from '../admin/session'
import { installTheme, useTheme } from '../admin/theme'
import { errorMessage, notifyError } from '../admin/ui'
import type { ShellNavItem, ShellOptions } from './types'

installTheme()
installI18n()

const shell = inject<ShellOptions>('hfsShell', { title: 'HFS', nav: [] })
const { i18n } = useI18n()
const { theme, toggleTheme } = useTheme()
const router = useRouter()
const drawer = ref(false)
const about = ref(false)
const username = ref('')
const password = ref('')
const loginError = ref('')
const busy = ref(false)

if (shell.authGuard)
  void refreshSession()

const loginBlocked = computed(() => shell.authGuard === true && session.loginRequired !== false)
const forbidden = computed(() => session.loginRequired === 403)
const navGroups = computed(() => {
  const ids = shell.groups?.length
    ? shell.groups
    : [...new Set(shell.nav.map(item => item.group ?? ''))]
  return ids
    .map(id => ({ id, items: shell.nav.filter(item => (item.group ?? '') === id) }))
    .filter(group => group.items.length > 0)
})

function navLabel(item: ShellNavItem): string {
  return item.labelKey ? t(item.labelKey) : item.label
}

function groupLabel(id: string): string {
  return id ? t(id) : t('menu')
}

function toggleLang(): void {
  setLang(i18n.lang === 'zh' ? 'en' : 'zh')
}

async function submitLogin(): Promise<void> {
  busy.value = true
  loginError.value = ''
  try {
    await login(username.value, password.value)
    password.value = ''
    if (hasAdminAccess())
      await router.replace(shell.nav[0]?.path ?? '/')
  }
  catch (error) {
    loginError.value = errorMessage(error)
    notifyError(error)
  }
  finally {
    busy.value = false
  }
}

async function submitLogout(): Promise<void> {
  try {
    await logout()
    await refreshSession(true)
  }
  catch (error) {
    notifyError(error)
  }
}
</script>
