using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep09.TokenBudget;

/// <summary>一条历史消息和它属于第几轮（裁剪时按轮整段带或整段不带）。</summary>
public sealed record HistoryEntry(int Turn, ChatMessage Message);

/// <summary>预算表的一行：分区、上限（没有上限为 null）、估算 Token、说明。</summary>
public sealed record BudgetRow(string Part, int? Limit, int Estimated, string Note = "");

/// <summary>请求前准备好的东西：要发的消息、输出上限、预算表、裁剪记录、估算的输入 Token。</summary>
public sealed record Prepared(List<ChatMessage> Messages, int MaxOutput, List<BudgetRow> Table, List<string> Trims, int EstimatedInput);

/// <summary>
/// 三种做法共用的设定：每次请求的预算 = 输入 + 输出上限，不超过 8,000 Token。
/// </summary>
public abstract class BudgetPolicy(TokenCounter counter, string instructions, IList<AITool> tools)
{
    public const int Budget = 8_000;
    public const int MaxOutput = 1_000;

    public static readonly string[] Names = ["count", "tokens", "budget"];

    protected TokenCounter Counter { get; } = counter;
    protected string Instructions { get; } = instructions;
    protected IList<AITool> Tools { get; } = tools;

    public abstract string Name { get; }

    /// <summary>工具结果进入上下文之前的处理（默认原样）。返回发给模型的文字，以及裁剪说明（没裁为 null）。</summary>
    public virtual (string Text, string? Trim) ShapeToolResult(string toolName, object? result) =>
        (TokenCounterResult(result), null);

    /// <summary>每次响应回来后：拿这次请求的估算和响应里的实际输入 Token 核对（默认不用）。</summary>
    public virtual void Observe(int estimated, int actual)
    {
    }

    /// <summary>每次调用模型之前：history 是之前各轮，current 是这一轮已有的消息（新问题、本轮的工具调用和结果）。</summary>
    public abstract Prepared Prepare(IReadOnlyList<HistoryEntry> history, IReadOnlyList<ChatMessage> current);

    public static BudgetPolicy Create(string name, TokenCounter counter, string instructions, IList<AITool> tools) => name switch
    {
        "count" => new CountPolicy(counter, instructions, tools),
        "tokens" => new TokensPolicy(counter, instructions, tools),
        "budget" => new PartitionPolicy(counter, instructions, tools, chunked: true),
        "slide" => new PartitionPolicy(counter, instructions, tools, chunked: false),
        "full" => new FullPolicy(counter, instructions, tools),
        _ => throw new ArgumentException($"没有这种做法：{name}"),
    };

    protected static string TokenCounterResult(object? result) =>
        result as string ?? global::System.Text.Json.JsonSerializer.Serialize(result, TokenCounter.Compact);

    protected ChatMessage SystemMessage => new(ChatRole.System, Instructions);

    /// <summary>开头不能是孤立的工具结果（它的调用已经被裁掉），否则请求会被拒绝；两种简单做法都至少做了这一步。</summary>
    protected static void DropOrphanToolResults(List<ChatMessage> messages)
    {
        while (messages.Count > 0 && messages[0].Role == ChatRole.Tool)
        {
            messages.RemoveAt(0);
        }
    }
}

/// <summary>录历史用：什么都不裁（不参与比较）。</summary>
public sealed class FullPolicy(TokenCounter counter, string instructions, IList<AITool> tools) : BudgetPolicy(counter, instructions, tools)
{
    public override string Name => "full";

    public override Prepared Prepare(IReadOnlyList<HistoryEntry> history, IReadOnlyList<ChatMessage> current)
    {
        List<ChatMessage> messages = [SystemMessage, .. history.Select(h => h.Message), .. current];
        return new Prepared(messages, MaxOutput, [], [], Counter.Count(messages) + Counter.Count(Tools));
    }
}

/// <summary>做法一：按条数截断。只保留最近 20 条消息，不看每条有多长。</summary>
public sealed class CountPolicy(TokenCounter counter, string instructions, IList<AITool> tools) : BudgetPolicy(counter, instructions, tools)
{
    public const int KeepMessages = 20;

    public override string Name => "count";

