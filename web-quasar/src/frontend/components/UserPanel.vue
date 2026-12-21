<template>
  <div class="row items-center q-gutter-sm">
    <q-btn
      v-if="session.username"
      flat
      dense
      icon="person"
      :label="session.username"
      :aria-label="t('userPanel')"
    >
      <q-menu>
        <q-list style="min-width: 240px">
          <q-item>
            <q-item-section>
              <q-item-label caption>{{ t('username') }}</q-item-label>
              <q-item-label>{{ session.username }}</q-item-label>
            </q-item-section>
          </q-item>
          <q-item v-if="session.accountExp">
            <q-item-section>
              <q-item-label caption>{{ t('accountExpiration') }}</q-item-label>
              <q-item-label>{{ session.accountExp }}</q-item-label>
            </q-item-section>
          </q-item>
          <q-item v-if="session.requireChangePassword">
            <q-item-section>
              <q-item-label class="text-warning">{{ t('passwordChangeRequired') }}</q-item-label>
            </q-item-section>
          </q-item>
          <q-separator />
          <q-item
            v-if="session.adminUrl"
            clickable
            :href="session.adminUrl"
            target="_blank"
          >
            <q-item-section avatar>
              <q-icon name="admin_panel_settings" />
            </q-item-section>
            <q-item-section>{{ t('adminPanel') }}</q-item-section>
          </q-item>
          <q-item
            clickable
            @click="doLogout"
          >
            <q-item-section avatar>
              <q-icon name="logout" />
            </q-item-section>
            <q-item-section>{{ t('logout') }}</q-item-section>
          </q-item>
        </q-list>
      </q-menu>
    </q-btn>

    <q-btn
      v-else
      flat
      dense
      icon="login"
      :label="t('login')"
      @click="openLogin"
    />

    <q-dialog
      v-model="dialogOpen"
      persistent
    >
      <q-card style="min-width: 320px">
        <q-card-section>
          <div class="text-h6">{{ t('login') }}</div>
        </q-card-section>
        <q-form @submit.prevent="submit">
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
            <q-banner
              v-if="loginError"
              rounded
              class="bg-negative text-white"
            >
              {{ loginError }}
            </q-banner>
          </q-card-section>
          <q-card-actions align="right">
            <q-btn
              flat
              :label="t('cancel')"
              @click="closeLogin"
            />
            <q-btn
              unelevated
              color="primary"
              type="submit"
              :label="t('login')"
              :loading="busy"
              :disable="!username"
            />
          </q-card-actions>
        </q-form>
      </q-card>
    </q-dialog>
  </div>
</template>

<script setup lang="ts">
import { computed, ref } from 'vue'
import { t } from '../../admin/i18n'
import { errorMessage, notifyError, notifySuccess } from '../../admin/ui'
import { login, logout, session } from '../session'

const username = ref('')
const password = ref('')
const loginError = ref('')
const busy = ref(false)

const dialogOpen = computed({
  get: () => session.loginRequired === true,
  set: (value: boolean) => {
    if (!value)
      session.loginRequired = false
  },
})

function openLogin(): void {
  loginError.value = ''
  dialogOpen.value = true
}

function closeLogin(): void {
  dialogOpen.value = false
}

async function submit(): Promise<void> {
  if (busy.value || !username.value)
    return
  busy.value = true
  loginError.value = ''
  try {
    const result = await login(username.value, password.value)
    password.value = ''
    dialogOpen.value = false
    notifySuccess(t('loggedIn'))
    if (result.redirect)
      window.location.assign(result.redirect)
  }
  catch (error) {
    loginError.value = errorMessage(error)
    notifyError(error)
  }
  finally {
    busy.value = false
  }
}

async function doLogout(): Promise<void> {
  try {
    await logout()
    notifySuccess(t('loggedOut'))
  }
  catch (error) {
    notifyError(error)
  }
}
</script>
