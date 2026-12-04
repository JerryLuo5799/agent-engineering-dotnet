using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Context;

/// <summary>一条历史消息和它属于第几轮（裁剪时按轮整段带或整段不带）。</summary>
public sealed record HistoryMessage(int Turn, ChatMessage Message);

/// <summary>预算表的一行：分区、上限（没有上限为 null）、估算 Token、说明。</summary>
public sealed record BudgetRow(string Part, int? Limit, int Estimated, string Note = "");

/// <summary>请求前准备好的东西：要发的消息、输出上限、预算表、裁剪记录、估算的输入 Token。</summary>
public sealed record Prepared(List<ChatMessage> Messages, int MaxOutput, List<BudgetRow> Table, List<string> Trims, int EstimatedInput);

/// <param name="Total">每次请求的预算：输入 + 输出上限。</param>
/// <param name="OutputReserve">输出预留，先从预算里扣掉。</param>
/// <param name="ToolResultCap">一个工具结果进入上下文之前的上限（估算 Token）。</param>
public sealed record BudgetOptions(int Total = 16_000, int OutputReserve = 2_000, int ToolResultCap = 2_000)
{
    /// <summary>还没有实际用量时的估算系数：这个模型实测比 o200k 估算多 19%–30%（第 09 期 README），先按 1.3 算。</summary>
    public const double DefaultRatio = 1.3;

    /// <summary>拿到实际用量后：实测比值再多留 5%。</summary>
    public const double Headroom = 1.05;
}

/// <summary>
/// 第 09 期（分区预留，chunked 那一版）：
///   先扣掉输出预留，再按估算系数折算（通用分词器对这个模型估得偏少，系数用响应里的实际用量校正）；
///   固定的（系统指令、工具定义、会话状态和会话事实）先算进去；
///   工具结果进上下文之前就按上限裁剪（保留最新的记录，注明省略了多少）；
///   剩下的给历史，按轮整段带，从新到旧；放不下时一次多裁一些（裁到历史上限的一半），
///   之后几次请求的前缀不变，供应商侧的提示缓存还能命中。
/// 每次请求一个实例：裁到哪一轮在这次 Run 里保持不变。每次请求的预算表记进 model.started 事件。
/// </summary>
public sealed class TokenBudget(TokenCounter counter, BudgetOptions? options = null)
{
    private readonly BudgetOptions _options = options ?? new BudgetOptions();
    private double _ratio = BudgetOptions.DefaultRatio;
    private double _observed;
    private int _start;

    public BudgetOptions Options => _options;

    public double Ratio => _ratio;

    /// <summary>响应回来后：拿这次请求的估算和响应里的实际输入 Token 核对，取见过的最大比值再多留 5%。</summary>
    public void Observe(int estimated, int actual)
    {
        if (estimated > 0 && actual > 0)
        {
            _observed = Math.Max(_observed, (double)actual / estimated);
            _ratio = _observed * BudgetOptions.Headroom;
        }
    }

    /// <summary>
    /// 工具结果进入上下文之前的裁剪。超过上限时，找到结果里最大的那个数组（记录从旧到新），
    /// 从最旧的开始丢，直到放得下，并在结果里写明「省略了最早的 N 条」，让模型知道自己看到的不是全部。
    /// </summary>
    public (string Text, string? Trim) ShapeToolResult(string toolName, string text)
    {
        var size = counter.Count(text);
        if (size <= _options.ToolResultCap)
        {
            return (text, null);
        }

        JsonNode? root = null;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
        }

        var (container, key, array) = root is null ? (null, null, null) : LargestArray(root);
        if (array is null || array.Count < 2)
        {
            var head = text[..Math.Min(text.Length, _options.ToolResultCap)];
            return (head + "…（应用已截断，只保留了开头）", $"工具结果 {toolName}：{size:N0} Token → 截到前 {head.Length:N0} 字符");
        }

        var all = array.Select(n => n?.DeepClone()).ToList();
        var keep = all.Count;
        string shaped;
        do
        {
            keep--;
            var omitted = all.Count - keep;
            var copy = new JsonArray(all.Skip(omitted).Select(n => n?.DeepClone()).ToArray());
            if (container is null)
            {
                shaped = Serialize(new JsonObject { ["omitted"] = omitted, ["note"] = Note(omitted, keep), ["items"] = copy });
            }
            else
            {
                var clone = root!.DeepClone();
                var target = FindContainer(clone, root!, container);
                target[key!] = copy;
                target["omitted"] = omitted;
                target["note"] = Note(omitted, keep);
                shaped = Serialize(clone);
            }
        }
        while (keep > 0 && counter.Count(shaped) > _options.ToolResultCap);

