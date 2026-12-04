using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentEngineering.App;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Tools;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Tests.App;

/// <summary>脚本里的一步：模型这一次回什么（文字、工具调用，或两者）。</summary>
public sealed record Step(IList<AIContent> Contents, int InputTokens = 100, int OutputTokens = 10)
{
    public static Step Say(string text) => new([new TextContent(text)]);

    public static Step Call(string name, object? arguments = null, string callId = "c1") =>
        new([new FunctionCallContent(callId, name, ToArguments(arguments))]);

    private static Dictionary<string, object?> ToArguments(object? arguments) =>
        arguments is null
            ? []
            : JsonSerializer.SerializeToElement(arguments).EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
}

/// <summary>
/// 脚本化的假模型：按顺序给出事先写好的回复，不访问网络。流式和非流式都支持（流式时文字按 3 个字一块推出去）。
/// 每次请求收到的消息和选项都记下来，测试可以检查「模型到底收到了什么」。
/// </summary>
public sealed class ScriptedClient : IChatClient
{
    private readonly Func<int, List<ChatMessage>, Step> _next;
    private int _calls;

    public ScriptedClient(params Step[] steps)
    {
        var queue = new Queue<Step>(steps);
        _next = (_, _) => queue.Count > 0 ? queue.Dequeue() : throw new InvalidOperationException($"脚本只有 {steps.Length} 步，模型被请求了第 {steps.Length + 1} 次");
    }

    public ScriptedClient(Func<int, List<ChatMessage>, Step> next) => _next = next;

    public List<List<ChatMessage>> Requests { get; } = [];

    public List<ChatOptions?> Options { get; } = [];

    public int Calls => _calls;

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var step = Take(messages, options);
        var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, step.Contents))
        {
            Usage = new UsageDetails { InputTokenCount = step.InputTokens, OutputTokenCount = step.OutputTokens },
        };
        return Task.FromResult(response);
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var step = Take(messages, options);
        foreach (var content in step.Contents)
        {
            if (content is TextContent text)
            {
                for (var i = 0; i < text.Text.Length; i += 3)
                {
                    yield return new ChatResponseUpdate(ChatRole.Assistant, text.Text.Substring(i, Math.Min(3, text.Text.Length - i)));
                    await Task.Yield();
                }
            }
            else
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [content]);
            }
        }

        yield return new ChatResponseUpdate(ChatRole.Assistant, [new UsageContent(new UsageDetails { InputTokenCount = step.InputTokens, OutputTokenCount = step.OutputTokens })]);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }

    private Step Take(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        var list = messages.ToList();
        Requests.Add(list);
        Options.Add(options);
        return _next(++_calls, list);
    }
}

/// <summary>每个测试一个临时数据目录和一个假模型。</summary>
public sealed class TestApp : IAsyncDisposable
{
    private TestApp(AppServices app, ScriptedClient client, string dir)
    {
        App = app;
        Client = client;
        Dir = dir;
    }

    public AppServices App { get; }

    public ScriptedClient Client { get; }

    public string Dir { get; }

    public static async Task<TestApp> CreateAsync(ScriptedClient client, DateOnly? today = null, string? dir = null,
        Microsoft.Extensions.AI.IEmbeddingGenerator<string, Embedding<float>>? embeddings = null)
    {
        dir ??= Path.Combine(Path.GetTempPath(), "app-tests", Guid.NewGuid().ToString("N"));
        var options = AppOptions.Default with { DataDir = dir, Today = today ?? AppOptions.DefaultToday };
        var knowledge = embeddings is null ? null : await KnowledgeBase.BuildAsync(embeddings, ("policy", PolicyDocument.Read()));
        var app = await AppServices.CreateAsync(options, _ => client, knowledge, loadKnowledge: false);
        return new TestApp(app, client, dir);
    }

    public async Task<List<AgentEvent>> TurnAsync(string session, string text, ChatService? chat = null)
    {
        var events = new List<AgentEvent>();
        await foreach (var e in (chat ?? new ChatService(App)).TurnAsync(session, text))
        {
            events.Add(e);
        }

        return events;
    }

    public ValueTask DisposeAsync() => App.DisposeAsync();
}

/// <summary>每段文字都映射成同一个向量：检索时所有片段得分相同，按文档顺序取前 3 个（G1、G2、R1），不需要真的 embedding 模型。</summary>
public sealed class FlatEmbeddings : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        var result = new GeneratedEmbeddings<Embedding<float>>();
        foreach (var _ in values)
        {
            result.Add(new Embedding<float>(new float[] { 1, 0, 0 }));
        }

        return Task.FromResult(result);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose()
    {
    }
}
