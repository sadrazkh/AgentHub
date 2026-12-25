#!/bin/bash
# Install, back up and move AgentHub. Run as root on the server: ./agenthub.sh help
set -euo pipefail

DEPLOY="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)"
ROOT="$(dirname -- "$DEPLOY")"
ENV_FILE="$DEPLOY/.env"
MOVED_FILE="$DEPLOY/MOVED"
HUB_UID=1654 # user of the .NET images
FIREWALL_UNIT="${AGENTHUB_UNIT_DIR:-/etc/systemd/system}/agenthub-firewall.service"
CIPHER=(-aes-256-cbc -pbkdf2 -iter 600000 -md sha256 -salt)

YES=0
TMP=""
RESTART_ON_FAILURE=0
STOPPED_WORKSPACES=()

say() { printf '%s\n' "$*"; }
step() { printf '\n==> %s\n' "$*"; }
warn() { printf 'Warning: %s\n' "$*" >&2; }
die() { printf 'Error: %s\n' "$*" >&2; exit 1; }

usage() {
  cat <<'EOF'
Usage: agenthub.sh COMMAND

  install [--portal-host NAME] [--work-host NAME] [--data-dir PATH]
  status
  start | stop
  firewall                       apply the network rules for workspaces again, as 'start' does
  build                          build the images without restarting anything
  update [--no-pull] [--no-backup]
  backup [FILE] [--online] [--keep N]
  verify FILE
  restore FILE [--force]
  move USER@HOST [--port N] [--overwrite-target] [--allow-arch-change]

Options for every command:
  --yes                    do not ask for confirmation
  --passphrase-file FILE   backup passphrase (or AGENTHUB_BACKUP_PASSPHRASE)
EOF
}

# --- small helpers -----------------------------------------------------------------------------

cleanup() {
  local code=$?
  trap - EXIT
  if [ "$code" -ne 0 ] && [ "$RESTART_ON_FAILURE" = 1 ]; then
    warn "failed; starting this server again"
    # A subshell, because a failure in there exits.
    (start_everything) || warn "could not start it: run '$DEPLOY/agenthub.sh start'"
  fi
  if [ -n "$TMP" ]; then rm -rf -- "$TMP"; fi
  exit "$code"
}

make_tmp() { [ -n "$TMP" ] || { TMP="$(mktemp -d "${TMPDIR:-/tmp}/agenthub.XXXXXX")"; chmod 700 "$TMP"; }; }

need() { command -v "$1" >/dev/null 2>&1 || die "'$1' is not installed"; }

need_root() { [ "${AGENTHUB_TEST:-0}" = 1 ] || [ "$(id -u)" = 0 ] || die "run this as root: homes belong to different users"; }

confirm() {
  [ "$YES" = 1 ] && return 0
  [ -t 0 ] || die "confirmation needed: $1 (use --yes in scripts)"
  local answer
  read -r -p "$1 [y/N] " answer
  case "$answer" in y | Y | yes) ;; *) die "cancelled" ;; esac
}

env_get() {
  [ -f "$ENV_FILE" ] || return 0
  sed -n "s/^$1=//p" "$ENV_FILE" | tail -n 1
}

env_set() { # NAME VALUE [FILE]
  local file="${3:-$ENV_FILE}" next
  next="$file.new"
  (umask 077 && { grep -v "^$1=" "$file" || true; } >"$next" && printf '%s=%s\n' "$1" "$2" >>"$next")
  mv -f -- "$next" "$file"
}

data_dir() {
  local dir
  dir="$(env_get DATA_DIR)"
  printf '%s' "${dir:-${AGENTHUB_DATA_DIR:-$DEPLOY/data}}"
}

compose() { (cd "$DEPLOY" && docker compose "$@"); }

need_installed() { [ -f "$ENV_FILE" ] || die "not installed here: $ENV_FILE is missing"; }

