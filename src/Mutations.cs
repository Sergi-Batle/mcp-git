namespace McpGit;

internal sealed partial class Workflow
{
    // Preview uses the cached ref. An explicitly configured remote may supply it on apply.
    private async Task<string?> ResolveBase()
    {
        if (repo.Remote != null)
        {
            Require((await Primary.Run("remote")).Split('\n').Contains(repo.Remote), "Remote is not configured.");
            if (request.Apply)
                await Primary.Run("fetch", "--no-tags", "--no-prune", "--no-recurse-submodules", "--no-write-fetch-head",
                    "--refmap=", repo.Remote, $"refs/heads/{repo.BaseBranch}:{repo.BaseRef}");
        }
        var commit = await Commit(Primary, repo.BaseRef);
        Require(commit != null || (!request.Apply && repo.Remote != null), $"Missing base {repo.BaseRef}.");
        return commit;
    }

    private async Task<Outcome> Create()
    {
        var path = Destination;
        var trees = await Trees();
        if (trees.Any(t => Catalog.Same(t.Path, path)))
        {
            await Linked();
            return Success(new { action = "reuse", path, branch = Branch });
        }
        Require(!File.Exists(path) && !Directory.Exists(path), "Destination already exists and is not a registered worktree.");
        Require(!trees.Any(t => string.Equals(t.Branch, Branch, StringComparison.OrdinalIgnoreCase)),
            "Branch is already checked out elsewhere.");
        var existing = await Commit(Primary, "refs/heads/" + Branch);
        var start = existing ?? await ResolveBase();
        if (request.Apply)
        {
            if (existing == null)
                await Primary.Run("worktree", "add", "--no-track", "-b", Branch, path, start!);
            else
                await Primary.Run("worktree", "add", "--no-guess-remote", path, Branch);
            await Linked();
        }
        return Success(new { action = "create", preview = !request.Apply, path, branch = Branch,
            existingBranch = existing != null, start, fetch = existing == null && repo.Remote != null });
    }

    private static async Task Ready(Git git)
    {
        string dir = await git.Run("rev-parse", "--absolute-git-dir");
        foreach (var marker in new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-apply",
            "rebase-merge", "sequencer", "BISECT_LOG", "index.lock" })
            Require(!Path.Exists(Path.Combine(dir, marker)), $"Git operation in progress ({marker}).");
        Require((await git.Run("ls-files", "-u")).Length == 0, "Unresolved index entries.");
    }

    private async Task<Outcome> Remove()
    {
        var git = await Linked(removing: true);
        await Ready(git);
        Require((await Changes(git, ignored: true)).Length == 0,
            "Refusing to remove a worktree containing changes, untracked or ignored files.");
        if (request.Apply) await Primary.Run("worktree", "remove", Destination);
        return Success(new { action = "remove", preview = !request.Apply, path = Destination,
            retainedBranch = Branch });
    }

    private async Task<bool> SaveChanges(Git git)
    {
        await Ready(git);
        if ((await Changes(git)).Length == 0) return false;
        Require(request.Stash, "Pending changes. Review them or explicitly enable stash.");
        if (request.Apply)
        {
            var before = await Commit(git, "refs/stash");
            var result = await git.Try("stash", "push", "--include-untracked", "-m", $"mcp-git {repo.Id} {DateTime.UtcNow:O}");
            var after = await Commit(git, "refs/stash");
            if (after != before) CreatedStash = after;
            result.Require();
            Require(CreatedStash != null && (await Changes(git)).Length == 0, "Stash did not leave a clean checkout.");
        }
        return true;
    }

    private async Task<Outcome> Checkout()
    {
        var git = Primary;
        var current = await Current(git);
        Require(current != null, "Refusing to leave a detached HEAD.");
        Require(!(await Trees()).Any(t => t.Branch == repo.BaseBranch && !Catalog.Same(t.Path, repo.Path)),
            "The base branch is checked out elsewhere.");
        var target = await ResolveBase();
        var local = await Commit(git, "refs/heads/" + repo.BaseBranch);
        if (local != null && target != null && local != target)
        {
            bool canAdvance = (await git.Try("merge-base", "--is-ancestor", local, target)).Code == 0;
            bool ahead = (await git.Try("merge-base", "--is-ancestor", target, local)).Code == 0;
            Require(canAdvance || ahead || (!request.Apply && repo.Remote != null),
                "Local and remote bases have diverged. Only fast-forward updates are supported.");
        }
        var stash = await SaveChanges(git);
        if (request.Apply)
        {
            if (local == null)
                await git.Run("checkout", "--no-overwrite-ignore", "-b", repo.BaseBranch, target!, "--");
            else if (current != repo.BaseBranch)
                await git.Run("checkout", "--no-overwrite-ignore", "--no-guess", repo.BaseBranch, "--");
            Require(await Current(git) == repo.BaseBranch, "Failed to switch to the configured base.");
            if (repo.Remote != null) await git.Run("merge", "--no-overwrite-ignore", "--ff-only", target!);
        }
        return Success(new { action = "checkout", preview = !request.Apply, previousBranch = current,
            repo.BaseBranch, target, fetch = repo.Remote != null, stash, CreatedStash });
    }

    private async Task<Outcome> Integrate(bool merge)
    {
        var git = request.Main ? Primary : await Linked();
        Require(await Current(git) == Branch, "The selected checkout is not on the requested feature branch.");
        var head = await Commit(git, "HEAD");
        Require(head != null, "The feature branch has no commits.");
        var target = await ResolveBase();
        int? behind = target == null ? null : (await Counts(git, target)).Behind;
        bool stash = merge && (behind != 0 || (!request.Apply && repo.Remote != null)) && await SaveChanges(git);
        string state = !merge ? "checked" : request.Apply ? "up_to_date" : "preview";
        if (merge && request.Apply && behind > 0)
        {
            Require(await Current(git) == Branch && await Commit(git, "HEAD") == head, "Branch changed during the operation.");
            var result = await git.Try("merge", "--ff", "--no-overwrite-ignore", "--no-edit", target!);
            if (result.Code != 0)
            {
                var files = (await git.Run("diff", "--name-only", "--diff-filter=U", "-z"))
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries);
                bool pending = await Commit(git, "MERGE_HEAD") != null;
                bool aborted = pending && (await git.Try("merge", "--abort")).Code == 0 && await Commit(git, "HEAD") == head;
                return Failure(files.Length > 0 ? "Merge conflict." : result.Error,
                    new { head, target, conflictFiles = files, aborted, CreatedStash });
            }
            state = "merged";
        }
        return Success(new { action = merge ? "merge" : "check", preview = !request.Apply, state,
            branch = Branch, head, repo.BaseRef, baseCommit = target, fetch = repo.Remote != null,
            missingBaseCommits = behind, requiresUpdate = behind.HasValue ? (bool?)(behind > 0 && state != "merged") : null,
            stash, CreatedStash, finalHead = await Commit(git, "HEAD") });
    }
}
