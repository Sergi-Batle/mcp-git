"""Run with `python tests/test_stdio.py` after building the Release server."""

import json
import os
from pathlib import Path
from queue import Empty, Queue
import subprocess
import tempfile
from threading import Thread
import time
import unittest


DLL = Path(__file__).resolve().parents[1] / "src/bin/Release/net10.0/McpGit.dll"
TIMEOUT = 20
BRANCH = "topic"

# Required and optional input properties for each public tool.
TOOLS = {
    "git_list_repositories": ((), ()),
    "git_get_status": ((), ("repositories", "branch")),
    "git_list_stashes": ((), ("repositories", "branch")),
    "git_list_worktrees": ((), ("repositories",)),
    "git_validate_worktrees": (("branch",), ("repositories",)),
    "git_checkout_base_branch": (("repositories",), ("apply", "stash")),
    "git_create_worktrees": (("repositories", "branch"), ("apply",)),
    "git_check_base_updates": (("repositories", "branch"), ("main", "apply")),
    "git_merge_base_into_worktrees": (
        ("repositories", "branch"), ("main", "apply", "stash")
    ),
    "git_remove_worktrees": (("repositories", "branch"), ("apply",)),
}


class StdioClient:
    def __init__(self, args, cwd, env):
        self.stderr_path = cwd / "server.stderr"
        with self.stderr_path.open("wb") as stderr:
            self.process = subprocess.Popen(
                args, cwd=cwd, env=env, stdin=subprocess.PIPE,
                stdout=subprocess.PIPE, stderr=stderr,
            )
        self.lines = Queue()
        self.next_id = 0
        self.reader = Thread(target=self._read_stdout, daemon=True)
        self.reader.start()

    def _read_stdout(self):
        try:
            for line in self.process.stdout:
                self.lines.put(line)
        finally:
            self.lines.put(None)

    def _fail(self, message):
        with self.stderr_path.open("rb") as stderr:
            stderr.seek(max(0, stderr.seek(0, os.SEEK_END) - 8192))
            tail = stderr.read().decode("utf-8", errors="replace").strip()
        raise AssertionError(f"{message}\nServer stderr: {tail or '(empty)'}")

    def _send(self, method, params, request_id=None):
        message = {"jsonrpc": "2.0", "method": method}
        if params is not None:
            message["params"] = params
        if request_id is not None:
            message["id"] = request_id
        try:
            self.process.stdin.write(json.dumps(message).encode("utf-8") + b"\n")
            self.process.stdin.flush()
        except OSError as error:
            self._fail(f"Could not send {method}: {error}")

    def notify(self, method):
        self._send(method, None)

    def request(self, method, params=None):
        self.next_id += 1
        request_id = self.next_id
        self._send(method, params, request_id)
        deadline = time.monotonic() + TIMEOUT
        while time.monotonic() < deadline:
            try:
                line = self.lines.get(timeout=max(0, deadline - time.monotonic()))
            except Empty:
                break
            if line is None:
                self._fail(f"Server closed stdout while handling {method}")
            try:
                message = json.loads(line)
            except (ValueError, UnicodeError):
                self._fail(f"Invalid JSON on stdout while handling {method}: {line[:500]!r}")
            if not isinstance(message, dict) or message.get("jsonrpc") != "2.0":
                self._fail(f"Invalid JSON-RPC envelope while handling {method}: {message!r}")
            if "id" not in message and "method" in message:
                continue  # Unsolicited notification, not the response to this request.
            if message.get("id") != request_id or "error" in message or "result" not in message:
                self._fail(f"Unexpected response to {method} (id {request_id}): {message!r}")
            return message["result"]
        self._fail(f"Timed out waiting for {method} (id {request_id})")

    def close(self):
        try:
            self.process.stdin.close()
        except BrokenPipeError:
            pass
        try:
            self.process.wait(timeout=3)
        except subprocess.TimeoutExpired:
            self.process.kill()
            self.process.wait(timeout=TIMEOUT)
        self.reader.join(timeout=3)
        self.process.stdout.close()


