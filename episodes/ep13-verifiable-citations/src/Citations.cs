using System.ComponentModel;
using System.Text.RegularExpressions;

namespace AgentEngineering.Ep13.VerifiableCitations;

public sealed record Claim(
    [property: Description("一条结论或依据，用自己的话说")] string Statement,
    [property: Description("出处")] string Source,
    [property: Description("从出处逐字摘录的原文，不要改写")] string Quote);

public sealed record Answer(
    [property: Description("一句话结论")] string Conclusion,
    [property: Description("已确定 或 待确认")] string Status,
    [property: Description("支撑结论的依据，每条都要有出处和原文")] List<Claim> Claims,
    [property: Description("资料之间有冲突、或还没最终确定、需要找人确认的事项")] List<string> Pending);

public sealed record ClaimCheck(Claim Claim, bool Verified, string? MatchedId, string Problem, int SourceDocs = 1);

/// <summary>
/// 引用核验（不调用模型）：出处能不能找到，摘录的原文在不在那个出处里。
/// 比较前去掉空白和引号，句末标点不算；除此之外必须逐字一致。
/// </summary>
public static class Citations
{
    public static string Normalize(string s) => Regex.Replace(s, @"[\s「」『』“”""'‘’]", "").TrimEnd('。', '，', '；', '.', ',');


    /// <summary>出处是应用分配的片段 id：只认这个片段。</summary>
    public static ClaimCheck CheckById(Claim c)
    {
        var p = Sources.Find(c.Source);
        if (p is null)
        {
            return new ClaimCheck(c, false, null, $"没有编号为 {c.Source} 的片段");
        }

        return Normalize(c.Quote).Length > 0 && Normalize(p.Text).Contains(Normalize(c.Quote))
            ? new ClaimCheck(c, true, p.Id, "")
            : new ClaimCheck(c, false, p.Id, $"{p.Id} 里找不到这段原文");
    }

    /// <summary>
    /// 出处是模型自己写的文字：先按出处里的标题、日期（和「初稿」「修订版」字样）找候选文档，
    /// 再到候选文档里找这段原文。正好找到一个片段才算可核验；
    /// 同名同日期的两份文档里都有这段原文，就分不清引用的是哪一份。
    /// </summary>
    public static ClaimCheck CheckByText(Claim c)
    {
        var docs = Sources.All.Where(d => c.Source.Contains(d.Title) || DateForms(d.Date).Any(c.Source.Contains)).ToList();
        if (c.Source.Contains("修订"))
        {
            docs = docs.Where(d => d.FullText.Contains("版本说明：修订版")).ToList();
        }
        else if (c.Source.Contains("初稿"))
        {
            docs = docs.Where(d => d.FullText.Contains("版本说明：初稿")).ToList();
        }

        if (docs.Count == 0)
        {
            return new ClaimCheck(c, false, null, "出处对不上任何一份文档");
        }

        var q = Normalize(c.Quote);
        var hits = docs.SelectMany(d => d.Passages).Where(p => q.Length > 0 && Normalize(p.Text).Contains(q)).ToList();
        return hits.Count switch
        {
            1 => new ClaimCheck(c, true, hits[0].Id, "", docs.Count),
            0 => new ClaimCheck(c, false, null, $"《{docs[0].Title}》里找不到这段原文", docs.Count),
            _ => new ClaimCheck(c, false, null, $"分不清是哪一份：{string.Join("、", hits.Select(h => h.Id))} 里都有这段原文", docs.Count),
        };
    }

    /// <summary>2026-11-27 → 2026-11-27、11-27、11月27日、11 月 27 日。</summary>
    private static IEnumerable<string> DateForms(string date)
    {
        var parts = date.Split('-');
        var (m, d) = (int.Parse(parts[1]), int.Parse(parts[2]));
        return [date, $"{parts[1]}-{parts[2]}", $"{m}月{d}日", $"{m} 月 {d} 日"];
    }
}
