// Believable in-memory data for `npm run dev:mock`. Nothing here is real.
import { randomBytes } from 'node:crypto'

/** Every mock account signs in with this. */
export const MOCK_PASSWORD = 'mock-password'
const now = () => new Date()
const ago = (min) => new Date(Date.now() - min * 60000).toISOString()

let seed = 7
const rnd = () => ((seed = (seed * 1103515245 + 12345) % 2147483648) / 2147483648)
const around = (v, spread = 0.5) => v * (1 - spread + rnd() * spread * 2)

const GB = 1024
const user = (id, username, displayName, groupId, more = {}) => ({
  id, username, displayName, role: 0, isActive: true, groupId, maxConcurrentRequests: 4, createdUtc: ago(60 * 24 * (120 - id * 6)), lastLoginUtc: ago(37 * id * id),
  workspace: { enabled: true, cpuLimit: 1.5, memoryMb: 3 * GB, state: 'stopped' }, mustChangePassword: false, ...more,
})
export const db = {
  settings: { timeZone: 'Asia/Tehran', monthCalendar: 'gregorian', weekStart: 6, idleStopMinutes: 120, maxRunningWorkspaces: 0, globalMaxConcurrentRequests: 40, queueWaitSeconds: 60 },
  groups: [{ id: 1, name: 'برنامه‌نویس‌ها' }, { id: 2, name: 'محتوا و پشتیبانی' }, { id: 3, name: 'طراحی' }],
  users: [
    user(1, 'admin', 'مدیر سیستم', null, { role: 1, lastLoginUtc: ago(4) }),
    user(2, 'sara', 'سارا محمدی', 1, { workspace: { enabled: true, cpuLimit: 2, memoryMb: 4 * GB, state: 'running' } }),
    user(3, 'reza', 'رضا کریمی', 1, { workspace: { enabled: true, cpuLimit: 2, memoryMb: 4 * GB, state: 'running' } }),
    user(4, 'maryam', 'مریم احمدی', 1),
    user(5, 'ali-h', 'علی حسینی', 1, { workspace: { enabled: true, cpuLimit: 1.5, memoryMb: 3 * GB, state: 'starting' } }),
    user(6, 'negar', 'نگار صالحی', 3, { workspace: { enabled: true, cpuLimit: 1, memoryMb: 2 * GB, state: 'running' } }),
    user(7, 'farhad', 'فرهاد نیک‌پور', 2),
    user(8, 'nima', 'نیما راد', 2, { mustChangePassword: true, lastLoginUtc: null, workspace: { enabled: true, cpuLimit: 1, memoryMb: 2 * GB, state: 'missing' } }),
    user(9, 'old-intern', 'کارآموز قبلی', null, { isActive: false, workspace: { enabled: false, cpuLimit: 1, memoryMb: 2 * GB, state: 'missing' } }),
  ],
  devices: [],
  connections: [
    { id: 1, name: 'Anthropic اصلی', provider: 1, baseUrl: 'https://api.anthropic.com', keyHint: 'sk-ant-…9fQA', priority: 10, enabled: true, modelPatterns: 'claude-*', modelMap: {}, groupId: null, priceMultiplier: 1, cooldownUntilUtc: null, lastError: null, lastErrorUtc: null },
    { id: 2, name: 'OpenRouter پشتیبان', provider: 1, baseUrl: 'https://openrouter.ai/api', keyHint: 'sk-or-…71cd', priority: 50, enabled: true, modelPatterns: '*', modelMap: { 'claude-sonnet-5-6': 'anthropic/claude-sonnet-5.6', 'claude-opus-5-6': 'anthropic/claude-opus-5.6' }, groupId: null, priceMultiplier: 1.05, cooldownUntilUtc: new Date(Date.now() + 9 * 60000).toISOString(), lastError: '429 rate limited, retry-after 600', lastErrorUtc: ago(1) },
    { id: 3, name: 'OpenAI', provider: 2, baseUrl: 'https://api.openai.com', keyHint: 'sk-…Zk02', priority: 10, enabled: true, modelPatterns: '*', modelMap: {}, groupId: null, priceMultiplier: 1, cooldownUntilUtc: null, lastError: '503 upstream overloaded', lastErrorUtc: ago(60 * 7) },
    { id: 4, name: 'Gemini', provider: 3, baseUrl: 'https://generativelanguage.googleapis.com', keyHint: 'AIza…p1w', priority: 10, enabled: true, modelPatterns: 'gemini-*', modelMap: {}, groupId: null, priceMultiplier: 1, cooldownUntilUtc: null, lastError: null, lastErrorUtc: null },
    { id: 5, name: 'فروشندهٔ دوم', provider: 1, baseUrl: 'https://api.reseller.example', keyHint: 'rs_…88', priority: 80, enabled: false, modelPatterns: 'claude-sonnet-*, claude-haiku-*', modelMap: {}, groupId: 2, priceMultiplier: 0.8, cooldownUntilUtc: null, lastError: '401 invalid key', lastErrorUtc: ago(60 * 24 * 6) },
  ],
  limits: [
    { id: 1, scope: 0, scopeId: null, provider: null, modelPattern: '*', mode: 1, metric: 1, window: 2, amount: 25, enabled: true, note: null },
    { id: 2, scope: 1, scopeId: 1, provider: 1, modelPattern: 'claude-opus-*', mode: null, metric: 2, window: 1, amount: 9000000, enabled: true, note: 'مدل گران؛ فقط برای کارهای سخت' },
    { id: 3, scope: 1, scopeId: 2, provider: 1, modelPattern: 'claude-opus-*', mode: null, metric: 3, window: 4, amount: 0, enabled: true, note: null },
    { id: 4, scope: 2, scopeId: 3, provider: null, modelPattern: '*', mode: 1, metric: 1, window: 4, amount: 180, enabled: true, note: null },
    { id: 5, scope: 3, scopeId: 11, provider: 1, modelPattern: '*', mode: 2, metric: 2, window: 3, amount: 120000000, enabled: true, note: 'سیستم خانه، حساب شخصی' },
    { id: 6, scope: 0, scopeId: null, provider: 2, modelPattern: '*', mode: null, metric: 3, window: 1, amount: 400, enabled: false, note: null },
  ].map((r) => ({ ...r, createdUtc: ago(60 * 24 * 20) })),
  prices: [
    [1, 'claude-opus-5-6', 4, 20, 0.2, 5, 8, true], [1, 'claude-opus-5-5', 4, 20, 0.2, 5, 8, true], [1, 'claude-opus-5', 5, 25, 0.5, 6.25, 10, true],
    [1, 'claude-sonnet-5-6', 2, 10, 0.1, 2.5, 4, true], [1, 'claude-sonnet-5-5', 2, 10, 0.1, 2.5, 4, true], [1, 'claude-haiku-5-5', 0.1, 0.5, 0.01, 0.125, 0.2, true], [1, 'claude-haiku-4-5', 1, 5, 0.1, 1.25, 2, true],
    [2, 'gpt-example', 2.5, 15, 0.25, 0, 0, false], [3, 'gemini-example-pro', 2, 12, 0.2, 0, 0, false],
  ].map(([provider, modelPattern, inputPerM, outputPerM, cacheReadPerM, cacheWritePerM, cacheWrite1hPerM, confirmed], i) => ({ id: i + 1, provider, modelPattern, inputPerM, outputPerM, cacheReadPerM, cacheWritePerM, cacheWrite1hPerM, confirmed })),
  audit: [],
  usage: [],
  sessions: new Map(),
}
// Live numbers as the runner gives them: null until measured, and only disk for a workspace that is off.
const DISK = { 1: 820, 2: 6300, 3: 14200, 4: 410, 7: 96 }
export const live = (u) => {
  const on = u.workspace?.state === 'running'
  return { cpuPercent: on ? 8 + u.id * 6.4 : null, memoryUsedMb: on ? 640 + u.id * 390 : null, diskUsedMb: DISK[u.id] ?? null }
}
export const newKey = () => 'ahk_' + randomBytes(32).toString('base64url')
let nextId = 100
export const id = () => ++nextId
const device = (did, userId, kind, name, own = false, seen = 30) => ({ id: did, userId, kind, name, keyPrefix: newKey().slice(0, 10), allowApiPool: true, allowOwnSubscription: own, isActive: true, createdUtc: ago(60 * 24 * 40), lastSeenUtc: seen == null ? null : ago(seen) })
db.devices = [...db.users.map((u) => device(u.id, u.id, 1, 'workspace', false, u.lastLoginUtc ? 12 * u.id : null)), device(11, 1, 2, 'PC خانه', true, 95), device(12, 1, 2, 'لپ‌تاپ دفتر', true, 2900)]

