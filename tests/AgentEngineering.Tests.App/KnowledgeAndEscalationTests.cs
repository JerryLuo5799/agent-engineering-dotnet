using AgentEngineering.App;
using AgentEngineering.App.ActionItems;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Escalation;
using AgentEngineering.App.Tickets;
using AgentEngineering.App.Tools;
using AgentEngineering.SampleData;

namespace AgentEngineering.Tests.App;

/// <summary>第 02 期（待办业务校验）、第 12 期（切分、检索、逾期工作日）、第 13 期（引用核验）。</summary>
public class KnowledgeAndEscalationTests
{
    private static readonly Dictionary<string, Chunk> Chunks =
        KnowledgeBase.Split("policy", PolicyDocument.Read()).ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

    private static Chunk? Find(string id) => Chunks.GetValueOrDefault(id.Trim());

    // ------------------------------------------------------------------ 第 12 期

    [Fact]
    public void PolicyIsSplitBySectionAndChunkIdsComeFromTheSectionNumbers()
    {
        Assert.Contains("policy#R1", Chunks.Keys);
        Assert.Contains("policy#R2", Chunks.Keys);
        Assert.Contains("policy#X1", Chunks.Keys);
        Assert.StartsWith("P2 工单逾期超过 3 个工作日", Chunks["policy#R2"].Text);
        Assert.Equal(11, Chunks.Count);
    }

    [Theory]
    [InlineData("2026-11-27", "2026-12-02", 3)]   // 周五到期，周六周日不算：11-30、12-01、12-02
    [InlineData("2026-11-28", "2026-12-01", 2)]   // 周六到期，11-29 周日不算：11-30、12-01
    [InlineData("2026-11-30", "2026-11-30", 0)]   // 到期当天不算逾期
    [InlineData("2026-11-30", "2026-12-01", 1)]
    [InlineData("2026-11-27", "2026-11-29", 0)]   // 只隔了周末
    public void OverdueWorkdaysSkipWeekends(string due, string today, int expected) =>
        Assert.Equal(expected, TicketQueries.OverdueWorkdays(AppOptions.ParseDate(due), AppOptions.ParseDate(today)));

    [Fact]
    public async Task OverdueToolReturnsTheDaysTheAppComputedAndSkipsResolvedTickets()
    {
        await using var t = await TestApp.CreateAsync(new ScriptedClient(), AppOptions.DefaultToday);
        var overdue = t.App.Queries.ListOverdueTickets();

        // 2026-12-01：APP-42（截止 11-28 阻塞）、APP-38（11-27）逾期 2 个工作日，OPS-7（11-30）1 个；APP-41、APP-45 已解决，APP-40 还没到期
        Assert.Equal(["APP-38", "APP-42", "OPS-7"], overdue.Tickets.Select(x => x.Id));
        Assert.Equal([2, 2, 1], overdue.Tickets.Select(x => x.OverdueWorkdays));
        Assert.Contains("G2", overdue.Rule);
        Assert.Equal(["APP-38", "OPS-7"], overdue.Tickets.Single(x => x.Id == "APP-42").DependsOn);
    }

    [Fact]
    public async Task OpenTicketsToolExplainsTheRangeAndWhichStatusesCount()
    {
        await using var t = await TestApp.CreateAsync(new ScriptedClient());
        var last = t.App.Queries.FindOpenTickets(Priority.P1, Week.LastWeek);

        Assert.Equal("2026-11-23 ~ 2026-11-29", last.CreatedBetween);
        Assert.Equal("待处理、进行中、阻塞", last.OpenStatuses);
        // 已解决的 APP-45 不算；周日 21:40 新建的 APP-46 算在这一周
        Assert.Equal(["APP-42", "OPS-7", "APP-46"], last.Tickets.Select(x => x.Id));
        Assert.Empty(t.App.Queries.FindOpenTickets(Priority.P1, Week.ThisWeek).Tickets);
    }

