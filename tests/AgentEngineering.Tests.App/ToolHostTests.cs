using System.Text.Json.Nodes;
using AgentEngineering.App;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Tickets;
using AgentEngineering.App.Tools;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.App;

/// <summary>第 14、15 期：Skill 名录和按需加载；进程内工具与 MCP 工具一致（会启动 TicketServer 进程）；Server 崩溃重启、超时。</summary>
public class ToolHostTests
{
    private static async Task<(AppServices App, string Db)> NewAppAsync()
    {
        var t = await TestApp.CreateAsync(new ScriptedClient());
        return (t.App, t.App.Options.TicketDb);
    }

    // ------------------------------------------------------------------ 第 15 期

    [Fact]
    public async Task McpServerExposesTheSameToolDefinitionsAsInProcessTools()
    {
        var (app, db) = await NewAppAsync();
        var inproc = new InProcTicketHost(app.Queries);
        await using var mcp = await McpTicketHost.StartAsync(db, AppOptions.DefaultToday);

        var local = inproc.Tools.ToDictionary(f => f.Name);
        Assert.Equal(4, local.Count);
        Assert.Equal(local.Keys.Order(), mcp.Tools.Select(t => t.Name).Order());
        foreach (var tool in mcp.Tools)
        {
            Assert.Equal(local[tool.Name].Description, tool.Description);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(local[tool.Name].JsonSchema.GetRawText()), JsonNode.Parse(tool.JsonSchema.GetRawText())),
                $"{tool.Name} 的参数 Schema 不一致：\n进程内 {local[tool.Name].JsonSchema.GetRawText()}\nMCP {tool.JsonSchema.GetRawText()}");
        }
    }

    [Fact]
    public async Task BothHostsReturnTheSameJsonTextToTheModel()
    {
        var (app, db) = await NewAppAsync();
        var inproc = new InProcTicketHost(app.Queries);
        await using var mcp = await McpTicketHost.StartAsync(db, AppOptions.DefaultToday);

        async Task SameAsync(string tool, Dictionary<string, object?>? args)
        {
            var a = await inproc.InvokeAsync(tool, args, default);
            var b = await mcp.InvokeAsync(tool, args, default);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(a), JsonNode.Parse(b)), $"{tool} 回包不同：\n{a}\n{b}");
            Assert.DoesNotContain("\\u", b);   // 中文没有转义成 \uXXXX
        }

        await SameAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-42" });
        await SameAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-404" });
        await SameAsync("list_overdue_tickets", null);
        await SameAsync("list_tickets_updated", new Dictionary<string, object?> { ["from"] = "2026-11-23", ["to"] = "2026-11-29" });
        await SameAsync("find_open_tickets", new Dictionary<string, object?> { ["priority"] = "P1", ["week"] = "last_week" });
        Assert.Contains("\"status\":\"阻塞\"", await mcp.InvokeAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-42" }, default));
    }

    [Fact]
    public async Task ChatTurnUsesTheMcpHostWhenToolsModeIsMcp()
    {
        var dir = Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N"));
        var client = new ScriptedClient(Step.Call("get_ticket", new { id = "APP-42" }), Step.Say("阻塞"));
        var options = AppOptions.Default with { DataDir = dir, ToolsMode = AppOptions.Mcp };
        await using var app = await AppServices.CreateAsync(options, _ => client, loadKnowledge: false);

        var events = new List<AgentEvent>();
        await foreach (var e in new ChatService(app).TurnAsync("s1", "APP-42 怎么样"))
        {
            events.Add(e);
        }

        Assert.Equal("mcp", events[0].Data.GetProperty("toolsMode").GetString());
        var tool = events.Single(e => e.Type == EventTypes.ToolCompleted);
        Assert.False(tool.Data.GetProperty("isError").GetBoolean());
        Assert.Contains("阻塞", tool.Data.GetProperty("summary").GetString());
        Assert.IsType<McpTicketHost>(await app.GetTicketHostAsync());
    }

    [Fact]
    public async Task ServerExitRestartsTheServerAndRetriesTheSameCall()
    {
        var (_, db) = await NewAppAsync();
        await using var mcp = await McpTicketHost.StartAsync(db, AppOptions.DefaultToday, fault: "crash-after:1");

        var first = await mcp.InvokeAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-42" }, default);
        Assert.Contains("APP-42", first);
        // 第二次调用时 Server 进程退出：应用发现、重启、同一个调用再试一次（重启后不再注入故障）
        var second = await mcp.InvokeAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-38" }, default);

        Assert.Contains("APP-38", second);
        Assert.Equal(1, mcp.Restarts);
        Assert.Contains("APP-42", await mcp.InvokeAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-42" }, default));
    }

    [Fact]
    public async Task ACallThatNeverReturnsTimesOutAndTheNextCallStillWorks()
    {
        var (_, db) = await NewAppAsync();
        await using var mcp = await McpTicketHost.StartAsync(db, AppOptions.DefaultToday, fault: "hang", timeout: TimeSpan.FromSeconds(1));

        await Assert.ThrowsAsync<TimeoutException>(() => mcp.InvokeAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-42" }, default));

        Assert.Contains("APP-42", await mcp.InvokeAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-42" }, default));
    }

    [Fact]
    public async Task ToolBoxTurnsToolFailuresIntoErrorResultsForTheModel()
    {
        var (app, _) = await NewAppAsync();
        var host = new InProcTicketHost(app.Queries);
        var box = new ToolBox(host, null, null, null, "run_x");

        var unknown = await box.InvokeAsync("delete_ticket", null, default);
        Assert.True(unknown.IsError);
        Assert.Contains("没有名为 delete_ticket 的工具", unknown.Text);

        var missing = await box.InvokeAsync("get_ticket", new Dictionary<string, object?> { ["id"] = "APP-404" }, default);
        Assert.False(missing.IsError);   // 查不到是正常回包，不是工具故障
        Assert.Contains("没有编号为 APP-404 的工单", missing.Text);

        var badArgs = await box.InvokeAsync("find_open_tickets", new Dictionary<string, object?> { ["priority"] = "P9", ["week"] = "last_week" }, default);
        Assert.True(badArgs.IsError);
    }

    // ------------------------------------------------------------------ 第 14 期：Skill

    [Fact]
    public async Task SkillCatalogHasNamesOnlyAndLoadSkillReturnsInstructionsAndTemplate()
    {
        await using var t = await TestApp.CreateAsync(new ScriptedClient());
        var skills = t.App.Skills;

        Assert.Equal(["incident-review", "release-notes", "weekly-report"], skills.All.Select(s => s.Name));
        var catalog = skills.Catalog();
        Assert.Contains("- weekly-report：写 APP、OPS 项目的团队周报", catalog);
        Assert.DoesNotContain("template.md", catalog);        // 名录里只有名字和一句描述
        Assert.DoesNotContain("风险与阻塞", catalog);

        var content = skills.Content("weekly-report");
        Assert.Contains("## 风险与阻塞", content);            // 模板
        Assert.Contains("今天是 2026-12-01（周二）", content);   // 日期按 app 的「今天」渲染
        Assert.Contains("覆盖 2026-11-23 ~ 2026-11-29", content);
        Assert.Contains("没有名为 x 的 Skill", skills.Content("x"));
    }

    [Fact]
    public void WeeklyReportCoversTheLastFullWeekWhateverTodayIs()
    {
        Assert.Equal((new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 29)), SkillLibrary.LastFullWeek(new DateOnly(2026, 12, 1)));   // 周二
        Assert.Equal((new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 29)), SkillLibrary.LastFullWeek(new DateOnly(2026, 11, 30)));  // 周一
        Assert.Equal((new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 29)), SkillLibrary.LastFullWeek(new DateOnly(2026, 12, 6)));   // 周日
        Assert.Equal((new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 6)), SkillLibrary.LastFullWeek(new DateOnly(2026, 12, 7)));
    }

    [Fact]
    public async Task OnlyTheCatalogIsInTheInstructionsAndTheSkillIsLoadedOnDemand()
    {
        var client = new ScriptedClient(Step.Call("load_skill", new { name = "weekly-report" }), Step.Say("好"));
        await using var t = await TestApp.CreateAsync(client);

        await t.TurnAsync("s1", "写周报");

        var system = client.Requests[0][0].Text;
        Assert.Contains("# 可用 Skill", system);
        Assert.Contains("- weekly-report：", system);
        Assert.DoesNotContain("## 风险与阻塞", system);
        // 第二次请求里，Skill 的指令和模板作为工具结果到达
        Assert.Contains(client.Requests[1], m => m.Contents.OfType<FunctionResultContent>().Any(r => r.Result?.ToString()!.Contains("## 风险与阻塞") == true));
    }

    // ------------------------------------------------------------------ 第 05 期：指令

    [Fact]
    public void InstructionsAreSectionedAndCarryNoMemberRoster()
    {
        var text = Instructions.Build(AppOptions.DefaultToday, new HashSet<string> { "get_ticket", "search_docs", "load_skill", "save_report" }, "- weekly-report：写周报", []);

        Assert.Contains("# 职责", text);
        Assert.Contains("# 工具使用", text);
        Assert.Contains("# 停止与求助条件", text);
        Assert.Contains("今天是 2026-12-01（周二）", text);
        foreach (var member in new[] { "陈晨", "李娜", "王磊", "赵敏", "周强" })
        {
            Assert.DoesNotContain(member, text);   // 成员分工会变，不写进指令，用工具查
        }

        Assert.Contains("search_docs", text);
        var withoutDocs = Instructions.Build(AppOptions.DefaultToday, new HashSet<string> { "get_ticket" }, null, []);
        Assert.DoesNotContain("search_docs", withoutDocs);
        Assert.DoesNotContain("# 可用 Skill", withoutDocs);
    }
}
