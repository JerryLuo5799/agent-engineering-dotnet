using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep08.ContextAssembly;

public sealed record OpenTicket(string Id, string Project, string Title, string Status, string Assignee, string DueDate);

/// <summary>两个只读工具。参数用普通 string 加默认值（可空参数会让这个端点把工具调用写成文字，见第 05 期）。</summary>
public sealed class TicketTools(TicketStore store)
{
    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListOpenTickets, name: "list_open_tickets",
            description: "列出还没关闭（待处理、进行中、阻塞）的工单：编号、项目、标题、状态、负责人、截止日期。可以按项目筛选（APP 或 OPS）。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按工单编号查询一张工单的详情，包括它依赖的工单编号（dependsOn）。"),
    ];

    public List<OpenTicket> ListOpenTickets([Description("项目：APP 或 OPS，不填则列出全部")] string project = "")
    {
        using var connection = store.OpenReadOnly();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, project, title, status, assignee, due_date FROM tickets
            WHERE status IN ('待处理', '进行中', '阻塞') AND ($project IS NULL OR project = $project COLLATE NOCASE)
            ORDER BY id
            """;
        command.Parameters.AddWithValue("$project", string.IsNullOrWhiteSpace(project) ? DBNull.Value : project.Trim());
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
