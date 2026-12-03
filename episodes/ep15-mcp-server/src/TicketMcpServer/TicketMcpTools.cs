using System.ComponentModel;
using System.Diagnostics;
using AgentEngineering.Ep15.Tickets;
using AgentEngineering.SampleData;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace AgentEngineering.Ep15.TicketMcpServer;

/// <summary>MCP 工具：只是把 TicketQueries 暴露出去，名字和描述与进程内工具相同。</summary>
[McpServerToolType]
public sealed class TicketMcpTools(TicketQueries queries, Fault fault, ILoggerFactory loggers)
{
    private readonly ILogger _log = loggers.CreateLogger("ticket-server");

    [McpServerTool(Name = TicketQueries.ListName, ReadOnly = true), Description(TicketQueries.ListDescription)]
    public List<Ticket> ListTicketsUpdated(
        [Description(TicketQueries.FromDescription)] string from,
        [Description(TicketQueries.ToDescription)] string to) =>
        Logged($"{TicketQueries.ListName} {from}~{to}", () => queries.ListTicketsUpdated(from, to));

    [McpServerTool(Name = TicketQueries.GetName, ReadOnly = true), Description(TicketQueries.GetDescription)]
    public object GetTicket([Description(TicketQueries.IdDescription)] string id) =>
        Logged($"{TicketQueries.GetName} {id}", () => queries.GetTicket(id));

    private T Logged<T>(string call, Func<T> body)
    {
        fault.BeforeCall(m => _log.LogError("{Message}", m), call);
        var sw = Stopwatch.StartNew();
        var result = body();
        _log.LogInformation("pid={Pid} {Call} {Ms:0.0} ms", Environment.ProcessId, call, sw.Elapsed.TotalMilliseconds);
        return result;
    }
}
