using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep04.WhenToStop;

public sealed record OpenTicket(string Id, string Title, string Status, string Priority, string Assignee, string DueDate);

/// <summary>
/// 本期的两个工具：先列出没关闭的工单，再逐张查详情和依赖。
/// 要判断「延期风险」，模型得顺着依赖一张张查下去，所以天然是多步调用。
/// </summary>
public sealed class TicketTools(TicketStore store)
{
    public static readonly string[] OpenStatuses = ["待处理", "进行中", "阻塞"];

    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListOpenTickets, name: "list_open_tickets",
            description: "列出所有还没关闭（待处理、进行中、阻塞）的工单：编号、标题、状态、优先级、负责人、截止日期。不含依赖关系。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按工单编号查询一张工单的详情，包括它依赖的工单编号（dependsOn）。"),
    ];

    public List<OpenTicket> ListOpenTickets()
    {
        using var connection = store.OpenReadOnly();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, status, priority, assignee, due_date FROM tickets
            WHERE status IN ('待处理', '进行中', '阻塞') ORDER BY due_date
            """;
        using var reader = command.ExecuteReader();
        var result = new List<OpenTicket>();
        while (reader.Read())
        {
            result.Add(new OpenTicket(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        }

        return result;
    }

    public object GetTicket([Description("工单编号，例如 APP-42")] string id) =>
        (object?)store.Find(id) ?? new { error = $"工单 {id} 不存在" };
}
