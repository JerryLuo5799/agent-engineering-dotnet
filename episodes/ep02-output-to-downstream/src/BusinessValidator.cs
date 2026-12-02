using AgentEngineering.SampleData;

namespace AgentEngineering.Ep02.OutputToDownstream;

public sealed record Verdict(ActionItem Item, IReadOnlyList<string> Problems)
{
    public bool Accepted => Problems.Count == 0;
}

/// <summary>
/// 应用层业务校验：Schema 只管「长得对不对」，这里管「在业务上成不成立」。
/// 规则只依赖应用自己的数据（成员名单、工单库），和用哪个模型、哪个框架无关。
/// </summary>
public sealed class BusinessValidator(IReadOnlyDictionary<string, Member> members, Func<string, bool> ticketExists, DateOnly meetingDate)
{
    public static BusinessValidator For(TicketStore store, DateOnly meetingDate) =>
        new(store.Members(), id => store.Find(id) is not null, meetingDate);

    public Verdict Check(ActionItem item)
    {
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(item.Title))
        {
            problems.Add("待办内容为空");
        }

        if (!members.ContainsKey(item.Assignee))
        {
            var similar = members.Keys.FirstOrDefault(name => DiffersByOneChar(name, item.Assignee));
            problems.Add(similar is null
                ? $"负责人「{item.Assignee}」不在项目成员名单中"
                : $"负责人「{item.Assignee}」不在项目成员名单中，是不是「{similar}」？");
        }

        if (item.DueDate < meetingDate)
        {
            problems.Add($"截止日期 {item.DueDate:yyyy-MM-dd} 早于开会日期 {meetingDate:yyyy-MM-dd}");
        }

        if (item.Ticket is { Length: > 0 } ticket && !ticketExists(ticket))
        {
            problems.Add($"关联工单 {ticket} 不存在");
        }

        return new Verdict(item, problems);
    }

    // 语音转写最常见的错：同音字。长度相同、只差一个字，就提示一下最可能的人。
    private static bool DiffersByOneChar(string a, string b) =>
        a.Length == b.Length && a.Zip(b).Count(p => p.First != p.Second) == 1;
}
