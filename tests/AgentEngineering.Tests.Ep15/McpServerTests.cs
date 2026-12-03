using System.Text.Json;
using System.Text.Json.Nodes;
using AgentEngineering.Ep15.Agent;
using AgentEngineering.Ep15.Tickets;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep15;

/// <summary>第 15 期的业务断言：不调用模型。会启动本地 MCP Server 进程。</summary>
public class McpServerTests
{
    private static readonly TicketQueries Queries = new(TicketQueries.OpenStore());

    [Fact]
    public async Task McpServerExposesTheSameToolDefinitionsAsInProcessTools()
    {
        await using var server = await McpTicketServer.StartAsync();
        var local = InProcessTools.Create(Queries).OfType<AIFunction>().ToDictionary(f => f.Name);
        Assert.Equal(local.Keys.Order(), server.Tools.Select(t => t.Name).Order());
        foreach (var t in server.Tools)
        {
            Assert.Equal(local[t.Name].Description, t.Description);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(local[t.Name].JsonSchema.GetRawText()), JsonNode.Parse(t.JsonSchema.GetRawText())));
        }
    }

    [Fact]
    public async Task DefaultMcpResultIsAContentBlockWithEscapedChinese()
    {
        await using var server = await McpTicketServer.StartAsync();
        var result = await server.Tools.Single(t => t.Name == TicketQueries.GetName).InvokeAsync(new AIFunctionArguments { ["id"] = "APP-42" });
        var text = Assert.IsType<TextContent>(result).Text;
        Assert.Contains("\\u963B\\u585E", text); // 「阻塞」被转义
    }

    [Fact]
    public async Task TunedMcpResultIsTheSameJsonAsInProcess()
    {
        await using var server = await McpTicketServer.StartAsync(tuned: true);
        var result = await server.Tools.Single(t => t.Name == TicketQueries.GetName).InvokeAsync(new AIFunctionArguments { ["id"] = "APP-42" });
        var text = Assert.IsType<string>(result);
        Assert.Contains("\"status\":\"阻塞\"", text);
        Assert.Equal("APP-42", JsonNode.Parse(text)!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task ServerCrashIsSeenByTheClientAndTheAgentProcessSurvives()
    {
        await using var server = await McpTicketServer.StartAsync("crash-after:1");
        var get = server.Tools.Single(t => t.Name == TicketQueries.GetName);
        await get.InvokeAsync(new AIFunctionArguments { ["id"] = "APP-42" });
        await Assert.ThrowsAnyAsync<Exception>(async () => await get.InvokeAsync(new AIFunctionArguments { ["id"] = "APP-38" }));

        await using var restarted = await McpTicketServer.StartAsync();
        var again = await restarted.Tools.Single(t => t.Name == TicketQueries.GetName).InvokeAsync(new AIFunctionArguments { ["id"] = "APP-38" });
        Assert.Contains("APP-38", JsonSerializer.Serialize(again));
    }

    [Fact]
    public void QueriesReturnApp42AndItsDependencies()
    {
        var t = Assert.IsType<AgentEngineering.SampleData.Ticket>(Queries.GetTicket("APP-42"));
        Assert.Equal("阻塞", t.Status);
        Assert.Equal(["APP-38", "OPS-7"], t.DependsOn);
    }

    [Theory]
    [InlineData("APP-42 阻塞，依赖 APP-38（进行中）和 OPS-7（进行中）。", true)]
    [InlineData("APP-42 阻塞。依赖的两张工单均为「进行中」：\n1. APP-38\n2. OPS-7", true)]
    [InlineData("APP-42 阻塞，APP-38 已完成，OPS-7 进行中。", false)]
    [InlineData("APP-42 阻塞，依赖工单没查到。", false)]
    public void GraderChecksStatusAndBothDependencies(string answer, bool expected) =>
        Assert.Equal(expected, Grader.Correct(answer));
}
