using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep06.RunEvents;

public sealed record OpenTicket(string Id, string Title, string Status, string Priority, string Assignee, string DueDate);

/// <summary>本期的两个只读工具。参数用普通 string 加默认值（第 05 期：可空参数会让这个端点把调用写成文字）。</summary>
public sealed class TicketTools(TicketStore store, TimeSpan? delay = null)
{
    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListOpenTickets, name: "list_open_tickets",
            description: "列出还没关闭的工单：编号、标题、状态、优先级、负责人、截止日期。可以按状态筛选（待处理、进行中、阻塞）。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按工单编号查询一张工单的详情，包括它依赖的工单编号（dependsOn）。"),
    ];

    public async Task<List<OpenTicket>> ListOpenTickets([Description("状态：待处理、进行中、阻塞；不填则列出全部")] string status = "")
    {
        await Slow();
        using var connection = store.OpenReadOnly();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, title, status, priority, assignee, due_date FROM tickets
            WHERE status IN ('待处理', '进行中', '阻塞') AND ($status = '' OR status = $status)
            ORDER BY due_date
            """;
        command.Parameters.AddWithValue("$status", status.Trim());
        using var reader = command.ExecuteReader();
        var result = new List<OpenTicket>();
        while (reader.Read())
        {
            result.Add(new OpenTicket(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5)));
        }

        return result;
    }

    public async Task<object> GetTicket([Description("工单编号，例如 APP-42")] string id)
    {
        await Slow();
        return (object?)store.Find(id) ?? new { error = $"工单 {id} 不存在" };
    }

    // 真实系统里查工单要走网络；本地 SQLite 太快，可以加一个固定延迟，模拟慢的工具（默认不加）。
    private Task Slow() => delay is { } d ? Task.Delay(d) : Task.CompletedTask;
}
