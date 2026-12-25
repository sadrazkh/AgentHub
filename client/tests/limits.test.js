import { describe, expect, it } from 'vitest'
import { amountText, iso, nearLimit, priceFor, ratioOf, ruleSentence } from '../src/lib/limits'
import { coverage, families, familyOf, globMatch } from '../src/lib/models'

const plain = (s) => s.replace(/[\u2066\u2069]/g, '')
const rule = (more) => ({ provider: null, modelPattern: '*', mode: null, metric: 1, window: 2, amount: 20, ...more })

describe('a rule as a sentence', () => {
  it.each([
    [rule(), 'هر کاربر در هر روز حداکثر $20.00 از همهٔ مدل‌ها روی هم استفاده می‌کند.'],
    [rule({ metric: 2, window: 1, amount: 9e6, modelPattern: 'claude-opus-*' }), 'هر کاربر در هر ۵ ساعت حداکثر 9M توکن از claude-opus-* استفاده می‌کند.'],
    [rule({ metric: 3, window: 4, amount: 1200, provider: 2, mode: 2 }), 'هر کاربر در هر ماه حداکثر 1,200 درخواست از همهٔ مدل‌های OpenAI روی هم استفاده می‌کند، فقط با اشتراک شخصی.'],
    [rule({ amount: 0, modelPattern: 'claude-opus-*' }), 'هر کاربر اجازهٔ استفاده از claude-opus-* را ندارد.'],
    [rule({ amount: 0, provider: 1 }), 'هر کاربر اجازهٔ استفاده از همهٔ مدل‌های Anthropic را ندارد.'],
  ])('%#', (r, text) => expect(plain(ruleSentence(r))).toBe(text))
  it('names the person', () => expect(ruleSentence(rule(), 'سارا')).toMatch(/^سارا در هر روز/))
  it('keeps Latin runs in order', () => expect(amountText(1, 5)).toBe(iso('$5.00')))
})

it('warns near the ceiling, but not about a closed model', () => {
  expect(nearLimit({ amount: 10, used: 7.9 })).toBe(false)
  expect(nearLimit({ amount: 10, used: 8 })).toBe(true)
  expect(nearLimit({ amount: 0, used: 0 })).toBe(false)
  expect(ratioOf({ amount: 0, used: 0 })).toBe(1)
})

describe('patterns mean what they mean in the gateway', () => {
  it.each([
    ['*', 'anything', true],
    ['claude-opus-5-6', 'claude-opus-5-6', true],
    ['claude-opus-5-6', 'claude-opus-5-5', false],
    ['claude-opus-5-6', 'CLAUDE-Opus-5-6', true],
    ['claude-opus-*', 'claude-opus-5-6', true],
    ['claude-opus-5', 'claude-opus-5-20260101', true], // dated snapshot
    ['claude-opus-5', 'claude-opus-5-2026-01-01', true],
    ['claude-opus-5', 'claude-opus-5-6', false],
    ['gpt-5.5', 'gpt-5x5', false], // a dot is a dot
    ['gpt-?.5', 'gpt-5.5', true],
    ['gpt-?.5', 'gpt-.5', false],
    ['*opus*', 'claude-opus-5', true],
  ])('%s on %s', (pattern, model, yes) => expect(globMatch(pattern, model)).toBe(yes))
})

describe('price of a model', () => {
  const prices = [
    { id: 1, provider: 1, modelPattern: 'claude-*' }, { id: 2, provider: 1, modelPattern: 'claude-opus-*' }, { id: 3, provider: 1, modelPattern: 'claude-opus-5-6' },
    { id: 4, provider: 2, modelPattern: '*' }, { id: 5, provider: 1, modelPattern: 'claude-opus-5-6*' }, { id: 6, provider: 1, modelPattern: '*?*?*haiku' }, { id: 7, provider: 1, modelPattern: '*-haiku' },
  ]
  it.each([[1, 'claude-opus-5-6', 3], [1, 'claude-opus-5-6-20260101', 3], [1, 'claude-opus-5-5', 2], [1, 'claude-sonnet-5', 1], [2, 'claude-opus-5-6', 4], [1, 'x-y-haiku', 7]])('%s %s', (provider, model, id) =>
    expect(priceFor(prices, provider, model).id).toBe(id))
  it('may be missing', () => expect(priceFor(prices, 3, 'gemini')).toBeUndefined())
})

describe('help with a pattern', () => {
  it.each([
    ['claude-opus-5-6', 'claude-opus-*'], ['claude-opus-5-*', 'claude-opus-*'], ['claude-opus-5-20260101', 'claude-opus-*'], ['gpt-6.2-sol', 'gpt-*-sol'], ['gpt-5.4', 'gpt-*'],
    ['gemini-3.5-flash-lite', 'gemini-*-flash-lite'], ['gemini-helium', null], ['o3-mini', null], ['*', null], ['claude-opus-*', 'claude-opus-*'],
  ])('family of %s', (model, family) => expect(familyOf(model)).toBe(family))

  const known = ['claude-opus-5-6', 'claude-opus-5-5', 'claude-haiku-5-5'].map((name) => ({ name, provider: 1 }))
  it('offers families that have several versions, and priced globs', () => {
    expect(families([...known, { name: 'gemini-*', provider: 3 }, { name: '*', provider: 2 }]).map((f) => f.name)).toEqual(['claude-opus-*', 'gemini-*'])
  })
  it('shows what one version leaves out', () => {
    const c = coverage('claude-opus-5-6', known)
    expect(c.hits.map((k) => k.name)).toEqual(['claude-opus-5-6'])
    expect(c.wider).toBe('claude-opus-*')
    expect(c.missed.map((k) => k.name)).toEqual(['claude-opus-5-5'])
  })
  it('has nothing to add to a whole family', () => {
    expect(coverage('claude-opus-*', known)).toMatchObject({ wider: null, missed: [] })
    expect(coverage('', known).hits).toHaveLength(3)
  })
})
