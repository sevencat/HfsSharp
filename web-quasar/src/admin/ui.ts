import { Dialog, Notify } from 'quasar'
import { ApiError } from '../shared/api'
import { t } from './i18n'

export type FeedbackType = 'positive' | 'negative' | 'warning' | 'info'

export interface ConfirmOptions {
  title?: string
  okLabel?: string
  cancelLabel?: string
}

export interface PromptOptions extends ConfirmOptions {
  inputType?: 'text' | 'password'
}

export function errorMessage(error: unknown): string {
  if (error instanceof ApiError)
    return error.message
  if (error instanceof Error)
    return error.message
  return String(error)
}

export function notify(message: string, type: FeedbackType = 'info'): void {
  Notify.create({
    message,
    type,
    position: 'top-right',
    timeout: type === 'negative' ? 5000 : 3200,
  })
}

export function notifyError(error: unknown): void {
  notify(errorMessage(error), 'negative')
}

export function notifySuccess(message = t('success')): void {
  notify(message, 'positive')
}

export function alertDialog(message: string, title = t('info')): Promise<void> {
  return new Promise(resolve => {
    Dialog.create({
      title,
      message,
      ok: { label: t('ok'), flat: true },
    }).onOk(() => resolve()).onDismiss(() => resolve())
  })
}

export function confirmDialog(message: string, options: ConfirmOptions = {}): Promise<boolean> {
  return new Promise(resolve => {
    let settled = false
    const done = (value: boolean) => {
      if (settled)
        return
      settled = true
      resolve(value)
    }
    Dialog.create({
      title: options.title ?? t('confirm'),
      message,
      ok: { label: options.okLabel ?? t('ok'), flat: true },
      cancel: { label: options.cancelLabel ?? t('cancel'), flat: true },
    }).onOk(() => done(true)).onCancel(() => done(false)).onDismiss(() => done(false))
  })
}

export function promptDialog(
  message: string,
  value = '',
  options: PromptOptions = {},
): Promise<string | undefined> {
  return new Promise(resolve => {
    let settled = false
    const done = (result?: string) => {
      if (settled)
        return
      settled = true
      resolve(result)
    }
    Dialog.create({
      title: options.title ?? t('info'),
      message,
      prompt: {
        model: value,
        type: options.inputType ?? 'text',
      },
      ok: { label: options.okLabel ?? t('ok'), flat: true },
      cancel: { label: options.cancelLabel ?? t('cancel'), flat: true },
    }).onOk(data => done(String(data))).onCancel(() => done()).onDismiss(() => done())
  })
}
