import { describe, expect, it } from 'vitest'
import { setup, TOOLS } from '../src/lib/snippets'

const base = 'https://hub.example.com/gw'
const key = 'ahk_test-Key_123'
const cases = TOOLS.flatMap(({ id: tool }) => [1, 2].flatMap((mode) => [true, false].map((win) => ({ tool, mode, win }))))
const files = (g) => g.steps.filter((s) => s.file)
const shell = (g) => g.steps.filter((s) => !s.file).map((s) => s.code).join('\n')

/** The little of TOML a config snippet may use. Throws on anything else, and on a key given twice. */
function toml(text) {
  const root = {}
  let at = root
  const value = (s) => {
    if (/^"[^"\\]*"$/.test(s)) return s.slice(1, -1)
    if (s === 'true' || s === 'false') return s === 'true'
    const inline = /^\{ (.*) \}$/.exec(s)
    if (inline) return Object.fromEntries(inline[1].split(', ').map((p) => pair(p)))
    throw new Error('not TOML: ' + s)
  }
  const pair = (line) => {
    const m = /^("[^"]+"|[A-Za-z0-9_-]+) = (.+)$/.exec(line)
    if (!m) throw new Error('not TOML: ' + line)
    return [m[1].replaceAll('"', ''), value(m[2])]
  }
  for (const line of text.split('\n')) {
    if (!line) continue
    const table = /^\[([A-Za-z0-9_.-]+)\]$/.exec(line)
    if (table) {
      at = table[1].split('.').reduce((o, k) => (o[k] ??= {}), root)
      if (Object.keys(at).length) throw new Error('table twice: ' + line)
      continue
    }
    const [k, v] = pair(line)
    if (k in at) throw new Error('key twice: ' + k)
    at[k] = v
  }
  return root
}

describe.each(cases)('$tool, mode $mode, windows $win', ({ tool, mode, win }) => {
  const g = setup({ tool, mode, win, base, key })
  const all = g.steps.map((s) => s.code).join('\n')

  it('is well formed', () => {
    expect(g.about).toBeTruthy()
    for (const s of files(g)) {
      expect(s.file).toMatch(win ? /^%USERPROFILE%\\[^/]+$/ : /^~\/[^\\]+$/)
      if (s.file.endsWith('.json')) expect(JSON.parse(s.code)).toBeTypeOf('object')
      else expect(toml(s.code)).toBeTypeOf('object')
    }
    for (const line of shell(g).split('\n').filter((l) => l.includes(key) || l.includes(base)))
      expect(line).toMatch(win ? /^\[Environment\]::SetEnvironmentVariable\("[A-Z_]+", "[^"]+", "User"\)$/ : /^export [A-Z_]+="[^"]+"$/)
  })
  it('sends the key and goes through the hub, or has no steps', () => {
    if (g.unsupported) return expect(g.steps).toEqual([])
    expect(all).toContain(key)
    expect(all).toContain(base + (mode === 2 ? '/sub/' : '/'))
  })
  if (mode === 2) {
    it('leaves the login of the owner alone', () => {
      // Any of these would replace the account of the person with the hub key.
      expect(all).not.toMatch(/ANTHROPIC_AUTH_TOKEN|ANTHROPIC_API_KEY|CLAUDE_CODE_OAUTH_TOKEN|OPENAI_API_KEY|GEMINI_API_KEY|AGENTHUB_KEY|env_key|bearer/i)
    })
  }
})

describe('Codex', () => {
  it.each(cases.filter((c) => c.tool === 'codex'))('mode $mode, windows $win', ({ mode, win }) => {
    const config = toml(files(setup({ tool: 'codex', mode, win, base, key }))[0].code)
    const provider = config.model_providers[config.model_provider]
    expect(provider.supports_websockets).toBe(false)
    expect(config.features.enable_request_compression).toBe(false)
    expect(provider.wire_api).toBe('responses')
    if (mode === 1) expect(provider).toMatchObject({ base_url: base + '/openai/v1', env_key: 'AGENTHUB_KEY' })
    else expect(provider).toMatchObject({ base_url: base + '/sub/codex', requires_openai_auth: true, http_headers: { 'X-AgentHub-Key': key } })
  })
})

describe('Claude Code', () => {
  const env = (mode) => JSON.parse(files(setup({ tool: 'claude', mode, win: false, base, key }))[0].code).env
  it('uses the hub key as its token with the API', () => expect(env(1)).toEqual({ ANTHROPIC_BASE_URL: base + '/anthropic', ANTHROPIC_AUTH_TOKEN: key }))
  it('only adds a header with an own subscription', () => expect(env(2)).toEqual({ ANTHROPIC_BASE_URL: base + '/sub/anthropic', ANTHROPIC_CUSTOM_HEADERS: 'X-AgentHub-Key: ' + key }))
})

it('says that an own Google login does not pass the hub', () => expect(setup({ tool: 'antigravity', mode: 2, win: true, base, key }).unsupported).toBe(true))
