using System.ComponentModel;
using System.Diagnostics;
using AgentEngineering.App.Tickets;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace AgentEngineering.App.TicketServer;

/// <summary>第 15 期：MCP 工具只是把 TicketQueries 暴露出去，名字、描述、参数说明和进程内工具相同（共用常量）。</summary>
[McpServerToolType]
public sealed class TicketMcpTools(TicketQueries queries, Fault fault, ILoggerFactory loggers)
{
    private readonly ILogger _log = loggers.CreateLogger("ticket-server");

    [McpServerTool(Name = TicketQueries.GetName, ReadOnly = true), Description(TicketQueries.GetDescription)]
    public object GetTicket([Description(TicketQueries.IdDescription)] string id) =>
        Logged($"{TicketQueries.GetName} {id}", () => queries.GetTicket(id));

    [McpServerTool(Name = TicketQueries.FindOpenName, ReadOnly = true), Description(TicketQueries.FindOpenDescription)]
    public OpenTicketsResult FindOpenTickets(
        [Description(TicketQueries.PriorityDescription)] Priority priority,
        [Description(TicketQueries.WeekDescription)] Week week) =>
        Logged($"{TicketQueries.FindOpenName} {priority} {week}", () => queries.FindOpenTickets(priority, week));

    [McpServerTool(Name = TicketQueries.ListUpdatedName, ReadOnly = true), Description(TicketQueries.ListUpdatedDescription)]
    public UpdatedTicketsResult ListTicketsUpdated(
        [Description(TicketQueries.FromDescription)] string from,
        [Description(TicketQueries.ToDescription)] string to) =>
        Logged($"{TicketQueries.ListUpdatedName} {from}~{to}", () => queries.ListTicketsUpdated(from, to));

    [McpServerTool(Name = TicketQueries.OverdueName, ReadOnly = true), Description(TicketQueries.OverdueDescription)]
    public OverdueResult ListOverdueTickets() =>
        Logged(TicketQueries.OverdueName, queries.ListOverdueTickets);

    private T Logged<T>(string call, Func<T> body)
    {
        fault.BeforeCall(m => _log.LogError("{Message}", m), call);
        var sw = Stopwatch.StartNew();
        var result = body();
        _log.LogInformation("pid={Pid} {Call} {Ms:0.0} ms", Environment.ProcessId, call, sw.Elapsed.TotalMilliseconds);
        return result;
    }
}
