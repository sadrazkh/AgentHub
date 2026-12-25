const SUMS = ['requests', 'inputTokens', 'outputTokens', 'cacheReadTokens', 'cacheWriteTokens', 'totalTokens', 'costUsd', 'subscriptionEquivalentUsd', 'unpricedRequests', 'estimatedRequests']

/** Totals and days of two reports whose ranges follow each other. */
export const joinReports = (a, b) => ({
  totals: Object.fromEntries(SUMS.map((k) => [k, (a.totals[k] ?? 0) + (b.totals[k] ?? 0)])),
  daily: [...a.daily, ...b.daily],
})
export const EMPTY_REPORT = { totals: {}, daily: [] }
