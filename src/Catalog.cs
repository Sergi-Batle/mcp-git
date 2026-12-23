using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace McpGit;

internal sealed record Repository(string Id, string Path, string BaseBranch, string? Remote, string WorktreeRoot)
{
    public string BaseRef => Remote is null ? $"refs/heads/{BaseBranch}" : $"refs/remotes/{Remote}/{BaseBranch}";

    public string Destination(string branch)
    {
        var path = System.IO.Path.Combine(WorktreeRoot, Uri.EscapeDataString(branch));
        Catalog.CheckPath(path);
        return path;
    }
}

internal static class Catalog
{
    private sealed record Entry(string Id, string Path, string BaseBranch = "main", string? Remote = null, string? WorktreeRoot = null);
    private sealed record Manifest(Entry[] Repositories);
    private static readonly StringComparison Comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool Same(string a, string b) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), Comparison);

    private static bool Within(string a, string b) =>
        Same(a, b) || Path.GetFullPath(a).StartsWith(Path.TrimEndingDirectorySeparator(b) + Path.DirectorySeparatorChar, Comparison);

    public static void CheckPath(string path)
    {
        for (var entry = new DirectoryInfo(path); entry != null; entry = entry.Parent)
        {
            if (entry.LinkTarget != null || (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new InvalidOperationException($"Linked directories are not allowed: {entry.FullName}");
        }
    }

    private static bool Identifier(string? s) =>
        s != null && Regex.IsMatch(s, @"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z") && !s.Contains("..") && !s.EndsWith('.');

    public static void CheckBranch(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch) || branch.StartsWith('-') || branch == "@" ||
            branch.Contains("..") || branch.Contains("@{") ||
            branch.Any(c => char.IsControl(c) || " ~^:?*[\\\"<>|".Contains(c)) ||
            branch.Split('/').Any(s => s.Length == 0 || s.StartsWith('.') || s.EndsWith('.') ||
                s.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(s, @"^(HEAD|CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)", RegexOptions.IgnoreCase)))
            throw new ArgumentException("Expected a valid, portable Git branch name.");
    }

    public static Repository[] Load(Dictionary<string, string> options)
    {
        var directory = Directory.GetCurrentDirectory();
        Entry[] entries;
        if (options.TryGetValue("--config", out var config))
        {
            if (options.Keys.Any(k => k is "--path" or "--remote" or "--base"))
                throw new ArgumentException("--config cannot be combined with --path, --base or --remote.");
            directory = Path.GetDirectoryName(Path.GetFullPath(config))!;
            var json = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                AllowDuplicateProperties = false
            };
            entries = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(config), json)?.Repositories ?? [];
        }
        else entries = [new("default", options.GetValueOrDefault("--path", "."),
            options.GetValueOrDefault("--base", "main"), options.GetValueOrDefault("--remote"))];

        if (entries.Length == 0) throw new ArgumentException("No repositories configured.");
        var repos = new List<Repository>();
        foreach (var e in entries)
        {
            if (e == null || !Identifier(e.Id) || string.IsNullOrWhiteSpace(e.Path) ||
                (e.Remote != null && !Identifier(e.Remote)) ||
                repos.Any(r => r.Id.Equals(e.Id, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("Invalid repository entry or duplicate ID.");
            CheckBranch(e.BaseBranch);
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(e.Path, directory));
            var root = e.WorktreeRoot == null ? path + ".worktrees" :
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(e.WorktreeRoot, directory));
            CheckPath(path);
            CheckPath(root);
            if (Directory.GetParent(path) == null || Directory.GetParent(root) == null ||
                Within(path, root) || Within(root, path) ||
                repos.Any(r => Within(r.Path, root) || Within(root, r.Path) || Within(path, r.WorktreeRoot) ||
                    Within(r.WorktreeRoot, path) || Within(r.WorktreeRoot, root) || Within(root, r.WorktreeRoot) ||
                    Within(path, r.Path) || Within(r.Path, path)))
                throw new ArgumentException("Repository and worktree roots must be distinct, non-overlapping directories.");
            repos.Add(new Repository(e.Id, path, e.BaseBranch, e.Remote, root));
        }
        return repos.ToArray();
    }
}