// ---- usage: one record per user, device, model, mode and day ----
const cost = (provider, model, t) => {
  const p = db.prices.find((x) => x.provider === provider && new RegExp('^' + x.modelPattern.replace(/\*/g, '.*') + '$').test(model))
  return p ? (t.inputTokens * p.inputPerM + t.outputTokens * p.outputPerM + t.cacheReadTokens * p.cacheReadPerM + t.cacheWriteTokens * p.cacheWritePerM) / 1e6 : null
}
const MIX = [
  [1, 1, 1, 'claude-sonnet-5-6', 1, 1, 0.3], [2, 2, 1, 'claude-opus-5-6', 1, 1, 1], [2, 2, 1, 'claude-sonnet-5-6', 1, 1, 1.4], [2, 2, 1, 'claude-haiku-5-5', 1, 1, 0.5],
  [3, 3, 1, 'claude-opus-5-6', 1, 1, 0.8], [3, 3, 2, 'gpt-example', 3, 1, 1.1], [3, 3, 1, 'claude-sonnet-5-6', 2, 1, 0.6], [4, 4, 1, 'claude-sonnet-5-6', 1, 1, 0.9], [4, 4, 3, 'gemini-example-pro', 4, 1, 0.7],
  [5, 5, 1, 'claude-sonnet-5-6', 1, 1, 0.8], [5, 5, 2, 'gpt-example', 3, 1, 0.5], [5, 5, 2, 'gpt-example-preview', 3, 1, 0.12], [6, 6, 3, 'gemini-example-pro', 4, 1, 0.8], [6, 6, 1, 'claude-haiku-5-5', 1, 1, 0.4],
  [7, 7, 1, 'claude-haiku-5-5', 1, 1, 0.6], [1, 11, 1, 'claude-opus-5-6', null, 2, 1.2], [1, 11, 1, 'claude-sonnet-5-6', null, 2, 1], [1, 12, 2, 'gpt-example', null, 2, 0.4],
]
const zoneDay = (t) => new Intl.DateTimeFormat('en-CA', { timeZone: db.settings.timeZone }).format(t)
for (let d = 75; d >= 0; d--) {
  const at = new Date(Date.now() - d * 864e5)
  const weekend = at.getUTCDay() === 5 ? 0.15 : at.getUTCDay() === 4 ? 0.5 : 1
  for (const [userId, deviceId, provider, model, connectionId, mode, weight] of MIX) {
    if (rnd() < 0.18) continue
    const k = weight * weekend * around(1, 0.6) * (d === 0 ? 0.7 : 1)
    const requests = Math.max(1, Math.round(70 * k))
    const t = { inputTokens: Math.round(requests * around(2100)), outputTokens: Math.round(requests * around(1500)), cacheReadTokens: Math.round(requests * around(62000)), cacheWriteTokens: provider === 1 ? Math.round(requests * around(5200)) : 0 }
    const c = cost(provider, model, t)
    db.usage.push({ userId, deviceId, provider, model, connectionId, mode, at, day: zoneDay(at), requests, ...t, money: (c ?? 0) * (connectionId === 2 ? 1.05 : 1), unpricedRequests: c == null ? requests : 0, estimatedRequests: rnd() < 0.12 ? 1 + Math.floor(rnd() * 3) : 0 })
  }
}

