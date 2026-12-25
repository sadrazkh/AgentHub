export const PROVIDER = { 1: 'Anthropic', 2: 'OpenAI', 3: 'Gemini' }
export const MODE = { 1: 'API سازمان', 2: 'اشتراک شخصی' }
export const ROLE = { 0: 'کارمند', 1: 'مدیر' }
export const METRIC = { 1: 'دلار', 2: 'توکن', 3: 'درخواست' }
export const WINDOW = { 1: 'هر ۵ ساعت', 2: 'هر روز', 3: 'هر هفته', 4: 'هر ماه' }
export const DEVICE_KIND = { 1: 'فضای کاری', 2: 'سیستم شخصی' }
export const WS_STATE = {
  running: { text: 'روشن', tone: 'good' },
  starting: { text: 'در حال روشن‌شدن', tone: 'warn' },
  stopped: { text: 'خاموش', tone: 'idle' },
  unknown: { text: 'وضعیت نامشخص', tone: 'warn' },
  missing: { text: 'هنوز ساخته نشده', tone: 'idle' },
}
export const wsState = (s) => WS_STATE[s] ?? WS_STATE.unknown

export const TOKEN_KINDS = [
  { key: 'inputTokens', label: 'ورودی', color: 'var(--series-1)' },
  { key: 'outputTokens', label: 'خروجی', color: 'var(--series-2)' },
  { key: 'cacheReadTokens', label: 'خواندن کش', color: 'var(--series-3)' },
  { key: 'cacheWriteTokens', label: 'نوشتن کش', color: 'var(--series-4)' },
]

/** Case-insensitive glob, same meaning as the gateway's: * is any run, ? is one character. */
export function globMatch(pattern, text) {
  const re = pattern.trim().replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*').replace(/\?/g, '.')
  return new RegExp(`^${re}$`, 'i').test(text)
}
