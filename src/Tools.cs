using System;
using System.ComponentModel;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpGit;

[McpServerToolType]
internal sealed class Tools(Engine engine)
{
    private const string ListRepositoriesName = "git_list_repositories";
    private const string GetStatusName = "git_get_status";
    private const string ListStashesName = "git_list_stashes";
    private const string ListWorktreesName = "git_list_worktrees";
    private const string ValidateWorktreesName = "git_validate_worktrees";
    private const string CheckoutBaseBranchName = "git_checkout_base_branch";
    private const string CreateWorktreesName = "git_create_worktrees";
    private const string CheckBaseUpdatesName = "git_check_base_updates";
    private const string MergeBaseIntoWorktreesName = "git_merge_base_into_worktrees";
    private const string RemoveWorktreesName = "git_remove_worktrees";

    private const string OptionalRepositories = "Repository IDs. Omit to inspect all configured repositories.";
    private const string RequiredRepositories = "Select one or more configured repository IDs explicitly.";
    private const string OptionalBranch = "Branch of the worktree to inspect. Omit to use the main checkout.";
    private const string RequiredBranch = "The target branch name, not the configured base branch.";
    private const string MainCheckout = "Use the main checkout, which must already be on the target branch. Defaults to false (use the branch worktree).";
    private const string ApplyChanges = "Set to true to apply the operation. Defaults to false (preview without making changes).";
    private const string StashChanges = "With apply enabled, stash tracked and untracked changes before the operation. The stash is not reapplied.";

