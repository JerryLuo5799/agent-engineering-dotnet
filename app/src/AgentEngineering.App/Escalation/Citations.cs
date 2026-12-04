using System.ComponentModel;
using System.Text.RegularExpressions;
using AgentEngineering.App.Tools;

namespace AgentEngineering.App.Escalation;

public sealed record Claim(
    [property: Description("一条依据，用自己的话说")] string Statement,
    [property: Description("出处：规范片段 id，例如 policy#R1")] string Source,
    [property: Description("从这个片段逐字摘录的原文，不要改写")] string Quote);

public sealed record ClaimCheck(Claim Claim, bool Verified, string? MatchedId, string Problem);

/// <summary>
/// 第 13 期（checked）：引用核验，不调用模型：出处能不能找到，摘录的原文在不在那个出处里。
/// 比较前去掉空白和引号，句末标点不算；除此之外必须逐字一致。
/// 出处是应用分配的片段 id（第 12 期切分时定的），模型只能写 id，不能自己编出处名字——
/// 第 13 期实测：模型自己写出处，同名同日期的两份文档里都有这段原文时，应用就分不清引用的是哪一份。
/// </summary>
public static class Citations
{
    public static string Normalize(string s) => Regex.Replace(s, @"[\s「」『』“”""'‘’]", "").TrimEnd('。', '，', '；', '.', ',');

    /// <param name="find">按片段 id 找片段（应用的知识库）。</param>
    /// <param name="wasRetrieved">可选：这个片段这次 Run 里检索到过吗。没检索到过却引用了，说明不是读来的。</param>
    public static ClaimCheck Check(Claim claim, Func<string, Chunk?> find, Func<string, bool>? wasRetrieved = null)
    {
        var chunk = find(claim.Source ?? "");
        if (chunk is null)
        {
            return new ClaimCheck(claim, false, null, $"没有编号为 {claim.Source} 的片段");
        }

        if (wasRetrieved is not null && !wasRetrieved(chunk.Id))
        {
            return new ClaimCheck(claim, false, chunk.Id, $"这次没有检索到 {chunk.Id}，不能引用");
        }

        var quote = Normalize(claim.Quote ?? "");
        // 片段的标题（「R2 P2 工单逾期」）和正文都算这个片段的原文
        return quote.Length > 0 && Normalize($"{chunk.Title}{chunk.Text}").Contains(quote)
            ? new ClaimCheck(claim, true, chunk.Id, "")
            : new ClaimCheck(claim, false, chunk.Id, quote.Length == 0 ? $"没有摘录 {chunk.Id} 的原文" : $"{chunk.Id} 里找不到这段原文");
    }
}
