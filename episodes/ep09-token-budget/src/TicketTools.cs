using System.ComponentModel;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep09.TokenBudget;

public sealed record OpenTicket(string Id, string Project, string Title, string Status, string Priority, string Assignee, string DueDate);

public sealed record LogEntry(string Time, string Author, string Text);

/// <summary>处理记录：按时间从旧到新。omitted 是应用裁剪时省略掉的最早几条（没裁剪时为 0）。</summary>
public sealed record TicketLog(string Id, int Total, int Omitted, string? Note, IReadOnlyList<LogEntry> Entries);

/// <summary>
/// 三个只读工具。get_ticket_log 是这期的「大体积工具回包」：APP-42 的处理记录有几百条，
/// 绝大多数是监控机器人每 10 分钟一条的告警，真正的进展只有几条人写的记录，最新的一条在最后。
/// </summary>
public sealed class TicketTools(TicketStore store)
{
    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(ListOpenTickets, name: "list_open_tickets",
            description: "列出还没关闭（待处理、进行中、阻塞）的工单：编号、项目、标题、状态、优先级、负责人、截止日期。可以按项目筛选（APP 或 OPS）。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按工单编号查询一张工单的详情，包括它依赖的工单编号（dependsOn）。"),
        AIFunctionFactory.Create(GetTicketLog, name: "get_ticket_log",
            description: "按工单编号查询这张工单的处理记录（按时间从旧到新），包括监控告警和成员写的进展。"),
    ];

    public List<OpenTicket> ListOpenTickets([Description("项目：APP 或 OPS，不填则列出全部")] string project = "")
    {
        using var connection = store.OpenReadOnly();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, project, title, status, priority, assignee, due_date FROM tickets
            WHERE status IN ('待处理', '进行中', '阻塞') AND ($project IS NULL OR project = $project COLLATE NOCASE)
            ORDER BY id
            """;
        command.Parameters.AddWithValue("$project", string.IsNullOrWhiteSpace(project) ? DBNull.Value : project.Trim());
        using var reader = command.ExecuteReader();
        var result = new List<OpenTicket>();
        while (reader.Read())
        {
            result.Add(new OpenTicket(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6)));
        }

        return result;
    }

    public object GetTicket([Description("工单编号，例如 APP-42")] string id) =>
        (object?)store.Find(id) ?? new { error = $"工单 {id} 不存在" };

    public object GetTicketLog([Description("工单编号，例如 APP-42")] string id) =>
        string.Equals(id.Trim(), "APP-42", StringComparison.OrdinalIgnoreCase)
            ? App42Log()
            : new TicketLog(id.Trim().ToUpperInvariant(), 0, 0, null, []);

    /// <summary>固定生成的样例记录（不随机）：2026-11-24 09:30 到 2026-11-28 17:50，工作时间每 10 分钟一条监控告警。</summary>
    public static TicketLog App42Log()
    {
        (string Time, string Author, string Text)[] people =
        [
            ("2026-11-24 09:30", "陈晨", "创建工单：导出周报时 /api/report/export 超时，用户拿不到周报。"),
            ("2026-11-24 14:05", "陈晨", "初步判断：报表服务只有一个实例，导出时 CPU 打满。要等 OPS-7 扩容，同时 APP-38 的数据库驱动升级也有影响。"),
            ("2026-11-25 10:10", "周强", "OPS-7 计划 11 月 30 日完成扩容，第二个实例上线后 APP-42 可以解除阻塞。"),
            ("2026-11-26 16:20", "李娜", "APP-38 驱动升级完成一半，测试环境导出耗时从 30 秒降到 22 秒，还是超时。"),
            ("2026-11-27 11:40", "陈晨", "周会结论：APP-42 保持阻塞，等 OPS-7。"),
            ("2026-11-28 17:50", "周强", "机房配额还没批下来，OPS-7 第二个实例推迟到 12 月 5 日上线；APP-42 解除阻塞也顺延到 12 月 5 日。"),
        ];

        var entries = new List<LogEntry>();
        var day = new DateTime(2026, 11, 24);
        for (var d = 0; d < 5; d++, day = day.AddDays(1))
        {
            for (var t = day.AddHours(9).AddMinutes(30); t <= day.AddHours(18); t = t.AddMinutes(10))
            {
                var seconds = 30 + (t.Minute + t.Hour * 7 + d * 3) % 9 * 0.1;
                var retry = (t.Hour + t.Minute / 10) % 3 + 1;
                entries.Add(new LogEntry(t.ToString("yyyy-MM-dd HH:mm"), "监控机器人",
                    $"告警：/api/report/export 导出超时（{seconds:0.0} 秒），自动重试 {retry} 次仍失败，队列积压 {12 + (t.Hour * 6 + t.Minute) % 17} 个任务。"));
            }
        }

        entries.AddRange(people.Select(p => new LogEntry(p.Time, p.Author, p.Text)));
        var ordered = entries.OrderBy(e => e.Time, StringComparer.Ordinal).ToList();
        return new TicketLog("APP-42", ordered.Count, 0, null, ordered);
    }
}
