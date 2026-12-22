import { ref } from 'vue'
import { notify } from '../admin/ui'
import type { FeedbackType } from '../admin/ui'
import { apiPrefix } from '../shared/api'

export interface FrontendNotification {
  channel: string
  name: string
  data: unknown
}

type NotificationCallback = (notification: FrontendNotification) => void

interface ChannelState {
  source: EventSource
  callbacks: Set<NotificationCallback>
}

interface HfsGlobal {
  HFS?: Record<string, unknown> & {
    getNotifications?: typeof getNotifications
  }
}

const channels = new Map<string, ChannelState>()
const defaultChannels = ['browser', 'files', 'upload']
const refreshNames = new Set([
  'reload', 'refresh', 'change', 'changed', 'files_changed', 'file_changed',
  'create_folder', 'rename', 'move_files', 'copy_files', 'delete',
  'comment', 'set_upload_approved', 'uploadFinished', 'upload_finished',
])
let initialized = false

/** Increments when a notification indicates that the file list should be reloaded. */
export const notificationRevision = ref(0)

function asObject(value: unknown): Record<string, unknown> | undefined {
  return value && typeof value === 'object' && !Array.isArray(value)
    ? value as Record<string, unknown>
    : undefined
}

function notificationMessage(name: string, data: unknown): string {
  if (typeof data === 'string')
    return data
  const payload = asObject(data)
  if (!payload) {
    if (name === 'error' || name === 'warning' || name === 'info')
      return typeof data === 'number' || typeof data === 'boolean' ? String(data) : ''
    return ''
  }
  for (const key of ['message', 'text', 'title', 'description', 'error']) {
    const value = payload[key]
    if (typeof value === 'string' && value)
      return value
  }
  return ''
}

function notificationType(name: string): FeedbackType {
  const lower = name.toLowerCase()
  if (lower.includes('error') || lower.includes('fail') || lower.includes('denied'))
    return 'negative'
  if (lower.includes('warn'))
    return 'warning'
  if (lower.includes('success') || lower.includes('done')
    || lower.includes('finish') || lower.includes('approv'))
    return 'positive'
  return 'info'
}

function shouldRefresh(name: string): boolean {
  return refreshNames.has(name) || name.startsWith('changed')
    || name.toLowerCase().endsWith('finished')
}

function handleRecord(channel: string, record: unknown): void {
  if (!Array.isArray(record) || typeof record[0] !== 'string')
    return
  const name = record[0]
  const data = record.length > 1 ? record[1] : undefined
  const notification: FrontendNotification = { channel, name, data }
  const state = channels.get(channel)
  if (state) {
    for (const callback of [...state.callbacks]) {
      try {
        callback(notification)
      }
      catch {
        // One bad consumer must not stop delivery to the others.
      }
    }
  }
  const message = notificationMessage(name, data)
  if (message)
    notify(message, notificationType(name))
  if (shouldRefresh(name))
    notificationRevision.value++
}

/**
 * HFS-compatible notification subscription. The returned function removes
 * this callback and closes the SSE connection when it was the last one.
 */
export function getNotifications(channel: string, callback: NotificationCallback): () => void {
  if (!channel)
    throw new Error('notification channel is required')
  let state = channels.get(channel)
  if (!state) {
    const url = `${apiPrefix()}get_notifications?channel=${encodeURIComponent(channel)}`
    const source = new EventSource(url)
    state = { source, callbacks: new Set<NotificationCallback>() }
    source.onmessage = event => {
      if (!event.data)
        return
      try {
        const records = JSON.parse(event.data) as unknown
        if (Array.isArray(records)) {
          for (const record of records)
            handleRecord(channel, record)
        }
      }
      catch {
        // Ignore malformed frames; EventSource keeps the stream alive.
      }
    }
    // EventSource reconnects automatically; no toast on transient errors.
    source.onerror = () => {}
    channels.set(channel, state)
  }
  state.callbacks.add(callback)
  return () => {
    const current = channels.get(channel)
    if (!current)
      return
    current.callbacks.delete(callback)
    if (current.callbacks.size === 0) {
      current.source.close()
      channels.delete(channel)
    }
  }
}

/** Starts the browser-wide notification streams and exposes the HFS helper. */
export function initFrontendNotifications(): void {
  if (initialized)
    return
  initialized = true
  for (const channel of defaultChannels)
    getNotifications(channel, () => {})
  const scope = window as unknown as HfsGlobal
  scope.HFS = { ...(scope.HFS ?? {}), getNotifications }
}

export function stopFrontendNotifications(): void {
  for (const state of channels.values())
    state.source.close()
  channels.clear()
  initialized = false
}
