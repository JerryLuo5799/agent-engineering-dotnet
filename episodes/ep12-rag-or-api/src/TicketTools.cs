using System.ComponentModel;
using System.Globalization;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep12.RagOrApi;

/// <summary>
/// 业务查询工具：直接查工单库，拿到的是此刻的状态。
/// 逾期的工作日数由应用按规则算好再返回（截止日期当天结束仍未解决，从下一个工作日起算；已解决、已关闭不算），不让模型自己数日子。
/// </summary>
public sealed class TicketTools(TicketStore store, DateOnly today)
{
    public List<string> Calls { get; } = [];

    public List<OverdueTicket> LastOverdue { get; private set; } = [];

    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListOverdueTickets, name: "list_overdue_tickets",
            description: "列出此刻已经逾期、还没解决的工单：编号、标题、状态、优先级、负责人、截止日期、逾期工作日数、依赖的工单。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按编号查一张工单此刻的详情：状态、优先级、负责人、截止日期、依赖的工单。"),
    ];

    public sealed record OverdueTicket(string Id, string Title, string Status, string Priority, string Assignee, string DueDate, int OverdueWorkdays, IReadOnlyList<string> DependsOn);

    public List<OverdueTicket> ListOverdueTickets()
    {
        Calls.Add("list_overdue_tickets");
        return LastOverdue = AllTickets()
            .Where(t => t.Status is not ("已解决" or "已关闭"))
            .Select(t => (Ticket: t, Days: OverdueWorkdays(DateOnly.Parse(t.DueDate, CultureInfo.InvariantCulture), today)))
            .Where(x => x.Days > 0)
            .Select(x => new OverdueTicket(x.Ticket.Id, x.Ticket.Title, x.Ticket.Status, x.Ticket.Priority, x.Ticket.Assignee, x.Ticket.DueDate, x.Days, x.Ticket.DependsOn))
            .ToList();
    }

    public object GetTicket([Description("工单编号，例如 APP-42")] string id)
    {
        Calls.Add($"get_ticket {id}");
        var t = store.Find(id);
        return t is null
            ? new { error = $"没有编号为 {id} 的工单" }
            : new { t.Id, t.Title, t.Status, t.Priority, t.Assignee, t.DueDate, t.DependsOn };
    }

    private List<Ticket> AllTickets()
    {
        var ids = new List<string>();
        using (var connection = store.OpenReadOnly())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM tickets ORDER BY id";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(reader.GetString(0));
            }
        }

        return ids.Select(id => store.Find(id)!).ToList();
    }

    /// <summary>从截止日期的下一个工作日起，到今天（含）为止的工作日数。</summary>
    public static int OverdueWorkdays(DateOnly due, DateOnly today)
    {
        var days = 0;
        for (var d = due.AddDays(1); d <= today; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                days++;
            }
        }

        return days;
    }
}
