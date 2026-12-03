using AgentEngineering.SampleData;

namespace AgentEngineering.Ep15.Tickets;

/// <summary>
/// 只读工单查询：同一份代码，进程内工具和 MCP Server 都调用它。
/// 名字和描述也放在这里，保证两种方式交给模型的工具定义一致。
/// </summary>
public sealed class TicketQueries(TicketStore store)
{
    public const string ListName = "list_tickets_updated";
    public const string ListDescription = "列出更新时间在某个日期范围内的工单：编号、标题、状态、优先级、负责人、截止日期、依赖。";
    public const string GetName = "get_ticket";
    public const string GetDescription = "按编号查一张工单的详情：状态、优先级、负责人、截止日期、依赖。";
    public const string FromDescription = "开始日期，yyyy-MM-dd，含";
    public const string ToDescription = "结束日期，yyyy-MM-dd，含";
    public const string IdDescription = "工单编号，例如 APP-42";

    public List<Ticket> ListTicketsUpdated(string from, string to)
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

    public object GetTicket(string id) =>
        (object?)store.Find(id) ?? new { error = $"没有编号为 {id} 的工单" };

    /// <summary>两种方式共用的样例库位置（只读查询，不需要每次重建）。</summary>
    public static TicketStore OpenStore() => new(Path.Combine(RepoPaths.Root, ".data", "ep15", "tickets.db"));
}
