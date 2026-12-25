#!/bin/bash
set -euo pipefail

if [ ! -w "$HOME" ]; then
  echo "agenthub: $HOME is not writable by uid $(id -u). Its owner on the host does not match this workspace." >&2
  exit 1
fi
mkdir -p "$HOME/projects"
# Left behind by an agy that was killed.
rm -rf -- "$HOME/.cache/agy-tmp" || true
mkdir -p "$HOME/.cache/agy-tmp" || echo "agenthub: $HOME/.cache/agy-tmp could not be made; agy may not start" >&2
python3 -I /usr/local/lib/agenthub/seed-home.py

cd "$HOME/projects"
exec t3 serve --host 0.0.0.0 --port 3773 --base-dir "$T3CODE_HOME" "$HOME/projects"
