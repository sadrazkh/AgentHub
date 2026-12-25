// In-memory API for `npm run dev:mock` and `npm run preview:mock`. It follows docs/CONTRACT.md,
// including the X-Requested-With rule and the error shape. Never part of a build.
import { randomUUID } from 'node:crypto'
import { MOCK_PASSWORD, db, id, live, log, newKey, report, select, statesFor } from './data.js'

class Fail extends Error { constructor(status, code, message) { super(message); Object.assign(this, { status, code }) } }
const need = (list, key) => list.find((x) => x.id === +key) ?? (() => { throw new Fail(404, 'not_found', 'این مورد پیدا نشد.') })()
const pub = ({ mustChangePassword, password, ...u }) => ({ ...u, workspace: u.workspace && { ...u.workspace, ...live(u) } })
const meOf = (u, host) => ({ id: u.id, username: u.username, displayName: u.displayName, role: u.role, mustChangePassword: u.mustChangePassword, hasWorkspace: !!u.workspace?.enabled, portalUrl: `http://${host}`, workHost: 'work.localhost:5173', timeZone: db.settings.timeZone, monthCalendar: db.settings.monthCalendar, weekStart: db.settings.weekStart })
const devOf = (d) => ({ ...d, username: db.users.find((u) => u.id === d.userId)?.username })
const wait = (ms) => new Promise((r) => setTimeout(r, ms))
const pickKeys = (o, keys) => Object.fromEntries(keys.filter((k) => k in o).map((k) => [k, o[k]]))

async function power(u, on) {
  if (on && u.username === 'maryam') throw new Fail(409, 'host_full', 'حافظهٔ سرور برای روشن کردن این فضا کافی نیست.')
  if (on) await wait(900)
  u.workspace.state = on ? 'running' : 'stopped'
}

const routes = []
const on = (method, path, fn, admin = true) => routes.push({ method, admin, fn, re: new RegExp('^' + path.replace(/:id/g, '(\\d+)') + '$') })

on('GET', 'auth/me', ({ me, host }) => meOf(me, host), false)
on('POST', 'auth/password', ({ me, body }) => {
  if (body.current !== (me.password ?? MOCK_PASSWORD)) throw new Fail(400, 'wrong_password', 'رمز فعلی درست نیست.')
  Object.assign(me, { password: body.next, mustChangePassword: false })
}, false)
on('GET', 'my/limits', ({ me }) => statesFor(me.id), false)
on('GET', 'my/usage', ({ me, q }) => report({ ...q, userId: me.id }), false)
on('GET', 'my/devices', ({ me }) => db.devices.filter((d) => d.userId === me.id).map(devOf), false)
on('GET', 'workspace', ({ me }) => {
  const w = me.workspace, run = w.state === 'running'
  return { enabled: w.enabled, state: w.state, startedAtUtc: run ? new Date(Date.now() - 48e5).toISOString() : null, ...live(me), cpuLimit: w.cpuLimit, memoryMb: w.memoryMb }
}, false)
on('POST', 'workspace/start', ({ me }) => power(me, true), false)
on('POST', 'workspace/stop', ({ me }) => power(me, false), false)
on('POST', 'workspace/open', ({ host }) => ({ url: `http://${host}/mock-workspace?ticket=mock` }), false)

