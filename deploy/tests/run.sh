#!/bin/bash
# Tests the scripts without Docker or a second server: docker, iptables, systemctl, ssh and rsync are stand-ins.
# Usage: deploy/tests/run.sh      (Linux, or Git Bash on Windows)
set -euo pipefail

HERE="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
DEPLOY="$(dirname -- "$HERE")"
PYTHON="$(command -v python3 || command -v python)"
"$PYTHON" -c '' 2>/dev/null || PYTHON="$(command -v python)" # Windows has a python3 that only opens the store
WORK="$(mktemp -d)"
trap 'rm -rf -- "$WORK"' EXIT
FAILED=0

ok() { printf '  ok    %s\n' "$1"; }
bad() { printf '  FAIL  %s\n' "$1"; FAILED=1; sed 's/^/        | /' "$WORK/out"; }
check() { local name="$1"; shift; if "$@"; then ok "$name"; else bad "$name"; fi; }
passes() { local name="$1"; shift; if "$@" >"$WORK/out" 2>&1; then ok "$name"; else bad "$name"; fi; }
refuses() { # NAME TEXT COMMAND...: fails, and says TEXT
  local name="$1" text="$2"; shift 2
  if "$@" >"$WORK/out" 2>&1; then bad "$name (it went through)"; elif grep -qF -- "$text" "$WORK/out"; then ok "$name"; else bad "$name (other message)"; fi
}

# --- stand-ins ---------------------------------------------------------------------------------

mkdir "$WORK/bin"
export STATE="$WORK/state" LOG="$WORK/log"
mkdir "$STATE"
cat >"$WORK/bin/docker" <<'EOF'
#!/bin/bash
# State per server: $STATE/$SERVER.services and .workspaces exist while those run.
server="${SERVER:-old}"
echo "$server docker $*" >>"$LOG"
case "$*" in
  "version"*) echo "${DOCKER_VERSION:-28.1.0}" ;;
  "compose version"*) echo 2.35.0 ;;
  "compose ps -q"*) [ ! -e "$STATE/$server.services" ] || echo c1 ;;
  "compose up"*) [ ! -e "$STATE/$server.broken" ] || exit 1; touch "$STATE/$server.services" ;;
  "compose stop"*) rm -f "$STATE/$server.services" ;;
  "ps -q --filter label"*) [ ! -e "$STATE/$server.workspaces" ] || printf 'w1\nw2\n' ;;
  "ps -q --filter name"*) [ ! -e "$STATE/$server.services" ] || echo c1 ;;
  "stop "*) rm -f "$STATE/$server.workspaces" ;;
  "start "*) touch "$STATE/$server.workspaces" ;;
  "inspect "*) echo healthy ;;
  "run "*)
    # The online copy: run the same python code on the mounted folders.
    for argument in "$@"; do
      case "$argument" in *:/hub) hub="${argument%:/hub}" ;; *:/out) out="${argument%:/out}" ;; esac
      code="$argument"
    done
    code="${code//\/hub\//$(native "$hub")/}"
    code="${code//\/out\//$(native "$out")/}"
    "$PYTHON" -I -c "import os
if not hasattr(os, 'chown'): os.chown = lambda *_: None
$code" ;;
esac
EOF
# The jumps to our chains are kept in $STATE/$SERVER.jumps, newest first, and the last rules in $STATE/$SERVER.rules.
cat >"$WORK/bin/iptables" <<'EOF'
#!/bin/bash
jumps="$STATE/${SERVER:-old}.jumps"
[ "$1" != -w ] || shift
case "$1 $2 $3" in
  "-n -L DOCKER-USER") [ ! -e "$STATE/no-docker-user" ] ;;
  "-C "*) shift; grep -qxF -- "$*" "$jumps" 2>/dev/null ;;
  "-I "*" 1") parent="$2"; shift 3; { echo "$parent $*"; cat "$jumps" 2>/dev/null; } >"$jumps.new"; mv "$jumps.new" "$jumps" ;;
  *) echo "iptables: not expected: $*" >&2; exit 2 ;;
