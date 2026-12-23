"""Black-box workflows. All remote traffic stays within the temporary directory."""
import json
from pathlib import Path
import subprocess
import tempfile
import unittest

from test_stdio import DLL, git, isolated_git_env, make_repo


class Workflows(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="git demo ")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.env = isolated_git_env(self.root)
        self.env["GIT_ALLOW_PROTOCOL"] = "file"
        self.app = self.root / "app"
        self.lib = self.root / "lib"
        make_repo(self.app, self.env)
        make_repo(self.lib, self.env)
        self.git(self.lib, "branch", "-m", "trunk")
        self.config = Path(__file__).resolve().parents[1] / "examples/repositories.json"
        self.manifest = self.root / "repositories.json"
        self.manifest.write_bytes(self.config.read_bytes())
        self.tree = self.root / "trees/app/topic"
        self.topic = ["--branch", "topic", "--repo", "app"]

    def git(self, directory, *args):
        return git(directory, self.env, *args)

    def commit(self, directory, text):
        (directory / "tracked.txt").write_text(text + "\n", encoding="utf-8")
        self.git(directory, "commit", "-am", text)
        return self.git(directory, "rev-parse", "HEAD")

    def cli(self, operation, *args, ok=True, single=False):
        selection = ["--path", self.app] if single else ["--config", self.manifest]
        result = subprocess.run(
            ["dotnet", DLL, operation, *selection, *args], env=self.env, cwd=self.root,
            capture_output=True, encoding="utf-8", timeout=45,
        )
        self.assertIn(result.returncode, [0] if ok else [1, 2], result.stdout + result.stderr)
        reply = json.loads(result.stdout)
        self.assertIs(reply["ok"], ok)
        return [r["data"] for r in reply["results"]]

    def test_multi_repo_preflight_reuse_and_retained_branches(self):
        args = ["--repo", "app", "--repo", "lib", "--branch", "feature/ui", "--apply"]
        first = self.root / "trees/app/feature%2Fui"
        second = self.root / "trees/lib/feature%2Fui"
        second.mkdir(parents=True)
        self.cli("create", *args, ok=False)
        self.assertFalse(first.exists())
        second.rmdir()
        self.cli("create", *args)
        self.assertTrue(first.is_dir() and second.is_dir())
        self.assertEqual(["reuse", "reuse"], [x["action"] for x in self.cli("create", *args)])
        self.assertEqual(len(self.cli("validate", "--branch", "feature/ui")), 2)
        tip = self.commit(first, "work")
        important = second / "untracked.txt"
        important.write_text("keep")
        self.cli("remove", *args, ok=False)
        self.assertTrue(first.is_dir())
        self.assertEqual(important.read_text(), "keep")
        important.unlink()
        self.cli("remove", *args)
        self.assertFalse(first.exists() or second.exists())
        self.assertEqual(self.git(self.app, "rev-parse", "feature/ui"), tip)
        self.cli("create", *args)
        self.assertEqual(self.git(first, "rev-parse", "HEAD"), tip)

    def test_refuse_ignored_locked_or_wrong_branch(self):
        self.cli("create", *self.topic, "--apply")
        ignored = self.tree / "ignored.txt"
        (self.app / ".git/info").mkdir(exist_ok=True)
        (self.app / ".git/info/exclude").write_text("ignored.txt\n")
        ignored.write_text("precious")
        self.cli("remove", *self.topic, "--apply", ok=False)
        self.assertEqual(ignored.read_text(), "precious")
        ignored.unlink()
        self.git(self.app, "worktree", "lock", self.tree)
        self.cli("remove", *self.topic, "--apply", ok=False)
        self.git(self.app, "worktree", "unlock", self.tree)
        self.git(self.tree, "switch", "-c", "different")
        for command in ["merge", "remove", "create"]:
            self.cli(command, *self.topic, "--apply", ok=False)
        self.assertTrue(self.tree.exists())

    def test_conflict_aborts_and_preserves_stash(self):
        self.cli("create", *self.topic, "--apply")
        head = self.commit(self.tree, "feature change")
        self.commit(self.app, "base change")
        self.cli("validate", *self.topic, ok=False)
        pending = self.tree / "untracked.txt"
        pending.write_text("unsaved")
        self.cli("merge", *self.topic, "--apply", ok=False)
        self.assertTrue(pending.exists())
        conflict = self.cli("merge", *self.topic, "--apply", "--stash", ok=False)[0]
        self.assertTrue(conflict["aborted"])
        self.assertEqual(["tracked.txt"], conflict["conflictFiles"])
        self.assertEqual(head, self.git(self.tree, "rev-parse", "HEAD"))
        self.assertEqual("", self.git(self.tree, "status", "--porcelain"))
        stash = self.cli("stashes", *self.topic)[0][0]
        self.assertEqual(stash["commit"], conflict["createdStash"])
        self.assertEqual("unsaved", self.git(self.tree, "show", stash["commit"] + "^3:untracked.txt"))
        self.assertEqual("stash@{0}", stash["reference"])

    def test_local_remote_fetch_merge_and_ff_checkout(self):
        remote = self.root / "remote.git"
        self.git(self.root, "clone", "--bare", self.app, remote)
        self.git(self.app, "remote", "add", "origin", remote)
        data = json.loads(self.manifest.read_text())
        data["repositories"][0]["remote"] = "origin"
        self.manifest.write_text(json.dumps(data))
        self.cli("create", *self.topic, "--apply")
        old = self.git(self.app, "rev-parse", "HEAD")
        clone = self.root / "writer"
        self.git(self.root, "clone", remote, clone)
        new = self.commit(clone, "upstream")
        self.git(clone, "push", "origin", "main")
        self.assertFalse(self.cli("check", *self.topic)[0]["requiresUpdate"])
        self.assertTrue(self.cli("check", *self.topic, "--apply")[0]["requiresUpdate"])
        self.assertEqual(old, self.git(self.tree, "rev-parse", "HEAD"))
        self.assertEqual("merged", self.cli("merge", *self.topic, "--apply")[0]["state"])
        self.assertEqual(new, self.git(self.tree, "rev-parse", "HEAD"))
        self.assertEqual(old, self.git(self.app, "rev-parse", "HEAD"))
        self.git(self.app, "switch", "-c", "other")
        self.cli("check", *self.topic, "--main", ok=False)
        self.cli("merge", "--branch", "other", "--repo", "app", "--main", "--apply")
        (self.app / "tracked.txt").write_text("pending")
        self.cli("checkout", "--repo", "app", "--apply", ok=False)
        checked = self.cli("checkout", "--repo", "app", "--stash", "--apply")[0]
        self.assertEqual(checked["createdStash"], self.git(self.app, "rev-parse", "refs/stash"))
        self.assertEqual("main", self.git(self.app, "branch", "--show-current"))
        self.assertEqual(new, self.git(self.app, "rev-parse", "HEAD"))

    def test_lock_and_inherited_checkout_cannot_redirect_changes(self):
        lock = self.app / ".git/mcp-git.lock"
        lock.write_text("held")
        self.cli("create", *self.topic, "--apply", ok=False)
        self.assertFalse(self.tree.exists())
        self.assertEqual(lock.read_text(), "held")
        lock.unlink()
        self.env.update(GIT_DIR=str(self.lib / ".git"), GIT_WORK_TREE=str(self.lib))
        self.cli("create", *self.topic, "--apply")
        del self.env["GIT_DIR"], self.env["GIT_WORK_TREE"]
        self.assertEqual("topic", self.git(self.tree, "branch", "--show-current"))
        self.assertEqual("trunk", self.git(self.lib, "branch", "--format=%(refname:short)"))
        self.assertFalse(lock.exists())

    def test_checkout_rejects_diverged_base_before_stashing(self):
        upstream = self.root / "upstream"
        self.git(self.root, "clone", self.app, upstream)
        self.git(self.app, "remote", "add", "origin", upstream)
        self.commit(upstream, "remote change")
        self.commit(self.app, "local change")
        self.git(self.app, "switch", "-c", "active")
        (self.app / "tracked.txt").write_text("pending")
        self.cli("checkout", "--repo", "default", "--remote", "origin", "--apply", "--stash",
                 single=True, ok=False)
        self.assertEqual("active", self.git(self.app, "branch", "--show-current"))
        self.assertEqual("", self.git(self.app, "stash", "list"))
        self.assertEqual("pending", (self.app / "tracked.txt").read_text())

    def test_manifest_and_destination_guards(self):
        self.assertEqual("main", self.cli("status", single=True)[0]["branch"])
        for branch in ["main", "../escape", "-b", "foo/.git", "HEAD", "a\\b", "x:y"]:
            self.cli("create", "--branch", branch, "--repo", "app", "--apply", ok=False)
        self.cli("create", *self.topic, "--repo", "unknown", "--apply", ok=False)
        self.cli("create", *self.topic, "--repo", "app", "--apply", ok=False)
        self.assertFalse(self.tree.exists())
        data = json.loads(self.manifest.read_text())
        data["repositories"][0]["worktreeRoot"] = "lib/inside"
        self.manifest.write_text(json.dumps(data))
        self.cli("create", *self.topic, "--apply", ok=False)
        self.assertFalse((self.lib / "inside").exists())


if __name__ == "__main__":
    unittest.main()
