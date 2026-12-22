import { resourceFetch } from '../shared/api'
import { getBootstrap } from '../shared/api'

export const HTTP_CONFLICT = 409
export const HTTP_PRECONDITION_FAILED = 412
export const HTTP_PAYLOAD_TOO_LARGE = 413
export const HTTP_RANGE_NOT_SATISFIABLE = 416
export const HTTP_INSUFFICIENT_STORAGE = 507

export type UploadOnExisting = 'rename' | 'overwrite' | 'skip'

export interface UploadEntry {
  file: File
  path: string
  comment?: string
  error?: string
}

interface QueuedUpload {
  entry: UploadEntry
  to: string
  existing: UploadOnExisting
}

export interface UploadQueueState {
  queue: UploadEntry[]
  current?: UploadEntry
  paused: boolean
  progress: number
  partial: number
  speed: number
  eta: number
  hashing?: number
  done: UploadEntry[]
  errors: UploadEntry[]
  interrupted: UploadEntry[]
}

const P1 = 2654435761
const P2 = 2246822519
const P3 = 3266489917
const P4 = 668265263
const P5 = 374761393

function rotl(value: number, bits: number): number {
  const v = value >>> 0
  return ((v << bits) | (v >>> (32 - bits))) >>> 0
}

/** Streaming xxHash32 matching HFS XXH.h32().digest().toString(16). */
export class XxHash32 {
  private readonly seed: number
  private readonly memory = new Uint8Array(16)
  private v1 = 0
  private v2 = 0
  private v3 = 0
  private v4 = 0
  private memorySize = 0
  private total = 0

  constructor(seed = 0) {
    this.seed = seed >>> 0
    this.reset()
  }

  reset(): void {
    this.v1 = (this.seed + P1 + P2) >>> 0
    this.v2 = (this.seed + P2) >>> 0
    this.v3 = this.seed >>> 0
    this.v4 = (this.seed - P1) >>> 0
    this.memorySize = 0
    this.total = 0
  }

  update(data: Uint8Array | ArrayBuffer): void {
    const bytes = data instanceof Uint8Array ? data : new Uint8Array(data)
    if (!bytes.length)
      return
    this.total += bytes.length
    let offset = 0

    if (this.memorySize + bytes.length < 16) {
      this.memory.set(bytes, this.memorySize)
      this.memorySize += bytes.length
      return
    }
    if (this.memorySize > 0) {
      const fill = 16 - this.memorySize
      this.memory.set(bytes.subarray(0, fill), this.memorySize)
      this.roundBlock(this.memory, 0)
      offset = fill
      this.memorySize = 0
    }
    while (offset + 16 <= bytes.length) {
      this.roundBlock(bytes, offset)
      offset += 16
    }
    if (offset < bytes.length) {
      const rest = bytes.subarray(offset)
      this.memory.set(rest, 0)
      this.memorySize = rest.length
    }
  }

  digest(): number {
    let hash = this.total >= 16
      ? (rotl(this.v1, 1) + rotl(this.v2, 7) + rotl(this.v3, 12) + rotl(this.v4, 18)) >>> 0
      : (this.seed + P5) >>> 0
    hash = (hash + this.total) >>> 0
    const view = new DataView(this.memory.buffer, 0, this.memorySize)
    let offset = 0
    while (offset + 4 <= this.memorySize) {
      hash = (hash + Math.imul(view.getUint32(offset, true), P3)) >>> 0
      hash = Math.imul(rotl(hash, 17), P4) >>> 0
      offset += 4
    }
    while (offset < this.memorySize) {
      hash = (hash + Math.imul(this.memory[offset], P5)) >>> 0
      hash = Math.imul(rotl(hash, 11), P1) >>> 0
      offset++
    }
    hash ^= hash >>> 15
    hash = Math.imul(hash, P2) >>> 0
    hash ^= hash >>> 13
    hash = Math.imul(hash, P3) >>> 0
    hash ^= hash >>> 16
    return hash >>> 0
  }

