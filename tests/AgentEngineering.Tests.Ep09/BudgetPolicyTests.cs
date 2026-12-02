using AgentEngineering.Ep09.TokenBudget;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep09;

/// <summary>第 09 期的业务断言：不调用模型，只检查三种做法怎么裁。</summary>
public class BudgetPolicyTests
{
    private static readonly TokenCounter Counter = new();
    private static readonly IList<AITool> Tools = new TicketTools(new TicketStore(Path.Combine(Path.GetTempPath(), $"ep09-{Guid.NewGuid():N}.db"))).All();
    private const string Newest = "推迟到 12 月 5 日";

    private static BudgetPolicy Policy(string name) => BudgetPolicy.Create(name, Counter, Agent.Instructions, Tools);

    /// <summary>n 轮历史：每轮 用户 → 助手调用工具 → 工具结果 → 助手回答，每轮大约 size 个字。</summary>
    private static List<HistoryEntry> History(int turns, int size = 300)
    {
        var history = new List<HistoryEntry>();
        for (var t = 1; t <= turns; t++)
        {
            var id = $"call_{t}";
            history.Add(new(t, new ChatMessage(ChatRole.User, $"第 {t} 轮的问题")));
            history.Add(new(t, new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, "get_ticket", new Dictionary<string, object?> { ["id"] = $"APP-{t}" })])));
            history.Add(new(t, new ChatMessage(ChatRole.Tool, [new FunctionResultContent(id, new string('工', size))])));
            history.Add(new(t, new ChatMessage(ChatRole.Assistant, $"第 {t} 轮的回答")));
        }

        return history;
    }

    private static List<ChatMessage> CurrentWithLog(BudgetPolicy policy)
    {
        var (text, _) = policy.ShapeToolResult("get_ticket_log", TicketTools.App42Log());
        return
        [
            new(ChatRole.User, "APP-42 最新进展是什么？"),
            new(ChatRole.Assistant, [new FunctionCallContent("c1", "get_ticket_log", new Dictionary<string, object?> { ["id"] = "APP-42" })]),
            new(ChatRole.Tool, [new FunctionResultContent("c1", text)]),
        ];
    }

    private static string AllText(Prepared p) => string.Join("\n", p.Messages.SelectMany(m => m.Contents).Select(c => c switch
    {
        TextContent t => t.Text,
        FunctionResultContent r => TokenCounter.ResultText(r),
        _ => "",
    }));

    [Fact]
    public void TheLogAloneIsBiggerThanTheBudget()
    {
        var log = TicketTools.App42Log();
        Assert.Contains(log.Entries, e => e.Text.Contains(Newest));
        Assert.True(Counter.Count(System.Text.Json.JsonSerializer.Serialize(log, TokenCounter.Compact)) > BudgetPolicy.Budget);
    }

    [Fact]
    public void PartitionKeepsTheNewestLogEntriesUnderTheCap()
    {
        var policy = Policy("budget");
        var (text, trim) = policy.ShapeToolResult("get_ticket_log", TicketTools.App42Log());
        Assert.NotNull(trim);
        Assert.True(Counter.Count(text) <= PartitionPolicy.ToolResultCap);
        Assert.Contains(Newest, text);
        Assert.Contains("省略了最早的", text);
    }

    [Fact]
    public void TokenMeteringCutsTheLogAndLosesTheNewestEntry()
    {
        var policy = Policy("tokens");
        var prepared = policy.Prepare(History(14), CurrentWithLog(policy));
        var text = AllText(prepared);
        Assert.Contains("创建工单", text);          // 开头还在
        Assert.DoesNotContain(Newest, text);       // 最新的那条被截掉了
        Assert.Contains(prepared.Trims, t => t.StartsWith("工具结果截短"));
    }

    [Fact]
    public void CountingMessagesIgnoresSize()
    {
        var policy = Policy("count");
        var prepared = policy.Prepare(History(14), CurrentWithLog(policy));
        Assert.Contains(Newest, AllText(prepared));
        Assert.True(prepared.EstimatedInput + prepared.MaxOutput > BudgetPolicy.Budget);
        Assert.NotEqual(ChatRole.Tool, prepared.Messages[1].Role);
    }

    [Fact]
    public void PartitionFitsTheBudgetAndKeepsWholeTurns()
    {
        var policy = Policy("budget");
        var history = History(30);
        var prepared = policy.Prepare(history, CurrentWithLog(policy));
        Assert.True(prepared.EstimatedInput * PartitionPolicy.DefaultRatio + PartitionPolicy.OutputReserve <= BudgetPolicy.Budget);
        Assert.Equal(ChatRole.User, prepared.Messages[1].Role);   // 历史从某一轮的用户消息开始
        var callIds = prepared.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Select(c => c.CallId).ToHashSet();
        Assert.All(prepared.Messages.SelectMany(m => m.Contents).OfType<FunctionResultContent>(), r => Assert.Contains(r.CallId, callIds));
    }

    [Fact]
    public void PartitionTrimsInOneChunkSoThePrefixStaysTheSame()
    {
        var policy = Policy("budget");
        var history = History(30);
        List<ChatMessage> question = [new(ChatRole.User, "APP-38 谁在跟？")];
        var first = policy.Prepare(history, question);
        Assert.NotEmpty(first.Trims);
        history.AddRange(History(1).Select(h => h with { Turn = 31 }));
        var second = policy.Prepare(history, question);
        Assert.Empty(second.Trims);
        // 第二次请求的开头和第一次完全一样（只是在后面多了一轮），提示缓存可以命中
        Assert.Equal(AllText(first).Replace("APP-38 谁在跟？", ""), AllText(second)[..(AllText(first).Length - "APP-38 谁在跟？".Length)]);
    }

    [Fact]
    public void CalibrationShrinksTheHistoryLimit()
    {
        var policy = (PartitionPolicy)Policy("budget");
        var history = History(30);
        List<ChatMessage> question = [new(ChatRole.User, "问题")];
        var before = policy.Prepare(history, question).Table.Single(r => r.Part == "历史").Limit;
        policy.Observe(1_000, 1_400);
        var after = policy.Prepare(history, question).Table.Single(r => r.Part == "历史").Limit;
        Assert.Equal(1.4 * PartitionPolicy.Headroom, policy.Ratio, 3);
        Assert.True(after < before);
    }
}
