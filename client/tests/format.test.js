import { beforeEach, describe, expect, it } from 'vitest'
import { addDays, compact, dayFull, dayStart, daysBetween, exact, faNum, faPercent, fromJalali, memory, monthStart, rangeQuery, relative, toEn, toFa, toJalali, usd, usdExact, ymdOf, zone } from '../src/lib/format'

beforeEach(() => Object.assign(zone, { timeZone: 'Asia/Tehran', monthCalendar: 'gregorian', weekStart: 6 }))

describe('Jalali calendar', () => {
  it.each([
    ['2025-03-20', 1403, 12, 30], // leap year
    ['2025-03-21', 1404, 1, 1],
    ['2026-03-20', 1404, 12, 29],
    ['2026-03-21', 1405, 1, 1],
    ['2025-09-22', 1404, 6, 31],
    ['2025-09-23', 1404, 7, 1],
    ['2026-12-25', 1405, 10, 4],
  ])('%s', (ymd, y, m, d) => {
    expect(toJalali(ymd)).toEqual({ y, m, d })
    expect(fromJalali(y, m, d)).toBe(ymd)
  })
  it('goes there and back for every day of fourteen years', () => {
    for (let day = '2020-01-01'; day < '2034-01-01'; day = addDays(day, 1)) {
      const { y, m, d } = toJalali(day)
      expect(fromJalali(y, m, d)).toBe(day)
    }
  })
  it('has no 30 Esfand in a common year', () => expect(fromJalali(1404, 12, 30)).toBeNull())
  it('writes a day in full', () => expect(dayFull('2026-12-25')).toBe('جمعه ۴ دی ۱۴۰۵'))
})

describe('start of the month', () => {
  it('follows the calendar of the hub', () => {
    expect(monthStart('2026-12-25')).toBe('2026-12-01')
    zone.monthCalendar = 'jalali'
    expect(monthStart('2026-12-25')).toBe('2026-12-22')
    expect(monthStart('2026-12-22')).toBe('2026-12-22')
    expect(monthStart('2025-03-20')).toBe('2025-02-19')
  })
})

describe('days in the zone of the hub', () => {
  it.each([
    ['Asia/Tehran', '2025-04-01', '2025-03-31T20:30:00.000Z'],
    ['UTC', '2025-04-01', '2025-04-01T00:00:00.000Z'],
    ['America/New_York', '2025-01-01', '2025-01-01T05:00:00.000Z'],
    ['Europe/Berlin', '2025-03-30', '2025-03-29T23:00:00.000Z'], // clocks change later that day
    ['Europe/Berlin', '2025-03-31', '2025-03-30T22:00:00.000Z'],
    ['Europe/Berlin', '2025-10-27', '2025-10-26T23:00:00.000Z'],
    ['Africa/Cairo', '2025-04-25', '2025-04-24T22:00:00.000Z'], // midnight itself is skipped
  ])('%s %s', (tz, day, at) => expect(dayStart(day, tz).toISOString()).toBe(at))

  it('knows which day an instant belongs to', () => {
    expect(ymdOf('2025-03-31T20:29:59Z')).toBe('2025-03-31')
    expect(ymdOf('2025-03-31T20:30:00Z')).toBe('2025-04-01')
  })
  it('turns inclusive days into a half-open range', () => {
    expect(rangeQuery('2025-04-01', '2025-04-01')).toEqual({ from: '2025-03-31T20:30:00.000Z', to: '2025-04-01T20:30:00.000Z' })
    zone.timeZone = 'Europe/Berlin'
    const { from, to } = rangeQuery('2025-03-30', '2025-03-30')
    expect(new Date(to) - new Date(from)).toBe(23 * 3600e3)
  })
  it('counts days', () => {
    expect(addDays('2024-02-28', 2)).toBe('2024-03-01')
    expect(daysBetween('2024-02-28', '2024-03-01')).toBe(2)
  })
})

describe('numbers', () => {
  it.each([
    [undefined, '0'], [0, '0'], [999, '999'], [1000, '1K'], [1540, '1.5K'], [123_456, '123K'], [999_499, '999K'],
    [999_960, '1M'], [12_340_000, '12.3M'], [999_600_000, '1B'], [1_234_000_000, '1.23B'],
  ])('compact %s', (n, text) => expect(compact(n)).toBe(text))
  it.each([[0, '$0.00'], [null, '$0.00'], [0.004, '<$0.01'], [0.01, '$0.01'], [1234.5, '$1,234.50']])('usd %s', (n, text) => expect(usd(n)).toBe(text))
  it('keeps small money exact', () => expect(usdExact(0.000123)).toBe('$0.000123'))
  it('writes figures', () => {
    expect(exact(1234567)).toBe('1,234,567')
    expect(faNum(1234.5)).toBe('۱٬۲۳۴٫۵')
    expect(faPercent(0.804)).toBe('۸۰٪')
  })
  it('does not show an unknown size as zero', () => {
    expect(memory(null)).toBe('–')
    expect(memory(0)).toBe('0 MB')
    expect(memory(1536)).toBe('1.5 GB')
  })
  it('reads what people type', () => {
    expect(toEn('۱۲٬۳۴۵٫۶')).toBe('12,345.6')
    expect(toEn('٤٥')).toBe('45')
    expect(toFa(1405)).toBe('۱۴۰۵')
  })
})

it('says how long ago', () => {
  const now = Date.parse('2026-12-25T12:00:00Z')
  expect(relative(null, now)).toBe('هرگز')
  expect(relative(now - 5000, now)).toBe('همین حالا')
  expect(relative(now + 5000, now)).toBe('چند لحظه دیگر')
  expect(relative(now - 3 * 3600e3, now)).toBe('۳ ساعت پیش')
})
