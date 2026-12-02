using AgentEngineering.Ep07.Sessions;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep07;

/// <summary>第 07 期的约定：完整消息按会话存、按轮取，会话之间互不可见。</summary>
public sealed class SessionStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ep07-test-{Guid.NewGuid():N}.db");

    public void Dispose() => File.Delete(_path);

    private static List<ChatMessage> Turn(int n) =>
    [
        new(ChatRole.User, $"问题 {n}"),
        new(ChatRole.Assistant, [new FunctionCallContent($"call_{n}", "get_ticket", new Dictionary<string, object?> { ["id"] = "APP-42" })]),
        new(ChatRole.Tool, [new FunctionResultContent($"call_{n}", new { id = "APP-42", dependsOn = new[] { "APP-38", "OPS-7" } })]),
        new(ChatRole.Assistant, $"回答 {n}"),
    ];

    [Fact]
    public void ToolCallsAndResultsSurviveTheRoundTrip()
    {
        var store = new SessionStore(_path);
        store.AppendTurn("s1", Turn(1));

        var (messages, range) = new SessionStore(_path).LoadTurns("s1");   // 新实例 = 重启以后

        Assert.Equal(["user", "assistant", "tool", "assistant"], messages.Select(m => m.Role.Value));
        var call = Assert.IsType<FunctionCallContent>(Assert.Single(messages[1].Contents));
        var result = Assert.IsType<FunctionResultContent>(Assert.Single(messages[2].Contents));
        Assert.Equal("get_ticket", call.Name);
        Assert.Equal(call.CallId, result.CallId);
        Assert.Contains("OPS-7", result.Result!.ToString());
        Assert.Equal((1, 1, 1, 4), (range.FirstTurn, range.LastTurn, range.FirstSeq, range.LastSeq));
    }

    [Fact]
    public void LoadingByTurnsNeverStartsInsideATurn()
    {
        var store = new SessionStore(_path);
        for (var i = 1; i <= 3; i++)
        {
            store.AppendTurn("s1", Turn(i));
        }

        var (byTurn, range) = store.LoadTurns("s1", maxTurns: 1);
        Assert.Equal("user", byTurn[0].Role.Value);
        Assert.Equal((3, 3, 9, 12, 3), (range.FirstTurn, range.LastTurn, range.FirstSeq, range.LastSeq, range.TotalTurns));

        // 按条数截断：最近 2 条从工具结果开始，对应的调用和用户的问题都被切掉了
        var (byCount, _) = store.LoadLastMessages("s1", 2);
        Assert.Equal("tool", byCount[0].Role.Value);
    }

    [Fact]
    public void SessionsDoNotSeeEachOther()
    {
        var store = new SessionStore(_path);
        store.AppendTurn("a", Turn(1));

        var (messages, range) = store.LoadTurns("b");

        Assert.Empty(messages);
        Assert.Equal(0, range.Count);
    }

    [Fact]
    public void EachAppendIsTheNextTurn()
    {
        var store = new SessionStore(_path);

        Assert.Equal(1, store.AppendTurn("s1", Turn(1)));
        Assert.Equal(2, store.AppendTurn("s1", Turn(2)));
        Assert.Equal(1, store.AppendTurn("s2", Turn(1)));
    }
}
