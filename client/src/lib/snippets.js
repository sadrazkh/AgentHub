/** Setup text for one device key. `win` switches shell syntax and paths. Base is `{portalUrl}/gw`. */
export const TOOLS = [
  { id: 'claude', label: 'Claude Code' },
  { id: 'codex', label: 'Codex' },
  { id: 'antigravity', label: 'Antigravity' },
]

const envCmd = (win, name, value) =>
  win ? `[Environment]::SetEnvironmentVariable("${name}", "${value}", "User")` : `export ${name}="${value}"`
const envWhere = (win) =>
  win ? 'در PowerShell اجرا کنید، بعد ترمینال را ببندید و دوباره باز کنید' : 'به انتهای ~/.bashrc یا ~/.zshrc اضافه کنید و ترمینال تازه باز کنید'
const home = (win, path) => (win ? '%USERPROFILE%\\' + path.replaceAll('/', '\\') : '~/' + path)
const json = (o) => JSON.stringify(o, null, 2)

// The hub reads each request to count it, so Codex must send it uncompressed.
const codexFeatures = '\n\n[features]\nenable_request_compression = false'

export function setup({ tool, mode, win, base, key }) {
  const own = mode === 2
  if (tool === 'claude') {
    const file = home(win, '.claude/settings.json')
    if (!own) {
      return {
        about: 'درخواست‌ها با API سازمان انجام می‌شود و هزینه‌اش پای سازمان است. ورود با حساب لازم نیست.',
        steps: [{ title: 'این را در فایل بگذارید؛ اگر فایل از قبل هست، فقط بخش env را به آن اضافه کنید', file, code: json({ env: { ANTHROPIC_BASE_URL: `${base}/anthropic`, ANTHROPIC_AUTH_TOKEN: key } }) }],
      }
    }
    return {
      about: 'Claude Code با اشتراک خود صاحب حساب کار می‌کند؛ هاب فقط مصرف را می‌شمارد و سقف را اعمال می‌کند.',
      steps: [
        { title: 'این را در فایل بگذارید؛ متغیر توکن نگذارید، وگرنه ورود با حساب کنار می‌رود', file, code: json({ env: { ANTHROPIC_BASE_URL: `${base}/sub/anthropic`, ANTHROPIC_CUSTOM_HEADERS: `X-AgentHub-Key: ${key}` } }) },
        { title: 'صاحب حساب روی همین سیستم وارد شود', code: 'claude auth login' },
      ],
    }
  }
  if (tool === 'codex') {
    const file = home(win, '.codex/config.toml')
    if (!own) {
      return {
        about: 'درخواست‌ها با API سازمان انجام می‌شود و هزینه‌اش پای سازمان است. ورود با حساب لازم نیست.',
        steps: [
          { title: 'خط model_provider باید بالای فایل و پیش از هر بخش [..] باشد؛ اگر بخش [features] از قبل هست، فقط خط زیرش را به آن اضافه کنید', file, code: `model_provider = "agenthub"\n\n[model_providers.agenthub]\nname = "AgentHub"\nbase_url = "${base}/openai/v1"\nwire_api = "responses"\nsupports_websockets = false\nenv_key = "AGENTHUB_KEY"${codexFeatures}` },
          { title: envWhere(win), code: envCmd(win, 'AGENTHUB_KEY', key) },
        ],
      }
    }
    return {
      experimental: true,
      about: 'Codex با اشتراک خود صاحب حساب کار می‌کند؛ هاب فقط مصرف را می‌شمارد و سقف را اعمال می‌کند.',
      steps: [
        { title: 'خط model_provider باید بالای فایل و پیش از هر بخش [..] باشد؛ اگر بخش [features] از قبل هست، فقط خط زیرش را به آن اضافه کنید', file, code: `model_provider = "agenthub"\n\n[model_providers.agenthub]\nname = "AgentHub"\nbase_url = "${base}/sub/codex"\nwire_api = "responses"\nsupports_websockets = false\nrequires_openai_auth = true\nhttp_headers = { "X-AgentHub-Key" = "${key}" }${codexFeatures}` },
        { title: 'صاحب حساب روی همین سیستم وارد شود', code: 'codex login' },
      ],
    }
  }
  if (own) {
    return {
      unsupported: true,
      about: 'مصرف Antigravity با ورود Google خود شخص از هاب عبور نمی‌کند؛ پس اینجا نه شمرده می‌شود و نه می‌شود برایش سقف گذاشت. برای کنترل مصرف، حالت API سازمان را انتخاب کنید.',
      steps: [],
    }
  }
  return {
    about: 'Antigravity با API سازمان کار می‌کند و هزینه‌اش پای سازمان است. ورود با حساب Google لازم نیست.',
    steps: [
      { title: 'این را در فایل بگذارید', file: home(win, '.gemini/antigravity-cli/settings.json'), code: json({ modelProvider: 'gemini' }) },
      { title: envWhere(win), code: envCmd(win, 'GEMINI_API_KEY', key) + '\n' + envCmd(win, 'GOOGLE_GEMINI_BASE_URL', `${base}/gemini`) },
    ],
  }
}