on('GET', 'users', () => db.users.map(pub))
on('POST', 'users', ({ me, body }) => {
  if (db.users.some((u) => u.username === body.username)) throw new Fail(409, 'username_taken', 'این نام کاربری قبلاً ساخته شده است.')
  const u = { id: id(), ...pickKeys(body, ['username', 'displayName', 'role', 'groupId', 'maxConcurrentRequests', 'password']), isActive: true, mustChangePassword: true, createdUtc: new Date().toISOString(), lastLoginUtc: null, workspace: body.workspace ? { ...body.workspace, state: 'missing' } : null }
  db.users.push(u)
  if (u.workspace) db.devices.push({ id: id(), userId: u.id, kind: 1, name: 'workspace', keyPrefix: newKey().slice(0, 10), allowApiPool: true, allowOwnSubscription: false, isActive: true, createdUtc: u.createdUtc, lastSeenUtc: null })
  log(me.id, 'user.create', u.username)
  return pub(u)
})
on('GET', 'users/:id', ({ p }) => pub(need(db.users, p[0])))
on('PUT', 'users/:id', ({ me, p, body }) => {
  const u = need(db.users, p[0])
  if (u.id === me.id && (body.role !== 1 || body.isActive === false)) throw new Fail(409, 'last_admin', 'آخرین مدیر فعال را نمی‌شود برداشت.')
  log(me.id, 'user.update', u.username)
  return pub(Object.assign(u, pickKeys(body, ['displayName', 'role', 'groupId', 'maxConcurrentRequests', 'isActive'])))
})
on('DELETE', 'users/:id', ({ me, p, q }) => {
  const u = need(db.users, p[0])
  if (q.confirm !== u.username) throw new Fail(400, 'confirm_required', 'برای حذف، نام کاربری را درست بنویسید.')
  db.users.splice(db.users.indexOf(u), 1)
  db.devices = db.devices.filter((d) => d.userId !== u.id)
  log(me.id, 'user.delete', u.username)
})
on('POST', 'users/:id/password', ({ p, body }) => { Object.assign(need(db.users, p[0]), { password: body.password, mustChangePassword: true }) })
on('POST', 'users/:id/workspace/start', ({ p }) => power(need(db.users, p[0]), true))
on('POST', 'users/:id/workspace/stop', ({ p }) => power(need(db.users, p[0]), false))
on('PUT', 'users/:id/workspace', ({ p, body }) => { const u = need(db.users, p[0]); u.workspace = { state: 'missing', ...u.workspace, ...body } })

on('GET', 'groups', () => db.groups.map((g) => ({ ...g, userCount: db.users.filter((u) => u.groupId === g.id).length })))
on('GET', 'devices', ({ q }) => db.devices.filter((d) => !q.userId || d.userId === +q.userId).map(devOf))
const withKey = (d) => { const key = newKey(); d.keyPrefix = key.slice(0, 10); return { device: devOf(d), key } }
on('POST', 'devices', ({ me, body }) => { const d = { id: id(), kind: 2, isActive: true, createdUtc: new Date().toISOString(), lastSeenUtc: null, ...body }; db.devices.push(d); log(me.id, 'device.create', d.name); return withKey(d) })
on('POST', 'devices/:id/rotate', ({ p }) => withKey(need(db.devices, p[0])))
on('POST', 'connections/:id/test', async ({ p }) => {
  await wait(700)
  const c = need(db.connections, p[0])
  return c.id === 5 ? { ok: false, status: 401, message: 'سرویس پاسخ داد، ولی کلید را نپذیرفت.', latencyMs: 310 } : { ok: true, status: 200, message: 'اتصال برقرار است و کلید پذیرفته شد.', latencyMs: 420 }
})
on('GET', 'limits/states', ({ q }) => statesFor(+q.userId))
on('GET', 'limits/states/all', () => db.users.filter((u) => u.isActive).map((u) => ({ userId: u.id, states: statesFor(u.id) })))

const crud = (path, list, clean = (b) => b) => {
  if (!routes.some((r) => r.method === 'GET' && r.re.test(path))) on('GET', path, () => db[list])
  if (!routes.some((r) => r.method === 'POST' && r.re.test(path))) on('POST', path, ({ body, me }) => { const o = { ...clean(body), id: id(), createdUtc: new Date().toISOString() }; db[list].push(o); log(me.id, `${path}.create`, body.name ?? body.modelPattern ?? ''); return o })
  on('PUT', path + '/:id', ({ p, body, me }) => { const o = Object.assign(need(db[list], p[0]), clean(body), { id: +p[0] }); log(me.id, `${path}.update`, o.name ?? o.modelPattern ?? ''); return o })
  on('DELETE', path + '/:id', ({ p, me }) => { const o = need(db[list], p[0]); db[list].splice(db[list].indexOf(o), 1); log(me.id, `${path}.delete`, o.name ?? o.modelPattern ?? '') })
}
crud('groups', 'groups'); crud('devices', 'devices'); crud('limits', 'limits'); crud('prices', 'prices')
crud('connections', 'connections', ({ apiKey, ...b }) => (apiKey ? { ...b, keyHint: '…' + apiKey.slice(-4) } : b))

