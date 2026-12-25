import { reactive, ref } from 'vue'

export const toasts = reactive([])
let id = 0
export function toast(text, tone = 'good') {
  const t = { id: ++id, text, tone }
  toasts.push(t)
  setTimeout(() => dismiss(t.id), tone === 'bad' ? 8000 : 4000)
}
export function dismiss(tid) {
  const i = toasts.findIndex((t) => t.id === tid)
  if (i >= 0) toasts.splice(i, 1)
}

/** Runs a button's work: busy flag, error toast, optional success toast. Resolves true on success. */
export function useAction() {
  const busy = ref(null)
  async function run(key, fn, done) {
    if (busy.value !== null) return false
    busy.value = key
    try {
      await fn()
      if (done) toast(done)
      return true
    } catch (e) {
      toast(e.message, 'bad')
      return false
    } finally {
      busy.value = null
    }
  }
  return { busy, run }
}

export const confirmState = reactive({ open: false, title: '', text: '', action: '', typed: '', danger: true, resolve: null })
/** Promise<boolean>. `typed` asks the person to type that word before the button works. */
export function confirmAsk({ title, text, action, typed = '', danger = true }) {
  return new Promise((resolve) => Object.assign(confirmState, { open: true, title, text, action, typed, danger, resolve }))
}

export async function copyText(text) {
  try {
    await navigator.clipboard.writeText(text)
    return true
  } catch {
    // Plain-http panels have no clipboard API.
    const el = document.createElement('textarea')
    el.value = text
    el.style.position = 'fixed'
    el.style.opacity = '0'
    ;(document.querySelector('dialog[open]') ?? document.body).append(el)
    el.select()
    const ok = document.execCommand('copy')
    el.remove()
    return ok
  }
}

const systemDark = matchMedia('(prefers-color-scheme: dark)')
export const theme = ref(document.documentElement.dataset.theme || 'auto')
export function toggleTheme() {
  const dark = theme.value === 'auto' ? systemDark.matches : theme.value === 'dark'
  theme.value = dark ? 'light' : 'dark'
  document.documentElement.dataset.theme = theme.value
  try { localStorage.setItem('ah-theme', theme.value) } catch { /* not remembered */ }
}
