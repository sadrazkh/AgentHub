#!/bin/bash
# Installs AgentHub on this machine and uses it, with a stand-in for the model services. Needs root, Docker, and
# ports 80 and 443. For a throwaway machine only: it installs into this folder and leaves everything running.
set -euo pipefail

DEPLOY="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
HUB=https://hub.localhost
WORK=https://code.localhost
WORKDIR="$(mktemp -d)"
trap 'rm -rf -- "$WORKDIR"' EXIT
cd "$WORKDIR"

[ ! -e "$DEPLOY/.env" ] || { echo "AgentHub is already installed here; this test is for an empty machine." >&2; exit 1; }
ok() { printf '  ok    %s\n' "$1"; }
fail() { printf '  FAIL  %s\n' "$1" >&2; exit 1; }
has() { if grep -q -- "$2" <<<"$3"; then ok "$1"; else printf '%s\n' "$3" | tail -n 20 >&2; fail "$1"; fi; }
api() { # JAR METHOD PATH [BODY]
  curl -ksS --fail-with-body -b "$1" -c "$1" -X "$2" -H 'X-Requested-With: agenthub' -H 'Content-Type: application/json' ${4:+-d "$4"} "$HUB/api/$3"
}
inside() { timeout 120 docker exec "ah-ws-$1" bash -lc "cd ~/projects && $2" </dev/null 2>&1; }

echo "Install"
"$DEPLOY/agenthub.sh" install --portal-host hub.localhost --work-host code.localhost | tee install.log
first="$(sed -n 's/^ *Password: *\([^ ]*\).*/\1/p' install.log)"
[ -n "$first" ] || fail "the first password is printed"
docker run -d --name fake-provider --network agenthub_edge -v "$DEPLOY/tests/fake-provider.mjs:/p.mjs:ro" node:24-alpine node /p.mjs >/dev/null
for _ in $(seq 30); do [ "$(curl -ks -o /dev/null -w '%{http_code}' "$HUB/healthz")" != 200 ] || break; sleep 1; done
has "the panel answers over TLS" '<div id="app"' "$(curl -ksS "$HUB/")"

echo "Panel"
api admin.jar POST auth/login "{\"username\":\"admin\",\"password\":\"$first\"}" >/dev/null
api admin.jar POST auth/password "{\"current\":\"$first\",\"next\":\"admin-e2e-password\"}" >/dev/null
number=0
for name in anthropic openai gemini; do
  number=$((number + 1))
  api admin.jar POST connections "{\"name\":\"$name\",\"provider\":$number,\"baseUrl\":\"http://fake-provider:8080\",\"apiKey\":\"provider-secret-$number\"}" >/dev/null
done
for user in sara reza; do
  api admin.jar POST users "{\"username\":\"$user\",\"displayName\":\"$user\",\"password\":\"first-password\",\"role\":0,\"workspace\":{\"enabled\":true,\"cpuLimit\":1,\"memoryMb\":2048}}" >/dev/null
  api "$user.jar" POST auth/login "{\"username\":\"$user\",\"password\":\"first-password\"}" >/dev/null
  api "$user.jar" POST auth/password '{"current":"first-password","next":"second-password"}' >/dev/null
  api "$user.jar" POST workspace/start >/dev/null
  for _ in $(seq 90); do
    state="$(api "$user.jar" GET workspace)"
    ! grep -q '"state":"running"' <<<"$state" || break
    sleep 1
  done
  has "workspace of $user runs" '"state":"running"' "$state"
done

echo "Workspace in the browser"
url="$(api sara.jar POST workspace/open | sed -n 's/.*"url":"\([^"]*\)".*/\1/p')"
page="$(curl -ksSL -b work.jar -c work.jar -w '\nstatus=%{http_code} type=%{content_type}\n' "$url")"
has "opens T3 Code" 'status=200 type=text/html' "$page"
has "stays open" 'status=200' "$(curl -ksS -b work.jar -o /dev/null -w 'status=%{http_code}' "$WORK/")"
has "is closed without a sign-in" 'status=\(302\|303\|401\|403\)' "$(curl -ksS -o /dev/null -w 'status=%{http_code}' "$WORK/")"

echo "CLIs"
has "Claude Code" PONG-CLAUDE "$(inside sara 'claude -p ping --model claude-sonnet-5-6' || true)"
has "Codex" PONG-CODEX "$(inside sara 'codex exec --skip-git-repo-check -m gpt-5.5 ping' || true)"
has "Antigravity" PONG-GEMINI "$(inside sara 'agy -p ping --print-timeout 60s' || true)"
sleep 2
usage="$(api admin.jar GET usage)"
for model in claude-sonnet-5-6 gpt-5.5 gemini; do has "usage of $model is recorded" "\"model\":\"$model" "$usage"; done
api admin.jar POST limits '{"scope":0,"provider":1,"modelPattern":"*","metric":1,"window":4,"amount":0,"enabled":true}' >/dev/null
has "a blocked model is refused" 'API Error' "$(inside sara 'claude -p ping --model claude-sonnet-5-6' || true)"

echo "Isolation"
[ "$(inside sara 'id -u')" -ge 1000 ] || fail "not root"
ok "not root"
has "no Docker socket" absent "$(inside sara '[ -e /var/run/docker.sock ] || echo absent')"
has "the runner is out of reach" blocked "$(inside sara 'curl -s -m 4 http://runner:8090/health || echo blocked')"
other="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}' ah-ws-reza)"
has "another workspace is out of reach" blocked "$(inside sara "curl -s -m 4 http://$other:3773/ || echo blocked")"
has "no provider key inside" none "$(inside sara '{ env; grep -rs provider-secret ~; } | grep -q provider-secret || echo none')"

echo "Backup and restore"
inside sara 'echo hello > note.txt' >/dev/null
export AGENTHUB_BACKUP_PASSPHRASE=e2e-test-passphrase
"$DEPLOY/agenthub.sh" backup "$WORKDIR/full.enc" --yes
"$DEPLOY/agenthub.sh" verify "$WORKDIR/full.enc"
"$DEPLOY/agenthub.sh" backup "$WORKDIR/online.enc" --online --yes
"$DEPLOY/agenthub.sh" restore "$WORKDIR/online.enc" --force --yes
"$DEPLOY/agenthub.sh" start
api again.jar POST auth/login '{"username":"sara","password":"second-password"}' >/dev/null
ok "accounts survive"
api again.jar POST workspace/start >/dev/null
for _ in $(seq 90); do ! api again.jar GET workspace | grep -q '"state":"running"' || break; sleep 1; done
has "files survive" hello "$(inside sara 'cat note.txt')"
api admin2.jar POST auth/login '{"username":"admin","password":"admin-e2e-password"}' >/dev/null
has "usage survives" '"model":"gpt-5.5"' "$(api admin2.jar GET usage)"

echo
echo "All passed."
docker stats --no-stream --format 'table {{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}'