on('GET', 'usage', ({ q }) => report(q))
on('GET', 'settings', () => db.settings)
on('PUT', 'settings', ({ body }) => Object.assign(db.settings, body))
on('GET', 'host', () => ({ cpuCount: 8, cpuPercent: 22 + Math.random() * 20, memoryTotalMb: 32000, memoryAvailableMb: 15800 - Math.random() * 900, diskTotalGb: 480, diskFreeGb: 88, running: db.users.filter((u) => u.workspace?.state === 'running').length, queueLength: Math.random() < 0.3 ? 2 : 0, inFlight: 3 + Math.floor(Math.random() * 6) }))
on('GET', 'audit', ({ q }) => db.audit.filter((a) => !q.before || a.id < +q.before).slice(0, +(q.take ?? 50)))

function csv(q) {
  const cell = (v) => { let s = String(v ?? ''); if (/^[=+\-@\t\r]/.test(s)) s = "'" + s; return `"${s.replaceAll('"', '""')}"` }
  const head = ['day', 'userId', 'deviceId', 'provider', 'model', 'mode', 'requests', 'inputTokens', 'outputTokens', 'cacheReadTokens', 'cacheWriteTokens', 'money']
  return '\uFEFF' + [head.join(','), ...select(q).map((r) => head.map((k) => cell(r[k])).join(','))].join('\r\n')
}

async function handle(req, res) {
  const url = new URL(req.url, 'http://x')
  const path = url.pathname.slice(5)
  const q = Object.fromEntries(url.searchParams)
  const send = (status, value, headers = {}) => { res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Cache-Control': 'no-store', ...headers }); res.end(value === undefined ? '' : JSON.stringify(value)) }
  try {
    await wait(120)
    if (req.method !== 'GET' && req.headers['x-requested-with'] !== 'agenthub') throw new Fail(403, 'csrf', 'درخواست معتبر نیست.')
    let raw = ''
    for await (const c of req) raw += c
    const body = raw ? JSON.parse(raw) : {}
    const sid = /ah_session=([\w-]+)/.exec(req.headers.cookie ?? '')?.[1]
    if (path === 'auth/login') {
      const u = db.users.find((x) => x.username === body.username && x.isActive)
      if (!u || body.password !== (u.password ?? MOCK_PASSWORD)) throw new Fail(401, 'invalid_credentials', 'نام کاربری یا رمز درست نیست.')
      const token = randomUUID()
      db.sessions.set(token, u.id)
      return send(200, meOf(u, req.headers.host), { 'Set-Cookie': `ah_session=${token}; Path=/; HttpOnly; SameSite=Strict` })
    }
    if (path === 'auth/logout') { db.sessions.delete(sid); return send(204) }
    const me = db.users.find((u) => u.id === db.sessions.get(sid) && u.isActive)
    if (!me) throw new Fail(401, 'unauthorized', 'اول وارد شوید.')
    if (me.mustChangePassword && !['auth/me', 'auth/password'].includes(path)) throw new Fail(403, 'password_change_required', 'اول رمز را عوض کنید.')
    if (path === 'usage/export.csv' && me.role === 1) { res.writeHead(200, { 'Content-Type': 'text/csv; charset=utf-8' }); return res.end(csv(q)) }
    for (const r of routes) {
      const m = r.method === req.method && r.re.exec(path)
      if (!m) continue
      if (r.admin && me.role !== 1) throw new Fail(403, 'forbidden', 'این بخش فقط برای مدیر است.')
      const out = await r.fn({ me, body, q, p: m.slice(1), host: req.headers.host })
      return out === undefined ? send(204) : send(200, out)
    }
    throw new Fail(404, 'not_found', 'این نشانی وجود ندارد.')
  } catch (e) {
    if (!(e instanceof Fail)) console.error(e)
    send(e.status ?? 500, { error: e.code ?? 'mock_error', message: e.message })
  }
}

/** The policy the panel has to live under. Applied to the built files in `preview:mock`. */
const CSP = "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'"

export function mockApi() {
  const use = (server, csp) => {
    server.middlewares.use((req, res, next) => {
      if (csp) res.setHeader('Content-Security-Policy', CSP)
      if (req.url.startsWith('/api/')) return handle(req, res)
      if (req.url.startsWith('/mock-workspace')) { res.setHeader('Content-Type', 'text/plain; charset=utf-8'); return res.end('Mock workspace') }
      next()
    })
  }
  return { name: 'agenthub-mock', configureServer: (s) => use(s, false), configurePreviewServer: (s) => use(s, true) }
}
