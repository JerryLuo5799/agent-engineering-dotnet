using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep05.SystemInstructions;

public sealed record OpenTicket(string Id, string Title, string Status, string Priority, string Assignee, string DueDate);

/// <summary>
/// 三版指令共用的两个只读工具。没有任何写工具。
/// assignee 用普通 string 加默认值，不用 string?：可空参数在 Schema 里是 ["string","null"]，
/// 实测这个端点遇到它时，会把工具调用当成文字放进回答（tool_calls 为空）。
/// </summary>
public sealed class TicketTools(TicketStore store)
{
    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListOpenTickets, name: "list_open_tickets",
            description: "列出还没关闭（待处理、进行中、阻塞）的工单：编号、标题、状态、优先级、负责人、截止日期。可以按负责人筛选。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按工单编号查询一张工单的详情，包括它依赖的工单编号（dependsOn）。"),
    ];

    public List<OpenTicket> ListOpenTickets([Description("负责人姓名，不填则列出全部")] string assignee = "")
    {
        using var connection = store.OpenReadOnly();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, status, priority, assignee, due_date FROM tickets
            WHERE status IN ('待处理', '进行中', '阻塞') AND ($assignee IS NULL OR assignee = $assignee)
            ORDER BY due_date
            """;
        command.Parameters.AddWithValue("$assignee", string.IsNullOrWhiteSpace(assignee) ? DBNull.Value : assignee.Trim());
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
