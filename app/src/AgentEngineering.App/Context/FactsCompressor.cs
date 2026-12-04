using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AgentEngineering.App.Sessions;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Context;

public sealed record Todo(string Owner, string Task, string Due, string Status);

public sealed record Facts(string LaunchDate, List<string> Decisions, List<Todo> Todos);

/// <summary>一次压缩：压缩了哪几轮、压缩前后的上下文估算 Token。</summary>
public sealed record CompressionEvent(IReadOnlyList<int> Turns, int Before, int After);

/// <summary>装配、压缩之后的上下文：事实消息（没压缩过为 null）、近期整轮、这次是否触发了压缩。</summary>
public sealed record Compressed(ChatMessage? FactsMessage, List<HistoryEntry> Recent, CompressionEvent? Event, Facts? Facts);

/// <summary>
/// 第 10 期：结构化事实压缩（三种里留下来的那种：滑动窗口会丢上线日期，滚动摘要会漏待办）。
/// 装配后的历史超过阈值时，把较早的整轮压缩成一份事实 JSON（上线日期、决定、待办），
/// 渲染成一条「[会话事实]」system 消息；最近 6 轮始终原样保留。
/// 压缩结果存进会话库（CompressionState），下次接着用：已经压缩过的轮不再重复带，也不再重复压缩。
/// </summary>
public static class FactsCompressor
{
    public const int Trigger = 3_000;
    public const int KeepTurns = 6;

    public const string Prompt = """
        你负责从对话里提取要长期记住的事实。根据【已有事实】和【要压缩的对话】，输出更新后的完整事实，只输出 JSON：
        {"launchDate": "上线日期", "decisions": ["决定"], "todos": [{"owner": "负责人", "task": "事项", "due": "截止日期，没有就空", "status": "待办 或 已完成"}]}
        后面的对话改变了前面的事实时（改期、完成、取消），以后面的为准。
        decisions 最多 3 条，只留会影响上线的决定；闲聊、标题、会议室这类细节不要记。
        """;

    private const string Header = "[会话事实] 下面是从本次对话更早部分提取的事实，原话已经压缩掉；回答时把它当作用户和你之前说过的话：";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// 在装配好的历史上做压缩。client 为 null 时只套用已有的压缩结果、不触发新的压缩（测试和只读场景用）。
    /// </summary>
    public static async Task<Compressed> ApplyAsync(IReadOnlyList<HistoryEntry> assembled, CompressionState state, TokenCounter counter,
        IChatClient? client, Action<CompressionState> save, int trigger = Trigger, int keepTurns = KeepTurns, CancellationToken ct = default)
    {
        var done = state.Turns.ToHashSet();
        var facts = state.FactsJson == "" ? null : JsonSerializer.Deserialize<Facts>(state.FactsJson, Json);
        var recent = assembled.Where(e => !done.Contains(e.Turn)).ToList();

        var before = counter.Count(Context(facts, recent));
        CompressionEvent? evt = null;
        if (client is not null && before > trigger)
        {
            var turns = recent.Select(e => e.Turn).Distinct().Order().ToList();
            var evict = turns.Take(Math.Max(0, turns.Count - keepTurns)).ToHashSet();
            if (evict.Count > 0)
            {
                var evicted = recent.Where(e => evict.Contains(e.Turn)).ToList();
                facts = await AbsorbAsync(client, facts, evicted, ct);
                recent = recent.Where(e => !evict.Contains(e.Turn)).ToList();
                var all = done.Union(evict).Order().ToList();
                save(new CompressionState(all, JsonSerializer.Serialize(facts, Json)));
                evt = new CompressionEvent(evict.Order().ToList(), before, counter.Count(Context(facts, recent)));
            }
        }

        return new Compressed(facts is null ? null : FactsMessage(facts), recent, evt, facts);
    }

    public static ChatMessage FactsMessage(Facts facts) => new(ChatRole.System, Header + "\n" + Render(facts));

    private static List<ChatMessage> Context(Facts? facts, IEnumerable<HistoryEntry> recent) =>
        [.. facts is null ? Array.Empty<ChatMessage>() : new[] { FactsMessage(facts) }, .. recent.Select(e => e.Message)];

    private static async Task<Facts> AbsorbAsync(IChatClient client, Facts? current, List<HistoryEntry> evicted, CancellationToken ct)
    {
        var existing = current ?? new Facts("", [], []);
        var input = $"【已有事实】\n{JsonSerializer.Serialize(existing, Json)}\n\n【要压缩的对话】\n{Transcript(evicted)}";
        var response = await client.GetResponseAsync([new(ChatRole.System, Prompt), new(ChatRole.User, input)],
            new ChatOptions { ResponseFormat = ChatResponseFormat.Json }, ct);
        return Parse(response.Text) ?? existing;
    }

    /// <summary>模型的回复里取出第一个 { 到最后一个 } 之间的 JSON。解析不了就返回 null（调用方保留旧事实）。</summary>
    public static Facts? Parse(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end < start)
        {
            return null;
        }

        try
        {
            var facts = JsonSerializer.Deserialize<Facts>(text[start..(end + 1)], Json);
            return facts is null ? null : facts with { Decisions = facts.Decisions ?? [], Todos = facts.Todos ?? [], LaunchDate = facts.LaunchDate ?? "" };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>只取用户和助手说的话；工具调用的原始回包不进压缩的输入（结论已经在助手的回答里）。</summary>
    public static string Transcript(IEnumerable<HistoryEntry> turns) =>
        string.Join("\n", turns
            .Where(t => t.Message.Role == ChatRole.User || (t.Message.Role == ChatRole.Assistant && t.Message.Text != ""))
            .Select(t => $"第 {t.Turn} 轮 {(t.Message.Role == ChatRole.User ? "用户" : "助手")}：{t.Message.Text}"));

    public static string Render(Facts facts)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"上线日期：{(string.IsNullOrEmpty(facts.LaunchDate) ? "（无）" : facts.LaunchDate)}");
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
