# mcp-git

Manage a feature branch across several local Git repositories from the command line or an MCP client. Each repository can use its own base branch, remote and worktree directory. The CLI and the ten MCP tools use the same execution engine.

**Writes preview by default.** Choose repository IDs explicitly and add `--apply` or `"apply": true` to execute. The server exposes a fixed set of operations. There is no arbitrary command runner, push, hard reset, forced removal or branch deletion.

## Start with one checkout

Build with the .NET 10 SDK and Git on PATH. The examples below use PowerShell. Tested with Git 2.56 on Windows.

```powershell
dotnet build src -c Release
$dll = (Resolve-Path ./src/bin/Release/net10.0/McpGit.dll).Path
dotnet $dll status --path .
dotnet $dll create --path . --repo default --branch feature/docs
```

The second call previews a worktree beside this repository. A single checkout has ID `default`, base `main`, and uses local refs. Pass `--base trunk` or `--remote origin` if needed. The current directory is used when you omit `--path`. Use a primary checkout with a committed base for the worktree examples.

## Try two disposable repositories

Run from the project root after the build above. This example uses a unique temporary directory and two local repositories. It leaves them available for inspection.

```powershell
$demo = Join-Path ([IO.Path]::GetTempPath()) ("git-demo-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $demo | Out-Null
$config = Join-Path $demo repositories.json
Copy-Item ./examples/repositories.json $config
git init -b main "$demo/app"
git init -b trunk "$demo/lib"
foreach ($id in 'app','lib') {
    git -C "$demo/$id" -c user.name=Demo -c user.email=demo@example.invalid commit --allow-empty -m Initial
}
$selection = @('--config', $config, '--repo', 'app', '--repo', 'lib', '--branch', 'feature/docs')
dotnet $dll repos --config $config
dotnet $dll create @selection
dotnet $dll create @selection --apply
dotnet $dll validate @selection
dotnet $dll status @selection
dotnet $dll remove @selection
dotnet $dll remove @selection --apply
```

### Manifest

Copy [examples/repositories.json](examples/repositories.json) into a private location and edit the entries. Relative paths resolve from the manifest directory. Use a separate root per repository.

```json
{
  "repositories": [
    { "id": "app", "path": "app", "baseBranch": "main", "remote": "origin", "worktreeRoot": "trees/app" },
    { "id": "lib", "path": "lib", "baseBranch": "trunk" }
  ]
}
```

- IDs are case-sensitive when selecting repositories. Use letters, digits, dots, underscores or hyphens, starting with a letter or digit.
- Omit `remote` for local operation. A remote is a configured Git remote name. Previews and reads use cached refs. Applying a check, merge, checkout or creation of a new branch fetches the configured base when a remote is set.
- `worktreeRoot` defaults to the checkout path plus `.worktrees`. Repository paths and worktree roots must be disjoint, without symlinks or junctions. A branch occupies one directory, so `feature/docs` becomes `feature%2Fdocs`.
- Use trusted local repositories, manifests and Git configuration. Git may run configured hooks, filters, credential helpers and transports. Keep secrets out of manifests, URLs, filenames and stash messages. The server uses the local user's permissions.

## Connect an MCP client

Use absolute paths so the client's working directory does not matter. Register the server in a client that supports stdio. For a single repository substitute `--path` and its checkout directory for `--config` and its file.

```json
{
  "mcpServers": {
    "mcp-git": {
      "command": "dotnet",
      "args": ["/absolute/path/McpGit.dll", "serve", "--config", "/absolute/path/repositories.json"]
    }
  }
}
```

To distribute the application with an installed .NET runtime, run `dotnet publish src -c Release -o out` and keep the whole output directory. A companion [agent skill](skills/mcp-git/SKILL.md) describes the workflow. No client settings are changed by the build.

| CLI | MCP tool | Purpose |
| --- | --- | --- |
| `repos` | `git_list_repositories` | Show the configured scope |
| `status` | `git_get_status` | Report branch, changes, stash summary and counts relative to the base |
| `stashes` | `git_list_stashes` | List shared stash refs, commits, dates and messages |
| `worktrees` | `git_list_worktrees` | Inspect registered checkouts, locks and stale entries |
| `validate` | `git_validate_worktrees` | Verify path, branch, cleanliness and cached base ancestry |
| `create` | `git_create_worktrees` | Create or reuse a worktree, preserving existing branch history |
| `check` | `git_check_base_updates` | Count missing base commits, with optional fetch |
| `merge` | `git_merge_base_into_worktrees` | Integrate the configured base into the selected feature branch |
| `checkout` | `git_checkout_base_branch` | Switch the primary checkout to its base and update by fast-forward only |
| `remove` | `git_remove_worktrees` | Remove clean managed worktrees and retain their branches |

Repeat `--repo ID` for a selection, equivalent to `"repositories": ["app","lib"]`. The last five commands require a selection, even for previews. Specify `--branch` for create, validate, check, merge and remove. Status and stashes default to the primary checkout. Check and merge accept `--main` to target the primary checkout if it already has the requested feature branch active.

A preview call to `git_create_worktrees` takes `{"repositories":["app","lib"],"branch":"feature/docs"}`. Inspect the paths, then add `"apply":true` to execute. CLI JSON and MCP structured content share `ok`, `results` and `error`. Each result includes `id`, `ok`, `data` and `error`. A failed operation sets MCP `isError` or a nonzero CLI exit code.

## Failure and recovery

- Before applying, the engine locks the selected repositories for cooperating writers and checks all targets. Execution follows manifest order and stops on failure. The batch is not atomic. Earlier changes and fetched refs may remain. Avoid simultaneous external Git operations.
- Checkout and merge refuse pending changes when they need a clean tree. With explicit `--stash`, tracked and untracked changes are saved. Record `createdStash`, the stash commit ID. Recover it deliberately with Git after reviewing the target. Stashes are never automatically popped.
- A conflicted merge attempts `git merge --abort`. Inspect `conflictFiles`, `aborted` and `createdStash`. If interrupted, timed out or unable to abort, inspect Git status before continuing. Individual Git commands have a two-minute deadline.
- Removal refuses locked, mismatched, dirty or unregistered worktrees, including those with ignored files. Review generated files manually before removing. A clean validation checks Git status and ancestry, so ignored build files can still block removal.

## Tests

```powershell
dotnet build src -c Release
python -m unittest discover -s tests -v
```

The Python 3.12 standard-library tests create temporary repositories and a local bare remote. They exercise the CLI, MCP initialization and schemas, change preservation, conflict recovery and multi-repository selection without requiring a network service.
