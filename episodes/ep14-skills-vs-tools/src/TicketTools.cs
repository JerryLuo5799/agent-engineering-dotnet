using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep14.SkillsVsTools;

/// <summary>普通工具：暴露业务操作（只读查询工单），不带任何「怎么写周报」的指令。</summary>
public sealed class TicketTools(TicketStore store)
{
    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListTicketsUpdated, name: "list_tickets_updated",
            description: "列出更新时间在某个日期范围内的工单：编号、标题、状态、优先级、负责人、截止日期、依赖。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按编号查一张工单的详情：状态、优先级、负责人、截止日期、依赖。"),
    ];

    public List<Ticket> ListTicketsUpdated(
        [Description("开始日期，yyyy-MM-dd，含")] string from,
        [Description("结束日期，yyyy-MM-dd，含")] string to)
    {
        var ids = new List<string>();
        using (var connection = store.OpenReadOnly())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM tickets WHERE substr(updated_at, 1, 10) BETWEEN $from AND $to ORDER BY id";
            command.Parameters.AddWithValue("$from", from);
            command.Parameters.AddWithValue("$to", to);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(reader.GetString(0));
            }
        }

        return ids.Select(id => store.Find(id)!).ToList();
    }

    public object GetTicket([Description("工单编号，例如 APP-42")] string id) =>
        (object?)store.Find(id) ?? new { error = $"没有编号为 {id} 的工单" };
}
