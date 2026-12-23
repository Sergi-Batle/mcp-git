using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace McpGit;

internal sealed record GitResult(int Code, string Output, string Error)
{
    public string Require()
    {
        if (Code != 0) throw new InvalidOperationException(Error);
        return Output.TrimEnd('\r', '\n');
    }
}

internal sealed class Git(string directory, CancellationToken token)
{
    public async Task<string> Run(params string[] args) => (await Try(args)).Require();

    public async Task<GitResult> Try(params string[] args)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        // Never inherit a caller's checkout, object store or injected per-command settings.
        // Keep its normal Git configuration, identity and transport restrictions.
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR", "GIT_INDEX_FILE",
            "GIT_OBJECT_DIRECTORY", "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_NAMESPACE", "GIT_PREFIX",
            "GIT_CONFIG", "GIT_CONFIG_COUNT", "GIT_CONFIG_PARAMETERS", "GIT_SHALLOW_FILE", "GIT_QUARANTINE_PATH" })
            info.Environment.Remove(name);
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GCM_INTERACTIVE"] = "never";
        info.Environment["GIT_MERGE_AUTOEDIT"] = "no";
        info.Environment["LC_ALL"] = "C";
        foreach (var arg in new[] { "--no-optional-locks", "--no-pager", "-c", "core.quotePath=false",
            "-c", "submodule.recurse=false", "-c", "merge.autoStash=false", "-c", "rerere.enabled=false" }.Concat(args))
            info.ArgumentList.Add(arg);

        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git.");
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"Git {args[0]} timed out. Inspect the repository before retrying.");
        }

        string message = (await error).Trim();
        if (args[0] == "fetch") message = "Fetch failed. Check the configured remote, base branch and credentials.";
        else message = Regex.Replace(message, @"(?i)(https?://)[^/\s]+@", "$1[redacted]@");
        if (message.Length == 0) message = $"Git {args[0]} failed with exit code {process.ExitCode}.";
        return new(process.ExitCode, await output, message);
    }
}
