import { reactive } from 'vue'

/** Zone and calendar of the hub. Admin pages load the real values from settings. */
export const zone = reactive({ timeZone: 'Asia/Tehran', monthCalendar: 'gregorian', weekStart: 6 })

const FA = 'fa-IR-u-ca-persian'
const FA_DIGITS = '۰۱۲۳۴۵۶۷۸۹'
export const toFa = (s) => String(s ?? '').replace(/\d/g, (d) => FA_DIGITS[d])
/** Persian and Arabic digits to Latin, for anything a person types. */
export const toEn = (s) =>
  String(s ?? '')
    .replace(/[۰-۹]/g, (d) => d.charCodeAt(0) - 0x06f0)
    .replace(/[٠-٩]/g, (d) => d.charCodeAt(0) - 0x0660)
    .replace(/٫/g, '.')
    .replace(/[٬،]/g, ',')

const faInt = new Intl.NumberFormat('fa-IR', { maximumFractionDigits: 1 })
export const faNum = (n) => faInt.format(n ?? 0)
export const faPercent = (ratio) => `${faInt.format(Math.round((ratio || 0) * 100))}٪`

const enInt = new Intl.NumberFormat('en-US')
export const exact = (n) => enInt.format(n ?? 0)
const trim = (v) => (v >= 100 ? v.toFixed(0) : v.toFixed(1).replace(/\.0$/, ''))
export function compact(n) {
  const v = Math.abs(n ?? 0)
  if (v < 1000) return enInt.format(Math.round(n ?? 0))
  // Thresholds sit just under the next unit so 999,960 reads 1M, not 1000K.
  if (v < 999_500) return trim(n / 1e3) + 'K'
  if (v < 999_500_000) return trim(n / 1e6) + 'M'
  return +(n / 1e9).toFixed(2) + 'B'
}

const usd2 = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD' })
const usd6 = new Intl.NumberFormat('en-US', { style: 'currency', currency: 'USD', maximumFractionDigits: 6 })
export const usd = (n) => (n > 0 && n < 0.01 ? '<$0.01' : usd2.format(n ?? 0))
export const usdExact = (n) => usd6.format(n ?? 0)

export function memory(mb) {
  if (mb == null) return '–'
  return mb < 1024 ? `${Math.round(mb)} MB` : `${trim(mb / 1024)} GB`
}

// ---- dates ----
const cache = new Map()
function dtf(locale, opts) {
  const key = locale + JSON.stringify(opts)
  if (!cache.has(key)) cache.set(key, new Intl.DateTimeFormat(locale, opts))
  return cache.get(key)
}
const asDate = (v) => (v instanceof Date ? v : new Date(v))

export const dateTime = (v) =>
  v ? dtf(FA, { timeZone: zone.timeZone, day: 'numeric', month: 'long', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).format(asDate(v)) : '–'
export const dateTimeFull = (v) =>
  v ? dtf(FA, { timeZone: zone.timeZone, dateStyle: 'full', timeStyle: 'medium' }).format(asDate(v)) : ''
export const clock = (v) => dtf(FA, { timeZone: zone.timeZone, hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).format(asDate(v))

const rel = new Intl.RelativeTimeFormat('fa', { numeric: 'auto' })
export function relative(v, now = Date.now()) {
  if (!v) return 'هرگز'
  const s = (asDate(v).getTime() - now) / 1000
  const a = Math.abs(s)
  if (a < 45) return s <= 0 ? 'همین حالا' : 'چند لحظه دیگر'
  if (a < 3600) return rel.format(Math.round(s / 60), 'minute')
  if (a < 86400) return rel.format(Math.round(s / 3600), 'hour')
  if (a < 86400 * 45) return rel.format(Math.round(s / 86400), 'day')
  return rel.format(Math.round(s / 86400 / 30), 'month')
}

/** Offset of a zone at an instant, in ms. */
function offsetAt(t, tz) {
  const p = Object.fromEntries(
    dtf('en-US', { timeZone: tz, hourCycle: 'h23', year: 'numeric', month: 'numeric', day: 'numeric', hour: 'numeric', minute: 'numeric', second: 'numeric' })
      .formatToParts(t).map((x) => [x.type, +x.value]),
  )
  return Date.UTC(p.year, p.month - 1, p.day, p.hour, p.minute, p.second) - Math.floor(t / 1000) * 1000
}
/** Midnight of a yyyy-MM-dd day in the hub zone, as an instant. */
export function dayStart(ymd, tz = zone.timeZone) {
  const wall = Date.parse(ymd + 'T00:00:00Z')
  const first = wall - offsetAt(wall, tz)
  return new Date(wall - offsetAt(first, tz))
}
export const ymdOf = (v = Date.now(), tz = zone.timeZone) =>
  dtf('en-CA', { timeZone: tz, year: 'numeric', month: '2-digit', day: '2-digit' }).format(asDate(v))
export const addDays = (ymd, n) => new Date(Date.parse(ymd + 'T00:00:00Z') + n * 864e5).toISOString().slice(0, 10)
export const daysBetween = (a, b) => Math.round((Date.parse(b) - Date.parse(a)) / 864e5)

const utcDay = (ymd) => new Date(ymd + 'T12:00:00Z')
export const dayLabel = (ymd) => dtf(FA, { timeZone: 'UTC', day: 'numeric', month: 'long' }).format(utcDay(ymd))
export const dayShort = (ymd) => dtf(FA, { timeZone: 'UTC', day: 'numeric', month: 'numeric' }).format(utcDay(ymd))
export function dayFull(ymd) {
  const { y, d } = toJalali(ymd)
  const weekday = dtf('fa-IR', { timeZone: 'UTC', weekday: 'long' }).format(utcDay(ymd))
  return `${weekday} ${toFa(d)} ${JALALI_MONTHS[toJalali(ymd).m - 1]} ${toFa(y)}`
}

/** Jalali parts of a yyyy-MM-dd day, and back. */
export function toJalali(ymd) {
  const p = Object.fromEntries(
    dtf('en-US-u-ca-persian-nu-latn', { timeZone: 'UTC', year: 'numeric', month: 'numeric', day: 'numeric' }).formatToParts(utcDay(ymd)).map((x) => [x.type, parseInt(x.value, 10)]),
  )
  return { y: p.year, m: p.month, d: p.day }
}
export function fromJalali(y, m, d) {
  const offset = (m <= 7 ? (m - 1) * 31 : 186 + (m - 7) * 30) + d - 1
  for (const day of [20, 21, 19, 22]) {
    const ymd = new Date(Date.UTC(y + 621, 2, day) + offset * 864e5).toISOString().slice(0, 10)
    const j = toJalali(ymd)
    if (j.y === y && j.m === m && j.d === d) return ymd
  }
  return null // 30 Esfand of a common year
}
export const JALALI_MONTHS = ['فروردین', 'اردیبهشت', 'خرداد', 'تیر', 'مرداد', 'شهریور', 'مهر', 'آبان', 'آذر', 'دی', 'بهمن', 'اسفند']

/** First day of the current month in the calendar the hub's month limits follow. */
export function monthStart(ymd = ymdOf()) {
  return zone.monthCalendar === 'jalali' ? addDays(ymd, 1 - toJalali(ymd).d) : ymd.slice(0, 8) + '01'
}

/** Inclusive days -> half-open instants for the API. */
export const rangeQuery = (from, to) => ({ from: dayStart(from).toISOString(), to: dayStart(addDays(to, 1)).toISOString() })