def isolated_git_env(root):
    env = {key: value for key, value in os.environ.items() if not key.upper().startswith("GIT_")}
    config = root / "gitconfig"
    config.touch()
    env.update(
        GIT_CONFIG_GLOBAL=str(config), GIT_CONFIG_NOSYSTEM="1",
        GIT_ALLOW_PROTOCOL="", GIT_TERMINAL_PROMPT="0",
        GIT_AUTHOR_NAME="Stdio Test", GIT_AUTHOR_EMAIL="stdio-test@example.invalid",
        GIT_COMMITTER_NAME="Stdio Test", GIT_COMMITTER_EMAIL="stdio-test@example.invalid",
    )
    return env


def git(cwd, env, *args):
    completed = subprocess.run(
        ["git", *args], cwd=cwd, env=env, capture_output=True,
        encoding="utf-8", errors="replace", timeout=TIMEOUT,
    )
    if completed.returncode:
        raise AssertionError(f"git {args!r} exited {completed.returncode}: {completed.stderr}")
    return completed.stdout.strip()


def make_repo(path, env):
    path.mkdir()
    git(path, env, "init", "--initial-branch=main", "--template=")
    (path / "tracked.txt").write_text("Fixture\n", encoding="utf-8")
    git(path, env, "add", "tracked.txt")
    git(path, env, "commit", "-m", "Initial test commit")


def schema_variants(schema):
    for keyword in ("anyOf", "oneOf"):
        if keyword in schema:
            for variant in schema[keyword]:
                yield from schema_variants(variant)
            return
    types = schema["type"]
    for kind in ([types] if isinstance(types, str) else types):
        if kind != "null":
            yield kind, schema


class StdioTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        if not DLL.is_file():
            raise FileNotFoundError(f"Release server not found: {DLL}. Build src/McpGit.csproj in Release mode first.")

    def setUp(self):
        temporary = tempfile.TemporaryDirectory(prefix="mcp-git-stdio-")
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        self.env = isolated_git_env(root)
        config_dir = root / "config"
        config_dir.mkdir()
        self.repos = {name: config_dir / name for name in ("app", "other")}
        entries = []
        for name, repo in self.repos.items():
            make_repo(repo, self.env)
            entries.append({
                "id": name, "path": name, "baseBranch": "main", "remote": None,
                "worktreeRoot": "trees" if name == "app" else "other-trees",
            })
        manifest = config_dir / "repositories.json"
        manifest.write_text(json.dumps({"repositories": entries}), encoding="utf-8")
        self.tree = config_dir / "trees" / BRANCH
        self.other_tree = config_dir / "other-trees" / BRANCH
        self.client = StdioClient(["dotnet", str(DLL), "serve", "--config", str(manifest)], root, self.env)
        self.addCleanup(self.client.close)
        initialized = self.client.request("initialize", {
            "protocolVersion": "2025-06-18",
            "capabilities": {},
            "clientInfo": {"name": "stdio-tests", "version": "1.0"},
        })
        self.assertIn(initialized["protocolVersion"], ("2025-06-18", "2025-11-25"))
        self.assertIsInstance(initialized["capabilities"]["tools"], dict)
        self.client.notify("notifications/initialized")

    def call_tool(self, name, arguments=None, *, ok=True, ids=None):
        params = {"name": name}
        if arguments is not None:
            params["arguments"] = arguments
        result = self.client.request("tools/call", params)
        self.assertIs(result.get("isError", False), not ok, result)
        reply = result["structuredContent"]
        texts = [block["text"] for block in result["content"] if block["type"] == "text"]
        self.assertEqual(len(texts), 1, result)
        self.assertEqual(reply, json.loads(texts[0]))
        self.assertIsInstance(reply, dict)
        self.assertIs(reply["ok"], ok, reply)
        self.assertIsInstance(reply["results"], list)
        if ids is not None:
            self.assertCountEqual([row["id"] for row in reply["results"]], ids)

    def repo_git(self, repo_id, *args):
        return git(self.repos[repo_id], self.env, *args)

    def worktrees(self, repo_id):
        return self.repo_git(repo_id, "worktree", "list", "--porcelain")

    def snapshot(self):
        return {
            name: (self.worktrees(name), self.repo_git(name, "show-ref", "--heads"))
            for name in self.repos
        }

    def test_tool_contract_and_reads(self):
        listed = []
        page = self.client.request("tools/list")
        seen_cursors = set()
        while True:
            listed.extend(page["tools"])
            cursor = page.get("nextCursor")
            if cursor is None:
                break
            self.assertNotIn(cursor, seen_cursors)
            seen_cursors.add(cursor)
            page = self.client.request("tools/list", {"cursor": cursor})
        self.assertCountEqual([tool["name"] for tool in listed], list(TOOLS))
        for tool in listed:
            with self.subTest(tool=tool["name"]):
                required, optional = TOOLS[tool["name"]]
                schema = tool["inputSchema"]
                self.assertEqual(schema["type"], "object")
                self.assertCountEqual(schema.get("required", []), required)
                properties = schema.get("properties", {})
                self.assertCountEqual(list(properties), required + optional)
                for name, property_schema in properties.items():
                    variants = list(schema_variants(property_schema))
                    expected = {"repositories": "array", "branch": "string"}.get(name, "boolean")
                    self.assertEqual([kind for kind, _ in variants], [expected], name)
                    if expected == "array":
                        items = variants[0][1]["items"]
                        self.assertEqual([kind for kind, _ in schema_variants(items)], ["string"])
                    if expected == "boolean" and "default" in property_schema:
                        self.assertIs(property_schema["default"], False, name)
        before = self.snapshot()
        self.call_tool("git_list_repositories", ids=self.repos)
        self.call_tool("git_get_status", ids=self.repos)
        self.call_tool("git_list_stashes", {"repositories": ["other"]}, ids=["other"])
        self.call_tool("git_list_worktrees", ids=self.repos)
        self.assertEqual(self.snapshot(), before)

    def test_worktree_lifecycle(self):
        selection = {"repositories": ["app"], "branch": BRANCH}
        before = self.snapshot()
        base_commit = self.repo_git("app", "rev-parse", "refs/heads/main")

        self.call_tool("git_create_worktrees", selection, ids=["app"])
        self.assertFalse(self.tree.exists())
        self.assertEqual(self.snapshot(), before)

        self.call_tool("git_create_worktrees", {**selection, "apply": True}, ids=["app"])
        self.assertTrue(self.tree.is_dir())
        self.assertIn(f"branch refs/heads/{BRANCH}", self.worktrees("app").splitlines())
        self.assertEqual(git(self.tree, self.env, "branch", "--show-current"), BRANCH)
        self.assertEqual(git(self.tree, self.env, "rev-parse", "HEAD"), base_commit)
        self.assertTrue((self.tree / "tracked.txt").is_file())
        self.assertEqual(self.repo_git("app", "branch", "--show-current"), "main")
        self.call_tool("git_validate_worktrees", selection, ids=["app"])
        self.call_tool("git_get_status", selection, ids=["app"])

        created = self.snapshot()
        self.call_tool("git_remove_worktrees", selection, ids=["app"])
        self.assertTrue(self.tree.is_dir())
        self.assertEqual(self.snapshot(), created)
        self.call_tool("git_remove_worktrees", {**selection, "apply": True}, ids=["app"])
        self.assertFalse(self.tree.exists())
        self.assertEqual(self.worktrees("app"), before["app"][0])
        self.assertEqual(self.snapshot()["other"], before["other"])
        self.assertFalse(self.other_tree.exists())

    def test_write_requires_repositories(self):
        before = self.snapshot()
        self.call_tool("git_create_worktrees", {
            "repositories": ["app"], "branch": BRANCH, "apply": True, "force": True
        }, ok=False)
        for tool, (required, optional) in TOOLS.items():
            if "apply" not in optional:
                continue
            with self.subTest(tool=tool):
                arguments = {"apply": True}
                if "branch" in required:
                    arguments["branch"] = BRANCH
                self.call_tool(tool, arguments, ok=False)
        self.assertFalse(self.tree.exists())
        self.assertFalse(self.other_tree.exists())
        self.assertEqual(self.snapshot(), before)


if __name__ == "__main__":
    unittest.main()
