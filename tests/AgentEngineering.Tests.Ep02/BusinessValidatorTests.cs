using System.Text.Json;
using AgentEngineering.Ep02.OutputToDownstream;
using AgentEngineering.SampleData;

namespace AgentEngineering.Tests.Ep02;

/// <summary>
/// 第 02 期的业务断言：模型输出交给下游前必须满足的条件。
/// 不调用模型，输入是第 02 期实跑时模型真实给出过的输出（见各用例注释）。
/// </summary>
public sealed class BusinessValidatorTests
{
    private static readonly DateOnly MeetingDate = new(2026, 11, 27);

    private static readonly Dictionary<string, Member> Members = new[] { "陈晨", "李娜", "王磊", "赵敏", "周强" }
        .ToDictionary(n => n, n => new Member(n, "成员", $"{n}@example.com"));

    private static readonly HashSet<string> Tickets = ["APP-38", "APP-40", "APP-42", "APP-44", "OPS-7"];

    private static readonly BusinessValidator Validator = new(Members, Tickets.Contains, MeetingDate);

    [Fact]
    public void 合法待办通过()
    {
        var verdict = Validator.Check(new ActionItem("补完驱动升级的回归测试并发布", "李娜", new DateOnly(2026, 12, 1), "APP-38"));
        Assert.True(verdict.Accepted);
    }

    [Fact]
    public void 负责人不在成员名单中被拦下并提示最接近的人()
    {
        // 实跑输出：纪要语音转写把「陈晨」转成了「陈辰」，模型照抄。
        var verdict = Validator.Check(new ActionItem("导出接口压测并出具压测报告", "陈辰", new DateOnly(2026, 12, 3), "APP-42"));
        Assert.False(verdict.Accepted);
        Assert.Contains(verdict.Problems, p => p.Contains("陈辰") && p.Contains("陈晨"));
    }

    [Fact]
    public void 两个工单号挤在一个字段里被拦下()
    {
        // 实跑输出：Schema 只要求 ticket 是字符串，「APP-42 / OPS-7」照样合法。
        var verdict = Validator.Check(new ActionItem("扩容到两个实例", "周强", new DateOnly(2026, 11, 30), "APP-42 / OPS-7"));
        Assert.False(verdict.Accepted);
        Assert.Contains(verdict.Problems, p => p.Contains("APP-42 / OPS-7"));
    }

    [Fact]
    public void 截止日期早于开会日期被拦下()
    {
        var verdict = Validator.Check(new ActionItem("整理需求清单", "王磊", new DateOnly(2026, 11, 20), "APP-40"));
        Assert.False(verdict.Accepted);
    }

    [Fact]
    public void 没有关联工单也可以通过()
    {
        var verdict = Validator.Check(new ActionItem("下周五照常开会", "王磊", new DateOnly(2026, 12, 4), null));
        Assert.True(verdict.Accepted);
    }

    [Fact]
    public void 包在代码块里的回复不能直接反序列化()
    {
        // 实跑输出：提示词约定「只输出 JSON 数组」，模型仍偶尔包一层 ```json。
        const string reply = "```json\n[{\"title\":\"压测\",\"assignee\":\"陈晨\",\"dueDate\":\"2026-12-03\",\"ticket\":\"APP-42\"}]\n```";
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<List<ActionItem>>(reply, JsonSerializerOptions.Web));
    }

    [Fact]
    public void 截止日期格式不对时反序列化直接失败()
    {
        // DueDate 是 DateOnly：「12月3日」这种写法进不了 ActionItem，问题在交给下游之前就暴露。
        const string reply = "[{\"title\":\"压测\",\"assignee\":\"陈晨\",\"dueDate\":\"12月3日\",\"ticket\":\"APP-42\"}]";
        Assert.ThrowsAny<JsonException>(() => JsonSerializer.Deserialize<List<ActionItem>>(reply, JsonSerializerOptions.Web));
    }

    [Fact]
    public void 样例纪要里的负责人陈辰不在样例成员名单中()
    {
        // 守住共享样例数据：第 02 期的演示依赖这个转写错误。
        var store = new TicketStore(Path.Combine(Path.GetTempPath(), $"ep02-{Guid.NewGuid():N}.db"));
        try
        {
            Assert.Contains("由陈辰负责", SampleDocs.Read(SampleDocs.WeeklyMinutes));
            var members = store.Members();
            Assert.True(members.ContainsKey("陈晨"));
            Assert.False(members.ContainsKey("陈辰"));
        }
        finally
        {
            File.Delete(store.DatabasePath);
        }
    }
}