esac
EOF
cat >"$WORK/bin/iptables-restore" <<'EOF'
#!/bin/bash
[ "$*" = "-w --noflush" ] && [ ! -e "$STATE/iptables-fails" ] || exit 1
cat >"$STATE/${SERVER:-old}.rules"
EOF
printf '#!/bin/bash\n[ "$1" != s_client ] || { [ ! -e "$STATE/no-tls" ]; exit; }\nexec "%s" "$@"\n' "$(command -v openssl)" >"$WORK/bin/openssl"
printf '#!/bin/bash\necho "systemctl $*" >>"$LOG"\n' >"$WORK/bin/systemctl"
printf '#!/bin/bash\n[ "$1" != -n ] || shift\nexec "$@"\n' >"$WORK/bin/sudo"
cat >"$WORK/bin/native" <<'EOF'
#!/bin/bash
if command -v cygpath >/dev/null; then cygpath -m "$1"; else printf '%s' "$1"; fi
EOF
# The other server is the folder $REMOTE on this machine: absolute paths of the installation are mapped into it.
cat >"$WORK/bin/ssh" <<'EOF'
#!/bin/bash
echo "ssh $*" >>"$LOG"
while [ $# -gt 0 ]; do case "$1" in -p | -o) shift 2 ;; *) break ;; esac; done
shift
export SERVER=new SSH_CONNECTION="1.1.1.1 1 203.0.113.7 22"
command="$*"
exec bash -c "${command//"$SITE"/"$REMOTE$SITE"}"
EOF
cat >"$WORK/bin/rsync" <<'EOF'
#!/bin/bash
echo "rsync $*" >>"$LOG"
dry=0
while [ $# -gt 2 ]; do case "$1" in -n) dry=1; shift ;; -e) shift 2 ;; *) shift ;; esac; done
from="${1%/}" to="$REMOTE${2#*:}"
to="${to%/}"
if [ "$dry" = 1 ]; then diff -rq "$from" "$to" || true; exit 0; fi
[ ! -e "$STATE/rsync-fails" ] || [ -e "$STATE/old.services" ] || exit 23
mkdir -p "$to"
(cd "$from" && tar --exclude=./deploy/data -cf - .) | tar -xf - -C "$to"
if [ -f "$to/deploy/.env" ]; then sed -i "s|^DATA_DIR=|DATA_DIR=$REMOTE|" "$to/deploy/.env"; fi
EOF
chmod +x "$WORK/bin/"*
export PYTHON PATH="$WORK/bin:$PATH" AGENTHUB_TEST=1 REMOTE="$WORK/remote" SITE="$WORK/site"
export AGENTHUB_BACKUP_PASSPHRASE="correct horse battery" AGENTHUB_BACKUP_DIR="$WORK/backups"
export AGENTHUB_SYSTEMD_RUN="$WORK/run-systemd" AGENTHUB_UNIT_DIR="$WORK/units"
mkdir "$AGENTHUB_SYSTEMD_RUN" "$AGENTHUB_UNIT_DIR"

new_site() { # FOLDER
  mkdir -p "$1/deploy"
  cp "$DEPLOY/agenthub.sh" "$DEPLOY/docker-compose.yml" "$DEPLOY/Caddyfile" "$1/deploy/"
}
contents() { (cd "$1" && find . -type f -print0 | sort -z | xargs -0 sha256sum); }

# --- the seeding of a home ----------------------------------------------------------------------

echo "Workspace home"
passes "seed-home.py" "$PYTHON" -I "$HERE/seed_test.py"

echo "Files"
passes "shell syntax" bash -n "$DEPLOY/agenthub.sh"
passes "shell syntax of the image" bash -n "$DEPLOY/workspace/entrypoint.sh"
passes "healthcheck syntax" bash -n "$DEPLOY/healthcheck.sh"
passes "policy.json and config.toml" "$PYTHON" -I -c '
import json, sys, tomllib
json.load(open(sys.argv[1], encoding="utf-8"))
tomllib.load(open(sys.argv[2], "rb"))' "$DEPLOY/workspace/etc/t3code/policy.json" "$DEPLOY/workspace/etc/codex/config.toml"
check "no Windows line endings" bash -c '! grep -rlI $'"'\\r'"' "$1" --include=* --exclude-dir=data' _ "$DEPLOY"

# --- install ------------------------------------------------------------------------------------

echo "Install"
AH="$SITE/deploy/agenthub.sh"
DATA="$SITE/deploy/data"
new_site "$SITE"
refuses "two equal host names" "must differ" "$AH" install --portal-host a.example.com --work-host a.example.com
DOCKER_VERSION=24.0.7 refuses "an old Docker" "Docker 25" "$AH" install --portal-host a.example.com --work-host b.example.com
check "nothing written after a refusal" test ! -e "$SITE/deploy/.env"
passes "installs" "$AH" install --portal-host hub.example.com --work-host code.example.com
PASSWORD="$(sed -n 's/^  Password:  \([0-9a-f]*\).*/\1/p' "$WORK/out")"
check "shows a password" test "${#PASSWORD}" = 24
check "does not keep the password" bash -c '! grep -q "$1" "$2"' _ "$PASSWORD" "$SITE/deploy/.env"
check "master key is 32 bytes" test "$(sed -n 's/^MASTER_KEY=//p' "$SITE/deploy/.env" | openssl base64 -d -A | wc -c)" = 32
refuses "a second install" "already installed" "$AH" install --portal-host a.example.com --work-host b.example.com

mv "$SITE/deploy/.env" "$WORK/finished.env"
touch "$STATE/old.broken"
refuses "an installation whose start fails" "" "$AH" install --portal-host hub.example.com --work-host code.example.com
rm "$STATE/old.broken"
passes "start finishes it" "$AH" start
check "and shows the password then" grep -qE '^  Password:  [0-9a-f]{24} ' "$WORK/out"
check "which is gone from .env" grep -qx 'BOOTSTRAP_ADMIN_PASSWORD=' "$SITE/deploy/.env"
passes "a normal start" "$AH" start
check "shows no password" bash -c '! grep -q Password "$1"' _ "$WORK/out"
mv "$WORK/finished.env" "$SITE/deploy/.env"

# --- network rules ------------------------------------------------------------------------------

echo "Network rules"
RULES="$STATE/old.rules" JUMPS="$STATE/old.jumps" UNIT="$AGENTHUB_UNIT_DIR/agenthub-firewall.service"
line_of() { grep -nxF -- "-A AGENTHUB-FORWARD $1" "$RULES" | cut -d : -f 1; }
check "one jump to each chain after several starts" test "$(cat "$JUMPS")" = "INPUT -i br-+ -s 10.213.0.0/16 -j AGENTHUB-INPUT
DOCKER-USER -i br-+ -s 10.213.0.0/16 -j AGENTHUB-FORWARD"
check "only our own chains are replaced" test "$(grep '^:' "$RULES")" = ":AGENTHUB-FORWARD - [0:0]
:AGENTHUB-INPUT - [0:0]"
check "the unit starts with Docker" grep -qx 'WantedBy=docker.service' "$UNIT"
check "and runs this copy" grep -qx "ExecStart=$SITE/deploy/agenthub.sh firewall" "$UNIT"
check "it was enabled once" test "$(grep -c 'systemctl enable agenthub-firewall.service' "$LOG")" = 1
check "DNS comes before the refusals" test "$(line_of "-p udp --dport 53 -j RETURN")" -lt "$(line_of "-d 169.254.0.0/16 -j REJECT")"
cp "$SITE/deploy/.env" "$WORK/before.env"
printf 'WORKSPACE_ALLOWED_PRIVATE_NETS=192.168.1.20, 10.0.5.0/24,nonsense\nWORKSPACE_SUBNET_POOL=10.99.0.0/16\n' >>"$SITE/deploy/.env"
passes "an allow list" "$AH" firewall
check "names what it skips" grep -q "'nonsense' is not a subnet" "$WORK/out"
check "allowed after metadata, before the private ranges" test "$(line_of "-d 169.254.0.0/16 -j REJECT")" -lt "$(line_of "-d 192.168.1.20 -j RETURN")" -a "$(line_of "-d 10.0.5.0/24 -j RETURN")" -lt "$(line_of "-d 10.0.0.0/8 -j REJECT")"
check "another subnet pool" grep -qxF -- "INPUT -i br-+ -s 10.99.0.0/16 -j AGENTHUB-INPUT" "$JUMPS"
mv "$WORK/before.env" "$SITE/deploy/.env"
rm "$JUMPS"
touch "$STATE/no-docker-user"
passes "Docker without DOCKER-USER" "$AH" firewall
check "uses FORWARD" grep -q '^FORWARD .* AGENTHUB-FORWARD$' "$JUMPS"
rm "$STATE/no-docker-user"
touch "$STATE/iptables-fails"
refuses "rules that cannot be set" "metadata service" "$AH" firewall
passes "AgentHub starts all the same" "$AH" start
check "with a warning" grep -q "^Warning: iptables refused" "$WORK/out"
rm "$STATE/iptables-fails"
rmdir "$AGENTHUB_SYSTEMD_RUN"
touch "$STATE/no-tls"
passes "a start without a certificate" env AGENTHUB_TLS_WAIT=1 "$AH" start
check "says that DNS may be missing" grep -q "has no certificate yet" "$WORK/out"
rm "$STATE/no-tls"
passes "a start without systemd" "$AH" start
check "says what to do after a reboot" grep -q "no systemd here" "$WORK/out"
mkdir "$AGENTHUB_SYSTEMD_RUN"

# --- backup and restore -------------------------------------------------------------------------

echo "Backup"
"$PYTHON" -c '
import sqlite3, sys
db = sqlite3.connect(sys.argv[1]); db.execute("create table t(x)"); db.execute("insert into t values (42)"); db.commit()' "$(native "$DATA/hub/hub.db")"
mkdir -p "$DATA/workspaces/ali/home/projects/پروژه" "$DATA/caddy/data"
echo 'code' >"$DATA/workspaces/ali/home/projects/پروژه/a b.txt"
head -c 300000 /dev/urandom >"$DATA/workspaces/ali/home/blob"
touch "$STATE/old.workspaces"
FILE="$WORK/b1.enc"
refuses "stopping without a yes" "confirmation needed" "$AH" backup "$FILE" </dev/null
AGENTHUB_BACKUP_PASSPHRASE=short refuses "a short passphrase" "12 characters" "$AH" backup "$FILE" --yes
: >"$LOG"
passes "backup" "$AH" backup "$FILE" --yes
check "stopped the hub, then the workspaces" bash -c 'grep -nE "compose stop|docker stop" "$1" | head -n 1 | grep -q "compose stop"' _ "$LOG"
check "everything runs again" test -e "$STATE/old.services" -a -e "$STATE/old.workspaces"
check "nothing readable inside" bash -c 'test -s "$1" && ! grep -aqE "MASTER_KEY|hub.db" "$1"' _ "$FILE"
check "no partial file left" test ! -e "$FILE.partial"
refuses "overwriting a backup" "already exists" "$AH" backup "$FILE" --yes
passes "verify" "$AH" verify "$FILE"
AGENTHUB_BACKUP_PASSPHRASE="wrong horse battery" refuses "a wrong passphrase" "cannot be read" "$AH" verify "$FILE"

SIZE="$(stat -c %s "$FILE")"
for place in 100 $((SIZE / 2)) $((SIZE - 40)); do
  cp "$FILE" "$WORK/bad.enc"
  printf '\x5a\xa5\x5a' | dd of="$WORK/bad.enc" bs=1 seek="$place" conv=notrunc status=none
  refuses "a change at byte $place" "Error:" "$AH" verify "$WORK/bad.enc"
done
head -c $((SIZE - 4096)) "$FILE" >"$WORK/bad.enc"
refuses "a truncated file" "Error:" "$AH" verify "$WORK/bad.enc"
cp "$FILE.sha256" "$WORK/bad.enc.sha256"
refuses "a file that differs from its .sha256" "does not match" "$AH" verify "$WORK/bad.enc"

passes "online backup" "$AH" backup "$WORK/online.enc" --online
check "online did not stop anything" bash -c '! tail -n 5 "$1" | grep -q " stop"' _ "$LOG"

echo "Rotation"
mkdir -p "$WORK/backups"
for day in 01 02 03; do touch "$WORK/backups/agenthub-online-202601$day-030000.tar.gz.enc"{,.sha256}; done
touch "$WORK/backups/agenthub-full-20250101-000000.tar.gz.enc"
passes "backup --keep 2" "$AH" backup --online --keep 2
check "keeps the newest two and other kinds" test "$(find "$WORK/backups" -name '*.enc' | wc -l)" -eq 3 -a -e "$WORK/backups/agenthub-online-20260103-030000.tar.gz.enc" -a -e "$WORK/backups/agenthub-full-20250101-000000.tar.gz.enc"

echo "Restore"
new_site "$WORK/second"
SECOND="$WORK/second/deploy"
refuses "a damaged backup" "Error:" "$SECOND/agenthub.sh" restore "$WORK/bad.enc"
check "nothing written from it" test ! -e "$SECOND/.env" -a ! -e "$SECOND/data"
passes "restore to an empty place" "$SECOND/agenthub.sh" restore "$FILE"
check "same files" test "$(contents "$DATA")" = "$(contents "$SECOND/data")"
check "same keys" test "$(sed -n 's/^MASTER_KEY=//p' "$SITE/deploy/.env")" = "$(sed -n 's/^MASTER_KEY=//p' "$SECOND/.env")"
check "its own data folder" grep -qx "DATA_DIR=$SECOND/data" "$SECOND/.env"
echo changed >"$SECOND/data/workspaces/ali/home/new.txt"
refuses "overwriting data" "--force" "$SECOND/agenthub.sh" restore "$FILE"
check "data still there" test -e "$SECOND/data/workspaces/ali/home/new.txt"
passes "restore --force, from the online backup" env SERVER=second "$SECOND/agenthub.sh" restore "$WORK/online.enc" --force --yes
check "old data kept aside" bash -c 'test -e "$1"/data.before-*/workspaces/ali/home/new.txt' _ "$SECOND"
check "new.txt is gone" test ! -e "$SECOND/data/workspaces/ali/home/new.txt"
check "the online copy of the database opens" "$PYTHON" -c '
import sqlite3, sys
sys.exit(sqlite3.connect(sys.argv[1]).execute("select x from t").fetchone() != (42,))' "$(native "$SECOND/data/hub/hub.db")"

# --- move ---------------------------------------------------------------------------------------

echo "Move"
TARGET=root@new.example.com
mkdir -p "$REMOTE$SITE"
echo x >"$REMOTE$SITE/someone-elses-file"
refuses "a folder with other things in it" "something other than AgentHub" "$AH" move "$TARGET" --yes
rm -r "$REMOTE"
touch "$STATE/rsync-fails"
refuses "a copy that fails after the stop" "copying failed" "$AH" move "$TARGET" --yes
check "this server runs again" test -e "$STATE/old.services" -a -e "$STATE/old.workspaces" -a ! -e "$SITE/deploy/MOVED"
rm "$STATE/rsync-fails"
refuses "data already on the target" "--overwrite-target" "$AH" move "$TARGET" --yes
touch "$STATE/new.broken"
refuses "a target that does not start" "did not start" "$AH" move "$TARGET" --yes --overwrite-target
check "this server runs again" test -e "$STATE/old.services" -a ! -e "$SITE/deploy/MOVED"
rm "$STATE/new.broken"
BEFORE="$(contents "$DATA")"
passes "move" "$AH" move "$TARGET" --port 2222 --yes --overwrite-target
check "prints the DNS records" bash -c 'grep -qE "hub.example.com +A +203.0.113.7" "$1" && grep -qE "code.example.com +A +203.0.113.7" "$1"' _ "$WORK/out"
check "uses the port" grep -q "ssh -p 2222" "$LOG"
check "the new server has the network rules" test -s "$STATE/new.rules"
check "new server runs, old one does not" test -e "$STATE/new.services" -a ! -e "$STATE/old.services" -a ! -e "$STATE/old.workspaces"
check "both hold the same data" test "$BEFORE" = "$(contents "$DATA")" -a "$BEFORE" = "$(contents "$REMOTE$DATA")"
refuses "starting the old one by mistake" "was moved to" "$AH" start
passes "going back with --force" "$AH" start --force

echo
if [ "$FAILED" = 0 ]; then echo "All passed."; else echo "Some tests failed."; exit 1; fi
