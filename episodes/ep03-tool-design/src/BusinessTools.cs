using System.ComponentModel;
using System.Text.Json.Serialization;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep03.ToolDesign;

[JsonConverter(typeof(JsonStringEnumConverter<Priority>))]
public enum Priority { P1, P2, P3 }

[JsonConverter(typeof(JsonStringEnumConverter<Week>))]
public enum Week
{
    [JsonStringEnumMemberName("this_week")] ThisWeek,
    [JsonStringEnumMemberName("last_week")] LastWeek,
}

public sealed record TicketSummary(string Id, string Title, string Status, string Assignee, string CreatedAt);

/// <summary>返回结构把「应用是怎么理解这次查询的」一起交还给模型：日期范围、哪些状态算没关闭。</summary>
public sealed record OpenTicketsResult(string Week, string CreatedBetween, string OpenStatuses, int Count, List<TicketSummary> Tickets);

/// <summary>
/// 做法二：按业务能力拆分的工具。名称说清做什么，参数只留业务上需要选的东西，并且用枚举限定取值；
/// 「上周」换算成哪几天、哪些状态算没关闭，由应用按自己的规则决定，不交给模型猜。
/// </summary>
public sealed class BusinessTools(TicketStore store, DateOnly today)
{
    /// <summary>业务定义：这三种状态算「没关闭」。已解决、已关闭都不算。</summary>
    public static readonly string[] OpenStatuses = ["待处理", "进行中", "阻塞"];

    public IList<AITool> All() =>
    [
        AIFunctionFactory.Create(FindOpenTickets, name: "find_open_tickets",
            description: "查询某一周新建、目前还没关闭（待处理、进行中、阻塞）的工单。日期范围由系统按周一到周日换算。"),
        AIFunctionFactory.Create(GetTicket, name: "get_ticket",
            description: "按工单编号查询一张工单的详情。"),
    ];

    public OpenTicketsResult FindOpenTickets(
        [Description("优先级")] Priority priority,
        [Description("哪一周：this_week 本周，last_week 上周")] Week week)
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

        command.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd"));
        command.Parameters.AddWithValue("$to", to.AddDays(1).ToString("yyyy-MM-dd"));
        using var reader = command.ExecuteReader();
        var tickets = new List<TicketSummary>();
        while (reader.Read())
        {
            tickets.Add(new TicketSummary(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }

        return new OpenTicketsResult(
            week == Week.LastWeek ? "上周" : "本周",
            $"{from:yyyy-MM-dd} ~ {to:yyyy-MM-dd}",
            string.Join("、", OpenStatuses),
            tickets.Count,
            tickets);
    }

    public object GetTicket([Description("工单编号，例如 APP-42")] string id) =>
        (object?)store.Find(id) ?? new { error = $"工单 {id} 不存在" };

    /// <summary>周一到周日。</summary>
    public (DateOnly From, DateOnly To) WeekRange(Week week)
    {
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        if (week == Week.LastWeek)
        {
            monday = monday.AddDays(-7);
        }

        return (monday, monday.AddDays(6));
    }
}
