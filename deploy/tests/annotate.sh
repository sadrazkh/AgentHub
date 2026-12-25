#!/bin/bash
# After a failed CI run: shows the end of each log as an annotation, which can be read without opening the full log.
# Usage: annotate.sh LOG...   Extra lines about the containers are added when Docker is there.
set -uo pipefail

note() { # TITLE TEXT
  local text
  text="$(tail -c 3500 <<<"$2")"
  text="${text//'%'/%25}"
  text="${text//$'\r'/}"
  printf '::error title=%s::%s\n' "$1" "${text//$'\n'/%0A}"
}

for file in "$@"; do [ ! -s "$file" ] || note "$(basename -- "$file")" "$(sed 's/\x1b\[[0-9;]*[A-Za-z]//g' "$file" | tail -n 60)"; done
[ -z "$(command -v docker)" ] || [ "${1##*/}" != e2e.log ] || {
  note containers "$(docker ps -a --format '{{.Names}}: {{.Status}}'; iptables -S 2>&1 | grep -i agenthub; systemctl status --no-pager agenthub-firewall 2>&1 | tail -n 8)"
  for name in agenthub-hub agenthub-runner agenthub-caddy-1 ah-ws-sara; do note "$name" "$(docker logs --tail 40 "$name" 2>&1)"; done
}
exit 0