    [Fact]
    public async Task UpdatedTicketsAreOldestFirstSoTheNewestSurviveTrimming()
    {
        await using var t = await TestApp.CreateAsync(new ScriptedClient());
        var result = t.App.Queries.ListTicketsUpdated("2026-11-23", "2026-11-29");
        Assert.Equal(10, result.Count);                       // OPS-9 是 11-20 更新的，不在范围内
        Assert.Equal("APP-44", result.Tickets[0].Id);         // 最早：11-23 11:00
        Assert.Equal("APP-46", result.Tickets[^1].Id);        // 最新：11-29 21:40，排在最后
    }

    // ------------------------------------------------------------------ 第 13 期：引用核验

    [Fact]
    public void VerbatimQuoteInTheCitedChunkPasses()
    {
        var check = Citations.Check(new Claim("P1 逾期当天升级", "policy#R1", "P1 工单一旦逾期，当天就要升级给项目经理，不等周会。"), Find);
        Assert.True(check.Verified);
        Assert.Equal("policy#R1", check.MatchedId);
    }

    [Fact]
    public void WhitespaceQuotesAndTrailingPunctuationDoNotMatter()
    {
        Assert.True(Citations.Check(new Claim("s", "policy#R1", "「P1 工单一旦逾期， 当天就要升级给项目经理」"), Find).Verified);
        Assert.True(Citations.Check(new Claim("s", "POLICY#r1", "P1工单一旦逾期，当天就要升级给项目经理，不等周会"), Find).Verified);
        Assert.True(Citations.Check(new Claim("s", "policy#R2", "“P2 工单逾期超过 3 个工作日，升级给项目经理”。"), Find).Verified);
    }

    [Fact]
    public void ParaphraseOrQuoteFromAnotherChunkFails()
    {
        var paraphrase = Citations.Check(new Claim("s", "policy#R1", "P1 工单逾期要马上升级"), Find);
        Assert.False(paraphrase.Verified);
        Assert.Contains("找不到这段原文", paraphrase.Problem);

        var wrongChunk = Citations.Check(new Claim("s", "policy#R2", "P1 工单一旦逾期，当天就要升级给项目经理"), Find);
        Assert.False(wrongChunk.Verified);
        Assert.False(Citations.Check(new Claim("s", "policy#R1", ""), Find).Verified);
    }

    [Fact]
    public void UnknownChunkIdFails()
    {
        var check = Citations.Check(new Claim("s", "policy#R9", "随便"), Find);
        Assert.False(check.Verified);
        Assert.Null(check.MatchedId);
        Assert.Contains("没有编号为 policy#R9 的片段", check.Problem);
    }

    [Fact]
    public void CitingAChunkThatWasNeverRetrievedFails()
    {
        var claim = new Claim("s", "policy#R1", "P1 工单一旦逾期，当天就要升级给项目经理");
        Assert.True(Citations.Check(claim, Find, id => id == "policy#R1").Verified);
        var check = Citations.Check(claim, Find, _ => false);
        Assert.False(check.Verified);
        Assert.Contains("没有检索到", check.Problem);
    }

    [Fact]
    public void FailedClaimsAreTakenOutOfTheDecisionAndListedAsUnverified()
    {
        var good = new Claim("P1 当天升级", "policy#R1", "P1 工单一旦逾期，当天就要升级给项目经理");
        var bad = new Claim("编的", "policy#R7", "不存在的规则");
        var answer = new EscalationAnswer("升级 2 张", [
            new EscalationDecision("APP-42", "升级", "P1 逾期", [good, bad]),
            new EscalationDecision("OPS-7", "升级", "P1 逾期", [bad]),
        ]);
        var checks = new[] { good, bad, bad }.Select(c => Citations.Check(c, Find)).ToList();
        var sources = new SourceTracker();
        sources.Record("list_overdue_tickets", null, """{"tickets":[{"id":"APP-42"}]}""");

        var result = EscalationService.Build("run_x", answer, checks, sources, rewritten: true, firstFailed: 2);

        Assert.Equal(["policy#R1"], result.Decisions[0].Verified.Select(v => v.MatchedId));
        Assert.Empty(result.Decisions[1].Verified);          // 依据全没通过：决定还在，但标明没有可核验的依据
        Assert.Equal(2, result.Unverified.Count);
        Assert.True(result.Decisions[0].TicketSeen);
        Assert.False(result.Decisions[1].TicketSeen);        // OPS-7 这次没查到过
        var text = EscalationService.Render(result);
        Assert.Contains("升级｜APP-42｜policy#R1｜P1 逾期", text);
        Assert.Contains("（依据未核验）", text);
        Assert.Contains("未核验：[policy#R7]", text);
    }

