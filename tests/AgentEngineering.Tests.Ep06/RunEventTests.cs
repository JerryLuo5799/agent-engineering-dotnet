using System.Runtime.CompilerServices;
using AgentEngineering.Ep06.RunEvents;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep06;

/// <summary>第 06 期的业务断言：用写死的流式回复（不调用模型）检查运行事件的约定。</summary>
public sealed class RunEventTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ep06-{Guid.NewGuid():N}.db");
    private readonly TicketTools _tools;

    public RunEventTests() => _tools = new TicketTools(new TicketStore(_dbPath));

    public void Dispose() => File.Delete(_dbPath);

    /// <summary>按轮次吐出写死的增量；记下每一轮请求有没有带工具。</summary>
    private sealed class ScriptedClient(params ChatResponseUpdate[][] rounds) : IChatClient
    {
        private int _round;

        public List<bool> RequestHadTools { get; } = [];

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            RequestHadTools.Add(options?.Tools is { Count: > 0 });
            foreach (var update in rounds[Math.Min(_round, rounds.Length - 1)])
            {
                await Task.Yield();
                yield return update;
            }

            _round++;
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static ChatResponseUpdate Text(string t) => new(ChatRole.Assistant, t);

    private static ChatResponseUpdate Call(string id, string name, string key, string value) =>
        new() { Role = ChatRole.Assistant, Contents = [new FunctionCallContent(id, name, new Dictionary<string, object?> { [key] = value })] };

    private async Task<List<AgentEvent>> Run(ScriptedClient client, int maxModelCalls = 6)
    {
        var events = new List<AgentEvent>();
        await foreach (var e in new StreamingAgent(client, _tools, new DateOnly(2026, 12, 3), maxModelCalls).RunAsync("汇总本周的阻塞项"))
        {
            events.Add(e);
        }

        return events;
    }

    private static ScriptedClient Normal() => new(
        [Text("我先查一下。"), Call("c1", "list_open_tickets", "status", "阻塞")],
        [Call("c2", "get_ticket", "id", "APP-42")],
        [Text("本周阻塞 1 项："), Text("APP-42，"), Text("依赖 APP-38、OPS-7。")]);

    [Fact]
    public async Task EveryEventCarriesTheSameRunIdAndConsecutiveSeq()
    {
        var events = await Run(Normal());
        Assert.Single(events.Select(e => e.RunId).Distinct());
        Assert.Equal(Enumerable.Range(1, events.Count), events.Select(e => e.Seq));
        Assert.Equal("run.started", events[0].Type);
        Assert.Equal("run.completed", events[^1].Type);
    }

    [Fact]
    public async Task ToolStartedComesBeforeToolCompletedWithTheSameCallId()
    {
        var events = await Run(Normal());
        foreach (var started in events.Where(e => e.Type == "tool.started"))
        {
            var id = started.Data.GetProperty("callId").GetString();
            var completed = events.Single(e => e.Type == "tool.completed" && e.Data.GetProperty("callId").GetString() == id);
            Assert.True(completed.Seq > started.Seq);
        }

        var list = events.Single(e => e.Type == "tool.completed" && e.Data.GetProperty("name").GetString() == "list_open_tickets");
        Assert.Equal("1 张：APP-42", list.Data.GetProperty("summary").GetString());
        var detail = events.Single(e => e.Type == "tool.completed" && e.Data.GetProperty("name").GetString() == "get_ticket");
        Assert.Equal("APP-42 阻塞，依赖 APP-38、OPS-7", detail.Data.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task TextDeltasJoinIntoTheFinalAnswer()
    {
        var events = await Run(Normal());
        var joined = string.Concat(events.Where(e => e.Type == "text.delta").Select(e => e.Data.GetProperty("text").GetString()));
        Assert.Equal(joined, events[^1].Data.GetProperty("answer").GetString());
        Assert.StartsWith("我先查一下。", joined); // 中间轮次的文字也推给了页面
        Assert.Equal(3, events.Count(e => e.Type == "model.started"));
    }

    [Fact]
    public async Task ModelThatNeverStopsEndsWithRunFailedAndLastRequestHasNoTools()
    {
        var client = new ScriptedClient([Call("c", "get_ticket", "id", "APP-42")]);
        var events = await Run(client, maxModelCalls: 3);
        Assert.Equal("run.failed", events[^1].Type);
        Assert.Equal([true, true, false], client.RequestHadTools);
    }

    [Fact]
    public async Task UnknownToolIsReportedNotThrown()
    {
        var events = await Run(new ScriptedClient([Call("x", "delete_ticket", "id", "APP-42")], [Text("好的。")]));
        var completed = events.Single(e => e.Type == "tool.completed");
        Assert.Equal("没有名为 delete_ticket 的工具", completed.Data.GetProperty("summary").GetString());
    }
}
