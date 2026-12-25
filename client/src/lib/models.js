/** Model names and patterns. Matching has the same meaning as ModelPattern in AgentHub.Core. */
export const isGlob = (s) => /[*?]/.test(s)

function glob(pattern, text) {
  const re = pattern.trim().replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*+/g, '.*').replace(/\?/g, '.')
  return new RegExp(`^${re}$`, 'i').test(text)
}
const undated = (model) => model.replace(/(.)-20\d{2}-?\d{2}-?\d{2}$/, '$1')
/** Case-insensitive: * is any run, ? is one character. A dated snapshot also counts as its undated name. */
export const globMatch = (pattern, model) => glob(pattern, model) || glob(pattern, undated(model))

/** The pattern for every version of a model: claude-opus-5-6 -> claude-opus-*, gpt-6.2-sol -> gpt-*-sol. */
export function familyOf(model) {
  const words = undated(model).split('-').map((w) => (/[\d*?]/.test(w) ? '*' : w))
  if (words[0] === '*' || !words.includes('*')) return null
  return words.filter((w, i) => w !== '*' || words[i - 1] !== '*').join('-')
}

/** Patterns worth offering: families with more than one known version, and the globs that already have a price. */
export function families(known) {
  const models = known.filter((k) => !isGlob(k.name))
  const m = new Map()
  for (const k of known) {
    const name = isGlob(k.name) ? k.name : familyOf(k.name)
    if (!name || name === '*' || m.has(k.provider + name)) continue
    if (isGlob(k.name) || models.filter((x) => x.provider === k.provider && globMatch(name, x.name)).length > 1) m.set(k.provider + name, { name, provider: k.provider })
  }
  return [...m.values()]
}

/** What a pattern covers among known models, and what a wider one would add. */
export function coverage(pattern, models) {
  const p = pattern || '*'
  const hits = models.filter((k) => globMatch(p, k.name))
  const wider = p === '*' ? null : familyOf(p)
  if (!wider || wider === p) return { hits, wider: null, missed: [] }
  return { hits, wider, missed: models.filter((k) => globMatch(wider, k.name) && !globMatch(p, k.name)) }
}