    [Fact]
    public void TicketFieldWithATitleStillMatchesTheTicketThatWasQueried()
    {
        var good = new Claim("s", "policy#R1", "P1 工单一旦逾期，当天就要升级给项目经理");
        var answer = new EscalationAnswer("升级 1 张", [new EscalationDecision("APP-42 导出周报时接口超时", "升级", "P1", [good])]);
        var sources = new SourceTracker();
        sources.Record("list_overdue_tickets", null, """{"tickets":[{"id":"APP-42"}]}""");

        var result = EscalationService.Build("run_x", answer, [Citations.Check(good, Find)], sources, rewritten: false, firstFailed: 0);

        Assert.Equal("APP-42", result.Decisions[0].Ticket);
        Assert.True(result.Decisions[0].TicketSeen);
    }

    [Fact]
    public async Task EscalationRetrievesPolicyChecksCitationsAndAsksTheModelToRewriteOnce()
    {
        var quote = "P1 工单一旦逾期，当天就要升级给项目经理";
        string Answer(string q) => $$"""
            {"conclusion":"APP-42 和 OPS-7 需要升级","decisions":[
              {"ticket":"APP-42","action":"升级","reason":"P1 逾期 2 个工作日；阻塞，通知李娜、周强","claims":[{"statement":"P1 逾期当天升级","source":"policy#R1","quote":"{{q}}"}]},
              {"ticket":"OPS-7","action":"升级","reason":"P1 逾期 1 个工作日","claims":[{"statement":"P1 逾期当天升级","source":"policy#R1","quote":"{{quote}}"}]}]}
            """;
        var client = new ScriptedClient(
            Step.Call("list_overdue_tickets", null, "c1"),
            Step.Call("search_docs", new { query = "P1 工单逾期怎么处理" }, "c2"),
            Step.Say("APP-42、OPS-7 是 P1，要升级。"),
            Step.Say(Answer("P1 工单逾期必须马上升级")),     // 第一次：原文是改写的，核验不通过
            Step.Say(Answer(quote)));                       // 重写后通过
        await using var t = await TestApp.CreateAsync(client, embeddings: new FlatEmbeddings());

        var events = new List<AgentEvent>();
        EscalationResult? result = null;
        await foreach (var e in new EscalationService(t.App).RunAsync(r => result = r))
        {
            events.Add(e);
        }

        Assert.Equal(EventTypes.RunCompleted, events[^1].Type);
        var checks = events.Where(e => e.Type == "citation.checked").ToList();
        Assert.Equal(2, checks.Count);
        Assert.Equal(1, checks[0].Data.GetProperty("failed").GetInt32());
        Assert.Equal(0, checks[1].Data.GetProperty("failed").GetInt32());
        Assert.NotNull(result);
        Assert.True(result!.Rewritten);
        Assert.Equal(1, result.FirstPassFailed);
        Assert.Empty(result.Unverified);
        Assert.All(result.Decisions, d => Assert.Single(d.Verified));
        Assert.All(result.Decisions, d => Assert.True(d.TicketSeen));
        // 重写那次，反馈把没通过的原因和原文逐条告诉了模型
        Assert.Contains("找不到这段原文", client.Requests[^1][^1].Text);
        // 这个流程没有 Skill 和登记产物的工具
        Assert.DoesNotContain(client.Options[0]!.Tools!, x => x.Name is "load_skill" or "save_report");
    }