    public override Prepared Prepare(IReadOnlyList<HistoryEntry> history, IReadOnlyList<ChatMessage> current)
    {
        var all = history.Select(h => h.Message).Concat(current).ToList();
        var kept = all.Skip(Math.Max(0, all.Count - KeepMessages)).ToList();
        DropOrphanToolResults(kept);
        var dropped = all.Count - kept.Count;
        var historyKept = Math.Max(0, kept.Count - current.Count);
        List<ChatMessage> messages = [SystemMessage, .. kept];
        var system = Counter.Count(SystemMessage);
        var tools = Counter.Count(Tools);
        var historyTokens = Counter.Count(kept.Take(historyKept));
        var currentTokens = Counter.Count(kept.Skip(historyKept));
        List<BudgetRow> table =
        [
            new("系统指令", null, system),
            new("工具定义", null, tools, "这种做法不算它"),
            new("历史", null, historyTokens, $"最近 {KeepMessages} 条里的 {historyKept} 条"),
            new("本轮", null, currentTokens, $"{current.Count} 条"),
            new("输出上限", null, MaxOutput),
        ];
        return new Prepared(messages, MaxOutput, table, dropped > 0 ? [$"丢掉最早的 {dropped} 条消息（只看条数）"] : [], system + tools + historyTokens + currentTokens);
    }
}

/// <summary>
/// 做法二：按 Token 计量。从最新往回装消息，装满 8,000 为止；一条消息本身就超了，就把它截短（保留开头）。
/// 只数了消息：工具定义和输出没算进去。
/// </summary>
public sealed class TokensPolicy(TokenCounter counter, string instructions, IList<AITool> tools) : BudgetPolicy(counter, instructions, tools)
{
    public override string Name => "tokens";

    public override Prepared Prepare(IReadOnlyList<HistoryEntry> history, IReadOnlyList<ChatMessage> current)
    {
        var trims = new List<string>();
        var all = history.Select(h => h.Message).Concat(current).ToList();
        var used = Counter.Count(SystemMessage);
        var kept = new List<ChatMessage>();
        for (var i = all.Count - 1; i >= 0; i--)
        {
            var message = all[i];
            var size = Counter.Count(message);
            if (used + size <= Budget)
            {
                kept.Insert(0, message);
                used += size;
                continue;
            }

            if (i >= history.Count && message.Contents.OfType<FunctionResultContent>().FirstOrDefault() is { } result)
            {
                // 这一轮的工具结果太大：截短，保留开头
                var text = TokenCounter.ResultText(result);
                // 给本轮更早的消息（新问题、工具调用）留出位置，剩下的都给这条结果
                var earlierCurrent = Counter.Count(all.Skip(history.Count).Take(i - history.Count));
                var room = Budget - used - earlierCurrent - TokenCounter.PerMessage - 10;
                var cut = CutToTokens(text, room);
                kept.Insert(0, new ChatMessage(ChatRole.Tool, [new FunctionResultContent(result.CallId, cut + "…（已截断）")]));
                used += Counter.Count(kept[0]);
                trims.Add($"工具结果截短：{Counter.Count(text):N0} → {Counter.Count(cut):N0} Token（保留开头 {cut.Length:N0} 字符）");
                continue;
            }

            trims.Add($"装满了：丢掉更早的 {i + 1} 条消息");
            break;
        }

        DropOrphanToolResults(kept);
        // 本轮的消息（新问题 + 本轮工具调用和结果）都在最后；kept 从后往前对应
        var currentKept = Math.Min(current.Count, kept.Count);
        var historyKept = kept.Count - currentKept;
        var system = Counter.Count(SystemMessage);
        var tools = Counter.Count(Tools);
        var historyTokens = Counter.Count(kept.Take(historyKept));
        var currentTokens = Counter.Count(kept.Skip(historyKept));
        List<BudgetRow> table =
        [
            new("系统指令", null, system),
            new("工具定义", null, tools, "没算进预算"),
            new("历史", null, historyTokens, $"{historyKept} 条"),
            new("本轮", null, currentTokens, $"{currentKept} 条"),
            new("消息合计", Budget, used, "只数了消息"),
            new("输出上限", null, MaxOutput, "没算进预算"),
        ];
        return new Prepared([SystemMessage, .. kept], MaxOutput, table, trims, system + tools + historyTokens + currentTokens);
    }

    private string CutToTokens(string text, int maxTokens)
    {
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (Counter.Count(text[..mid]) <= maxTokens)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return text[..lo];
    }
}

/// <summary>
/// 做法三：分区预留。先扣掉输出预留，再按估算系数折算（通用分词器对这个模型估得偏少）；
/// 固定的（系统指令、工具定义）先算进去；工具结果进上下文之前就按上限裁剪（保留最新的记录）；
/// 剩下的给历史，按轮整段带，从新到旧。
/// chunked = true：历史放不下时一次多裁一些（裁到历史上限的一半），之后几轮前缀不变，提示缓存还能命中。
/// chunked = false（slide，只用来对比缓存）：每次只丢掉刚好放得下的最早几轮。
/// </summary>
public sealed class PartitionPolicy(TokenCounter counter, string instructions, IList<AITool> tools, bool chunked) : BudgetPolicy(counter, instructions, tools)
{
    /// <summary>还没有实际用量时的估算系数：这个模型实测比 o200k 估算多 19%–30%（见 README），先按 1.3 算。</summary>
    public const double DefaultRatio = 1.3;

