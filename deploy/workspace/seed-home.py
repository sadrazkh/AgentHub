"""Prepares a workspace home before each start.

Two kinds of values:
  managed  the hub's address and key. Written on every start, so a rotated key takes effect.
  default  everything else. Written once and remembered in ~/.agenthub/seeded.json, so a value the user
           changes or deletes stays that way.
A file that cannot be parsed is left alone.
"""

import json
import os
import re
import sys
import tomllib
from pathlib import Path

HOME = Path(os.environ["HOME"])
GATEWAY = os.environ["AGENTHUB_GATEWAY_URL"].rstrip("/")
ALLOW_OWN = os.environ.get("AGENTHUB_ALLOW_OWN") == "1"
KEY_FILE = HOME / ".agenthub" / "key"
SEEDED_FILE = HOME / ".agenthub" / "seeded.json"
KEY_HEADER = "X-AgentHub-Key"
COMPRESSION = "enable_request_compression"
# Path the CLIs see, also when this script runs against a test home.
KEY_PATH_IN_WORKSPACE = "/home/dev/.agenthub/key"
# On disk: /tmp counts against the workspace's memory, and agy may unpack about 1 GB. The entrypoint empties it.
AGY_TEMP = {"name": "TMPDIR", "value": "/home/dev/.cache/agy-tmp", "sensitive": False}


def warn(message):
    print(f"agenthub: {message}", file=sys.stderr)


def write(path, text):
    """Replaces the file in one step. A symlink, as dotfile managers make, keeps pointing at its target."""
    path = Path(os.path.realpath(path))
    if path.exists() and path.read_text(encoding="utf-8") == text:
        return
    path.parent.mkdir(parents=True, exist_ok=True)
    temporary = path.with_name(path.name + ".agenthub-tmp")
    temporary.unlink(missing_ok=True)
    descriptor = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    with open(descriptor, "w", encoding="utf-8", newline="\n") as stream:
        stream.write(text)
    os.replace(temporary, path)


class Seeded:
    """Names of defaults that were already given once."""

    def __init__(self):
        try:
            self.names = set(json.loads(SEEDED_FILE.read_text(encoding="utf-8")))
        except (OSError, ValueError, TypeError):
            self.names = set()

    def first_time(self, name):
        new = name not in self.names
        self.names.add(name)
        return new

    def save(self):
        write(SEEDED_FILE, json.dumps(sorted(self.names), indent=2) + "\n")


def edit_json(path, edit):
    """Calls edit(document, is_new) and saves what it changed."""
    is_new = not path.exists()
    document = {}
    if not is_new:
        try:
            document = json.loads(path.read_text(encoding="utf-8") or "{}")
            if not isinstance(document, dict):
                raise ValueError("not an object")
        except (OSError, ValueError) as error:
            warn(f"{path} was left unchanged: {error}")
            return
    before = json.dumps(document)
    edit(document, is_new)
    if is_new or json.dumps(document) != before:
        write(path, json.dumps(document, indent=2, ensure_ascii=False) + "\n")


def child(document, name):
    """The object under `name`, replacing anything there that is not one."""
    if not isinstance(document.get(name), dict):
        document[name] = {}
    return document[name]


def seed_claude(key, seeded):
    def hub(document, is_new):
        env = child(document, "env")
        env["ANTHROPIC_BASE_URL"] = f"{GATEWAY}/anthropic"
        env["ANTHROPIC_AUTH_TOKEN"] = key
        if seeded.first_time("claude:model-discovery") or is_new:
            env.setdefault("CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY", "1")

    def own(document, _):
        env = child(document, "env")
        env["ANTHROPIC_BASE_URL"] = f"{GATEWAY}/sub/anthropic"
        others = [
            line
            for line in str(env.get("ANTHROPIC_CUSTOM_HEADERS", "")).splitlines()
            if line.strip() and line.split(":")[0].strip().lower() != KEY_HEADER.lower()
        ]
        env["ANTHROPIC_CUSTOM_HEADERS"] = "\n".join([f"{KEY_HEADER}: {key}", *others])

    edit_json(HOME / ".claude" / "settings.json", hub)
    if ALLOW_OWN:
        edit_json(HOME / ".claude-own" / "settings.json", own)


