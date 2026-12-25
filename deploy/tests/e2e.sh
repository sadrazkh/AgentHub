#!/bin/bash
# Installs AgentHub on this machine and uses it, with a stand-in for the model services. Needs root, Docker, and
# ports 80 and 443. For a throwaway machine only: it installs into this folder and leaves everything running.
set -Eeuo pipefail

DEPLOY="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
HUB=https://hub.localhost
WORK=https://code.localhost
WORKDIR="$(mktemp -d)"
trap 'rm -rf -- "$WORKDIR"' EXIT
trap 'echo "Stopped at line $LINENO." >&2' ERR
cd "$WORKDIR"

[ ! -e "$DEPLOY/.env" ] || { echo "AgentHub is already installed here; this test is for an empty machine." >&2; exit 1; }
ok() { printf '  ok    %s\n' "$1"; }
fail() { printf '  FAIL  %s\n' "$1" >&2; exit 1; }
has() { if grep -q -- "$2" <<<"$3"; then ok "$1"; else printf '%s\n' "$3" | tail -n 20 >&2; fail "$1"; fi; }
api() { # JAR METHOD PATH [BODY]
  curl -ksS --fail-with-body -b "$1" -c "$1" -X "$2" -H 'X-Requested-With: agenthub' -H 'Content-Type: application/json' ${4:+-d "$4"} "$HUB/api/$3"
}
inside() { timeout 120 docker exec "ah-ws-$1" bash -lc "cd ~/projects && $2" </dev/null 2>&1; }
start_workspace() { # JAR USER
  local state=""
  api "$1" POST workspace/start >/dev/null
  for _ in $(seq 90); do
    state="$(api "$1" GET workspace)"
    ! grep -q '"state":"running"' <<<"$state" || break
    sleep 1
  done
  has "workspace of $2 runs" '"state":"running"' "$state"
}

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
  start_workspace "$user.jar" "$user"
done

echo "Workspace in the browser"
open_url() { api sara.jar POST "workspace/open$1" | sed -n 's/.*"url":"\([^"]*\)".*/\1/p'; }
# The work host keeps a value in this browser and sends it to the panel, which gives a ticket for this browser only.
back="$(curl -ksS -b work.jar -c work.jar -o /dev/null -w '%{redirect_url}' "$(open_url '')")"
has "the work host asks the panel" "^$HUB/open?state=." "$back"
url="$(open_url "?state=${back#*state=}")"
for _ in $(seq 10); do # the hub's own waiting page is also a 200
  page="$(curl -ksSL -b work.jar -c work.jar -w '\nstatus=%{http_code} type=%{content_type} url=%{url_effective}\n' "$url")"
  ! grep -q "url=$WORK/pair" <<<"$page" || break
  url="$WORK/__hub/enter" # the ticket works once; the cookie is there now
  sleep 2
done
has "opens T3 Code" "status=200 type=text/html.* url=$WORK/pair" "$page"
has "stays open" 'status=200' "$(curl -ksS -b work.jar -o /dev/null -w 'status=%{http_code}' "$WORK/")"
has "is closed without a sign-in" 'status=\(302\|303\|401\|403\)' "$(curl -ksS -o /dev/null -w 'status=%{http_code}' "$WORK/")"

has "T3 Code answers" environmentId "$(inside sara 'curl -s -m 5 http://127.0.0.1:3773/.well-known/t3/environment' || true)"
# T3 Code moves a key out of a settings file it accepts, and leaves a file it rejects as it is.
has "it accepted the prepared settings" accepted "$(inside sara '[ -s "$T3CODE_HOME/userdata/settings.json" ] && ! grep -qF "$(cat ~/.agenthub/key)" "$T3CODE_HOME/userdata/settings.json" && echo accepted' || true)"
has "programs run from /tmp" runs "$(inside sara 'printf "#!/bin/sh\necho runs\n" >/tmp/x && chmod +x /tmp/x && /tmp/x' || true)"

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

echo "Network"
address="$(ip -4 route get 1.1.1.1 | sed -n 's/.* src \([0-9.]*\).*/\1/p')"
gateway="$(docker inspect -f '{{range .NetworkSettings.Networks}}{{.Gateway}}{{end}}' ah-ws-sara)"
server='require("http").createServer((_, reply) => reply.end("open")).listen(8099)'
docker run -d --name host-service --network host node:24-alpine node -e "$server" >/dev/null
docker run -d --name published-service -p 8098:8099 node:24-alpine node -e "$server" >/dev/null
sleep 3
for port in 8098 8099; do # without this the refusals below would prove nothing
  has "port $port of the server answers other containers" open "$(docker run --rm node:24-alpine wget -q -T 5 -O - "http://$address:$port/" 2>&1 || true)"
done
has "the internet is open" 200 "$(inside sara 'curl -s -m 20 -o /dev/null -w "%{http_code}" https://registry.npmjs.org/')"
has "a service on the server is closed" refused "$(inside sara "curl -s -m 5 http://$address:8099/ || echo refused")"
has "also through the workspace's gateway" refused "$(inside sara "curl -s -m 5 http://$gateway:8099/ || echo refused")"
has "another container's published port is closed" refused "$(inside sara "curl -s -m 5 http://$address:8098/ || echo refused")"
has "the cloud's metadata service is closed" refused "$(inside sara 'curl -s -m 5 http://169.254.169.254/ || echo refused')"
has "private addresses are closed" 'code 7' "$(inside sara 'curl -s -m 5 http://192.168.255.1/ || echo "code $?"')" # 7: refused at once, not timed out
has "the panel answers from inside" ok "$(inside sara "curl -ks -m 10 --resolve hub.localhost:443:$address https://hub.localhost/healthz || echo refused")"
"$DEPLOY/agenthub.sh" firewall
has "the rules are there once" '^1$' "$(iptables -S DOCKER-USER | grep -c AGENTHUB-FORWARD)"
docker rm -f host-service published-service >/dev/null

echo "Size of a home"
inside sara 'head -c 5000000 /dev/urandom > blob' >/dev/null
has "the runner can measure it" '^[1-9][0-9]*[[:space:]]' "$(docker exec agenthub-runner nice -n 19 ionice -t -c 3 du -s -x -B 1M -- /data/workspaces/sara/home 2>&1 || true)"

echo "Update"
"$DEPLOY/agenthub.sh" update --no-pull --no-backup --yes
start_workspace sara.jar sara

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
start_workspace again.jar sara
has "files survive" hello "$(inside sara 'cat note.txt')"
api admin2.jar POST auth/login '{"username":"admin","password":"admin-e2e-password"}' >/dev/null
has "usage survives" '"model":"gpt-5.5"' "$(api admin2.jar GET usage)"

echo "Docker restart"
iptables -F DOCKER-USER
systemctl restart docker
for _ in $(seq 30); do ! iptables -S DOCKER-USER | grep -q AGENTHUB-FORWARD || break; sleep 1; done
has "the network rules are back" AGENTHUB-FORWARD "$(iptables -S DOCKER-USER)"
for _ in $(seq 90); do [ "$(curl -ks -o /dev/null -w '%{http_code}' "$HUB/healthz")" != 200 ] || break; sleep 1; done
has "the panel is back" ok "$(curl -ksS "$HUB/healthz" || true)"

echo
echo "All passed."
docker stats --no-stream --format 'table {{.Name}}\t{{.CPUPerc}}\t{{.MemUsage}}'
