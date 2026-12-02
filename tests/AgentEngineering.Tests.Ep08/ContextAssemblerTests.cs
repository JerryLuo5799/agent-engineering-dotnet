using AgentEngineering.Ep08.ContextAssembly;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep08;

/// <summary>第 08 期的约定：装配清单里每条历史带不带、为什么，都是确定的，不靠模型。</summary>
public sealed class ContextAssemblerTests
{
    private const string Question = "按上次的格式，更新一下还没关闭的工单。";

    private static List<HistoryEntry> History()
    {
        var list = new List<HistoryEntry>();
        var project = "";
        var turn = 0;

        void Turn(string user, params ChatMessage[] replies)
        {
            turn++;
            (project, var kind) = AgentEngineering.Ep08.ContextAssembly.History.Tag(user, project);
            list.Add(new HistoryEntry(turn, project, kind, new ChatMessage(ChatRole.User, user)));
            list.AddRange(replies.Select(r => new HistoryEntry(turn, project, kind, r)));
        }

        ChatMessage Call(string id, string arg) => new(ChatRole.Assistant, [new FunctionCallContent(id, "list_open_tickets", new Dictionary<string, object?> { ["project"] = arg })]);
        ChatMessage Result(string id, string ticket) => new(ChatRole.Tool, [new FunctionResultContent(id, new[] { new { id = ticket } })]);

        Turn("以后列工单都用这个格式：每行「编号｜标题｜负责人｜截止日期」。", new ChatMessage(ChatRole.Assistant, "好的"));
        Turn("先列一下 APP 项目还没关闭的工单。", Call("c1", "APP"), Result("c1", "APP-42"), new ChatMessage(ChatRole.Assistant, "APP-42｜…"));
        Turn("APP-38 现在谁在跟？", new ChatMessage(ChatRole.Assistant, "李娜"));
        Turn("现在换到 OPS 项目。", Call("c2", "OPS"), Result("c2", "OPS-7"), new ChatMessage(ChatRole.Assistant, "OPS-7 …"));
        return list;
    }

    [Fact]
    public void TagsFollowTheUsersWords()
    {
        Assert.Equal(("通用", "设定"), AgentEngineering.Ep08.ContextAssembly.History.Tag("以后都用这个格式", ""));
        Assert.Equal(("APP", "对话"), AgentEngineering.Ep08.ContextAssembly.History.Tag("先列 APP 的", "通用"));
        Assert.Equal(("APP", "对话"), AgentEngineering.Ep08.ContextAssembly.History.Tag("它还有哪些依赖？", "APP"));
        Assert.Equal(("OPS", "切换"), AgentEngineering.Ep08.ContextAssembly.History.Tag("现在换到 OPS 项目。", "APP"));
    }

    [Fact]
    public void TaskKeepsOnlyTheCurrentProjectAndStatesItExplicitly()
    {
        var (context, manifest, current) = ContextAssembler.Assemble("task", History(), Question);

        Assert.Equal("OPS", current);
        var state = Assert.Single(context, m => m.Role == ChatRole.System);
        Assert.Contains("当前项目：OPS", state.Text);
        Assert.Contains("编号｜标题｜负责人｜截止日期", state.Text);
        Assert.DoesNotContain(manifest, m => m.Included && m.Project == "APP");
        Assert.All(manifest.Where(m => !m.Included), m => Assert.False(string.IsNullOrEmpty(m.Reason)));
    }

    [Fact]
    public void FilterDropsOtherProjectsButKeepsTheFormatSetting()
    {
        var (context, manifest, _) = ContextAssembler.Assemble("filter", History(), Question);

        Assert.DoesNotContain(context, m => m.Role == ChatRole.System);
        Assert.Contains(manifest, m => m.Included && m.Kind == "设定" && m.Role == "user");
        Assert.DoesNotContain(manifest, m => m.Included && m.Project == "APP");
    }

    [Fact]
    public void WindowLosesTheFormatSettingAndFullKeepsEverything()
    {
        var (_, window, _) = ContextAssembler.Assemble("window", History(), Question);
        var (full, _, _) = ContextAssembler.Assemble("full", History(), Question);

        Assert.DoesNotContain(window, m => m.Included && m.Kind == "设定");
        Assert.Equal(History().Count, full.Count);
    }

    [Theory]
    [InlineData("full")]
    [InlineData("window")]
    [InlineData("filter")]
    [InlineData("task")]
    public void ToolResultsNeverLoseTheirCalls(string strategy)
    {
        var (context, _, _) = ContextAssembler.Assemble(strategy, History(), Question);

        var calls = new HashSet<string>();
        foreach (var message in context)
        {
            foreach (var c in message.Contents.OfType<FunctionCallContent>())
            {
                calls.Add(c.CallId);
            }

            foreach (var r in message.Contents.OfType<FunctionResultContent>())
            {
                Assert.Contains(r.CallId, calls);
            }
        }
    }
}
