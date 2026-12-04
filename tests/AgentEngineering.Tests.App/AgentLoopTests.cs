using System.Text.Json;
using AgentEngineering.App;
using AgentEngineering.App.Agent;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.App;

/// <summary>第 01、04、06 期：循环、停止条件、类型化事件。全部用脚本化的假模型。</summary>
public class AgentLoopTests
{
    [Fact]
    public async Task LoopEmitsConsistentTypedEvents()
    {
        var client = new ScriptedClient(Step.Call("get_ticket", new { id = "APP-42" }), Step.Say("APP-42 现在是阻塞状态。"));
        await using var t = await TestApp.CreateAsync(client);

        var events = await t.TurnAsync("s1", "APP-42 现在是什么情况？");

        // 同一个 Run ID，序号从 1 连续
        Assert.All(events, e => Assert.Equal(events[0].RunId, e.RunId));
        Assert.Equal(Enumerable.Range(1, events.Count), events.Select(e => e.Seq));
        Assert.Equal(EventTypes.RunStarted, events[0].Type);
        Assert.Equal(EventTypes.RunCompleted, events[^1].Type);
        Assert.Single(events, e => e.Type == EventTypes.RunCompleted);

        // tool.started / tool.completed 成对，callId 一致
        var started = events.Where(e => e.Type == EventTypes.ToolStarted).ToList();
        var completed = events.Where(e => e.Type == EventTypes.ToolCompleted).ToList();
        Assert.Single(started);
        Assert.Equal(started[0].Data.GetProperty("callId").GetString(), completed[0].Data.GetProperty("callId").GetString());
        Assert.True(started[0].Seq < completed[0].Seq);
        Assert.Contains("阻塞", completed[0].Data.GetProperty("summary").GetString());

        // 文字增量拼起来等于最终回答
        var answer = events[^1].Data.GetProperty("answer").GetString();
        var deltas = string.Concat(events.Where(e => e.Type == EventTypes.TextDelta).Select(e => e.Data.GetProperty("text").GetString()));
        Assert.Equal("APP-42 现在是阻塞状态。", answer);
        Assert.Equal(answer, deltas);
        Assert.Equal("FinalAnswer", events[^1].Data.GetProperty("stopReason").GetString());

        // events.jsonl 里的行和事件一一对应（Seq 一致），工具回包存成了文件
        var dir = Path.Combine(t.App.Options.RunsDir, events[0].RunId);
        var lines = File.ReadAllLines(Path.Combine(dir, "events.jsonl"));
        Assert.Equal(events.Count, lines.Length);
        Assert.Equal(events.Select(e => e.Seq), lines.Select(l => JsonDocument.Parse(l).RootElement.GetProperty("seq").GetInt32()));
        Assert.Contains("\"status\":\"阻塞\"", File.ReadAllText(Path.Combine(dir, completed[0].Data.GetProperty("resultFile").GetString()!)));
    }

    [Fact]
    public async Task EveryRequestCarriesTheBudgetTable()
    {
        var client = new ScriptedClient(Step.Call("get_ticket", new { id = "APP-42" }), Step.Say("好"));
        await using var t = await TestApp.CreateAsync(client);

        var events = await t.TurnAsync("s1", "APP-42 现在是什么情况？");

        var models = events.Where(e => e.Type == EventTypes.ModelStarted).ToList();
        Assert.Equal(2, models.Count);
        Assert.All(models, m =>
        {
            var parts = m.Data.GetProperty("budget").EnumerateArray().Select(r => r.GetProperty("part").GetString()).ToList();
            Assert.Contains("固定：系统指令", parts);
            Assert.Contains("固定：工具定义", parts);
            Assert.Contains("输出预留", parts);
        });
        // 响应里的实际用量校正估算系数
        var requests = events[^1].Data.GetProperty("requests").EnumerateArray().ToList();
        Assert.Equal(100, requests[0].GetProperty("actualInput").GetInt32());
    }

