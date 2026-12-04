using AgentEngineering.App;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Context;
using AgentEngineering.App.Sessions;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.App;

/// <summary>第 07、08、09、10 期：会话存储、按任务装配、Token 预算、事实压缩。</summary>
public class SessionAndContextTests
{
    private static ChatMessage User(string text) => new(ChatRole.User, text);

    private static ChatMessage Bot(string text) => new(ChatRole.Assistant, text);

    private static HistoryEntry E(int turn, string project, string kind, ChatMessage m) => new(turn, project, kind, m);

    // ------------------------------------------------------------------ 第 07 期：会话

    [Fact]
    public async Task SessionIsReadBackByWholeTurnsAcrossProcesses()
    {
        var dir = Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N"));
        await using (var first = await TestApp.CreateAsync(new ScriptedClient(Step.Call("get_ticket", new { id = "APP-42" }), Step.Say("阻塞。")), dir: dir))
        {
            await first.TurnAsync("s1", "APP-42 现在是什么情况？");
        }

        // 「重启」：新的进程只认库里的数据；第二问的请求里要能看到第一轮（含工具调用和结果）
        var client = new ScriptedClient(Step.Say("依赖 APP-38 和 OPS-7。"));
        await using var second = await TestApp.CreateAsync(client, dir: dir);
        await second.TurnAsync("s1", "它还有哪些依赖？");

        var request = client.Requests[0];
        Assert.Contains(request, m => m.Role == ChatRole.User && m.Text == "APP-42 现在是什么情况？");
        Assert.Contains(request, m => m.Contents.OfType<FunctionCallContent>().Any(c => c.Name == "get_ticket"));
        Assert.Contains(request, m => m.Contents.OfType<FunctionResultContent>().Any());
        Assert.Equal("它还有哪些依赖？", request[^1].Text);

        var (messages, range) = second.App.Sessions.LoadTurns("s1");
        Assert.Equal(2, range.TotalTurns);
        Assert.Equal(1, range.FirstTurn);
        Assert.Equal(2, range.LastTurn);
        Assert.Equal(ChatRole.User, messages[0].Role);
        // 一轮不被拆开：每个工具调用后面紧跟它的结果
        for (var i = 0; i < messages.Count; i++)
        {
            if (messages[i].Contents.OfType<FunctionCallContent>().Any())
            {
                Assert.Equal(ChatRole.Tool, messages[i + 1].Role);
            }
        }

        var (lastOnly, lastRange) = second.App.Sessions.LoadTurns("s1", maxTurns: 1);
        Assert.Equal(2, lastRange.FirstTurn);
        Assert.Equal(ChatRole.User, lastOnly[0].Role);
        Assert.Equal("它还有哪些依赖？", lastOnly[0].Text);
    }

    [Fact]
    public async Task SessionsAreSeparatedByClientSessionId()
    {
        await using var t = await TestApp.CreateAsync(new ScriptedClient(Step.Say("a"), Step.Say("b")));
        await t.TurnAsync("s1", "第一个会话");
        await t.TurnAsync("s2", "第二个会话");
        Assert.Equal(2, t.App.Sessions.Entries("s1").Count);
        Assert.DoesNotContain(t.Client.Requests[1], m => m.Text == "第一个会话");
    }

    // ------------------------------------------------------------------ 第 08 期：按任务装配

    [Theory]
    [InlineData("APP-42 为什么阻塞？", "", "APP", "对话")]
    [InlineData("OPS-7 做到哪一步了？", "APP", "OPS", "切换")]
    [InlineData("它还有哪些依赖？", "APP", "APP", "对话")]
    [InlineData("以后列工单都用这个格式：编号｜标题", "", "通用", "设定")]
    [InlineData("帮我写这周 APP 和 OPS 项目的周报", "APP", "全部", "切换")]
    [InlineData("APP项目有哪些没关闭的", "", "APP", "对话")]
    public void TaggerFollowsTheAppRules(string text, string previous, string project, string kind) =>
        Assert.Equal((project, kind), Tagger.Tag(text, previous));