  digestHex(): string {
    return this.digest().toString(16)
  }

  private roundBlock(bytes: Uint8Array, offset: number): void {
    const view = new DataView(bytes.buffer, bytes.byteOffset + offset, 16)
    this.v1 = this.round(this.v1, view.getUint32(0, true))
    this.v2 = this.round(this.v2, view.getUint32(4, true))
    this.v3 = this.round(this.v3, view.getUint32(8, true))
    this.v4 = this.round(this.v4, view.getUint32(12, true))
  }

  private round(accumulator: number, input: number): number {
    const value = (accumulator + Math.imul(input, P2)) >>> 0
    return Math.imul(rotl(value, 13), P1) >>> 0
  }
}

export function wait(ms: number): Promise<void> {
  return new Promise(resolve => setTimeout(resolve, ms))
}

export function randomId(): string {
  const cryptoObject = globalThis.crypto
  if (cryptoObject && typeof cryptoObject.randomUUID === 'function')
    return cryptoObject.randomUUID().replace(/-/g, '')
  return Math.random().toString(36).slice(2) + Date.now().toString(36)
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0)
    return ''
  if (bytes < 1024)
    return `${bytes} B`
  if (bytes < 1024 * 1024)
    return `${(bytes / 1024).toFixed(1)} KB`
  if (bytes < 1024 * 1024 * 1024)
    return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${(bytes / 1024 / 1024 / 1024).toFixed(1)} GB`
}

export function formatTime(ms: number): string {
  if (!Number.isFinite(ms) || ms <= 0)
    return ''
  const seconds = Math.ceil(ms / 1000)
  const minutes = Math.floor(seconds / 60)
  const rest = seconds % 60
  return minutes > 0 ? `${minutes}m ${rest}s` : `${rest}s`
}

export function normalizeAccept(accept?: string): string | undefined {
  return accept?.replace(/\|/g, ',').replace(/ +/g, '')
}

export function simulateBrowserAccept(file: File, accept?: string): boolean {
  const patterns = normalizeAccept(accept)
  if (!patterns)
    return true
  return patterns.split(/ *[|,] */).some(pattern => {
    if (!pattern)
      return false
    if (pattern.startsWith('.'))
      return file.name.toLowerCase().endsWith(pattern.toLowerCase())
    const regex = pattern.replace(/\./g, '\\.').replace(/\*/g, '.*')
    try { return new RegExp(regex, 'i').test(file.type) }
    catch { return false }
  })
}

export function filePathOf(file: File): string {
  return (file.webkitRelativePath || file.name).replace(/\/\//g, '/')
}

export function joinUri(base: string, path: string): string {
  const folder = base.endsWith('/') ? base : `${base}/`
  return folder + path.split('/').map(encodeURIComponent).join('/')
}

export function errorMessageForStatus(status: number, text = ''): string {
  if (text && status >= 400)
    return text
  if (status === HTTP_PAYLOAD_TOO_LARGE)
    return 'file too large'
  if (status === HTTP_CONFLICT)
    return 'upload conflict'
  if (status === HTTP_INSUFFICIENT_STORAGE)
    return 'insufficient storage'
  if (status === HTTP_RANGE_NOT_SATISFIABLE)
    return 'range not satisfiable'
  return status > 0 ? `upload failed: ${status}` : 'network error'
}

function buildQuery(values: Record<string, string | number | undefined>): string {
  const search = new URLSearchParams()
  for (const [key, value] of Object.entries(values)) {
    if (value !== undefined && value !== '')
      search.set(key, String(value))
  }
  const result = search.toString()
  return result ? `?${result}` : ''
}

async function calcHash(file: File, limit: number, onProgress?: (ratio: number) => void): Promise<string> {
  const hash = new XxHash32()
  const reader = file.stream().getReader()
  let left = Math.max(0, limit)
  try {
    while (left > 0) {
      const read = await reader.read()
      if (read.done)
        break
      const bytes = read.value.subarray(0, left)
      hash.update(bytes)
      left -= bytes.length
      onProgress?.(Math.min(1, (limit - left) / limit))
      await wait(0)
    }
  }
  finally {
    onProgress?.(1)
    reader.releaseLock()
  }
  return hash.digestHex()
}

/** Vanilla TS port of HFS frontend/src/uploadQueue.ts (no framework dependency). */
export class UploadQueue {
  readonly state: UploadQueueState = {
    queue: [],
    paused: false,
    progress: 0,
    partial: 0,
    speed: 0,
    eta: 0,
    done: [],
    errors: [],
    interrupted: [],
  }

  private readonly jobs: QueuedUpload[] = []
  private readonly listeners = new Set<() => void>()
  private readonly targets = new Map<UploadEntry, string>()
  private readonly id = randomId()
  private controller?: AbortController
  private running = false
  private userAborted = false
  private lastBytesAt = 0
  private lastBytes = 0

  subscribe(listener: () => void): () => void {
    this.listeners.add(listener)
    return () => this.listeners.delete(listener)
  }

  getState(): Readonly<UploadQueueState> {
    return this.state
  }

  enqueue(entries: UploadEntry[], to = location.pathname, existing: UploadOnExisting = 'rename', accept?: string): void {
    const accepted = entries.filter(entry => simulateBrowserAccept(entry.file, accept))
    const known = new Set([
      ...this.jobs.map(job => `${job.to}|${job.entry.path}`),
      ...this.state.queue.map(entry => entry.path),
    ])
    for (const entry of accepted) {
      const key = `${to}|${entry.path}`
      if (known.has(key))
        continue
      known.add(key)
      this.jobs.push({ entry, to, existing })
      this.state.queue.push(entry)
      this.targets.set(entry, to)
    }
    if (accepted.length !== entries.length)
      this.state.errors.push(...entries.filter(entry => !accepted.includes(entry))
        .map(entry => ({ ...entry, error: 'file type not accepted' })))
    this.notify()
    void this.drain()
  }

  pause(): void {
    this.state.paused = true
    this.notify()
  }

  resume(): void {
    if (!this.state.paused)
      return
    this.state.paused = false
    this.notify()
    void this.drain()
  }

  cancel(): void {
    if (!this.controller)
      return
    this.userAborted = true
    this.controller.abort()
  }

  retry(): void {
    const failed = [...this.state.errors, ...this.state.interrupted]
    this.state.errors = []
    this.state.interrupted = []
    for (const entry of failed)
      entry.error = undefined
    const known = new Set(this.jobs.map(job => `${job.to}|${job.entry.path}`))
    for (const entry of failed) {
      const to = this.targets.get(entry) ?? location.pathname
      const key = `${to}|${entry.path}`
      if (known.has(key))
        continue
      known.add(key)
      this.jobs.push({ entry, to, existing: 'rename' })
      this.state.queue.push(entry)
    }
    this.notify()
    void this.drain()
  }

  private notify(): void {
    for (const listener of this.listeners)
      listener()
  }

  private async drain(): Promise<void> {
    if (this.running)
      return
    this.running = true
    try {
      while (this.jobs.length && !this.state.paused) {
        const job = this.jobs[0]
        this.state.current = job.entry
        this.state.progress = 0
        this.state.partial = 0
        this.notify()
        await this.uploadOne(job)
        this.jobs.shift()
        this.state.queue.shift()
        this.state.current = undefined
        this.state.partial = 0
        this.notify()
      }
      this.state.progress = this.jobs.length ? this.state.progress : 0
    }
    finally {
      this.running = false
      this.notify()
    }
  }

  private async waitWhilePaused(signal: AbortSignal): Promise<void> {
    while (this.state.paused && !signal.aborted) {
      await wait(200)
    }
  }

  private async uploadOne(job: QueuedUpload): Promise<void> {
    const { entry } = job
    const fullSize = entry.file.size
    const splitSize = Math.max(0, Number(getBootstrap()?.splitUploads ?? 0))
    const uri = joinUri(job.to, entry.path)
    const controller = new AbortController()
    this.controller = controller
    this.userAborted = false
    this.lastBytesAt = Date.now()
    this.lastBytes = 0
    let resume = 0
    let strict = true

    try {
      for (;;) {
        await this.waitWhilePaused(controller.signal)
        if (controller.signal.aborted)
          break
        const partial = splitSize > 0 && resume + splitSize < fullSize
        const query = buildQuery({
          id: this.id,
          mtime: entry.file.lastModified,
          resume: strict ? `${resume}!` : String(resume),
          partial: partial ? fullSize - resume : undefined,
          comment: entry.comment || undefined,
          existing: job.existing === 'rename' ? undefined : job.existing,
        })
        const body = entry.file.slice(resume, splitSize > 0 ? resume + splitSize : undefined)
        let response: Response
        try {
          response = await resourceFetch(uri + query, {
            method: 'PUT',
            body,
            signal: controller.signal,
          })
        }
        catch {
          const probe = await this.probe(uri, entry, fullSize)
          if (probe && probe.status >= 400)
            entry.error = errorMessageForStatus(probe.status, await probe.text().catch(() => ''))
          else if (!probe)
            entry.error = 'network error'
          await wait(2000)
          continue
        }

        if (response.status === HTTP_RANGE_NOT_SATISFIABLE) {
          entry.error = errorMessageForStatus(response.status)
          break
        }
        if (response.status === HTTP_PRECONDITION_FAILED) {
          const size = Number(response.headers.get('x-size')) || 0
          if (response.headers.has('x-mtime-check')) {
            const hashUri = `${uri}?get=upload-temp-hash`
            const serverHash = await resourceFetch(hashUri).then(r => r.ok ? r.text() : '').catch(() => '')
            const localHash = await calcHash(entry.file, size, ratio => {
              this.state.hashing = ratio
              this.notify()
            })
            this.state.hashing = undefined
            if (serverHash && serverHash !== localHash)
              strict = false
          }
          resume = size
          this.updateProgress(resume, fullSize, body.size)
          continue
        }
        if (response.status === HTTP_CONFLICT && (await response.text().catch(() => '')) === 'retry') {
          await wait(2000)
          continue
        }
        if (!response.ok) {
          entry.error = errorMessageForStatus(response.status, await response.text().catch(() => ''))
          break
        }
        this.updateProgress(Math.min(fullSize, resume + body.size), fullSize, body.size)
        if (splitSize > 0 && resume + splitSize < fullSize) {
          resume += splitSize
          continue
        }
        this.state.progress = 1
        this.state.done.push(entry)
        this.state.speed = 0
        this.state.eta = 0
        break
      }
    }
    catch {
      entry.error = 'network error'
    }
    finally {
      this.controller = undefined
      this.state.hashing = undefined
      if (controller.signal.aborted || this.userAborted) {
        this.state.interrupted.push(entry)
      }
      else if (entry.error) {
        this.state.errors.push(entry)
      }
      this.notify()
    }
  }

  private updateProgress(sent: number, total: number, bytes: number): void {
    const now = Date.now()
    const seconds = (now - this.lastBytesAt) / 1000
    this.state.partial = sent
    this.state.progress = total > 0 ? Math.min(1, sent / total) : 1
    if (seconds > 0) {
      const speed = bytes / seconds
      this.state.speed = this.state.speed > 0 ? this.state.speed * 0.6 + speed * 0.4 : speed
      this.state.eta = this.state.speed > 0 ? (total - sent) / this.state.speed : 0
    }
    this.lastBytesAt = now
    this.lastBytes += bytes
    this.notify()
  }

  private async probe(uri: string, entry: UploadEntry, size: number): Promise<Response | undefined> {
    try {
      return await resourceFetch(`${uri}?simulate=${size}&id=${this.id}${entry.comment ? `&comment=${encodeURIComponent(entry.comment)}` : ''}`, {
        method: 'PUT',
        body: new Blob([]),
      })
    }
    catch {
      return undefined
    }
  }
}

export const uploadQueue = new UploadQueue()
