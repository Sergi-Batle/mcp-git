using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace McpGit;

internal static class Server
{
    public static Task RunAsync(Engine engine, CancellationToken token)
    {
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Services.AddSingleton(engine);
        builder.Services.AddMcpServer(options => options.ServerInfo = new Implementation
            {
                Name = "mcp-git",
                Version = typeof(Server).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"
            })
            .WithStdioServerTransport()
            .WithTools<Tools>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(Tools.WithReplyErrors));

        return builder.Build().RunAsync(token);
    }
}
