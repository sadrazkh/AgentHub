# Login shells reset PATH.
case ":$PATH:" in *":$HOME/.local/bin:"*) ;; *) PATH="$PATH:$HOME/.local/bin" ;; esac

# For `agy` in a terminal: it reads its key and endpoint only from the environment. T3 Code passes its own.
if [ -r "$HOME/.agenthub/key" ] && [ -n "${AGENTHUB_GATEWAY_URL:-}" ]; then
  GEMINI_API_KEY="$(cat "$HOME/.agenthub/key")"
  GOOGLE_GEMINI_BASE_URL="$AGENTHUB_GATEWAY_URL/gemini"
  export GEMINI_API_KEY GOOGLE_GEMINI_BASE_URL
fi
# On disk, as /tmp counts against the workspace's memory. Only for agy: other programs are faster in /tmp.
agy() { TMPDIR="$HOME/.cache/agy-tmp" command agy "$@"; }
