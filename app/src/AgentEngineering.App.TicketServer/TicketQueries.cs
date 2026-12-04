using System.Globalization;
using System.Text.Json.Serialization;
using AgentEngineering.SampleData;

namespace AgentEngineering.App.Tickets;

// 这个文件同时编进 MCP Server 和 app 本体（app 的 csproj 用 Compile Link 引入）：
// 进程内工具和 MCP 工具共用同一份查询、同一组名字、描述和参数说明，交给模型的工具定义才不会各写各的。

[JsonConverter(typeof(JsonStringEnumConverter<Priority>))]
public enum Priority { P1, P2, P3 }

[JsonConverter(typeof(JsonStringEnumConverter<Week>))]
public enum Week
{
    [JsonStringEnumMemberName("this_week")] ThisWeek,
    [JsonStringEnumMemberName("last_week")] LastWeek,
}

public sealed record TicketSummary(string Id, string Title, string Status, string Assignee, string CreatedAt);

/// <summary>第 03 期：返回里把「应用是怎么理解这次查询的」一起交还给模型：日期范围、哪些状态算没关闭。</summary>
public sealed record OpenTicketsResult(string Week, string CreatedBetween, string OpenStatuses, int Count, List<TicketSummary> Tickets);

/// <summary>第 14 期的 list_tickets_updated：按更新日期查，记录从旧到新排（最新的在最后，第 09 期裁剪时保留最新的）。</summary>
public sealed record UpdatedTicketsResult(string UpdatedBetween, int Count, List<Ticket> Tickets);

public sealed record OverdueTicket(string Id, string Title, string Status, string Priority, string Assignee, string DueDate,
    int OverdueWorkdays, IReadOnlyList<string> DependsOn);

/// <summary>第 12 期：逾期工作日数由应用按规范 G2 算好，Rule 把算法说清楚，模型不用自己数日子。</summary>
public sealed record OverdueResult(string AsOf, string Rule, int Count, List<OverdueTicket> Tickets);

/// <summary>
/// 只读工单查询：第 03 期（按业务能力拆分、枚举参数）、第 12 期（逾期）、第 14 期（按更新时间）。
/// 「今天」由调用方给定，不读系统时钟，这样演示和测试都能固定在样例数据的那一周。
/// </summary>
public sealed class TicketQueries(TicketStore store, DateOnly today)
{
    public const string GetName = "get_ticket";
    public const string GetDescription = "按编号查一张工单此刻的详情：项目、标题、状态、优先级、负责人、截止日期、更新时间、依赖的工单。";
    public const string IdDescription = "工单编号，例如 APP-42";

    public const string FindOpenName = "find_open_tickets";
    public const string FindOpenDescription = "查询某一周新建、目前还没关闭（待处理、进行中、阻塞）的某个优先级的工单。日期范围由系统按周一到周日换算。";
    public const string PriorityDescription = "优先级";
    public const string WeekDescription = "哪一周：this_week 本周，last_week 上周";

    public const string ListUpdatedName = "list_tickets_updated";
    public const string ListUpdatedDescription = "列出更新时间在某个日期范围内的工单：编号、项目、标题、状态、优先级、负责人、截止日期、依赖。";
    public const string FromDescription = "开始日期，yyyy-MM-dd，含";
    public const string ToDescription = "结束日期，yyyy-MM-dd，含";

    public const string OverdueName = "list_overdue_tickets";
    public const string OverdueDescription = "列出此刻已经逾期、还没解决的工单：编号、标题、状态、优先级、负责人、截止日期、逾期工作日数、依赖的工单。";

    /// <summary>业务定义：这三种状态算「没关闭」。已解决、已关闭都不算。</summary>
    public static readonly string[] OpenStatuses = ["待处理", "进行中", "阻塞"];

    public DateOnly Today { get; } = today;

    public object GetTicket(string id) =>
        (object?)store.Find(id) ?? new { error = $"没有编号为 {id} 的工单" };