check_docker() {
  need docker
  local version
  version="$(docker version --format '{{.Server.Version}}' 2>/dev/null)" || die "Docker does not answer. Is it running?"
  [ "${version%%.*}" -ge 25 ] 2>/dev/null || die "Docker 25 or newer is needed (found $version)"
  docker compose version >/dev/null 2>&1 || die "the Docker Compose plugin is missing"
  case "$(docker info --format '{{.DockerRootDir}}' 2>/dev/null)" in
    /var/snap/*) die "Docker from snap cannot read $DEPLOY. Remove it and install Docker's own packages: https://docs.docker.com/engine/install/" ;;
  esac
}

workspace_ids() { docker ps -q --filter label=agenthub.workspace; }

wait_healthy() {
  local name state="" i
  for name in agenthub-runner agenthub-hub; do
    for ((i = 0; i < 90; i++)); do
      state="$(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{end}}' "$name" 2>/dev/null || true)"
      [ "$state" = healthy ] && break
      sleep 2
    done
    [ "$state" = healthy ] || die "$name did not become healthy. See: docker logs $name"
  done
}

# Caddy opens its port a moment before it can speak TLS, and the first certificate takes a while. Without a DNS record
# there is none, which is no reason to stop.
wait_https() {
  local name left="${AGENTHUB_TLS_WAIT:-30}"
  [ "$(env_get PUBLIC_SCHEME)" != http ] || return 0
  for name in "$(env_get PORTAL_HOST)" "$(env_get WORK_HOST)"; do
    while :; do
      ! timeout 5 openssl s_client -connect 127.0.0.1:443 -servername "$name" </dev/null >/dev/null 2>&1 || continue 2
      [ "$left" -gt 0 ] || break
      left=$((left - 1))
      sleep 1
    done
    warn "https://$name has no certificate yet. Its DNS record must point to this server, with ports 80 and 443 open. See: docker logs agenthub-caddy-1"
  done
}

# The hub goes first, or it would start workspaces again.
stop_everything() {
  local ids
  compose stop caddy hub runner
  ids="$(workspace_ids)"
  STOPPED_WORKSPACES=()
  if [ -n "$ids" ]; then
    mapfile -t STOPPED_WORKSPACES <<<"$ids"
    docker stop -t 20 "${STOPPED_WORKSPACES[@]}" >/dev/null
  fi
}

start_everything() {
  # A clone made under a strict umask: Caddy may not read files of another owner.
  chmod a+r "$DEPLOY/Caddyfile"
  apply_firewall && install_firewall_unit || true
  compose up -d --no-build
  wait_healthy
  wait_https
  # Only the ones this run stopped; the hub starts the others when their user comes back.
  if [ "${#STOPPED_WORKSPACES[@]}" -gt 0 ]; then
    docker start "${STOPPED_WORKSPACES[@]}" >/dev/null || warn "some workspaces did not start; the hub starts them on demand"
    STOPPED_WORKSPACES=()
  fi
}

# --- what workspaces may reach ------------------------------------------------------------------
#
# Agents run whatever a web page or a package talks them into, so a workspace gets the internet and the hub, but not the
# cloud's metadata service (it hands out credentials), this server's own services, or its private network. The hub is on
# the workspace's own bridge. DNS stays open everywhere: Docker asks the server's resolver from inside the container's
# network, and that resolver often has a private or link-local address. Workspace networks have no IPv6.

METADATA_NETS="169.254.0.0/16 168.63.129.16/32 100.100.100.200/32" # the last two: Azure and Alibaba
PRIVATE_NETS="10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 100.64.0.0/10"

subnet_ok() { [[ "$1" =~ ^([0-9]{1,3}\.){3}[0-9]{1,3}(/[0-9]{1,2})?$ ]]; }

firewall_rules() { # POOL [ALLOWED_NET...]
  local pool="$1" net
  shift
  # Naming a chain here empties it, and COMMIT replaces everything at once.
  cat <<EOF
*filter
:AGENTHUB-FORWARD - [0:0]
:AGENTHUB-INPUT - [0:0]
-A AGENTHUB-FORWARD -m conntrack --ctstate RELATED,ESTABLISHED -j RETURN
-A AGENTHUB-FORWARD -d $pool -j RETURN
-A AGENTHUB-FORWARD -p udp --dport 53 -j RETURN
-A AGENTHUB-FORWARD -p tcp --dport 53 -j RETURN
-A AGENTHUB-FORWARD -p tcp -m conntrack --ctstate DNAT --ctorigdstport 80 -j RETURN
-A AGENTHUB-FORWARD -p tcp -m conntrack --ctstate DNAT --ctorigdstport 443 -j RETURN
-A AGENTHUB-FORWARD -p udp -m conntrack --ctstate DNAT --ctorigdstport 443 -j RETURN
-A AGENTHUB-FORWARD -m conntrack --ctstate DNAT -j REJECT
EOF
  for net in $METADATA_NETS; do printf -- '-A AGENTHUB-FORWARD -d %s -j REJECT\n' "$net"; done
  for net in "$@"; do printf -- '-A AGENTHUB-FORWARD -d %s -j RETURN\n' "$net"; done
  for net in $PRIVATE_NETS; do printf -- '-A AGENTHUB-FORWARD -d %s -j REJECT\n' "$net"; done
  # Ports 80 and 443 here too: depending on its version, Docker passes them to Caddy through a process on the host.
  cat <<'EOF'
-A AGENTHUB-INPUT -m conntrack --ctstate RELATED,ESTABLISHED -j RETURN
-A AGENTHUB-INPUT -p udp --dport 53 -j RETURN
-A AGENTHUB-INPUT -p tcp --dport 53 -j RETURN
-A AGENTHUB-INPUT -p tcp --dport 80 -j RETURN
-A AGENTHUB-INPUT -p tcp --dport 443 -j RETURN
-A AGENTHUB-INPUT -p udp --dport 443 -j RETURN
-A AGENTHUB-INPUT -j REJECT
COMMIT
EOF
}

# Safe to repeat. Touches nothing but its own two chains and one jump to each.
apply_firewall() {
  local PATH="$PATH:/usr/sbin:/sbin" pool net allowed=() valid=() parent=FORWARD
  local open="workspaces can reach this server's own services, its private network and the cloud's metadata service (169.254.169.254)"
  pool="$(env_get WORKSPACE_SUBNET_POOL)"
  pool="${pool:-10.213.0.0/16}"
  subnet_ok "$pool" || { warn "WORKSPACE_SUBNET_POOL=$pool is not a subnet; $open"; return 1; }
  net="$(env_get WORKSPACE_ALLOWED_PRIVATE_NETS)"
  read -r -a allowed <<<"${net//,/ }" || true
  for net in ${allowed[@]+"${allowed[@]}"}; do
    if subnet_ok "$net"; then valid+=("$net"); else warn "WORKSPACE_ALLOWED_PRIVATE_NETS: '$net' is not a subnet such as 192.168.1.0/24, skipped"; fi
  done
  command -v iptables >/dev/null 2>&1 || { warn "iptables is not installed; $open"; return 1; }
  firewall_rules "$pool" ${valid[@]+"${valid[@]}"} | iptables-restore -w --noflush || { warn "iptables refused the rules; $open"; return 1; }
  # Docker keeps what is in DOCKER-USER. It has no such chain when it works with nftables; a refusal counts from anywhere then.
  if iptables -w -n -L DOCKER-USER >/dev/null 2>&1; then parent=DOCKER-USER; fi
  hook_chain "$parent" "$pool" AGENTHUB-FORWARD && hook_chain INPUT "$pool" AGENTHUB-INPUT || { warn "iptables refused the rules; $open"; return 1; }
}

# Only what comes from a Docker network (br-...), so a real network that uses the same addresses is not locked out.
hook_chain() { # PARENT POOL CHAIN
  iptables -w -C "$1" -i br-+ -s "$2" -j "$3" 2>/dev/null || iptables -w -I "$1" 1 -i br-+ -s "$2" -j "$3"
}

# The rules are gone after a reboot, so systemd applies them each time Docker starts.
install_firewall_unit() {
  local text
  if [ ! -d "${AGENTHUB_SYSTEMD_RUN:-/run/systemd/system}" ]; then
    warn "no systemd here: after a reboot, run '$DEPLOY/agenthub.sh firewall', or workspaces can reach this server's own services"
    return 0
  fi
  text="[Unit]
Description=AgentHub network rules for workspaces
After=docker.service
PartOf=docker.service

[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=$DEPLOY/agenthub.sh firewall

[Install]
WantedBy=docker.service"
  [ "$(cat "$FIREWALL_UNIT" 2>/dev/null)" != "$text" ] || return 0
  { printf '%s\n' "$text" >"$FIREWALL_UNIT" && systemctl daemon-reload && systemctl enable "$(basename -- "$FIREWALL_UNIT")" >/dev/null 2>&1; } ||
    warn "could not set up $FIREWALL_UNIT: the network rules are gone after a reboot until 'agenthub.sh firewall' runs"
}

cmd_firewall() {
  need_root
  need_installed
  apply_firewall || exit 1
}

# --- install, start, update ---------------------------------------------------------------------

host_ok() { [[ "$1" =~ ^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$ ]]; }

ask_host() { # QUESTION
  [ -t 0 ] || die "missing --portal-host or --work-host"
  local answer
  read -r -p "$1: " answer
  printf '%s' "$answer"
}

cmd_install() {
  local portal="" work="" data="$DEPLOY/data"
  while [ $# -gt 0 ]; do
    case "$1" in
      --portal-host) portal="${2:?}"; shift 2 ;;
      --work-host) work="${2:?}"; shift 2 ;;
      --data-dir) data="${2:?}"; shift 2 ;;
      *) die "unknown option $1" ;;
    esac
  done
  need_root
  [ ! -f "$ENV_FILE" ] || die "already installed ($ENV_FILE exists). Use 'update' or 'start'; 'start' also finishes an installation that stopped half-way."
  check_docker
  need openssl
  [ -n "$portal" ] || portal="$(ask_host 'Panel address, such as hub.example.com')"
  [ -n "$work" ] || work="$(ask_host 'Workspace address, such as code.example.com')"
  host_ok "$portal" || die "'$portal' is not a host name"
  host_ok "$work" || die "'$work' is not a host name"
  [ "$portal" != "$work" ] || die "the two addresses must differ: this keeps code in a workspace away from the panel"
  case "$data" in /*) ;; *) die "--data-dir must be an absolute path" ;; esac
  case "$data" in *[!A-Za-z0-9_./-]*) die "--data-dir may hold only letters, digits and _ . / -" ;; esac
  [ ! -e "$data/hub/hub.db" ] || die "$data already holds a database but there is no .env with its master key. Restore a backup instead."

  local memory
  memory="$(awk '/^MemTotal:/ { print int($2 / 1024) }' /proc/meminfo 2>/dev/null || echo 0)"
  [ "$memory" -ge 3500 ] || warn "this server has ${memory} MB of memory; 8 GB is a sensible minimum for two or three people"

  step "Writing $ENV_FILE"
  local password
  password="$(openssl rand -hex 12)"
  (umask 077 && cat >"$ENV_FILE" <<EOF
PORTAL_HOST=$portal
WORK_HOST=$work
PUBLIC_SCHEME=https
DATA_DIR=$data
MASTER_KEY=$(openssl rand -base64 32)
RUNNER_TOKEN=$(openssl rand -hex 32)
BOOTSTRAP_ADMIN_PASSWORD=$password
EOF
  )
  make_data_dirs "$data"
  cmd_build
  step "Starting"
  start_everything
  finish_install
}

# The first start creates the user "admin". `start` ends up here too when `install` failed after writing .env.
finish_install() {
  local password portal code=0
  password="$(env_get BOOTSTRAP_ADMIN_PASSWORD)"
  portal="$(env_get PORTAL_HOST)"
  # Only an empty database reads it. The hub is recreated so it does not stay in the container's environment either.
  env_set BOOTSTRAP_ADMIN_PASSWORD ""
  (compose up -d --no-build && wait_healthy && wait_https) || code=$?

  say ""
  say "AgentHub is running."
  say "  Panel:     https://$portal"
  say "  User:      admin"
  say "  Password:  $password     (shown only now; the panel asks for a new one)"
  say ""
  say "Both names must have a DNS A record for this server: $portal, $(env_get WORK_HOST)"
  say "Make a backup and keep its passphrase elsewhere: $DEPLOY/agenthub.sh backup"
  [ "$code" = 0 ] || die "the hub did not come back after that. See: docker logs agenthub-hub"
}

make_data_dirs() {
  mkdir -p "$1/hub" "$1/workspaces" "$1/caddy/data" "$1/caddy/config"
  chmod 700 "$1/hub" "$1/workspaces" "$1/caddy"
  if [ "$(id -u)" = 0 ]; then chown "$HUB_UID:$HUB_UID" "$1/hub"; fi
}

cmd_build() {
  need_installed
  docker buildx version >/dev/null 2>&1 || die "the Docker Buildx plugin is missing (package docker-buildx-plugin, or docker-buildx from Ubuntu)"
  step "Building the images (the first time takes several minutes)"
  compose --profile build build "$@"
}

cmd_start() {
  local force=0
  [ "${1:-}" != --force ] || force=1
  need_root
  need_installed
  if [ -f "$MOVED_FILE" ]; then
    [ "$force" = 1 ] || die "this server was moved to $(cat "$MOVED_FILE"). Starting both splits the data in two. To go back, stop the other one and run: start --force"
    rm -f -- "$MOVED_FILE"
  fi
  check_docker
  docker image inspect agenthub-hub agenthub-runner agenthub-workspace >/dev/null 2>&1 || cmd_build
  start_everything
  if [ -n "$(env_get BOOTSTRAP_ADMIN_PASSWORD)" ]; then finish_install; else say "Running: https://$(env_get PORTAL_HOST)"; fi
}

cmd_stop() {
  need_root
  need_installed
  confirm "Stop AgentHub and every workspace?"
  stop_everything
}

cmd_status() {
  need_installed
  [ ! -f "$MOVED_FILE" ] || warn "this server was moved to $(cat "$MOVED_FILE")"
  compose ps
  say ""
  say "Workspaces:"
  docker ps -a --filter label=agenthub.workspace --format '  {{.Names}}  {{.Status}}'
  say ""
  df -h "$(data_dir)"
}

cmd_update() {
  local pull=1 backup=1
  while [ $# -gt 0 ]; do
    case "$1" in
      --no-pull) pull=0; shift ;;
      --no-backup) backup=0; shift ;;
      *) die "unknown option $1" ;;
    esac
  done
  need_root
  need_installed
  [ ! -f "$MOVED_FILE" ] || die "this server was moved to $(cat "$MOVED_FILE")"
  check_docker
  if [ "$backup" = 1 ]; then
    get_passphrase new
    # The old state comes first, and the running version goes on until the new images are built.
    cmd_backup
  fi
  if [ "$pull" = 1 ]; then
    if git -C "$ROOT" rev-parse '@{upstream}' >/dev/null 2>&1; then
      step "Fetching the new version"
      git -C "$ROOT" pull --ff-only
    else
      warn "no git branch to pull from in $ROOT; building the files as they are"
    fi
  fi
  # --pull also brings the security fixes of the base images.
  cmd_build --pull
  compose pull --quiet caddy
  confirm "Restart now? Running tasks in workspaces stop."
  stop_everything
  STOPPED_WORKSPACES=() # they still have the old image; the hub replaces them when their user comes back
  start_everything
  say "Updated."
}

# --- backup and restore ---------------------------------------------------------------------------
#
# A backup is one encrypted file: a gzipped tar followed by the SHA-256 of that gzip in 64 hex digits. The digest is
# inside the encryption, so a changed file cannot be given a matching one without the passphrase.

PASSPHRASE=""
PASSPHRASE_FILE=""

get_passphrase() { # new|existing
  [ -z "$PASSPHRASE" ] || return 0
  if [ -n "$PASSPHRASE_FILE" ]; then
    PASSPHRASE="$(head -n 1 -- "$PASSPHRASE_FILE")"
  elif [ -n "${AGENTHUB_BACKUP_PASSPHRASE:-}" ]; then
    PASSPHRASE="$AGENTHUB_BACKUP_PASSPHRASE"
  else
    [ -t 0 ] || die "a passphrase is needed: --passphrase-file or AGENTHUB_BACKUP_PASSPHRASE"
    read -r -s -p "Backup passphrase: " PASSPHRASE
    say ""
    if [ "$1" = new ]; then
      local again
      read -r -s -p "Again: " again
      say ""
      [ "$PASSPHRASE" = "$again" ] || die "the two do not match"
    fi
  fi
  [ "$1" != new ] || [ "${#PASSPHRASE}" -ge 12 ] || die "use a passphrase of at least 12 characters: the backup holds every API key"
  [ -n "$PASSPHRASE" ] || die "the passphrase is empty"
}

# The environment, not an argument: arguments are visible to every user of the server.
encrypt() { AH_PASS="$PASSPHRASE" openssl enc "${CIPHER[@]}" -pass env:AH_PASS; }
decrypt() { AH_PASS="$PASSPHRASE" openssl enc -d "${CIPHER[@]}" -pass env:AH_PASS -in "$1"; }

# Copies stdin to stdout and writes its SHA-256 to FILE.
hash_through() {
  local hasher
  mkfifo "$1.pipe"
  sha256sum <"$1.pipe" >"$1" &
  hasher=$!
  tee "$1.pipe"
  wait "$hasher"
  rm -f -- "$1.pipe"
}

snapshot_database() { # DATA: a consistent copy of hub.db while the hub is running
  mkdir -p "$TMP/snapshot"
  docker run --rm --network none --user 0 --entrypoint python3 \
    -v "$1/hub:/hub" -v "$TMP/snapshot:/out" agenthub-workspace:latest -I -c '
import os, sqlite3
source, target = sqlite3.connect("/hub/hub.db"), sqlite3.connect("/out/hub.db")
source.backup(target)
target.close()
owner = os.stat("/hub/hub.db")
os.chown("/out/hub.db", owner.st_uid, owner.st_gid)'
  [ -s "$TMP/snapshot/hub.db" ] || die "could not copy the database"
}

write_backup() { # DATA ONLINE FILE
  local data="$1" online="$2" file="$3" members=(backup.info) from_data=() folder code=0
  cat >"$TMP/backup.info" <<EOF
format=1
created=$(date -u +%Y-%m-%dT%H:%M:%SZ)
host=$(hostname)
arch=$(uname -m)
online=$online
EOF
  for folder in hub workspaces caddy; do [ ! -d "$data/$folder" ] || from_data+=("$folder"); done
  local tar_options=(--numeric-owner --sparse --format=gnu)
  if [ "$online" = 1 ]; then
    members+=(snapshot)
    tar_options+=(--anchored "--exclude=hub/hub.db*" --warning=no-file-changed --warning=no-file-removed)
  fi
  {
    {
      tar "${tar_options[@]}" -cf - -C "$TMP" "${members[@]}" -C "$DEPLOY" .env -C "$data" "${from_data[@]}" || code=$?
      # 1 means a file changed while it was read. That is expected online, and an error when everything is stopped.
      [ "$code" = 0 ] || { [ "$code" = 1 ] && [ "$online" = 1 ]; }
    } | gzip -c | hash_through "$TMP/sum"
    head -c 64 "$TMP/sum"
  } | encrypt >"$file"
}

# shellcheck disable=SC2120 # main passes the arguments
cmd_backup() {
  local file="" online=0 keep=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --online) online=1; shift ;;
      --keep) keep="${2:?}"; shift 2 ;;
      -*) die "unknown option $1" ;;
      *) [ -z "$file" ] || die "only one file name"; file="$1"; shift ;;
    esac
  done
  [[ "$keep" =~ ^[0-9]+$ ]] || die "--keep needs a number"
  need_root
  need_installed
  need openssl
  local data kind=full folder
  data="$(data_dir)"
  [ -d "$data" ] || die "$data does not exist"
  [ "$online" = 0 ] || kind=online
  folder="$(env_get BACKUP_DIR)"
  folder="${folder:-${AGENTHUB_BACKUP_DIR:-/var/backups/agenthub}}"
  if [ -z "$file" ]; then
    (umask 077 && mkdir -p "$folder")
    file="$folder/agenthub-$kind-$(date +%Y%m%d-%H%M%S).tar.gz.enc"
  elif [ "$keep" -gt 0 ]; then
    die "--keep works only with the automatic file name"
  fi
  [ ! -e "$file" ] || die "$file already exists"
  get_passphrase new
  make_tmp

  step "Backing up to $file"
  local running=0
  if [ "$online" = 1 ]; then
    snapshot_database "$data"
  elif [ -n "$(compose ps -q --status running)$(workspace_ids)" ]; then
    running=1
    confirm "Stop AgentHub for the copy? Running tasks in workspaces stop too. (--online copies without stopping)"
    RESTART_ON_FAILURE=1
    stop_everything
  fi
  rm -f -- "$file.partial"
  (umask 077 && write_backup "$data" "$online" "$file.partial")
  if [ "$running" = 1 ]; then
    start_everything
    RESTART_ON_FAILURE=0
  fi
  check_backup "$file.partial"
  mv -- "$file.partial" "$file"
  (cd "$(dirname -- "$file")" && sha256sum "$(basename -- "$file")" >"$(basename -- "$file").sha256")

  if [ "$keep" -gt 0 ]; then
    local old
    # Names carry the date, so sorting by name is sorting by age.
    find "$folder" -maxdepth 1 -name "agenthub-$kind-*.tar.gz.enc" | sort -r | tail -n "+$((keep + 1))" | while IFS= read -r old; do
      rm -f -- "$old" "$old.sha256"
      say "Removed old backup $(basename -- "$old")"
    done
  fi
  say "Done: $file ($(du -h -- "$file" | cut -f 1))"
  say "It holds the master key and every login. Copy it to another machine and keep the passphrase apart from it."
}

check_backup() { # FILE: decrypts once and compares the digest
  make_tmp
  rm -f -- "$TMP/trailer" "$TMP/trailer.pipe" "$TMP/actual"
  mkfifo "$TMP/trailer.pipe"
  tail -c 64 <"$TMP/trailer.pipe" >"$TMP/trailer" &
  local reader=$! code=0
  decrypt "$1" 2>"$TMP/openssl.log" | tee "$TMP/trailer.pipe" | head -c -64 | sha256sum >"$TMP/actual" || code=$?
  wait "$reader"
  [ "$code" = 0 ] || die "this backup cannot be read: wrong passphrase, or the file is damaged"
  [ "$(cat "$TMP/trailer")" = "$(head -c 64 "$TMP/actual")" ] || die "this backup is damaged or was changed: its checksum does not match"
}

verify_file() {
  local file="$1"
  [ -f "$file" ] || die "$file does not exist"
  if [ -f "$file.sha256" ]; then
    [ "$(cut -c 1-64 "$file.sha256")" = "$(sha256sum <"$file" | cut -c 1-64)" ] || die "the file does not match $file.sha256"
  fi
  get_passphrase existing
  check_backup "$file"
  decrypt "$file" | head -c -64 | tar -xzOf - backup.info >"$TMP/info" 2>/dev/null || true
  grep -q '^format=1$' "$TMP/info" || die "this is not an AgentHub backup this version can read"
}

cmd_verify() {
  [ $# = 1 ] || die "usage: verify FILE"
  need openssl
  verify_file "$1"
  say "The backup is complete and unchanged."
  sed 's/^/  /' "$TMP/info"
}

cmd_restore() {
  local file="" force=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --force) force=1; shift ;;
      -*) die "unknown option $1" ;;
      *) [ -z "$file" ] || die "only one file name"; file="$1"; shift ;;
    esac
  done
  [ -n "$file" ] || die "usage: restore FILE [--force]"
  need_root
  need openssl
  local data stamp occupied=0
  data="$(data_dir)"
  if [ -e "$ENV_FILE" ] || { [ -d "$data" ] && [ -n "$(ls -A "$data")" ]; }; then occupied=1; fi
  [ "$occupied" = 0 ] || [ "$force" = 1 ] || die "there is already an installation here ($data). --force moves it aside and restores over it."

  step "Checking the backup"
  verify_file "$file"

  step "Unpacking"
  stamp="$(date +%Y%m%d-%H%M%S)"
  local fresh="$data.restoring-$stamp"
  mkdir -p "$fresh"
  chmod 700 "$fresh"
  decrypt "$file" | head -c -64 | tar --numeric-owner -xpzf - -C "$fresh" || { rm -rf -- "$fresh"; die "could not unpack the backup"; }
  if [ -f "$fresh/snapshot/hub.db" ]; then mv -- "$fresh/snapshot/hub.db" "$fresh/hub/hub.db"; fi
  rm -rf -- "$fresh/snapshot" "$fresh/backup.info"
  mv -- "$fresh/.env" "$DEPLOY/.env.restoring"

  if [ "$occupied" = 1 ]; then
    confirm "Replace the installation in $data? It is kept as $data.before-$stamp"
    if [ -f "$ENV_FILE" ]; then
      stop_everything
      # Their files change under them, so the hub has to create them again.
      local old
      old="$(docker ps -aq --filter label=agenthub.workspace)"
      # shellcheck disable=SC2086 # one id per word
      [ -z "$old" ] || docker rm -f $old >/dev/null
      mv -- "$ENV_FILE" "$ENV_FILE.before-$stamp"
    fi
    if [ -d "$data" ]; then mv -- "$data" "$data.before-$stamp"; fi
  elif [ -d "$data" ]; then
    rmdir -- "$data"
  fi
  mv -- "$fresh" "$data"
  mv -- "$DEPLOY/.env.restoring" "$ENV_FILE"
  env_set DATA_DIR "$data"
  rm -f -- "$MOVED_FILE"
  chmod 600 "$ENV_FILE"

  say "Restored to $data."
  [ "$occupied" = 0 ] || say "The previous state is in $data.before-$stamp and $ENV_FILE.before-$stamp. Delete them when you no longer need them."
  say "Start it with: $DEPLOY/agenthub.sh start"
}

# --- moving to another server ---------------------------------------------------------------------

cmd_move() {
  local target="" port=22 overwrite=0 arch_change=0
  while [ $# -gt 0 ]; do
    case "$1" in
      --port) port="${2:?}"; shift 2 ;;
      --overwrite-target) overwrite=1; shift ;;
      --allow-arch-change) arch_change=1; shift ;;
      -*) die "unknown option $1" ;;
      *) [ -z "$target" ] || die "only one target"; target="$1"; shift ;;
    esac
  done
  [[ "$target" =~ ^[A-Za-z0-9._-]+@[A-Za-z0-9.:_-]+$ ]] || die "usage: move USER@HOST [--port N]"
  [[ "$port" =~ ^[0-9]+$ ]] || die "--port needs a number"
  need_root
  need_installed
  [ ! -f "$MOVED_FILE" ] || die "this server was already moved to $(cat "$MOVED_FILE")"
  need rsync
  need ssh
  make_tmp
  local data
  data="$(data_dir)"
  local ssh_options=(-p "$port" -o ServerAliveInterval=30 -o ControlMaster=auto -o "ControlPath=$TMP/ssh" -o ControlPersist=15m)
  remote() { ssh "${ssh_options[@]}" "$target" "$@"; }

  step "Checking $target"
  local info need_kb
  info="$(remote "bash -s -- $(printf '%q ' "$ROOT" "$data")" <<'EOF'
root="$1"; data="$2"
sudo=""; if [ "$(id -u)" != 0 ]; then sudo="sudo -n"; $sudo true 2>/dev/null || { echo error=no-root; exit 0; }; fi
echo "sudo=$sudo"
echo "arch=$(uname -m)"
echo "docker=$($sudo docker version --format '{{.Server.Version}}' 2>/dev/null)"
echo "compose=$($sudo docker compose version --short 2>/dev/null)"
command -v rsync >/dev/null && echo rsync=yes
$sudo mkdir -p "$root" "$data"
[ -n "$($sudo ls -A "$root")" ] && ! $sudo test -f "$root/deploy/agenthub.sh" && [ "$($sudo ls -A "$root")" != deploy ] && echo foreign=yes
echo "free=$(df -Pk "$data" | awk 'NR == 2 { print $4 }')"
{ [ -n "$($sudo ls -A "$data")" ] || $sudo test -e "$root/deploy/.env"; } && echo occupied=yes
[ -n "$($sudo docker ps -q --filter name='^agenthub-hub$' 2>/dev/null)" ] && echo running=yes
echo "address=$(echo "$SSH_CONNECTION" | awk '{ print $3 }')"
EOF
  )" || die "cannot connect to $target"
  field() { sed -n "s/^$1=//p" <<<"$info" | tail -n 1; }

  [ -z "$(field error)" ] || die "$target needs root, or sudo without a password: files belong to different users"
  local docker_version
  docker_version="$(field docker)"
  [ -n "$docker_version" ] || die "Docker is not running on $target. Install it first: https://docs.docker.com/engine/install/"
  [ "${docker_version%%.*}" -ge 25 ] 2>/dev/null || die "Docker 25 or newer is needed on $target (found $docker_version)"
  [ -n "$(field compose)" ] || die "the Docker Compose plugin is missing on $target"
  [ -n "$(field rsync)" ] || die "rsync is missing on $target"
  # rsync --delete runs on this folder.
  [ -z "$(field foreign)" ] || die "$ROOT on $target holds something other than AgentHub"
  if [ "$(field arch)" != "$(uname -m)" ]; then
    [ "$arch_change" = 1 ] || die "$target is $(field arch) and this server is $(uname -m). Programs built inside projects would not run there. --allow-arch-change goes on anyway."
  fi
  [ -z "$(field running)" ] || die "AgentHub is running on $target. Stop it there first."
  if [ -n "$(field occupied)" ]; then
    [ "$overwrite" = 1 ] || die "$target already has AgentHub data in $data, perhaps from an earlier move. --overwrite-target replaces it."
    confirm "Replace the AgentHub data on $target with this server's?"
  fi
  need_kb="$(du -sk "$data" | cut -f 1)"
  # The images take about 5 GB. Data already there from an earlier move is counted as free only by being replaced.
  if [ -z "$(field occupied)" ] && [ "$(field free)" -lt $((need_kb * 11 / 10 + 6 * 1024 * 1024)) ]; then
    die "$target has $(($(field free) / 1024 / 1024)) GB free; about $((need_kb * 11 / 10 / 1024 / 1024 + 6)) GB are needed"
  fi
  local remote_sudo
  remote_sudo="$(field sudo)"
  say "Fine: Docker $docker_version, $(($(field free) / 1024 / 1024)) GB free, $((need_kb / 1024)) MB to copy."

  local rsync_base=(rsync -aHS --numeric-ids --delete -e "ssh $(printf '%q ' "${ssh_options[@]}")")
  [ -z "$remote_sudo" ] || rsync_base+=(--rsync-path="sudo -n rsync")
  remote_agenthub() { remote "cd / && $remote_sudo $(printf '%q ' "$DEPLOY/agenthub.sh" "$@")"; }
  copy() {
    local code=0
    # The data has its own copy below, also when --data-dir is somewhere inside $ROOT.
    "${rsync_base[@]}" '--exclude=/deploy/data*' "--exclude=${data#"$ROOT"}" '--exclude=/deploy/.env.before-*' --exclude=/deploy/MOVED "$ROOT/" "$target:$ROOT/" || die "copying failed (rsync $?)"
    "${rsync_base[@]}" "$data/" "$target:$data/" || code=$?
    # 24: files disappeared while copying, normal as long as people are working.
    [ "$code" = 0 ] || { [ "$code" = 24 ] && [ "$1" = live ]; } || die "copying failed (rsync $code)"
  }

  step "First copy, while everything keeps running"
  copy live
  step "Building the images on $target"
  remote_agenthub build

  confirm "Ready to switch. Stop AgentHub here and finish the move?"
  step "Stopping this server"
  local began=$SECONDS
  RESTART_ON_FAILURE=1
  stop_everything
  step "Copying what changed"
  copy stopped

  step "Comparing both sides"
  local differences
  differences="$("${rsync_base[@]}" -n -i "$data/" "$target:$data/")"
  # The hub's own files byte by byte; homes by size, time, owner and mode.
  differences+="$("${rsync_base[@]}" -n -i --checksum "$data/hub/" "$target:$data/hub/")"
  [ -z "$differences" ] || die "the copy differs: $(head -n 5 <<<"$differences")"
  local here there
  here="$(sha256sum <"$data/hub/hub.db" | cut -c 1-64)"
  there="$(remote "$remote_sudo sha256sum $(printf '%q' "$data/hub/hub.db")" | cut -c 1-64)"
  [ "$here" = "$there" ] || die "hub.db differs on $target"

  step "Starting $target"
  if ! remote_agenthub start --force; then
    remote_agenthub stop --yes || warn "could not stop AgentHub on $target; do that before people work here again"
    die "$target did not start"
  fi

  RESTART_ON_FAILURE=0
  printf '%s on %s\n' "$target" "$(date -u +%Y-%m-%dT%H:%MZ)" >"$MOVED_FILE"
  local address
  address="$(field address)"
  say ""
  say "Moved. AgentHub was off for $((SECONDS - began)) seconds and is now running on $target."
  say ""
  say "Change these two DNS records now:"
  say "  $(env_get PORTAL_HOST)   A   ${address:-address of the new server}"
  say "  $(env_get WORK_HOST)   A   ${address:-address of the new server}"
  say ""
  say "This server is stopped and its data untouched. To come back instead:"
  say "  1. on $target:   $DEPLOY/agenthub.sh stop"
  say "  2. here:         $DEPLOY/agenthub.sh start --force"
  say "Work done on the new server after this moment would stay there."
}

# --------------------------------------------------------------------------------------------------

main() {
  local command="${1:-help}" arguments=()
  [ $# = 0 ] || shift
  while [ $# -gt 0 ]; do
    case "$1" in
      --yes | -y) YES=1; shift ;;
      --passphrase-file) PASSPHRASE_FILE="${2:?}"; shift 2 ;;
      *) arguments+=("$1"); shift ;;
    esac
  done
  trap cleanup EXIT
  trap 'exit 130' INT TERM HUP
  case "$command" in
    install | status | start | stop | firewall | build | update | backup | verify | restore | move) "cmd_$command" ${arguments[@]+"${arguments[@]}"} ;;
    help | -h | --help) usage ;;
    *) usage >&2; exit 2 ;;
  esac
}

# Read completely before anything runs: `update` and `move` may replace this very file.
main "$@"
exit
