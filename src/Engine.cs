namespace McpGit;

internal sealed record Request(string[]? Repositories = null, string? Branch = null,
    bool Main = false, bool Apply = false, bool Stash = false);
internal sealed record Reply(bool Ok, object[] Results, string? Error = null);
internal sealed record Outcome(string Id, bool Ok, object? Data = null, string? Error = null);

internal sealed class Engine(Repository[] catalog)
{
    private readonly SemaphoreSlim gate = new(1, 1);

    public async Task<Reply> RunAsync(string operation, Request request, CancellationToken token)
    {
        bool write = operation is "git_create_worktrees" or "git_remove_worktrees" or "git_checkout_base_branch"
            or "git_check_base_updates" or "git_merge_base_into_worktrees";
        var ids = request.Repositories;
        if (write && ids is not { Length: > 0 })
            return new(false, [], "Select at least one repository explicitly.");
        if (ids != null && (ids.Length == 0 || ids.Distinct().Count() != ids.Length ||
            ids.Any(id => !catalog.Any(r => r.Id == id))))
            return new(false, [], "Unknown, duplicate or empty repository selection.");
        if ((!write && request.Apply) ||
            (request.Main && operation is not ("git_check_base_updates" or "git_merge_base_into_worktrees")) ||
            (request.Stash && operation is not ("git_checkout_base_branch" or "git_merge_base_into_worktrees")) ||
            (request.Branch != null && operation is "git_checkout_base_branch" or "git_list_repositories" or "git_list_worktrees"))
            return new(false, [], "Unsupported option for this operation.");
        bool needBranch = operation is "git_create_worktrees" or "git_validate_worktrees" or "git_remove_worktrees"
            or "git_check_base_updates" or "git_merge_base_into_worktrees";
        var selected = catalog.Where(r => ids == null || ids.Contains(r.Id)).ToArray();
        if (needBranch || request.Branch != null)
        {
            try { Catalog.CheckBranch(request.Branch); }
            catch (ArgumentException ex) { return new(false, [], ex.Message); }
            if (selected.Any(r => r.BaseBranch.Equals(request.Branch, StringComparison.OrdinalIgnoreCase)))
                return new(false, [], "The feature branch cannot be the configured base.");
        }

        await gate.WaitAsync(token);
        var locks = new List<FileStream>();
        try
        {
            if (request.Apply)
            {
                foreach (var repo in selected)
                {
                    var dir = Path.Combine(repo.Path, ".git");
                    Catalog.CheckPath(dir);
                    if (!Directory.Exists(dir)) return new(false, [], $"Expected a primary checkout for {repo.Id}.");
                    var file = Path.Combine(dir, "mcp-git.lock");
                    try
                    {
                        locks.Add(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                            1, FileOptions.DeleteOnClose));
                    }
                    catch (IOException) { return new(false, [], $"Unable to lock {repo.Id}. Check for another operation."); }
                }
            }

            // Check every target before the first mutation. A later Git failure can still leave partial success.
            var preview = await Execute(selected, operation, request with { Apply = false }, token);
            if (!request.Apply) return preview;
            if (!preview.Ok) return preview with { Error = "Preflight failed. No changes were applied." };
            return await Execute(selected, operation, request, token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(false, [], ex.Message); }
        finally
        {
            foreach (var handle in locks) handle.Dispose();
            gate.Release();
        }
    }

    private static async Task<Reply> Execute(Repository[] repos, string operation, Request request, CancellationToken token)
    {
        var results = new List<Outcome>();
        foreach (var repo in repos)
        {
            token.ThrowIfCancellationRequested();
            var workflow = new Workflow(repo, request, token);
            try
            {
                var outcome = await workflow.Run(operation);
                results.Add(outcome);
                if (!outcome.Ok && request.Apply) break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                results.Add(new(repo.Id, false, new { workflow.CreatedStash }, ex.Message));
                if (request.Apply) break;
            }
        }
        return new(results.All(r => r.Ok), results.ToArray());
    }
}
