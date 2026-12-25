# AgentHub

One Linux server for a team of 2 to 10. Each person signs in with a username and password and works in the browser, in a private workspace, with Claude Code, Codex and Antigravity. The administrator manages API keys, per-person and per-model limits, usage and cost in a Persian panel.

The coding interface inside a workspace is [T3 Code](https://github.com/pingdotgg/t3code), a separate MIT-licensed project that is not affiliated with AgentHub and is installed unmodified. Do not use its name or logo as this service's own.

The [Persian README](../README.md) is the full guide. [CONTRACT.md](CONTRACT.md) is the technical specification.

## Install

You need 64-bit Linux, Docker 25 or newer with Compose and Buildx (from Docker's own repository, not the snap), `git`, `openssl`, `rsync`, ports 80 and 443, and two DNS names pointing to the server. As an estimate, plan 8 GB of memory and 4 cores for two or three people working at once, and 32 GB and 8 to 12 cores for ten.

```bash
sudo git clone https://github.com/sadrazkh/AgentHub.git /opt/agenthub
sudo /opt/agenthub/deploy/agenthub.sh install --portal-host hub.example.com --work-host code.example.com
```

The password of `admin` is shown once, at the end.

## Operate

All commands are `sudo /opt/agenthub/deploy/agenthub.sh ...`

| Command | What it does |
|---|---|
| `status`, `start`, `stop` | |
| `firewall` | Applies the network rules for workspaces again, as `start` does |
| `update` | Backs up, pulls, rebuilds, restarts |
| `backup [FILE] [--online] [--keep N]` | One encrypted file with everything, including the master key. `--online` does not stop anything; a project changing at that moment may be copied half-way |
| `verify FILE` | Decrypts and checks the checksum |
| `restore FILE [--force]` | Never overwrites data without `--force`, and then keeps the old state aside |
| `move root@NEW_SERVER [--port N]` | Copies while people work, stops, copies the rest, compares, starts the new server, and prints the DNS records to change. The old server stays stopped and intact |

`deploy/systemd` has a daily backup timer. CLI versions are pinned in `deploy/workspace/Dockerfile`.

## For employees

- **Claude – My plan**: before first use, open Settings → Providers in T3 Code and choose *Change account* on that entry to sign in. T3 Code shows it as ready from the start, but messages fail until then.
- **Antigravity**: press *Connect* once in Settings → Providers. Its models appear after that.
- Files attached to a conversation can be up to 50 MB.
- A dev server running inside a workspace (`localhost:5173`) cannot be opened from your own browser at a normal URL.
- An idle workspace stops by itself, after 2 hours unless the administrator changed it. An open tab keeps it running, but after 4 hours without a model call or CPU use it stops anyway. Files stay, and opening it from the panel starts it again.

## Security and limits

- A workspace is a container with its own user, network and folder. Agents have full access inside it, because the container is the boundary.
- Only the runner has the Docker socket, which equals root on the server. It is reachable only from the hub.
- The server's administrator can technically read everyone's files.
- Antigravity with a Google login is not metered, and neither is any personal login used outside the hub's address. ChatGPT plans through the hub are experimental.
- There is no disk quota per person (the panel shows the size of each home, measured about every 15 minutes), and everything runs on one server.
- Workspaces can reach the internet, but not other services on the server, private networks, or the cloud's metadata service (`169.254.169.254`). Only ports 80 and 443 (the hub) and 53 (DNS) stay open. `start` sets these rules with iptables and a systemd unit repeats them whenever Docker starts; without either you get a warning. List internal addresses that workspaces do need in `WORKSPACE_ALLOWED_PRIVATE_NETS` in `deploy/.env`, then run `start`.
- Costs come from the panel's price table. For plans they are the API equivalent, not what was paid.

## Development

```bash
dotnet test
deploy/tests/run.sh    # no Docker needed; Linux or Git Bash
```
