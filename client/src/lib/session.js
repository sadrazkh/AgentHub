import { reactive } from 'vue'
import { api } from './api'
import { zone } from './format'

export const session = reactive({ me: null, checked: false })
export const isAdmin = () => session.me?.role === 1

export async function loadMe() {
  try {
    setMe(await api.get('auth/me'))
    session.checked = true
  } catch (e) {
    session.me = null
    // Only a clear "not signed in" ends the check; a dead server should be retried.
    if (e.status === 401) session.checked = true
    else throw e
  }
}

export function setMe(me) {
  session.me = me
  applyZone(me)
}
/** "Today" and "this month" follow the hub's own zone and calendar. */
export function applyZone(s) {
  zone.timeZone = s.timeZone
  zone.monthCalendar = s.monthCalendar
  zone.weekStart = s.weekStart
}
export function clearSession() {
  session.me = null
  session.checked = true
}