def turn_compression_off(text, has_table):
    """The gateway has to read each request to count it, and refuses compressed ones."""
    setting = f"{COMPRESSION} = false"
    if not has_table:
        return text.rstrip("\n") + f"\n\n[features]\n{setting}\n"
    lines, inside = [], False
    for line in text.splitlines():
        if line.lstrip().startswith("["):
            inside = re.match(r"^\s*\[\s*features\s*\]", line) is not None
            lines.append(line)
            if inside:
                lines.append(setting)
        elif not (inside and re.match(rf"^\s*{COMPRESSION}\s*=", line)):
            lines.append(line)
    return "\n".join(lines) + "\n"


def edit_codex(path, provider, table, default_marker, seeded):
    """Sets one [model_providers.<provider>] table and turns request compression off. Leaves every other line of the file as it is."""
    is_new = not path.exists()
    text = "" if is_new else path.read_text(encoding="utf-8")
    try:
        current = tomllib.loads(text)
    except tomllib.TOMLDecodeError as error:
        warn(f"{path} was left unchanged: {error}")
        return

    updated = text
    wanted = tomllib.loads(table)["model_providers"][provider]
    providers = current.get("model_providers", {})
    if not isinstance(providers, dict) or providers.get(provider) != wanted:
        header = re.compile(rf"^\s*\[\s*model_providers\s*\.\s*{provider}\s*(\.[^\]]*)?\]")
        kept, ours = [], False
        for line in text.splitlines():
            if line.lstrip().startswith("["):
                ours = header.match(line) is not None
            if not ours:
                kept.append(line)
        updated = "\n".join(kept).rstrip("\n")
        updated = (updated + "\n\n" if updated else "") + table
    if current.get("features", {}).get(COMPRESSION) is not False:
        updated = turn_compression_off(updated, "features" in current)
    if (seeded.first_time(default_marker) or is_new) and "model_provider" not in current:
        # A top-level key has to come before the first table.
        updated = f'model_provider = "{provider}"\n' + ("\n" if updated and not updated.startswith("\n") else "") + updated

    try:
        result = tomllib.loads(updated)
        unchanged = without(result, provider) == without(current, provider)
        unchanged = unchanged and result["features"][COMPRESSION] is False
    except (tomllib.TOMLDecodeError, AttributeError, KeyError, TypeError):
        unchanged = False
    if not unchanged:
        warn(f"{path} was left unchanged: the settings for AgentHub could not be added safely")
        return
    if updated != text:
        write(path, updated)


def without(document, provider):
    """The document minus what edit_codex may change, to compare the rest."""
    rest = {name: value for name, value in document.items() if name not in ("model_provider", "model_providers", "features")}
    providers = {name: value for name, value in document.get("model_providers", {}).items() if name != provider}
    features = {name: value for name, value in document.get("features", {}).items() if name != COMPRESSION}
    return rest, providers, features


def seed_codex(key, seeded):
    edit_codex(
        HOME / ".codex" / "config.toml",
        "agenthub",
        f"""[model_providers.agenthub]
name = "AgentHub"
base_url = {json.dumps(GATEWAY + "/openai/v1")}
wire_api = "responses"
supports_websockets = false

[model_providers.agenthub.auth]
command = "/bin/cat"
args = [{json.dumps(KEY_PATH_IN_WORKSPACE)}]
""",
        "codex:provider",
        seeded,
    )
    if ALLOW_OWN:
        edit_codex(
            HOME / ".codex-own" / "config.toml",
            "agenthub_own",
            f"""[model_providers.agenthub_own]
name = "ChatGPT through AgentHub"
base_url = {json.dumps(GATEWAY + "/sub/codex")}
wire_api = "responses"
supports_websockets = false
requires_openai_auth = true
http_headers = {{ {KEY_HEADER} = {json.dumps(key)} }}
""",
            "codex-own:provider",
            seeded,
        )


