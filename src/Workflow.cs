namespace McpGit;

internal sealed partial class Workflow(Repository repo, Request request, CancellationToken token)
{
    private Git Primary => new(repo.Path, token);
    private string Branch => request.Branch!;
    private string Destination => repo.Destination(Branch);
    private string GitDir => Path.Combine(repo.Path, ".git");
    public string? CreatedStash { get; private set; }

    private Outcome Success(object data) => new(repo.Id, true, data);
    private Outcome Failure(string error, object? data = null) => new(repo.Id, false, data, error);
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public async Task<Outcome> Run(string operation)
    {
        if (operation == "git_list_repositories") return Success(repo);
        Catalog.CheckPath(GitDir);
        Require(Directory.Exists(GitDir), "Expected a primary, non-bare Git checkout.");
        await VerifyRoot(Primary, repo.Path);
        switch (operation)
        {
            case "git_get_status":
                return await Status(request.Branch == null ? Primary : await Linked());
            case "git_list_stashes":
                return Success(await Stashes(request.Branch == null ? Primary : await Linked()));
            case "git_list_worktrees":
                return Success(await Trees());
            case "git_validate_worktrees":
                return await Validate();
            case "git_create_worktrees":
                return await Create();
            case "git_remove_worktrees":
                return await Remove();
            case "git_checkout_base_branch":
                return await Checkout();
            case "git_check_base_updates":
            case "git_merge_base_into_worktrees":
                return await Integrate(operation == "git_merge_base_into_worktrees");
            default:
                return Failure("Unknown operation.");
        }
    }

    private async Task VerifyRoot(Git git, string path)
    {
        var root = await git.Run("rev-parse", "--show-toplevel");
        var common = await git.Run("rev-parse", "--path-format=absolute", "--git-common-dir");
        Require(Catalog.Same(path, root) && Catalog.Same(GitDir, common), "Unexpected Git root or common directory.");
    }

    private sealed record Tree(string Path, string? Head, string? Branch, bool Locked, bool Prunable);

    private async Task<Tree[]> Trees()
    {
        string raw = await Primary.Run("worktree", "list", "--porcelain", "-z");
        return raw.Split("\0\0", StringSplitOptions.RemoveEmptyEntries).Select(block =>
        {
            string[] fields = block.Split('\0');
            string? Read(string prefix) => fields.FirstOrDefault(x => x.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
            return new Tree(Read("worktree ")!, Read("HEAD "), Read("branch refs/heads/"),
                fields.Any(x => x.StartsWith("locked")), fields.Any(x => x.StartsWith("prunable")));
        }).ToArray();
    }

    private static async Task<string?> Current(Git git)
    {
        var result = await git.Try("symbolic-ref", "-q", "HEAD");
        if (result.Code == 1) return null;
        string reference = result.Require();
        return reference.StartsWith("refs/heads/") ? reference[11..] : null;
    }

    private async Task<Git> Linked(bool removing = false)
    {
        var path = Destination;
        var found = (await Trees()).SingleOrDefault(t => Catalog.Same(t.Path, path));
        if (found == null || found.Prunable || !File.Exists(Path.Combine(path, ".git")))
            throw new InvalidOperationException($"Missing or stale worktree at {path}.");
        Require(!removing || !found.Locked, "Worktree is locked.");
        var git = new Git(path, token);
        await VerifyRoot(git, path);
        Require(found.Branch == Branch && await Current(git) == Branch, "Unexpected worktree branch.");
        return git;
    }

    private sealed record Stash(string Reference, string Commit, string Date, string Message);
    private static async Task<Stash[]> Stashes(Git git)
    {
        var raw = await git.Run("stash", "list", "-z", "--format=%gd%x00%H%x00%cI%x00%gs");
        if (raw.Length == 0) return [];
        return raw[..^1].Split('\0').Chunk(4).Select(f => new Stash(f[0], f[1], f[2], f[3])).ToArray();
    }

    private static async Task<string[]> Changes(Git git, bool ignored = false)
    {
        var args = new List<string> { "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none" };
        if (ignored) args.Add("--ignored=matching");
        return (await git.Run(args.ToArray())).Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    private static async Task<string?> Commit(Git git, string reference)
    {
        var result = await git.Try("rev-parse", "--quiet", "--verify", "--end-of-options", reference + "^{commit}");
        return result.Code == 1 ? null : result.Require();
    }

    private static async Task<(int Ahead, int Behind)> Counts(Git git, string reference)
    {
        var counts = (await git.Run("rev-list", "--left-right", "--count", $"HEAD...{reference}")).Split('\t');
        return (int.Parse(counts[0]), int.Parse(counts[1]));
    }

    private async Task<Outcome> Status(Git git)
    {
        var changes = await Changes(git);
        var stashes = await Stashes(git);
        var head = await Commit(git, "HEAD");
        var baseCommit = await Commit(git, repo.BaseRef);
        (int? ahead, int? behind) = (null, null);
        if (head != null && baseCommit != null) (ahead, behind) = await Counts(git, baseCommit);
        return Success(new { branch = await Current(git), head, repo.BaseRef, baseCommit, ahead, behind,
            isDirty = changes.Length > 0, changes, stashCount = stashes.Length, latestStash = stashes.FirstOrDefault() });
    }

    private async Task<Outcome> Validate()
    {
        var git = await Linked();
        var changes = await Changes(git);
        var baseCommit = await Commit(git, repo.BaseRef);
        var baseAncestor = baseCommit != null && (await Counts(git, baseCommit)).Behind == 0;
        var valid = changes.Length == 0 && baseAncestor;
        return new(repo.Id, valid, new { path = Destination, branch = Branch, isDirty = changes.Length != 0,
            repo.BaseRef, baseCommit, baseAncestor, isValid = valid },
            valid ? null : "Worktree is dirty or does not contain the cached base.");
    }
}