    /// <summary>拿到实际用量后：实测比值再多留 5%。</summary>
    public const double Headroom = 1.05;

    public const int OutputReserve = MaxOutput;
    public const int ToolResultCap = 2_000;

    /// <summary>校准系数：实际输入 ÷ 估算，取见过的最大值；还没有实际用量时为 1。</summary>
    private double _ratio = DefaultRatio;
    private double _observed;

    /// <summary>历史从第几条开始带（会话内保持，裁剪一次就定下来）。</summary>
    private int _start;

    public override string Name => chunked ? "budget" : "slide";

    public double Ratio => _ratio;

    public override void Observe(int estimated, int actual)
    {
        if (estimated > 0 && actual > 0)
        {
            _observed = Math.Max(_observed, (double)actual / estimated);
            _ratio = _observed * Headroom;
        }
    }

    public override (string Text, string? Trim) ShapeToolResult(string toolName, object? result)
    {
        var text = TokenCounterResult(result);
        var size = Counter.Count(text);
        if (size <= ToolResultCap)
        {
            return (text, null);
        }

        if (result is TicketLog log)
        {
            // 记录按时间从旧到新：从最新往回留，留到上限为止
            var keep = log.Entries.Count;
            string shaped;
            do
            {
                keep--;
                var omitted = log.Entries.Count - keep;
                shaped = TokenCounterResult(log with
                {
                    Omitted = omitted,
                    Note = $"记录太长，应用省略了最早的 {omitted} 条，只保留最新的 {keep} 条",
                    Entries = log.Entries.Skip(omitted).ToList(),
                });
            }
            while (keep > 0 && Counter.Count(shaped) > ToolResultCap);

            return (shaped, $"工具结果 {toolName}：{log.Entries.Count} 条记录 {size:N0} Token → 保留最新 {keep} 条，{Counter.Count(shaped):N0} Token");
        }

        var head = text[..Math.Min(text.Length, 2_000)];
        return (head + "…（应用已截断）", $"工具结果 {toolName}：{size:N0} Token → 截到前 2,000 字符");
    }

    public override Prepared Prepare(IReadOnlyList<HistoryEntry> history, IReadOnlyList<ChatMessage> current)
    {
        var system = Counter.Count(SystemMessage);
        var tools = Counter.Count(Tools);
        var currentTokens = Counter.Count(current);
        // 输入能用的 = 预算 - 输出预留，再按估算系数折回估算的单位
        var inputLimit = (int)((Budget - OutputReserve) / _ratio);
        var historyLimit = inputLimit - system - tools - currentTokens;

        var trims = new List<string>();
        var turns = history.GroupBy(h => h.Turn).Select(g => (Turn: g.Key, Messages: g.Select(h => h.Message).ToList(), Tokens: Counter.Count(g.Select(h => h.Message)))).ToList();
        _start = Math.Min(_start, turns.Count);
        if (turns.Skip(_start).Sum(t => t.Tokens) > historyLimit)
        {
            var before = _start;
            var target = chunked ? historyLimit / 2 : historyLimit;
            while (_start < turns.Count && turns.Skip(_start).Sum(t => t.Tokens) > target)
            {
                _start++;
            }

            trims.Add($"历史超出上限 {Math.Max(historyLimit, 0):N0}：{(chunked ? "一次裁到一半以内" : "裁到刚好放下")}，丢掉第 {turns.ElementAtOrDefault(before).Turn}–{turns.ElementAtOrDefault(_start - 1).Turn} 轮（整轮）");
        }

        var keptTurns = turns.Skip(_start).ToList();
        var historyMessages = keptTurns.SelectMany(t => t.Messages).ToList();
        var historyTokens = keptTurns.Sum(t => t.Tokens);
        var range = keptTurns.Count == 0 ? "不带" : $"第 {keptTurns[0].Turn}–{keptTurns[^1].Turn} 轮，整轮带";
        List<BudgetRow> table =
        [
            new("固定：系统指令", null, system),
            new("固定：工具定义", null, tools),
            new("输出预留", OutputReserve, OutputReserve),
            new("输入上限（估算单位）", inputLimit, system + tools + currentTokens + historyTokens, $"({Budget:N0} - {OutputReserve:N0}) ÷ 估算系数"),
            new("本轮：问题和工具结果", null, currentTokens, $"工具结果每个最多 {ToolResultCap:N0}"),
            new("历史", Math.Max(historyLimit, 0), historyTokens, range),
            new("估算系数", null, (int)Math.Round(_ratio * 100), _observed == 0 ? "默认 130%：还没有实际用量" : $"实测 {_observed * 100:0}% × 1.05"),
        ];
        return new Prepared([SystemMessage, .. historyMessages, .. current], OutputReserve, table, trims, system + tools + historyTokens + currentTokens);
    }
}