def seed_antigravity(seeded):
    """For `agy` in a terminal. T3 Code runs it in a separate profile, set up in seed_t3."""

    def edit(document, is_new):
        if seeded.first_time("agy:provider") or is_new:
            document.setdefault("modelProvider", "gemini")

    edit_json(HOME / ".gemini" / "antigravity-cli" / "settings.json", edit)


HUB_INSTANCES = {
    # T3 Code's own default ids, so these take the place of its built-in entries.
    "claudeAgent": {"driver": "claudeAgent", "displayName": "Claude – هاب (Hub API)", "enabled": True, "config": {}},
    "codex": {"driver": "codex", "displayName": "Codex – هاب (Hub API)", "enabled": True, "config": {}},
    "antigravity": {
        "driver": "antigravity",
        "displayName": "Antigravity – هاب (Hub API)",
        "enabled": True,
        "config": {"authMethod": "gemini-api-key"},
        "environment": [AGY_TEMP],
    },
}

OWN_INSTANCES = {
    "claudeAgent_own": {
        "driver": "claudeAgent",
        "displayName": "Claude – اشتراک خودم (My plan)",
        "enabled": True,
        "config": {"homePath": "~/.claude-own"},
    },
    "codex_own": {
        "driver": "codex",
        "displayName": "Codex – اشتراک خودم (My plan)",
        "enabled": True,
        "config": {"homePath": "~/.codex-own"},
    },
    # Google sign-in has no address the hub could count at, so it is off until the user turns it on.
    "antigravity_own": {
        "driver": "antigravity",
        "displayName": "Antigravity – حساب گوگل خودم، بدون شمارش (My account, not metered)",
        "enabled": False,
        "config": {"authMethod": "oauth-personal"},
        "environment": [AGY_TEMP],
    },
}


def seed_t3(key, seeded):
    base = Path(os.environ.get("T3CODE_HOME") or HOME / ".t3")

    def edit(document, is_new):
        instances = child(document, "providerInstances")
        offered = {**HUB_INSTANCES, **(OWN_INSTANCES if ALLOW_OWN else {})}
        for name, instance in offered.items():
            if seeded.first_time(f"t3:{name}") or is_new:
                instances.setdefault(name, json.loads(json.dumps(instance)))
        if not ALLOW_OWN:
            # The hub refuses these now. The sign-in folders stay, and the entries return with the permission.
            for name in OWN_INSTANCES:
                instances.pop(name, None)
                seeded.names.discard(f"t3:{name}")

        antigravity = instances.get("antigravity")
        config = antigravity.get("config") if isinstance(antigravity, dict) else None
        if isinstance(config, dict) and config.get("authMethod") == "gemini-api-key":
            # T3 Code ignores GEMINI_API_KEY from outside. It moves this key into its secret store when it starts.
            config["apiKey"] = key
            variable = {"name": "GOOGLE_GEMINI_BASE_URL", "value": f"{GATEWAY}/gemini", "sensitive": False}
            environment = antigravity.get("environment")
            others = [
                entry
                for entry in (environment if isinstance(environment, list) else [])
                if not (isinstance(entry, dict) and entry.get("name") == variable["name"])
            ]
            antigravity["environment"] = [variable, *others]

    edit_json(base / "userdata" / "settings.json", edit)


def main():
    key = KEY_FILE.read_text(encoding="utf-8").strip()
    if not key:
        sys.exit(f"agenthub: {KEY_FILE} is empty")
    seeded = Seeded()
    seed_claude(key, seeded)
    seed_codex(key, seeded)
    seed_antigravity(seeded)
    seed_t3(key, seeded)
    seeded.save()


if __name__ == "__main__":
    main()
