using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.ML.Tokenizers;

namespace AgentEngineering.Ep10.ContextCompression;

/// <summary>估算 Token（通用分词器 o200k_base，第 09 期讲过：只是估算）。</summary>
public sealed class TokenCounter
{
    private readonly Tokenizer _tokenizer = TiktokenTokenizer.CreateForEncoding("o200k_base");

    public int Count(string text) => string.IsNullOrEmpty(text) ? 0 : _tokenizer.CountTokens(text);

    public int Count(IEnumerable<ChatMessage> messages) => messages.Sum(m => 4 + Count(m.Text));
}

/// <summary>一次压缩：在第几轮触发、压缩前后的上下文 Token、压缩了哪几轮、压缩后的记忆（摘要或事实）。</summary>
public sealed record CompressionEvent(int AtTurn, int Before, int After, int FromTurn, int ToTurn, string Memory);

/// <summary>
/// 三种做法共用的规则：上下文（记忆 + 近期消息）超过 500 Token 就压缩；最近 6 轮始终原样保留，更早的交给 Absorb 处理。
/// </summary>
public abstract class Compressor(TokenCounter counter)
{
    public const int Trigger = 500;
    public const int KeepTurns = 6;

    public static readonly string[] Names = ["window", "summary", "facts"];

    private readonly List<(int Turn, ChatMessage Message)> _recent = [];

    protected TokenCounter Counter { get; } = counter;

    public abstract string Name { get; }

    /// <summary>压缩出来的记忆（滑动窗口没有）。</summary>
    public string Memory { get; protected set; } = "";

    public List<CompressionEvent> Events { get; } = [];

    public IReadOnlyList<(int Turn, ChatMessage Message)> Recent => _recent;

    /// <summary>记忆放在一条 system 消息里，后面是近期消息原文。</summary>
    public List<ChatMessage> Context()
    {
        var context = new List<ChatMessage>();
        if (Memory != "")
        {
            context.Add(new ChatMessage(ChatRole.System, MemoryHeader + "\n" + Memory));
        }

        context.AddRange(_recent.Select(r => r.Message));
        return context;
    }

    protected abstract string MemoryHeader { get; }

    public int Tokens => Counter.Count(Context());

    public async Task AddTurnAsync(int turn, string user, string assistant)
    {
        _recent.Add((turn, new ChatMessage(ChatRole.User, user)));
        _recent.Add((turn, new ChatMessage(ChatRole.Assistant, assistant)));
        var before = Tokens;
        if (before <= Trigger)
        {
            return;
        }

        var keepFrom = turn - KeepTurns + 1;
        var evicted = _recent.Where(r => r.Turn < keepFrom).ToList();
        if (evicted.Count == 0)
        {
            return;
        }

        await AbsorbAsync(evicted);
        _recent.RemoveAll(r => r.Turn < keepFrom);
        Events.Add(new CompressionEvent(turn, before, Tokens, evicted[0].Turn, evicted[^1].Turn, Memory));
    }

    /// <summary>把要移出近期消息的那几轮，并进记忆。</summary>
    protected abstract Task AbsorbAsync(List<(int Turn, ChatMessage Message)> evicted);

    protected static string Transcript(IEnumerable<(int Turn, ChatMessage Message)> turns) =>
        string.Join("\n", turns.Select(t => $"第 {t.Turn} 轮 {(t.Message.Role == ChatRole.User ? "用户" : "助手")}：{t.Message.Text}"));

    public static Compressor Create(string name, TokenCounter counter, IChatClient client) => name switch
    {
        "window" => new WindowCompressor(counter),
        "summary" => new SummaryCompressor(counter, client),
        "facts" => new FactsCompressor(counter, client),
        _ => throw new ArgumentException($"没有这种做法：{name}"),
    };
}

/// <summary>做法一：滑动窗口。更早的直接丢掉。</summary>
public sealed class WindowCompressor(TokenCounter counter) : Compressor(counter)
{
    public override string Name => "window";

    protected override string MemoryHeader => "";

    protected override Task AbsorbAsync(List<(int Turn, ChatMessage Message)> evicted) => Task.CompletedTask;
}

/// <summary>做法二：滚动摘要。让模型把「之前的摘要 + 要移出的几轮」合并成一段新摘要。</summary>
public sealed class SummaryCompressor(TokenCounter counter, IChatClient client) : Compressor(counter)
{
    public const string Prompt = """
        你负责压缩对话历史。把【之前的摘要】和【要压缩的对话】合并成一段新的摘要，不超过 150 字。
        只输出摘要本身。
        """;

    public override string Name => "summary";

    protected override string MemoryHeader => "[对话摘要] 下面是本次对话更早部分的内容，已经压缩成摘要；回答时把它当作用户和你之前说过的话：";

    protected override async Task AbsorbAsync(List<(int Turn, ChatMessage Message)> evicted)
    {
        var input = $"【之前的摘要】\n{(Memory == "" ? "（无）" : Memory)}\n\n【要压缩的对话】\n{Transcript(evicted)}";
        var response = await client.GetResponseAsync([new(ChatRole.System, Prompt), new(ChatRole.User, input)]);
        Memory = response.Text.Trim();
    }
}

public sealed record Todo(string Owner, string Task, string Due, string Status);

public sealed record Facts(string LaunchDate, List<string> Decisions, List<Todo> Todos);

/// <summary>做法三：结构化事实提取。让模型按固定的格式更新「上线日期、决定、待办（负责人、事项、截止、状态）」。</summary>
public sealed class FactsCompressor(TokenCounter counter, IChatClient client) : Compressor(counter)
{
    public const string Prompt = """
        你负责从对话里提取要长期记住的事实。根据【已有事实】和【要压缩的对话】，输出更新后的完整事实，只输出 JSON：
        {"launchDate": "上线日期", "decisions": ["决定"], "todos": [{"owner": "负责人", "task": "事项", "due": "截止日期，没有就空", "status": "待办 或 已完成"}]}
        后面的对话改变了前面的事实时（改期、完成、取消），以后面的为准。
        decisions 最多 3 条，只留会影响上线的决定；闲聊、标题、会议室这类细节不要记。
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public override string Name => "facts";

    protected override string MemoryHeader => "[会话事实] 下面是从本次对话更早部分提取的事实，原话已经压缩掉；回答时把它当作用户和你之前说过的话：";

    public Facts Current { get; private set; } = new("", [], []);

    protected override async Task AbsorbAsync(List<(int Turn, ChatMessage Message)> evicted)
    {
        var input = $"【已有事实】\n{JsonSerializer.Serialize(Current, Json)}\n\n【要压缩的对话】\n{Transcript(evicted)}";
        var response = await client.GetResponseAsync([new(ChatRole.System, Prompt), new(ChatRole.User, input)],
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json });
        var text = response.Text.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        Current = JsonSerializer.Deserialize<Facts>(text[start..(end + 1)], Json) ?? Current;
        Memory = Render(Current);
    }

    public static string Render(Facts facts)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"上线日期：{facts.LaunchDate}");
        foreach (var d in facts.Decisions ?? [])
        {
            sb.AppendLine($"决定：{d}");
        }

        foreach (var t in facts.Todos ?? [])
        {
            sb.AppendLine($"待办：{t.Owner}｜{t.Task}｜{(string.IsNullOrEmpty(t.Due) ? "-" : t.Due)}｜{t.Status}");
        }

        return sb.ToString().TrimEnd();
    }
}
