import { reactive } from 'vue'

export class ApiError extends Error {
  constructor(code, message, status) {
    super(message)
    this.code = code
    this.status = status
  }
}

const FALLBACK = {
  0: 'به سرور وصل نشدیم. اینترنت یا روشن بودن سرور را بررسی کنید.',
  400: 'اطلاعات فرستاده‌شده درست نیست.',
  401: 'نشست شما تمام شده است. دوباره وارد شوید.',
  403: 'اجازهٔ این کار را ندارید.',
  404: 'این مورد پیدا نشد؛ شاید حذف شده باشد.',
  409: 'این کار با وضعیت فعلی جور نیست. صفحه را تازه کنید و دوباره امتحان کنید.',
  429: 'درخواست‌ها زیاد بود. کمی صبر کنید.',
}

/** Set by the router: what to do when the session ended or a new password is due. */
export const hooks = { onUnauthorized() {}, onPasswordRequired() {} }

export function query(params = {}) {
  const q = new URLSearchParams()
  for (const [k, v] of Object.entries(params)) if (v !== null && v !== undefined && v !== '') q.set(k, v)
  const s = q.toString()
  return s ? '?' + s : ''
}

async function request(method, path, body, { timeout = 30000, raw = false } = {}) {
  const ctl = new AbortController()
  const timer = setTimeout(() => ctl.abort(), timeout)
  let res
  try {
    res = await fetch('/api/' + path, {
      method,
      signal: ctl.signal,
      credentials: 'same-origin',
      headers: {
        Accept: 'application/json',
        ...(method === 'GET' ? {} : { 'X-Requested-With': 'agenthub' }),
        ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
      },
      body: body === undefined ? undefined : JSON.stringify(body),
    })
    if (res.ok) {
      if (raw) return await res.blob()
      const text = await res.text()
      return text ? JSON.parse(text) : null
    }
  } catch (e) {
    if (e instanceof SyntaxError) throw new ApiError('bad_response', 'پاسخ سرور خوانا نبود. دوباره امتحان کنید.', res?.status ?? 0)
    if (e.name === 'AbortError') throw new ApiError('timeout', 'سرور به‌موقع جواب نداد. دوباره امتحان کنید.', 0)
    throw new ApiError('network', FALLBACK[0], 0)
  } finally {
    clearTimeout(timer)
  }
  const err = await res.json().catch(() => ({}))
  const code = err?.error ?? 'http_' + res.status
  if (res.status === 401 && !path.startsWith('auth/')) hooks.onUnauthorized()
  if (code === 'password_change_required') hooks.onPasswordRequired()
  throw new ApiError(code, err?.message || FALLBACK[res.status] || `خطای سرور (${res.status}). دوباره امتحان کنید.`, res.status)
}

export const api = {
  get: (path, params, opts) => request('GET', path + query(params), undefined, opts),
  post: (path, body, opts) => request('POST', path, body, opts),
  put: (path, body, opts) => request('PUT', path, body, opts),
  del: (path, opts) => request('DELETE', path, undefined, opts),
}

/** Runs tasks a few at a time so one page never floods a small server. */
export async function pooled(items, worker, size = 4) {
  const out = new Array(items.length)
  let next = 0
  await Promise.all(Array.from({ length: Math.min(size, items.length) }, async () => {
    while (next < items.length) {
      const i = next++
      out[i] = await worker(items[i])
    }
  }))
  return out
}

/** Every rule state of every given user. The API answers for one user at a time. */
export const statesByUser = (users) =>
  pooled(users, async (user) => ({ user, states: await api.get('limits/states', { userId: user.id }) }))

/** Loads once, keeps the old data on screen while reloading, ignores answers that arrive late. */
export function useLoad(fn) {
  const s = reactive({ data: null, error: null, loading: false, reload })
  let turn = 0
  async function reload() {
    const mine = ++turn
    s.loading = true
    try {
      const data = await fn()
      if (mine === turn) { s.data = data; s.error = null }
    } catch (e) {
      if (mine === turn) s.error = e
    } finally {
      if (mine === turn) s.loading = false
    }
  }
  return s
}
