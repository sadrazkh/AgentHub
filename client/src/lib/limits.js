import { compact, exact, usd } from './format'
import { MODE, PROVIDER, WINDOW, globMatch } from './labels'

/** Keeps a Latin run in order inside a Persian sentence. */
export const iso = (s) => `\u2066${s}\u2069`

export function amountText(metric, v) {
  if (metric === 1) return iso(usd(v))
  if (metric === 2) return `${iso(compact(v))} توکن`
  return `${iso(exact(v))} درخواست`
}

export function modelText(rule) {
  const p = rule.modelPattern || '*'
  if (p !== '*') return iso(p)
  return rule.provider ? `همهٔ مدل‌های ${iso(PROVIDER[rule.provider])} روی هم` : 'همهٔ مدل‌ها روی هم'
}

export function ruleSentence(rule, who = 'هر کاربر') {
  const mode = rule.mode ? `، فقط با ${MODE[rule.mode]}` : ''
  if (+rule.amount === 0) return `${who} اجازهٔ استفاده از ${modelText(rule).replace(' روی هم', '')} را ندارد${mode}.`
  return `${who} در ${WINDOW[rule.window]} حداکثر ${amountText(rule.metric, rule.amount)} از ${modelText(rule)} استفاده می‌کند${mode}.`
}

export const ratioOf = (s) => (s.amount > 0 ? s.used / s.amount : 1)
/** Rules people should look at: near or past the ceiling. A blocked model is a decision, not a warning. */
export const nearLimit = (s, from = 0.8) => s.amount > 0 && s.used / s.amount >= from

/** First match by longest pattern, as the gateway does. */
export const priceFor = (prices, provider, model) =>
  prices.filter((p) => p.provider === provider && globMatch(p.modelPattern, model)).sort((a, b) => b.modelPattern.length - a.modelPattern.length)[0]