    [Fact]
    public void AssemblyKeepsOnlyTheCurrentProjectAndTheSettingTurn()
    {
        List<HistoryEntry> history =
        [
            E(1, "通用", "设定", User("以后列工单都用这个格式：编号｜标题")),
            E(1, "通用", "设定", Bot("好的")),
            E(2, "APP", "对话", User("APP-42 为什么阻塞？")),
            E(2, "APP", "对话", new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "get_ticket")])),
            E(2, "APP", "对话", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "{}")])),
            E(2, "APP", "对话", Bot("依赖 OPS-7")),
            E(3, "OPS", "切换", User("OPS-7 做到哪一步了？")),
            E(3, "OPS", "切换", Bot("进行中")),
        ];

        var assembly = ContextAssembler.Assemble(history, "OPS-7 还要多久？");

        Assert.Equal("OPS", assembly.CurrentProject);
        Assert.Equal([1, 3, 3], assembly.Entries.Select(e => e.Turn));   // 设定的原话 + 第 3 轮整轮
        Assert.DoesNotContain(assembly.Entries, e => e.Project == "APP");
        Assert.DoesNotContain(assembly.Entries, e => e.Message.Text == "好的");   // 设定的确认回复不带
        // 会话状态：当前项目 + 用户设定的格式
        Assert.Equal(ChatRole.System, assembly.State.Role);
        Assert.Contains("当前项目：OPS", assembly.State.Text);
        Assert.Contains("编号｜标题", assembly.State.Text);
        // 清单里每条都有理由和项目来源
        Assert.All(assembly.Manifest, m => Assert.NotEmpty(m.Reason));
        Assert.Contains(assembly.Manifest, m => !m.Included && m.Project == "APP");
    }

    [Fact]
    public void ToolResultStaysWithItsCallWhenATurnIsIncluded()
    {
        List<HistoryEntry> history =
        [
            E(1, "APP", "对话", User("APP-42 为什么阻塞？")),
            E(1, "APP", "对话", new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("c1", "get_ticket")])),
            E(1, "APP", "对话", new ChatMessage(ChatRole.Tool, [new FunctionResultContent("c1", "{}")])),
            E(1, "APP", "对话", Bot("依赖 OPS-7")),
        ];
        var kept = ContextAssembler.Assemble(history, "APP-38 呢？").Entries;
        Assert.Equal(4, kept.Count);
        var dropped = ContextAssembler.Assemble(history, "OPS-7 呢？").Entries;
        Assert.Empty(dropped);   // 整轮不带，不会只剩一个孤立的工具结果
    }

    [Fact]
    public async Task ChatTurnSendsTheStateMessageAndOnlyTheCurrentProject()
    {
        var client = new ScriptedClient(Step.Say("ok1"), Step.Say("ok2"), Step.Say("ok3"));
        await using var t = await TestApp.CreateAsync(client);
        await t.TurnAsync("s1", "以后列工单都用这个格式：编号｜标题｜负责人");
        await t.TurnAsync("s1", "APP-42 为什么阻塞？");
        await t.TurnAsync("s1", "现在换到 OPS 项目。OPS-7 做到哪一步了？");

        var request = client.Requests[2];
        Assert.Contains(request, m => m.Role == ChatRole.System && m.Text.StartsWith("[会话状态]") && m.Text.Contains("当前项目：OPS"));
        Assert.DoesNotContain(request, m => m.Text == "APP-42 为什么阻塞？");
        Assert.Contains(request, m => m.Text.StartsWith("以后列工单"));
    }

    // ------------------------------------------------------------------ 第 09 期：Token 预算

    [Fact]
    public void OversizedToolResultKeepsTheNewestRecordsAndSaysHowManyWereOmitted()
    {
        var budget = new TokenBudget(new TokenCounter(), new BudgetOptions(ToolResultCap: 300));
        var entries = Enumerable.Range(1, 120).Select(i => new { time = $"2026-11-24 09:{i:000}", author = "监控机器人", text = $"告警 第 {i} 条：导出超时，重试仍失败" });
        var json = System.Text.Json.JsonSerializer.Serialize(new { id = "APP-42", total = 120, entries }, TokenCounter.Compact);

        var (shaped, trim) = budget.ShapeToolResult("get_ticket_log", json);

        Assert.NotNull(trim);
        var node = System.Text.Json.Nodes.JsonNode.Parse(shaped)!;
        var kept = node["entries"]!.AsArray();
        Assert.True(kept.Count is > 0 and < 120);
        Assert.Contains("第 120 条", kept[^1]!["text"]!.GetValue<string>());      // 最新的一条还在
        Assert.DoesNotContain("第 1 条", shaped);                               // 最早的被省略
        Assert.Equal(120 - kept.Count, node["omitted"]!.GetValue<int>());
        Assert.Contains("省略了最早的", node["note"]!.GetValue<string>());
        Assert.True(new TokenCounter().Count(shaped) <= 300);
    }

    [Fact]
    public void SmallToolResultIsLeftAlone()
    {
        var budget = new TokenBudget(new TokenCounter());
        var (text, trim) = budget.ShapeToolResult("get_ticket", """{"id":"APP-42","status":"阻塞"}""");
        Assert.Equal("""{"id":"APP-42","status":"阻塞"}""", text);
        Assert.Null(trim);
    }

    [Fact]
    public void BudgetDropsWholeOldestTurnsAndKeepsTheFixedParts()
    {
        var counter = new TokenCounter();
        var budget = new TokenBudget(counter, new BudgetOptions(Total: 1_500, OutputReserve: 300));
        var history = Enumerable.Range(1, 10).SelectMany(turn => new[]
        {
            new HistoryMessage(turn, User($"第 {turn} 轮的问题：" + new string('问', 200))),
            new HistoryMessage(turn, Bot($"第 {turn} 轮的回答：" + new string('答', 200))),
        }).ToList();
        List<ChatMessage> fixedMessages = [new(ChatRole.System, "[会话状态] 当前项目：APP")];

        var prepared = budget.Prepare("系统指令", fixedMessages, [], history, [User("新问题")]);

        Assert.Equal("系统指令", prepared.Messages[0].Text);
        Assert.Equal("[会话状态] 当前项目：APP", prepared.Messages[1].Text);
        Assert.Equal("新问题", prepared.Messages[^1].Text);
        Assert.NotEmpty(prepared.Trims);
        // 带上的历史是最近的整轮：成对出现，且是最新的那几轮
        var kept = prepared.Messages.Skip(2).SkipLast(1).ToList();
        Assert.True(kept.Count is > 0 and < 20);
        Assert.Equal(0, kept.Count % 2);
        Assert.Contains("第 10 轮", kept[^1].Text);
        Assert.DoesNotContain(kept, m => m.Text.Contains("第 1 轮"));
        Assert.Contains(prepared.Table, r => r.Part == "输出预留" && r.Estimated == 300);
        Assert.Contains(prepared.Table, r => r.Part == "历史");
    }

    [Fact]
    public void ObservedUsageCorrectsTheEstimateRatio()
    {
        var budget = new TokenBudget(new TokenCounter());
        Assert.Equal(1.3, budget.Ratio);
        budget.Observe(estimated: 1_000, actual: 1_500);   // 实际比估算多 50%
        Assert.Equal(1.5 * 1.05, budget.Ratio, precision: 3);
        budget.Observe(estimated: 1_000, actual: 1_100);   // 取见过的最大比值
        Assert.Equal(1.5 * 1.05, budget.Ratio, precision: 3);
    }

    // ------------------------------------------------------------------ 第 10 期：事实压缩

    private static List<HistoryEntry> Turns(int count) =>
        Enumerable.Range(1, count).SelectMany(n => new[]
        {
            E(n, "APP", "对话", User($"第 {n} 轮用户说的话 " + new string('话', 100))),
            E(n, "APP", "对话", Bot($"第 {n} 轮助手回答 " + new string('答', 100))),
        }).ToList();

    private const string FactsJson = """{"launchDate":"12 月 15 日","decisions":["先灰度 10%"],"todos":[{"owner":"陈晨","task":"压测报告","due":"12 月 8 日","status":"待办"}]}""";

    [Fact]
    public async Task CompressionKeepsTheLatestSixTurnsAndRendersAFactsMessage()
    {
        var saved = new List<CompressionState>();
        var client = new ScriptedClient(Step.Say(FactsJson));

        var result = await FactsCompressor.ApplyAsync(Turns(10), CompressionState.None, new TokenCounter(), client, saved.Add, trigger: 500);

        Assert.NotNull(result.Event);
        Assert.Equal([1, 2, 3, 4], result.Event!.Turns);
        Assert.Equal([5, 6, 7, 8, 9, 10], result.Recent.Select(e => e.Turn).Distinct());   // 最近 6 轮原样保留
        Assert.Equal(12, result.Recent.Count);
        Assert.NotNull(result.FactsMessage);
        Assert.Equal(ChatRole.System, result.FactsMessage!.Role);
        Assert.StartsWith("[会话事实]", result.FactsMessage.Text);
        Assert.Contains("上线日期：12 月 15 日", result.FactsMessage.Text);
        Assert.Contains("待办：陈晨｜压测报告｜12 月 8 日｜待办", result.FactsMessage.Text);
        Assert.True(result.Event.After < result.Event.Before);
        // 压缩的输入里有较早的几轮，没有近期的
        Assert.Contains("第 1 轮用户说的话", client.Requests[0][^1].Text);
        Assert.DoesNotContain("第 7 轮", client.Requests[0][^1].Text);
        // 压缩结果存下来了
        Assert.Equal([1, 2, 3, 4], Assert.Single(saved).Turns);
    }

    [Fact]
    public async Task SavedCompressionIsReusedNextTimeWithoutCompressingAgain()
    {
        var state = new CompressionState([1, 2, 3, 4], FactsJson);

        var result = await FactsCompressor.ApplyAsync(Turns(10), state, new TokenCounter(), client: null, _ => { });

        Assert.Null(result.Event);
        Assert.Equal([5, 6, 7, 8, 9, 10], result.Recent.Select(e => e.Turn).Distinct());
        Assert.Contains("12 月 15 日", result.FactsMessage!.Text);
    }

    [Fact]
    public async Task ShortHistoryIsNotCompressed()
    {
        var client = new ScriptedClient();
        var result = await FactsCompressor.ApplyAsync(Turns(3), CompressionState.None, new TokenCounter(), client, _ => { });
        Assert.Null(result.Event);
        Assert.Null(result.FactsMessage);
        Assert.Equal(0, client.Calls);
    }

    [Fact]
    public async Task ChatTurnCompressesOldTurnsAndStoresTheResult()
    {
        await using var t = await TestApp.CreateAsync(new ScriptedClient(
            Step.Say(FactsJson),             // 压缩那次调用
            Step.Say("上线日期是 12 月 15 日。")));
        for (var n = 1; n <= 8; n++)
        {
            t.App.Sessions.AppendTurn("s1", $"APP 第 {n} 轮", [User($"APP 第 {n} 轮 " + new string('话', 150)), Bot($"第 {n} 轮回答 " + new string('答', 150))]);
        }

        var chat = new ChatService(t.App) { CompressionTrigger = 500 };
        var events = await t.TurnAsync("s1", "上线日期是哪天？", chat);

        var started = events[0].Data.GetProperty("context");
        Assert.True(started.GetProperty("compression").GetProperty("turns").GetArrayLength() > 0);
        var request = t.Client.Requests[1];   // 第 2 次请求才是循环里的
        Assert.Contains(request, m => m.Role == ChatRole.System && m.Text.StartsWith("[会话事实]") && m.Text.Contains("12 月 15 日"));
        Assert.Contains(request, m => m.Text.StartsWith("APP 第 8 轮"));
        Assert.DoesNotContain(request, m => m.Text.StartsWith("APP 第 1 轮"));
        var state = t.App.Sessions.GetCompression("s1");
        Assert.Equal([1, 2], state.Turns);
        Assert.Contains("12 月 15 日", state.FactsJson);
    }
}
