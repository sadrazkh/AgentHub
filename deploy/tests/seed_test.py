"""Runs workspace/seed-home.py against a temporary home. Usage: python3 -I deploy/tests/seed_test.py"""

import json
import os
import subprocess
import sys
import tempfile
import tomllib
import unittest
from pathlib import Path

SCRIPT = Path(__file__).resolve().parent.parent / "workspace" / "seed-home.py"
GW = "http://hub:8080/gw"


class SeedTest(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.home = Path(folder.name)
        (self.home / ".agenthub").mkdir()

    def seed(self, key="ahk_one", own=False):
        (self.home / ".agenthub" / "key").write_text(key, encoding="utf-8")
        environment = {**os.environ, "HOME": str(self.home), "AGENTHUB_GATEWAY_URL": GW + "/", "AGENTHUB_ALLOW_OWN": "1" if own else "0"}
        environment.pop("T3CODE_HOME", None)
        result = subprocess.run([sys.executable, "-I", str(SCRIPT)], env=environment, capture_output=True, text=True, encoding="utf-8")
        self.assertEqual(result.returncode, 0, result.stderr)
        return result.stderr

    def path(self, name):
        return self.home / name

    def json(self, name):
        return json.loads(self.path(name).read_text(encoding="utf-8"))

    def toml(self, name):
        return tomllib.loads(self.path(name).read_text(encoding="utf-8"))

    def change(self, name, edit):
        document = self.json(name)
        edit(document)
        self.path(name).write_text(json.dumps(document), encoding="utf-8")

    def snapshot(self):
        return {str(p.relative_to(self.home)): p.read_bytes() for p in self.home.rglob("*") if p.is_file()}

    AGY_TEMP = {"name": "TMPDIR", "value": "/home/dev/.cache/agy-tmp", "sensitive": False}
    CLAUDE, CODEX, T3 = ".claude/settings.json", ".codex/config.toml", ".t3/userdata/settings.json"

    def test_api_only(self):
        self.assertEqual(self.seed(), "")
        env = self.json(self.CLAUDE)["env"]
        self.assertEqual((env["ANTHROPIC_BASE_URL"], env["ANTHROPIC_AUTH_TOKEN"]), (GW + "/anthropic", "ahk_one"))
        codex = self.toml(self.CODEX)
        self.assertEqual(codex["model_provider"], "agenthub")
        provider = codex["model_providers"]["agenthub"]
        self.assertEqual((provider["base_url"], provider["wire_api"]), (GW + "/openai/v1", "responses"))
        self.assertEqual(provider["auth"], {"command": "/bin/cat", "args": ["/home/dev/.agenthub/key"]})
        self.assertEqual((provider["supports_websockets"], codex["features"]), (False, {"enable_request_compression": False}))
        self.assertNotIn("ahk_one", self.path(self.CODEX).read_text(encoding="utf-8"))
        instances = self.json(self.T3)["providerInstances"]
        self.assertEqual(set(instances), {"claudeAgent", "codex", "antigravity"})
        self.assertEqual(instances["antigravity"]["config"], {"authMethod": "gemini-api-key", "apiKey": "ahk_one"})
        self.assertEqual(instances["antigravity"]["environment"], [
            {"name": "GOOGLE_GEMINI_BASE_URL", "value": GW + "/gemini", "sensitive": False}, self.AGY_TEMP])
        self.assertEqual(self.json(".gemini/antigravity-cli/settings.json"), {"modelProvider": "gemini"})
        self.assertFalse(self.path(".claude-own").exists() or self.path(".codex-own").exists())

    def test_own_subscription(self):
        self.seed(own=True)
        env = self.json(".claude-own/settings.json")["env"]
        self.assertEqual(env, {"ANTHROPIC_BASE_URL": GW + "/sub/anthropic", "ANTHROPIC_CUSTOM_HEADERS": "X-AgentHub-Key: ahk_one"})
        codex = self.toml(".codex-own/config.toml")
        self.assertEqual((codex["model_provider"], codex["features"]), ("agenthub_own", {"enable_request_compression": False}))
        self.assertEqual(codex["model_providers"]["agenthub_own"], {
            "name": "ChatGPT through AgentHub", "base_url": GW + "/sub/codex", "wire_api": "responses", "supports_websockets": False,
            "requires_openai_auth": True, "http_headers": {"X-AgentHub-Key": "ahk_one"}})
        instances = self.json(self.T3)["providerInstances"]
        self.assertEqual(instances["claudeAgent_own"]["config"]["homePath"], "~/.claude-own")
        self.assertEqual(instances["codex_own"]["config"]["homePath"], "~/.codex-own")
        self.assertFalse(instances["antigravity_own"]["enabled"])
        self.assertEqual(instances["antigravity_own"]["environment"], [self.AGY_TEMP])

        self.path(".claude-own/.credentials.json").write_text("{}", encoding="utf-8")
        self.seed(own=False)
        self.assertEqual(set(self.json(self.T3)["providerInstances"]), {"claudeAgent", "codex", "antigravity"})
        self.assertTrue(self.path(".claude-own/.credentials.json").exists())
        self.seed(own=True)
        self.assertIn("claudeAgent_own", self.json(self.T3)["providerInstances"])

    def test_second_run_changes_nothing(self):
        self.seed(own=True)
        before = self.snapshot()
        self.seed(own=True)
        self.assertEqual(self.snapshot(), before)

    def test_user_edits_stay_and_a_new_key_arrives(self):
        self.seed(own=True)

        def claude(d):
            d["model"] = "opus"
            d["env"]["MY_VAR"] = "1"
            del d["env"]["CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY"]

        def t3(d):
            d["defaultRuntimeMode"] = "approval-required"
            d["providerInstances"]["claudeAgent"]["displayName"] = "نام من"
            del d["providerInstances"]["codex"]
            d["providerInstances"]["antigravity"]["config"]["apiKey"] = "••••••"  # what T3 Code leaves behind
            d["providerInstances"]["antigravity"]["environment"].append({"name": "X", "value": "y"})

        self.change(self.CLAUDE, claude)
        self.change(self.T3, t3)
        self.change(".claude-own/settings.json", lambda d: d["env"].update(ANTHROPIC_CUSTOM_HEADERS="X-Mine: 1\nx-agenthub-key: old"))
        codex = self.path(self.CODEX)
        text = codex.read_text(encoding="utf-8").replace('model_provider = "agenthub"\n', 'model_provider = "agenthub"\nmodel = "mine" # note\n')
        codex.write_text(text.replace("/openai/v1", "/old") + '\n[projects."/home/dev/projects/a"]\ntrust_level = "trusted"\n', encoding="utf-8")

        self.seed("ahk_two", own=True)

        settings = self.json(self.CLAUDE)
        self.assertEqual((settings["model"], settings["env"]["MY_VAR"], settings["env"]["ANTHROPIC_AUTH_TOKEN"]), ("opus", "1", "ahk_two"))
        self.assertNotIn("CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY", settings["env"])
        t3_settings = self.json(self.T3)
        instances = t3_settings["providerInstances"]
        self.assertEqual((t3_settings["defaultRuntimeMode"], instances["claudeAgent"]["displayName"]), ("approval-required", "نام من"))
        self.assertNotIn("codex", instances)
        self.assertEqual(instances["antigravity"]["config"]["apiKey"], "ahk_two")
        self.assertEqual([e["name"] for e in instances["antigravity"]["environment"]], ["GOOGLE_GEMINI_BASE_URL", "TMPDIR", "X"])
        self.assertEqual(self.json(".claude-own/settings.json")["env"]["ANTHROPIC_CUSTOM_HEADERS"], "X-AgentHub-Key: ahk_two\nX-Mine: 1")
        config = self.toml(self.CODEX)
        self.assertEqual((config["model"], config["model_providers"]["agenthub"]["base_url"]), ("mine", GW + "/openai/v1"))
        self.assertEqual(config["projects"]["/home/dev/projects/a"]["trust_level"], "trusted")
        self.assertIn("# note", codex.read_text(encoding="utf-8"))
        self.assertEqual(self.toml(".codex-own/config.toml")["model_providers"]["agenthub_own"]["http_headers"], {"X-AgentHub-Key": "ahk_two"})

    def test_a_different_choice_of_provider_or_sign_in_is_kept(self):
        self.seed()
        codex = self.path(self.CODEX)
        codex.write_text(codex.read_text(encoding="utf-8").replace('model_provider = "agenthub"', 'model_provider = "openai"'), encoding="utf-8")
        self.change(self.T3, lambda d: d["providerInstances"]["antigravity"].update(config={"authMethod": "oauth-personal"}, environment=[]))
        self.change(".gemini/antigravity-cli/settings.json", lambda d: d.clear())
        self.seed("ahk_two")
        self.assertEqual(self.toml(self.CODEX)["model_provider"], "openai")
        self.assertEqual(self.json(self.T3)["providerInstances"]["antigravity"]["config"], {"authMethod": "oauth-personal"})
        self.assertEqual(self.json(".gemini/antigravity-cli/settings.json"), {})

    def test_existing_home_from_elsewhere(self):
        self.path(".codex").mkdir()
        self.path(self.CODEX).write_text('model = "x"\n\n[model_providers.other]\nname = "Other"\nbase_url = "http://o"\n', encoding="utf-8")
        self.seed()
        config = self.toml(self.CODEX)
        self.assertEqual((config["model"], config["model_provider"], set(config["model_providers"])), ("x", "agenthub", {"other", "agenthub"}))

    def test_other_codex_features_stay(self):
        self.path(".codex").mkdir()
        self.path(self.CODEX).write_text('[features] # mine\nenable_request_compression = true\nother = true\n\n[tui]\ntheme = "x"\n', encoding="utf-8")
        self.seed()
        before = self.snapshot()
        config = self.toml(self.CODEX)
        self.assertEqual(config["features"], {"enable_request_compression": False, "other": True})
        self.assertEqual((config["tui"], config["model_provider"]), ({"theme": "x"}, "agenthub"))
        self.seed()
        self.assertEqual(self.snapshot(), before)

    def test_files_that_do_not_parse_or_cannot_be_edited_safely_are_left_alone(self):
        broken = {
            self.CLAUDE: "{ not json",
            self.CODEX: "= broken",
            self.T3: "[]",
        }
        for name, text in broken.items():
            self.path(name).parent.mkdir(parents=True, exist_ok=True)
            self.path(name).write_text(text, encoding="utf-8")
        errors = self.seed()
        for name, text in broken.items():
            self.assertEqual(self.path(name).read_text(encoding="utf-8"), text)
        self.assertEqual(errors.count("left unchanged"), 3)
        for tricky in ('model_providers = { mine = { name = "m" } }\n', 'notes = """\n[model_providers.agenthub]\nkept?\n"""\n'):
            self.path(self.CODEX).write_text(tricky, encoding="utf-8")
            self.assertIn("left unchanged", self.seed())
            self.assertEqual(self.path(self.CODEX).read_text(encoding="utf-8"), tricky)

    @unittest.skipIf(os.name == "nt", "needs POSIX permissions")
    def test_files_with_keys_are_private(self):
        self.seed(own=True)
        for name in (self.CLAUDE, ".claude-own/settings.json", ".codex-own/config.toml", self.T3):
            self.assertEqual(self.path(name).stat().st_mode & 0o777, 0o600)


if __name__ == "__main__":
    unittest.main()
