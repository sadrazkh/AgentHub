import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { api, ApiError, hooks, query, statesByUser, useLoad } from '../src/lib/api'

const answer = (status, body) => vi.fn(async () => new Response(body === undefined ? null : typeof body === 'string' ? body : JSON.stringify(body), { status }))
const use = (fetch) => { vi.stubGlobal('fetch', fetch); return fetch }
const failure = async (promise) => {
  const e = await promise.then(() => null, (x) => x)
  expect(e).toBeInstanceOf(ApiError)
  return { code: e.code, message: e.message, status: e.status }
}

beforeEach(() => {
  hooks.onUnauthorized = vi.fn()
  hooks.onPasswordRequired = vi.fn()
})
afterEach(() => { vi.unstubAllGlobals(); vi.useRealTimers() })

describe('requests', () => {
  it('marks everything but GET as coming from the panel', async () => {
    const fetch = use(answer(200, {}))
    await api.get('users')
    await api.post('users', { a: 1 })
    await api.del('users/1')
    const [get, post, del] = fetch.mock.calls.map(([url, o]) => ({ url, ...o }))
    expect(get.url).toBe('/api/users')
    expect(get.headers).not.toHaveProperty('X-Requested-With')
    expect(post).toMatchObject({ body: '{"a":1}', headers: { 'X-Requested-With': 'agenthub', 'Content-Type': 'application/json' } })
    expect(del.headers['X-Requested-With']).toBe('agenthub')
    expect(del.body).toBeUndefined()
  })
  it('leaves empty filters out, but not zero', () => expect(query({ a: '', b: null, c: undefined, d: 0, e: 'x y' })).toBe('?d=0&e=x+y'))
  it('takes an empty answer as null', async () => {
    use(answer(204))
    expect(await api.post('auth/logout')).toBeNull()
  })
})

describe('failures', () => {
  it('shows the message of the hub', async () => {
    use(answer(409, { error: 'username_taken', message: 'این نام گرفته شده است.' }))
    expect(await failure(api.post('users', {}))).toEqual({ code: 'username_taken', message: 'این نام گرفته شده است.', status: 409 })
  })
  it('has its own words when a proxy answers with a page', async () => {
    use(answer(502, '<html>Bad gateway</html>'))
    expect(await failure(api.get('users'))).toEqual({ code: 'http_502', message: 'خطای سرور (502). دوباره امتحان کنید.', status: 502 })
    use(answer(403, ''))
    expect(await failure(api.get('users'))).toMatchObject({ code: 'http_403', message: 'اجازهٔ این کار را ندارید.' })
  })
  it('tells a dead server from a slow one and from nonsense', async () => {
    use(vi.fn(async () => { throw new TypeError('failed to fetch') }))
    expect(await failure(api.get('users'))).toMatchObject({ code: 'network', status: 0 })
    use(answer(200, '{oops'))
    expect(await failure(api.get('users'))).toMatchObject({ code: 'bad_response', status: 200 })
    vi.useFakeTimers()
    use(vi.fn((url, { signal }) => new Promise((_, no) => signal.addEventListener('abort', () => no(signal.reason)))))
    const slow = failure(api.get('users', undefined, { timeout: 1000 }))
    await vi.advanceTimersByTimeAsync(1000)
    expect(await slow).toMatchObject({ code: 'timeout', status: 0 })
  })
  it('reports an ended session, but not a wrong password at sign-in', async () => {
    use(answer(401, { error: 'unauthenticated', message: 'x' }))
    await failure(api.post('auth/login', {}))
    expect(hooks.onUnauthorized).not.toHaveBeenCalled()
    await failure(api.get('users'))
    expect(hooks.onUnauthorized).toHaveBeenCalledOnce()
  })
  it('sends people to the password page when a new one is due', async () => {
    use(answer(403, { error: 'password_change_required', message: 'x' }))
    await failure(api.get('users'))
    expect(hooks.onPasswordRequired).toHaveBeenCalledOnce()
  })
})

describe('useLoad', () => {
  it('keeps the last data when a reload fails', async () => {
    let fail = false
    const s = useLoad(async () => { if (fail) throw new Error('no'); return 1 })
    await s.reload()
    fail = true
    await s.reload()
    expect(s).toMatchObject({ data: 1, loading: false, error: { message: 'no' } })
  })
  it('ignores an answer that a newer one has overtaken', async () => {
    const waiting = []
    const s = useLoad(() => new Promise((ok) => waiting.push(ok)))
    const first = s.reload(), second = s.reload()
    waiting[1]('new')
    await second
    waiting[0]('old')
    await first
    expect(s).toMatchObject({ data: 'new', loading: false })
  })
})

it('gives every person their limit states, also those without any', async () => {
  use(answer(200, [{ userId: 2, states: ['s'] }]))
  expect(await statesByUser([{ id: 1 }, { id: 2 }])).toEqual([{ user: { id: 1 }, states: [] }, { user: { id: 2 }, states: ['s'] }])
})