        return (shaped, $"工具结果 {toolName}：{all.Count} 条记录 {size:N0} Token → 保留最新 {keep} 条，省略最早的 {all.Count - keep} 条，{counter.Count(shaped):N0} Token");
    }

    /// <param name="instructions">系统指令。</param>
    /// <param name="fixedMessages">每次都要带的 system 消息：会话状态（第 08 期）、会话事实（第 10 期）。</param>
    /// <param name="tools">本次请求带的工具定义。</param>
    /// <param name="history">之前各轮（已经按任务装配、压缩过）。</param>
    /// <param name="current">这一轮已有的消息：新问题、本轮的工具调用和结果。</param>
    public Prepared Prepare(string instructions, IReadOnlyList<ChatMessage> fixedMessages, IList<AITool> tools,
        IReadOnlyList<HistoryMessage> history, IReadOnlyList<ChatMessage> current)
    {
        var system = new ChatMessage(ChatRole.System, instructions);
        var systemTokens = counter.Count(system);
        var fixedTokens = counter.Count(fixedMessages);
        var toolTokens = counter.Count(tools);
        var currentTokens = counter.Count(current);
        // 输入能用的 = 预算 - 输出预留，再按估算系数折回估算的单位
        var inputLimit = (int)((_options.Total - _options.OutputReserve) / _ratio);
        var historyLimit = inputLimit - systemTokens - fixedTokens - toolTokens - currentTokens;

        var trims = new List<string>();
        var turns = history.GroupBy(h => h.Turn)
            .Select(g => (Turn: g.Key, Messages: g.Select(h => h.Message).ToList(), Tokens: counter.Count(g.Select(h => h.Message)))).ToList();
        _start = Math.Min(_start, turns.Count);
        if (turns.Skip(_start).Sum(t => t.Tokens) > historyLimit)
        {
            var before = _start;
            var target = Math.Max(historyLimit, 0) / 2;
            while (_start < turns.Count && turns.Skip(_start).Sum(t => t.Tokens) > target)
            {
                _start++;
            }

            trims.Add($"历史超出上限 {Math.Max(historyLimit, 0):N0}：一次裁到一半以内，丢掉第 {turns[before].Turn}–{turns[_start - 1].Turn} 轮（整轮）");
        }

        var keptTurns = turns.Skip(_start).ToList();
        var historyMessages = keptTurns.SelectMany(t => t.Messages).ToList();
        var historyTokens = keptTurns.Sum(t => t.Tokens);
        var range = keptTurns.Count == 0 ? "不带" : $"第 {keptTurns[0].Turn}–{keptTurns[^1].Turn} 轮，整轮带";
        List<BudgetRow> table =
        [
            new("固定：系统指令", null, systemTokens),
            new("固定：工具定义", null, toolTokens),
            new("固定：会话状态与事实", null, fixedTokens),
            new("输出预留", _options.OutputReserve, _options.OutputReserve),
            new("输入上限（估算单位）", inputLimit, systemTokens + fixedTokens + toolTokens + currentTokens + historyTokens,
                $"({_options.Total:N0} - {_options.OutputReserve:N0}) ÷ 估算系数"),
            new("本轮：问题和工具结果", null, currentTokens, $"工具结果每个最多 {_options.ToolResultCap:N0}"),
            new("历史", Math.Max(historyLimit, 0), historyTokens, range),
            new("估算系数", null, (int)Math.Round(_ratio * 100), _observed == 0 ? "默认 130%：还没有实际用量" : $"实测 {_observed * 100:0}% × 1.05"),
        ];
        List<ChatMessage> messages = [system, .. fixedMessages, .. historyMessages, .. current];
        return new Prepared(messages, _options.OutputReserve, table, trims, systemTokens + fixedTokens + toolTokens + currentTokens + historyTokens);
    }

    private static string Note(int omitted, int keep) => $"记录太长，应用省略了最早的 {omitted} 条，只保留最新的 {keep} 条";

    private static string Serialize(JsonNode node) => node.ToJsonString(TokenCounter.Compact);

    /// <summary>找出结果里元素最多的数组：返回它所在的对象（根是数组时为 null）、属性名和数组本身。</summary>
    private static (JsonObject? Container, string? Key, JsonArray? Array) LargestArray(JsonNode root)
    {
        if (root is JsonArray rootArray)
        {
            return (null, null, rootArray);
        }

        if (root is not JsonObject obj)
        {
            return (null, null, null);
        }

        (JsonObject?, string?, JsonArray?) best = (null, null, null);
        foreach (var (name, value) in obj)
        {
            if (value is JsonArray a && (best.Item3 is null || a.Count > best.Item3.Count))
            {
                best = (obj, name, a);
            }
        }

        return best;
    }

    // 裁剪时先深拷贝整个结果再改，这里只会是根对象；保留这个函数是为了让「数组所在对象」的约定清楚。
    private static JsonObject FindContainer(JsonNode clone, JsonNode original, JsonObject container) =>
        ReferenceEquals(original, container) ? (JsonObject)clone : throw new InvalidOperationException("只支持顶层数组");
}
