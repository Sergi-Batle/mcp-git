using System.Text.Json;
using McpGit;

if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
{
    Console.WriteLine("""
        McpGit <command> [--config FILE | --path DIRECTORY [--base BRANCH] [--remote NAME]]
        serve                         Start the MCP stdio server
        repos                         Show the manifest
        status | stashes [--branch B] Inspect main checkout or a linked worktree
        worktrees                     List registered worktrees
        validate --branch B           Check worktree, branch, cleanliness and base ancestry
        create | remove --branch B    Add or remove a linked worktree, keeping its branch
        checkout [--stash]            Switch the main checkout to its base
        check --branch B [--main]     Compare a feature branch with its base
        merge --branch B [--main] [--stash]
                                      Merge the configured base into the feature branch

        Select repositories with --repo ID (repeatable). Required for create, remove,
        checkout, check and merge. These preview by default. Pass --apply to execute.
        Without a manifest the current directory is repository 'default', local base 'main'.
        """);
    return 0;
}

var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
using var stopping = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stopping.Cancel(); };
try
{
    var values = new Dictionary<string, string>();
    var ids = new List<string>();
    for (int i = 1; i < args.Length; i++)
    {
        string key = args[i];
        var value = key switch
        {
            "--apply" or "--main" or "--stash" => "true",
            "--repo" or "--branch" or "--config" or "--path" or "--base" or "--remote"
                when i + 1 < args.Length && !args[i + 1].StartsWith("--") => args[++i],
            _ => throw new ArgumentException($"Unknown or incomplete option {key}")
        };
        if (key == "--repo") ids.Add(value);
        else if (!values.TryAdd(key, value)) throw new ArgumentException($"Repeated option {key}");
    }

    var request = new Request(ids.Count == 0 ? null : ids.ToArray(), values.GetValueOrDefault("--branch"),
        values.ContainsKey("--main"), values.ContainsKey("--apply"), values.ContainsKey("--stash"));
    var engine = new Engine(Catalog.Load(values));
    if (args[0] == "serve")
    {
        if (request != new Request()) throw new ArgumentException("serve only accepts repository configuration.");
        await Server.RunAsync(engine, stopping.Token);
        return 0;
    }

    var operation = args[0] switch
    {
        "repos" => "git_list_repositories",
        "status" => "git_get_status",
        "stashes" => "git_list_stashes",
        "worktrees" => "git_list_worktrees",
        "validate" => "git_validate_worktrees",
        "checkout" => "git_checkout_base_branch",
        "create" => "git_create_worktrees",
        "check" => "git_check_base_updates",
        "merge" => "git_merge_base_into_worktrees",
        "remove" => "git_remove_worktrees",
        _ => throw new ArgumentException("Unknown command. Run with --help for usage.")
    };
    var reply = await engine.RunAsync(operation, request, stopping.Token);
    Console.WriteLine(JsonSerializer.Serialize(reply, json));
    return reply.Ok ? 0 : 1;
}
catch (OperationCanceledException) { return 130; }
catch (Exception ex)
{
    var message = JsonSerializer.Serialize(new Reply(false, [], ex.Message), json);
    (args[0] == "serve" ? Console.Error : Console.Out).WriteLine(message);
    return 2;
}