    private static readonly JsonSerializerOptions ReplyJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [McpServerTool(Name = ListRepositoriesName, ReadOnly = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("List configured repositories and their base and worktree settings.")]
    public Task<CallToolResult> ListRepositories(CancellationToken token) =>
        RunAsync(ListRepositoriesName, new(), token);

    [McpServerTool(Name = GetStatusName, ReadOnly = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("Report Git status for the main checkout or the worktree for a branch.")]
    public Task<CallToolResult> GetStatus(CancellationToken token,
        [Description(OptionalRepositories)] string[]? repositories = null,
        [Description(OptionalBranch)] string? branch = null) =>
        RunAsync(GetStatusName, new(Repositories: repositories, Branch: branch), token);

    [McpServerTool(Name = ListStashesName, ReadOnly = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("List Git stash entries, which are shared across a repository's worktrees.")]
    public Task<CallToolResult> ListStashes(CancellationToken token,
        [Description(OptionalRepositories)] string[]? repositories = null,
        [Description(OptionalBranch)] string? branch = null) =>
        RunAsync(ListStashesName, new(Repositories: repositories, Branch: branch), token);

    [McpServerTool(Name = ListWorktreesName, ReadOnly = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("List the Git worktrees registered in each selected repository.")]
    public Task<CallToolResult> ListWorktrees(CancellationToken token,
        [Description(OptionalRepositories)] string[]? repositories = null) =>
        RunAsync(ListWorktreesName, new(Repositories: repositories), token);

    [McpServerTool(Name = ValidateWorktreesName, ReadOnly = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("Verify that each selected repository has a valid worktree for the requested branch without changing it.")]
    public Task<CallToolResult> ValidateWorktrees(CancellationToken token,
        [Description(RequiredBranch)] string branch,
        [Description(OptionalRepositories)] string[]? repositories = null) =>
        RunAsync(ValidateWorktreesName, new(Repositories: repositories, Branch: branch), token);

    [McpServerTool(Name = CheckoutBaseBranchName, ReadOnly = false, Destructive = true, OpenWorld = true,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("Preview or check out each selected repository's configured base branch in its main checkout. Applying can fetch from a configured remote.")]
    public Task<CallToolResult> CheckoutBaseBranch(CancellationToken token,
        [Description(RequiredRepositories)] string[] repositories,
        [Description(ApplyChanges)] bool apply = false,
        [Description(StashChanges)] bool stash = false) =>
        RunAsync(CheckoutBaseBranchName, new(Repositories: repositories, Apply: apply, Stash: stash), token);

    [McpServerTool(Name = CreateWorktreesName, ReadOnly = false, Destructive = false, OpenWorld = true,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("Preview or create a worktree for the requested branch. A new branch starts from the configured base; applying can fetch from a configured remote.")]
    public Task<CallToolResult> CreateWorktrees(CancellationToken token,
        [Description(RequiredRepositories)] string[] repositories,
        [Description(RequiredBranch)] string branch,
        [Description(ApplyChanges)] bool apply = false) =>
        RunAsync(CreateWorktreesName, new(Repositories: repositories, Branch: branch, Apply: apply), token);

    [McpServerTool(Name = CheckBaseUpdatesName, ReadOnly = false, Destructive = false, OpenWorld = true,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("Compare the requested branch against the configured base, optionally fetching first. Does not switch branches or merge.")]
    public Task<CallToolResult> CheckBaseUpdates(CancellationToken token,
        [Description(RequiredRepositories)] string[] repositories,
        [Description(RequiredBranch)] string branch,
        [Description(MainCheckout)] bool main = false,
        [Description("Set to true to fetch from configured remotes before comparing. Defaults to false (compare using existing refs).")]
        bool apply = false) =>
        RunAsync(CheckBaseUpdatesName, new(Repositories: repositories, Branch: branch, Main: main, Apply: apply), token);

    [McpServerTool(Name = MergeBaseIntoWorktreesName, ReadOnly = false, Destructive = true, OpenWorld = true,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("Preview or merge the configured base into the requested branch in its worktree or in the main checkout. Applying can fetch from a configured remote.")]
    public Task<CallToolResult> MergeBaseIntoWorktrees(CancellationToken token,
        [Description(RequiredRepositories)] string[] repositories,
        [Description(RequiredBranch)] string branch,
        [Description(MainCheckout)] bool main = false,
        [Description(ApplyChanges)] bool apply = false,
        [Description(StashChanges)] bool stash = false) =>
        RunAsync(MergeBaseIntoWorktreesName, new(Repositories: repositories, Branch: branch, Main: main, Apply: apply, Stash: stash), token);

    [McpServerTool(Name = RemoveWorktreesName, ReadOnly = false, Destructive = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(Reply))]
    [Description("Preview or remove the worktree for the requested branch in each selected repository.")]
    public Task<CallToolResult> RemoveWorktrees(CancellationToken token,
        [Description(RequiredRepositories)] string[] repositories,
        [Description(RequiredBranch)] string branch,
        [Description(ApplyChanges)] bool apply = false) =>
        RunAsync(RemoveWorktreesName, new(Repositories: repositories, Branch: branch, Apply: apply), token);

    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> WithReplyErrors(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (context, token) =>
    {
        if (context.MatchedPrimitive is not McpServerTool tool)
            return await next(context, token);

        // The SDK binds typed arguments but may ignore keys not declared by the tool.
        var arguments = context.Params?.Arguments;
        var schema = tool.ProtocolTool.InputSchema;
        if (arguments is not null)
        {
            foreach (var name in arguments.Keys)
                if (!schema.TryGetProperty("properties", out var properties) || !properties.TryGetProperty(name, out _))
                    return Fail($"Unexpected argument '{name}'.");
        }
        if (schema.TryGetProperty("required", out var required))
        {
            foreach (var parameter in required.EnumerateArray())
            {
                var name = parameter.GetString()!;
                if (arguments is null || !arguments.TryGetValue(name, out var value) || value.ValueKind == JsonValueKind.Null)
                    return Fail($"Missing required argument '{name}'.");
            }
        }

        try
        {
            return await next(context, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (JsonException)
        {
            return Fail("An argument does not match the tool's input schema.");
        }
        catch (Exception exception)
        {
            context.Services?.GetService<ILogger<Tools>>()?.LogError(exception,
                "Tool {ToolName} failed unexpectedly.", tool.ProtocolTool.Name);
            return Fail("The tool could not complete the operation.");
        }
    };

    private async Task<CallToolResult> RunAsync(string operation, Request request, CancellationToken token) =>
        ToResult(await engine.RunAsync(operation, request, token));

    private static CallToolResult Fail(string message) => ToResult(new Reply(false, [], message));

    private static CallToolResult ToResult(Reply reply)
    {
        var json = JsonSerializer.SerializeToElement(reply, ReplyJson);
        return new CallToolResult
        {
            IsError = !reply.Ok,
            StructuredContent = json,
            Content = [new TextContentBlock { Text = json.GetRawText() }]
        };
    }
}
