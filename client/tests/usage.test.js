import { expect, it } from 'vitest'
import { EMPTY_REPORT, joinReports } from '../src/lib/usage'

it('joins the days that are over with today', () => {
  const past = { totals: { requests: 3, costUsd: 1.5, subscriptionEquivalentUsd: 0 }, daily: [{ day: '2026-12-01' }, { day: '2026-12-02' }] }
  const today = { totals: { requests: 2, costUsd: 0.25, subscriptionEquivalentUsd: 4 }, daily: [{ day: '2026-12-03' }] }
  const month = joinReports(past, today)
  expect(month.totals).toMatchObject({ requests: 5, costUsd: 1.75, subscriptionEquivalentUsd: 4, totalTokens: 0 })
  expect(month.daily.map((d) => d.day)).toEqual(['2026-12-01', '2026-12-02', '2026-12-03'])
  expect(joinReports(EMPTY_REPORT, today).totals.requests).toBe(2)
})