    [Fact]
    public async Task ClaimsThatStillFailAfterTheRewriteAreListedAsUnverified()
    {
        string Answer(string src, string q) => $$"""
            {"conclusion":"APP-42 升级","decisions":[{"ticket":"APP-42","action":"升级","reason":"P1","claims":[{"statement":"x","source":"{{src}}","quote":"{{q}}"}]}]}
            """;
        var client = new ScriptedClient(
            Step.Call("list_overdue_tickets", null, "c1"),
            Step.Call("search_docs", new { query = "P1" }, "c2"),
            Step.Say("升级。"),
            Step.Say(Answer("policy#R8", "编的")),
            Step.Say(Answer("policy#R8", "还是编的")));
        await using var t = await TestApp.CreateAsync(client, embeddings: new FlatEmbeddings());

        EscalationResult? result = null;
        await foreach (var _ in new EscalationService(t.App).RunAsync(r => result = r))
        {
        }

        Assert.Single(result!.Unverified);
        Assert.Empty(result.Decisions[0].Verified);
        Assert.Contains("没有编号为 policy#R8 的片段", result.Unverified[0].Problem);
    }

    // ------------------------------------------------------------------ 第 02 期：待办业务校验

    [Fact]
    public void ValidatorBlocksAnAssigneeWhoIsNotInTheMemberList()
    {
        var validator = NewValidator();
        var bad = validator.Check(new ActionItem("压测报告", "陈辰", new DateOnly(2026, 12, 3), "APP-42"));

        Assert.False(bad.Accepted);
        Assert.Contains("不在项目成员名单中，是不是「陈晨」？", Assert.Single(bad.Problems));
        Assert.True(validator.Check(new ActionItem("压测报告", "陈晨", new DateOnly(2026, 12, 3), "APP-42")).Accepted);
    }

    [Fact]
    public void ValidatorChecksDueDateAndTicketToo()
    {
        var validator = NewValidator();
        var early = validator.Check(new ActionItem("x", "李娜", new DateOnly(2026, 11, 20), null));
        Assert.Contains("早于开会日期", Assert.Single(early.Problems));
        var noTicket = validator.Check(new ActionItem("x", "李娜", new DateOnly(2026, 12, 1), "APP-999"));
        Assert.Contains("关联工单 APP-999 不存在", Assert.Single(noTicket.Problems));
        var several = validator.Check(new ActionItem("", "路人", new DateOnly(2026, 11, 1), "APP-999"));
        Assert.Equal(4, several.Problems.Count);
    }

    private static BusinessValidator NewValidator() =>
        BusinessValidator.For(new TicketStore(Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N"), "t.db")), ActionItemService.MeetingDate);

    [Fact]
    public async Task ActionItemsAreStoredOnlyWhenTheyPassAndRejectedOnesComeBackWithReasons()
    {
        var client = new ScriptedClient(Step.Say("""
            {"items":[
              {"title":"补充压测报告","assignee":"陈辰","dueDate":"2026-12-03","ticket":"APP-42"},
              {"title":"补完回归测试并发布","assignee":"李娜","dueDate":"2026-12-01","ticket":"APP-38"},
              {"title":"发出需求清单","assignee":"王磊","dueDate":"2026-12-02","ticket":null}]}
            """));
        await using var t = await TestApp.CreateAsync(client);

        ActionItemsResult? result = null;
        var events = new List<AgentEvent>();
        await foreach (var e in new ActionItemService(t.App).RunAsync(r => result = r))
        {
            events.Add(e);
        }

        Assert.Equal(["李娜", "王磊"], result!.Accepted.Select(a => a.Assignee));
        var rejected = Assert.Single(result.Rejected);
        Assert.Equal("陈辰", rejected.Item.Assignee);
        Assert.Contains("是不是「陈晨」", rejected.Problems[0]);
        Assert.Equal(2, result.Stored);
        Assert.Equal(["李娜", "王磊"], t.App.ActionItemStore.All().Select(r => r.Assignee));
        Assert.Equal(EventTypes.RunCompleted, events[^1].Type);
        // 请求带着 Schema 约束
        Assert.NotNull(client.Options[0]!.ResponseFormat);

        // 再提取一次：同一份纪要的旧记录先清掉，不会重复入库
        var again = new ScriptedClient(Step.Say("""{"items":[{"title":"发出需求清单","assignee":"王磊","dueDate":"2026-12-02","ticket":null}]}"""));
        await using var t2 = await TestApp.CreateAsync(again, dir: t.Dir);
        await foreach (var _ in new ActionItemService(t2.App).RunAsync())
        {
        }

        Assert.Equal(["王磊"], t2.App.ActionItemStore.All().Select(r => r.Assignee));
    }
}
