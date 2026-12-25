import { reactive } from 'vue'
import { api } from './api'
import { zone } from './format'

export const session = reactive({ me: null, checked: false })
export const isAdmin = () => session.me?.role === 1

export async function loadMe() {
  try {
    session.me = await api.get('auth/me')
    session.checked = true
  } catch (e) {
    session.me = null
    // Only a clear "not signed in" ends the check; a dead server should be retried.
    if (e.status === 401) session.checked = true
    else throw e
  }
}

let zoneLoaded = false
/** Admin pages compute "today" and "this month" in the hub's own zone and calendar. */
export async function loadZone() {
  if (zoneLoaded || !isAdmin()) return
  try {
    applyZone(await api.get('settings'))
  } catch { /* defaults stay; the settings page shows the real error */ }
}
export function applyZone(s) {
  zone.timeZone = s.timeZone
  zone.monthCalendar = s.monthCalendar
  zone.weekStart = s.weekStart
  zoneLoaded = true
}
export function clearSession() {
  session.me = null
  session.checked = true
  zoneLoaded = false
}