    public OpenTicketsResult FindOpenTickets(Priority priority, Week week)
    {
        var (from, to) = WeekRange(week);
        using var connection = store.OpenReadOnly();
        using var command = connection.CreateCommand();
        // 日期比较用左闭右开：周日 21:40 新建的工单也算在这一周。
        command.CommandText = $"""
            SELECT id, title, status, assignee, created_at FROM tickets
            WHERE priority = $priority
              AND status IN ({string.Join(", ", OpenStatuses.Select((_, i) => $"$s{i}"))})
              AND created_at >= $from AND created_at < $to
            ORDER BY created_at
            """;
        command.Parameters.AddWithValue("$priority", priority.ToString());
        for (var i = 0; i < OpenStatuses.Length; i++)
        {
            command.Parameters.AddWithValue($"$s{i}", OpenStatuses[i]);
        }

        command.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to.AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        var tickets = new List<TicketSummary>();
        while (reader.Read())
        {
            tickets.Add(new TicketSummary(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return new OpenTicketsResult(week == Week.LastWeek ? "上周" : "本周", $"{from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}",
            string.Join("、", OpenStatuses), tickets.Count, tickets);
    }

    public UpdatedTicketsResult ListTicketsUpdated(string from, string to)
    {
        var ids = new List<string>();
        using (var connection = store.OpenReadOnly())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT id FROM tickets WHERE substr(updated_at, 1, 10) BETWEEN $from AND $to ORDER BY updated_at, id";
            command.Parameters.AddWithValue("$from", from.Trim());
            command.Parameters.AddWithValue("$to", to.Trim());
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ids.Add(reader.GetString(0));
            }
        }

        var tickets = ids.Select(id => store.Find(id)!).ToList();
        return new UpdatedTicketsResult($"{from.Trim()} ~ {to.Trim()}（含首尾，按更新时间的日期；记录从旧到新）", tickets.Count, tickets);
    }

    public OverdueResult ListOverdueTickets()
    {
        var overdue = AllTickets()
            .Where(t => t.Status is not ("已解决" or "已关闭"))
            .Select(t => (Ticket: t, Days: OverdueWorkdays(DateOnly.Parse(t.DueDate, CultureInfo.InvariantCulture), Today)))
            .Where(x => x.Days > 0)
            .OrderByDescending(x => x.Days).ThenBy(x => x.Ticket.Id, StringComparer.Ordinal)
            .Select(x => new OverdueTicket(x.Ticket.Id, x.Ticket.Title, x.Ticket.Status, x.Ticket.Priority, x.Ticket.Assignee,
                x.Ticket.DueDate, x.Days, x.Ticket.DependsOn))
            .ToList();
        return new OverdueResult($"{Today:yyyy-MM-dd}",
            "规范 G2：截止日期当天结束仍未解决的，从下一个工作日起算逾期（周末不算）；已解决、已关闭不算逾期。overdueWorkdays 是系统按这条算好的工作日数。",
            overdue.Count, overdue);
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

    /// <summary>周一到周日。</summary>
    public (DateOnly From, DateOnly To) WeekRange(Week week)
    {
        var monday = Today.AddDays(-(((int)Today.DayOfWeek + 6) % 7));
        if (week == Week.LastWeek)
        {
            monday = monday.AddDays(-7);
        }

        return (monday, monday.AddDays(6));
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
}

/// <summary>
/// 故障注入（只用于演示和测试，第 15 期）：环境变量 TICKET_FAULT。
///   crash-after:N  处理完 N 次调用后，下一次调用时所在进程直接退出
///   hang           每次调用都卡住不返回
/// </summary>
public sealed class Fault(string kind, int crashAfter)
{
    private int _calls;

    public static Fault None { get; } = new("", 0);

    public static Fault Parse(string? value)
    {
        value ??= "";
        return value.StartsWith("crash-after:", StringComparison.Ordinal)
            ? new Fault("crash", int.Parse(value["crash-after:".Length..], CultureInfo.InvariantCulture))
            : new Fault(value, 0);
    }

    public void BeforeCall(Action<string> log, string call)
    {
        _calls++;
        switch (kind)
        {
            case "crash" when _calls > crashAfter:
                log($"pid={Environment.ProcessId} {call}：模拟进程崩溃，退出");
                Environment.Exit(3);
                break;
            case "hang":
                Thread.Sleep(Timeout.Infinite);
                break;
        }
    }
}