const EMPTY = { requests: 0, inputTokens: 0, outputTokens: 0, cacheReadTokens: 0, cacheWriteTokens: 0, totalTokens: 0, costUsd: 0, subscriptionEquivalentUsd: 0, unpricedRequests: 0, estimatedRequests: 0 }
function group(records, keys) {
  const m = new Map()
  for (const r of records) {
    const label = keys(r)
    const key = JSON.stringify(label)
    if (!m.has(key)) m.set(key, { ...label, ...EMPTY })
    const o = m.get(key)
    for (const k of ['requests', 'inputTokens', 'outputTokens', 'cacheReadTokens', 'cacheWriteTokens', 'unpricedRequests', 'estimatedRequests']) o[k] += r[k]
    o.totalTokens += r.inputTokens + r.outputTokens + r.cacheReadTokens + r.cacheWriteTokens
    o[r.mode === 1 ? 'costUsd' : 'subscriptionEquivalentUsd'] += r.money
  }
  return [...m.values()]
}
const nameOf = (uid) => { const u = db.users.find((x) => x.id === uid); return { userId: uid, username: u?.username, displayName: u?.displayName } }
export function select(q) {
  const f = (k) => (q[k] ? +q[k] : null)
  return db.usage.filter((r) => (!q.from || r.at >= new Date(q.from)) && (!q.to || r.at < new Date(q.to)) && (!f('userId') || r.userId === f('userId')) && (!f('deviceId') || r.deviceId === f('deviceId')) && (!f('provider') || r.provider === f('provider')) && (!f('mode') || r.mode === f('mode')) && (!q.model || r.model === q.model) && (!f('groupId') || db.users.find((u) => u.id === r.userId)?.groupId === f('groupId')))
}
export function report(q) {
  const rows = select(q)
  return {
    totals: group(rows, () => ({}))[0] ?? { ...EMPTY },
    byUser: group(rows, (r) => nameOf(r.userId)),
    byModel: group(rows, (r) => ({ provider: r.provider, model: r.model, mode: r.mode })),
    byUserModel: group(rows, (r) => ({ ...nameOf(r.userId), provider: r.provider, model: r.model, mode: r.mode })),
    byDevice: group(rows, (r) => ({ ...nameOf(r.userId), deviceId: r.deviceId, deviceName: db.devices.find((d) => d.id === r.deviceId)?.name })),
    byConnection: group(rows, (r) => ({ connectionId: r.connectionId, connectionName: db.connections.find((c) => c.id === r.connectionId)?.name, provider: r.connectionId ? r.provider : null })),
    daily: group(rows, (r) => ({ day: r.day })).sort((a, b) => a.day.localeCompare(b.day)),
  }
}
const SPAN = { 1: 5 / 24, 2: 1, 3: 7, 4: 30 }
export function statesFor(uid) {
  const u = db.users.find((x) => x.id === uid)
  return db.limits.filter((r) => r.enabled && (r.scope === 0 || (r.scope === 1 && u?.groupId === r.scopeId) || (r.scope === 2 && r.scopeId === uid) || (r.scope === 3 && db.devices.find((d) => d.id === r.scopeId)?.userId === uid))).map((r) => {
    const days = SPAN[r.window]
    const start = new Date(Date.now() - (days < 1 ? 0.2 : days * 0.6) * 864e5)
    const re = new RegExp('^' + r.modelPattern.replace(/\*/g, '.*') + '$', 'i')
    const rows = db.usage.filter((x) => x.userId === uid && x.at >= start && (!r.provider || x.provider === r.provider) && (!r.mode || x.mode === r.mode) && (r.scope !== 3 || x.deviceId === r.scopeId) && re.test(x.model))
    const used = rows.reduce((s, x) => s + (r.metric === 1 ? x.money : r.metric === 3 ? x.requests : x.inputTokens + x.outputTokens + x.cacheReadTokens + x.cacheWriteTokens), 0)
    return { ruleId: r.id, scope: r.scope, provider: r.provider, modelPattern: r.modelPattern, mode: r.mode, metric: r.metric, window: r.window, amount: r.amount, used, windowStartUtc: start.toISOString(), resetsAtUtc: new Date(start.getTime() + days * 864e5).toISOString() }
  })
}
export function log(actorUserId, action, detail) {
  db.audit.unshift({ id: id(), atUtc: now().toISOString(), actorUserId, action, detail, ip: '192.0.2.10' })
}
const ACTIONS = [['user.create', 'nima'], ['limit.update', 'rule 2: amount 9000000'], ['connection.test', 'OpenRouter ok'], ['device.create', 'PC خانه (admin)'], ['settings.update', 'idleStopMinutes 60 -> 120'], ['auth.login', 'admin'], ['workspace.stop', 'maryam (idle)']]
for (let i = 0; i < 120; i++) {
  const [action, detail] = ACTIONS[i % ACTIONS.length]
  db.audit.push({ id: 5000 - i, atUtc: ago(20 + i * 190), actorUserId: action === 'workspace.stop' ? null : 1, action, detail, ip: action === 'workspace.stop' ? null : '192.0.2.10' })
}