    [Fact]
    public async Task StopsAtTheModelCallLimitAndStillAnswers()
    {
        // 模型一直要不同的工具调用，永远不收尾
        var client = new ScriptedClient((n, _) => n <= 3
            ? Step.Call("get_ticket", new { id = $"APP-{n}" }, $"c{n}")
            : Step.Say("只查到部分信息：APP-1、APP-2 不存在。"));
        await using var t = await TestApp.CreateAsync(client);

        var chat = new ChatService(t.App) { Limits = new LoopSettings(MaxModelCalls: 4) };
        var events = await t.TurnAsync("s1", "把所有工单都查一遍", chat);

        var done = events[^1];
        Assert.Equal(EventTypes.RunCompleted, done.Type);
        Assert.Equal("MaxCalls", done.Data.GetProperty("stopReason").GetString());
        Assert.Equal(4, done.Data.GetProperty("modelCalls").GetInt32());   // 3 次带工具 + 留给收尾的 1 次
        Assert.Equal(3, done.Data.GetProperty("toolCalls").GetInt32());
        // 收尾请求不带工具，并告诉模型为什么停
        Assert.Null(client.Options[^1]!.Tools);
        Assert.Contains("达到模型调用上限", client.Requests[^1][^1].Text);
        Assert.Equal("只查到部分信息：APP-1、APP-2 不存在。", done.Data.GetProperty("answer").GetString());
    }

    [Fact]
    public async Task RepeatedIdenticalCallsMeanNoProgress()
    {
        var client = new ScriptedClient(
            Step.Call("get_ticket", new { id = "APP-42" }, "c1"),
            Step.Call("get_ticket", new { id = "APP-42" }, "c2"),   // 一模一样
            Step.Say("APP-42 阻塞。"));
        await using var t = await TestApp.CreateAsync(client);

        var events = await t.TurnAsync("s1", "APP-42 怎么样");

        var done = events[^1];
        Assert.Equal("NoProgress", done.Data.GetProperty("stopReason").GetString());
        Assert.Single(events, e => e.Type == EventTypes.ToolCompleted);   // 第二次没有执行
        Assert.Contains("重复同样的调用", client.Requests[^1][^1].Text);
        Assert.Equal("APP-42 阻塞。", done.Data.GetProperty("answer").GetString());
    }

    [Fact]
    public async Task StopsWhenTheTokenBudgetIsSpent()
    {
        var client = new ScriptedClient((n, _) => n == 1
            ? Step.Call("get_ticket", new { id = "APP-42" }) with { InputTokens = 5_000, OutputTokens = 500 }
            : Step.Say("预算用完了，先给出已查到的。"));
        await using var t = await TestApp.CreateAsync(client);

        var chat = new ChatService(t.App) { Limits = new LoopSettings(MaxModelCalls: 8, MaxTokens: 5_000) };
        var events = await t.TurnAsync("s1", "APP-42 怎么样", chat);

        Assert.Equal("TokenBudget", events[^1].Data.GetProperty("stopReason").GetString());
        Assert.Equal(2, client.Calls);
    }

    [Fact]
    public void StopPolicyReservesOneCallForTheAnswer()
    {
        var policy = new StopPolicy(3, 10_000);
        Assert.Null(policy.BeforeModelCall());
        policy.Charge(10, 1);
        Assert.Null(policy.BeforeModelCall());
        policy.Charge(10, 1);
        Assert.Equal(StopReason.MaxCalls, policy.BeforeModelCall());   // 只剩最后 1 次，留给收尾
        Assert.False(policy.IsRepeat("get_ticket", "{\"id\":\"APP-42\"}"));
        Assert.True(policy.IsRepeat("get_ticket", "{\"id\":\"APP-42\"}"));
        Assert.False(policy.IsRepeat("get_ticket", "{\"id\":\"APP-38\"}"));
    }

    [Fact]
    public async Task ModelFailureBecomesRunFailedAndIsNotSaved()
    {
        var client = new ScriptedClient((_, _) => throw new HttpRequestException("模拟：连接被拒绝"));
        await using var t = await TestApp.CreateAsync(client);

        var events = await t.TurnAsync("s1", "你好");

        Assert.Equal(EventTypes.RunFailed, events[^1].Type);
        Assert.Contains("连接被拒绝", events[^1].Data.GetProperty("error").GetString());
        Assert.Empty(t.App.Sessions.Entries("s1"));   // 失败的这一轮不存，不留下残缺的工具调用
    }

    [Fact]
    public void ToolSummaryIsOneLine()
    {
        Assert.Equal("APP-42 阻塞，依赖 APP-38、OPS-7", ToolSummary.Of("""{"id":"APP-42","status":"阻塞","dependsOn":["APP-38","OPS-7"]}"""));
        Assert.Equal("2 张：APP-1、APP-2", ToolSummary.Of("""{"count":2,"tickets":[{"id":"APP-1"},{"id":"APP-2"}]}"""));
        Assert.Equal("没有编号为 X 的工单", ToolSummary.Of("""{"error":"没有编号为 X 的工单"}"""));
    }
}
