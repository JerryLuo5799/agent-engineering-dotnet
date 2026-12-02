using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep07.Sessions;

public sealed record OpenTicket(string Id, string Title, string Status, string Priority, string Assignee);

/// <summary>和前几期一样的两个只读工具。参数用普通 string 加默认值（可空参数会让这个端点把工具调用写成文字，见第 05 期）。</summary>
public sealed class TicketTools(TicketStore store)
{
    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListOpenTickets, name: "list_open_tickets",
            description: "列出还没关闭（待处理、进行中、阻塞）的工单：编号、标题、状态、优先级、负责人。可以按状态筛选。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按工单编号查询一张工单的详情，包括它依赖的工单编号（dependsOn）。"),
    ];

    public List<OpenTicket> ListOpenTickets([Description("状态：待处理、进行中或阻塞，不填则列出全部")] string status = "")
    {
        using var connection = store.OpenReadOnly();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, status, priority, assignee FROM tickets
            WHERE status IN ('待处理', '进行中', '阻塞') AND ($status IS NULL OR status = $status)
            ORDER BY id
            """;
        command.Parameters.AddWithValue("$status", string.IsNullOrWhiteSpace(status) ? DBNull.Value : status.Trim());
        using var reader = command.ExecuteReader();
        var result = new List<OpenTicket>();
        while (reader.Read())
        {
            result.Add(new OpenTicket(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return result;
    }

    public object GetTicket([Description("工单编号，例如 APP-42")] string id) =>
        (object?)store.Find(id) ?? new { error = $"工单 {id} 不存在" };
}
