using System.Text.Json;
using AgentEngineering.Ep03.ToolDesign;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep03;

/// <summary>
/// 第 03 期的业务断言：「上周新建、没关闭的 P1 工单」的业务定义，以及两种工具各自能做的校验。
/// 不调用模型；SQL 用例是第 03 期实跑时模型真实写过的语句，或同类的常见写法（见各用例注释）。
/// </summary>
public sealed class ToolDesignTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 3);

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ep03-{Guid.NewGuid():N}.db");
    private readonly TicketStore _store;

    public ToolDesignTests() => _store = new TicketStore(_dbPath);

    public void Dispose() => File.Delete(_dbPath);

    [Fact]
    public void 上周按周一到周日换算()
    {
        var (from, to) = new BusinessTools(_store, Today).WeekRange(Week.LastWeek);
        Assert.Equal(new DateOnly(2026, 11, 23), from);
        Assert.Equal(new DateOnly(2026, 11, 29), to);
    }

    [Fact]
    public void 业务工具返回上周新建且没关闭的P1工单()
    {
        var result = new BusinessTools(_store, Today).FindOpenTickets(Priority.P1, Week.LastWeek);
        Assert.Equal(["APP-42", "OPS-7", "APP-46"], result.Tickets.Select(t => t.Id));
        Assert.Equal("2026-11-23 ~ 2026-11-29", result.CreatedBetween);
    }

    [Fact]
    public void 周日晚上新建的工单也算上周()
    {
        var result = new BusinessTools(_store, Today).FindOpenTickets(Priority.P1, Week.LastWeek);
        Assert.Contains(result.Tickets, t => t.Id == "APP-46" && t.CreatedAt == "2026-11-29 21:40");
    }

    [Fact]
    public void 已关闭和已解决的工单都不算没关闭()
    {
        // 团队约定：已解决 = 已修复、等待验证，不再算「没关闭」的待跟进工单。这条规则写在工具里，不让模型猜。
        var result = new BusinessTools(_store, Today).FindOpenTickets(Priority.P1, Week.LastWeek);
        Assert.DoesNotContain(result.Tickets, t => t.Id is "OPS-10" or "APP-45");
    }

    [Fact]
    public void 标准答案与业务工具一致()
    {
        var tool = new BusinessTools(_store, Today).FindOpenTickets(Priority.P1, Week.LastWeek);
        Assert.Equal(tool.Tickets.Select(t => t.Id).Order(StringComparer.Ordinal), Verifier.Expected(_store, Today));
    }

    [Fact]
    public async Task 枚举外的优先级在参数反序列化时就被拒绝()
    {
        var function = new BusinessTools(_store, Today).All().OfType<AIFunction>().Single(f => f.Name == "find_open_tickets");
        var args = new AIFunctionArguments(new Dictionary<string, object?> { ["priority"] = "high", ["week"] = "last_week" });
        await Assert.ThrowsAnyAsync<Exception>(async () => await function.InvokeAsync(args));
    }

    [Fact]
    public void 通用工具拒绝写语句()
    {
        var result = Serialize(new GenericTools(_store).QueryDatabase("DELETE FROM tickets WHERE id = 'APP-42'"));
        Assert.Contains("error", result);
        Assert.NotNull(_store.Find("APP-42"));
    }

    [Fact]
    public void 通用工具猜错状态值会把已关闭的工单带进来()
    {
        // 实跑：模型第一次查询写的是 status != 'closed'，库里的状态是中文，条件形同虚设。
        var result = Serialize(new GenericTools(_store).QueryDatabase(
            "SELECT id FROM tickets WHERE priority = 'P1' AND created_at >= '2026-11-23' AND created_at < '2026-11-30' AND status != 'closed'"));
        Assert.Contains("OPS-10", result);
    }

    [Fact]
    public void 通用工具用小于等于周日比较会漏掉周日晚上的工单()
    {
        // 常见写法：created_at 带时分，和「2026-11-29」按字符串比较时，周日 21:40 的工单大于它。
        var result = Serialize(new GenericTools(_store).QueryDatabase(
            "SELECT id FROM tickets WHERE priority = 'P1' AND status != '已关闭' AND created_at BETWEEN '2026-11-23' AND '2026-11-29'"));
        Assert.DoesNotContain("APP-46", result);
    }

    [Fact]
    public void 回答核对只看第一行的工单编号()
    {
        var expected = new List<string> { "APP-42", "APP-46", "OPS-7" };
        Assert.True(Verifier.Check("APP-42、OPS-7、APP-46\n另外 OPS-10 已关闭。", expected).Passed);
        var check = Verifier.Check("APP-42、OPS-7、OPS-10\nAPP-46 未列出", expected);
        Assert.Equal(["APP-46"], check.Missing);
        Assert.Equal(["OPS-10"], check.Extra);
    }

    private static string Serialize(object value) => JsonSerializer.Serialize(value);
}
