using AgentEngineering.Ep10.ContextCompression;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.Ep10;

/// <summary>第 10 期的业务断言：不调用真实模型（摘要和事实提取用一个固定回复的假客户端），只检查压缩的规则。</summary>
public class CompressorTests
{
    private static readonly TokenCounter Counter = new();

    private sealed class FixedClient(string reply) : IChatClient
    {
        public List<IEnumerable<ChatMessage>> Calls { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Calls.Add(messages.ToList());
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, reply)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private static async Task Feed(Compressor compressor)
    {
        for (var i = 0; i < Conversation.Turns.Length; i++)
        {
            await compressor.AddTurnAsync(i + 1, Conversation.Turns[i].User, Conversation.Turns[i].Assistant);
        }
    }

    [Fact]
    public void TheWholeConversationIsOverTheTrigger()
    {
        Assert.Equal(30, Conversation.Turns.Length);
        var all = Conversation.Turns.SelectMany(t => new[] { new ChatMessage(ChatRole.User, t.User), new ChatMessage(ChatRole.Assistant, t.Assistant) });
        Assert.True(Counter.Count(all) > Compressor.Trigger);
    }

    [Theory]
    [InlineData("window")]
    [InlineData("summary")]
    public async Task CompressionKeepsTheLastSixTurnsVerbatim(string name)
    {
        var compressor = Compressor.Create(name, Counter, new FixedClient("摘要"));
        await Feed(compressor);
        Assert.NotEmpty(compressor.Events);
        var turns = compressor.Recent.Select(r => r.Turn).Distinct().ToList();
        Assert.Equal(Enumerable.Range(25, 6), turns.Where(t => t >= 25));
        Assert.All(compressor.Events, e => Assert.True(e.After < e.Before));
    }

    [Fact]
    public async Task WindowForgetsEarlyTodos()
    {
        var compressor = Compressor.Create("window", Counter, new FixedClient(""));
        await Feed(compressor);
        Assert.DoesNotContain(compressor.Context(), m => m.Text.Contains("陈晨"));   // 第 6 轮的待办被丢掉了
        Assert.Equal("", compressor.Memory);
    }

    [Fact]
    public async Task SummaryGoesIntoOneSystemMessageAndSeesThePreviousSummary()
    {
        var client = new FixedClient("上线 12 月 15 日；待办……");
        var compressor = Compressor.Create("summary", Counter, client);
        await Feed(compressor);
        var first = compressor.Context()[0];
        Assert.Equal(ChatRole.System, first.Role);
        Assert.StartsWith("[对话摘要]", first.Text);
        Assert.True(client.Calls.Count >= 2);
        Assert.Contains("上线 12 月 15 日", client.Calls[1].Last().Text);   // 第二次压缩带上了上一次的摘要
    }

    [Fact]
    public async Task FactsAreParsedAndRendered()
    {
        const string json = """{"launchDate":"12 月 15 日","decisions":["先灰度 10%"],"todos":[{"owner":"李娜","task":"升级数据库驱动","due":"","status":"已完成"},{"owner":"王磊","task":"回滚预案","due":"","status":"待办"}]}""";
        var compressor = (FactsCompressor)Compressor.Create("facts", Counter, new FixedClient(json));
        await Feed(compressor);
        Assert.Equal("12 月 15 日", compressor.Current.LaunchDate);
        Assert.Contains("待办：李娜｜升级数据库驱动｜-｜已完成", compressor.Memory);
        Assert.StartsWith("[会话事实]", compressor.Context()[0].Text);
    }
}
