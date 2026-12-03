using System.Collections.Concurrent;
using System.ComponentModel;
using AgentEngineering.Ep15.Tickets;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;

namespace AgentEngineering.Ep15.Agent;

/// <summary>两种方式拿到的都是 AITool 列表，Agent 循环不关心工具在哪个进程里。</summary>
public static class InProcessTools
{
    public static IList<AITool> Create(TicketQueries q, Fault? fault = null)
    {
        fault ??= Fault.None;
        void Before(string call) => fault.BeforeCall(m => Console.WriteLine($"   [进程内] {m}"), call);
        return
        [
            AIFunctionFactory.Create(
                ([Description(TicketQueries.FromDescription)] string from, [Description(TicketQueries.ToDescription)] string to) =>
                {
                    Before($"{TicketQueries.ListName} {from}~{to}");
                    return q.ListTicketsUpdated(from, to);
                },
                name: TicketQueries.ListName, description: TicketQueries.ListDescription),
            AIFunctionFactory.Create(
                ([Description(TicketQueries.IdDescription)] string id) =>
                {
                    Before($"{TicketQueries.GetName} {id}");
                    return q.GetTicket(id);
                },
                name: TicketQueries.GetName, description: TicketQueries.GetDescription),
        ];
    }
}

/// <summary>启动本地 MCP Server 进程（stdio），握手后列出它的工具。</summary>
public sealed class McpTicketServer : IAsyncDisposable
{
    public McpClient Client { get; }

    /// <summary>交给模型的工具。tuned 时包一层 <see cref="TextResultTool"/>。</summary>
    public IList<AIFunction> Tools { get; }

    /// <summary>Server 写到 stderr 的日志（调用记录）。</summary>
    public ConcurrentQueue<string> ServerLog { get; }

    private McpTicketServer(McpClient client, IList<AIFunction> tools, ConcurrentQueue<string> log)
    {
        Client = client;
        Tools = tools;
        ServerLog = log;
    }

    /// <param name="fault">故障注入，见 Tickets/Fault.cs。</param>
    /// <param name="tuned">Server 用 --relaxed-json，客户端只把回包里的文本交给模型。</param>
    public static async Task<McpTicketServer> StartAsync(string? fault = null, bool tuned = false, CancellationToken ct = default)
    {
        var log = new ConcurrentQueue<string>();
        var options = new StdioClientTransportOptions
        {
            Name = "ticket-server",
            Command = "dotnet",
            Arguments = tuned ? [ServerDll(), "--relaxed-json"] : [ServerDll()],
            EnvironmentVariables = new Dictionary<string, string?> { ["TICKET_FAULT"] = fault },
            // 只收调用记录（pid=…）和工具异常的第一行，略去堆栈
            StandardErrorLines = line =>
            {
                if (line.Contains("pid=") || line.Contains("threw an unhandled exception") || line.Contains("Exception:"))
                {
                    log.Enqueue(line.Trim());
                }
            },
        };
        var client = await McpClient.CreateAsync(new StdioClientTransport(options), cancellationToken: ct);
        var tools = await client.ListToolsAsync(cancellationToken: ct);
        return new McpTicketServer(client, tuned ? [.. tools.Select(t => new TextResultTool(t))] : [.. tools], log);
    }

    /// <summary>Server 的构建输出，和当前进程同一个配置（Debug / Release）。测试项目也从这里找。</summary>
    public static string ServerDll()
    {
        var config = AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}") ? "Release" : "Debug";
        return Path.Combine(RepoPaths.Root, "episodes", "ep15-mcp-server", "src", "TicketMcpServer", "bin", config, "net10.0",
            "AgentEngineering.Ep15.TicketMcpServer.dll");
    }

    public ValueTask DisposeAsync() => Client.DisposeAsync();
}

/// <summary>
/// MCP 的回包是内容块（{"$type":"text","text":"..."}）。默认整个内容块交给模型；
/// 这里只把文本取出来，模型读到的和进程内工具的回包一样是一段 JSON。
/// </summary>
public sealed class TextResultTool(AIFunction inner) : DelegatingAIFunction(inner)
{
    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        var result = await base.InvokeCoreAsync(arguments, cancellationToken);
        return result is TextContent text ? text.Text : result;
    }
}
