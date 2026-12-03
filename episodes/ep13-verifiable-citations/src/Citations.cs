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

/// <summary>ids-only 模式的依据：只有说法和片段编号，没有原文摘录。</summary>
public sealed record IdClaim(
    [property: Description("一条结论或依据，用自己的话说")] string Statement,
    [property: Description("出处：片段编号，一个或几个，例如 C4")] string Source);

public sealed record IdAnswer(
    [property: Description("一句话结论")] string Conclusion,
    [property: Description("已确定 或 待确认")] string Status,
    [property: Description("支撑结论的依据，每条都要写片段编号")] List<IdClaim> Claims,
    [property: Description("资料之间有冲突、或还没最终确定、需要找人确认的事项")] List<string> Pending)
{
    public Answer ToAnswer() => new(Conclusion, Status, Claims.Select(c => new Claim(c.Statement, c.Source, "")).ToList(), Pending);
}

/// <summary>说法里的关键事实是否都出现在引用的片段里：Missing 是片段里找不到的事实；Facts 为空表示说法里没有能自动核对的事实。</summary>
public sealed record FactCheck(IReadOnlyList<string> Facts, IReadOnlyList<string> Missing)
{
    public bool Checkable => Facts.Count > 0;
    public bool Supported => Checkable && Missing.Count == 0;
}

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
        // 出处里「初稿」「修订」都可能出现（「初稿，已被修订版替代」「修订版，替代初稿」），以先出现的为准
        var revised = c.Source.IndexOf("修订", StringComparison.Ordinal);
        var draft = c.Source.IndexOf("初稿", StringComparison.Ordinal);
        if (revised >= 0 && (draft < 0 || revised < draft))
        {
            docs = docs.Where(d => d.FullText.Contains("版本说明：修订版")).ToList();
        }
        else if (draft >= 0)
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

    public static readonly string[] People = ["陈晨", "李娜", "周强", "王磊", "赵敏"];

    /// <summary>
    /// 从一段文字里取出能机械核对的事实：日期（统一成「M月D日」）、时间（HH:mm）、工单号、人名。
    /// 只能核对这些；「调整」「待确认」这类判断取不出来，也就核对不了。
    /// </summary>
    public static HashSet<string> Facts(string text)
    {
        var t = text;
        var facts = new HashSet<string>();
        // 「12 月 17 日」，也认「12 月 1、3、8 日」这种列举
        foreach (Match m in Regex.Matches(t, @"(\d{1,2})\s*月\s*(\d{1,2}(?:\s*[、,，]\s*\d{1,2})*)\s*日"))
        {
            foreach (var day in Regex.Matches(m.Groups[2].Value, @"\d{1,2}").Select(d => int.Parse(d.Value)))
            {
                facts.Add($"{int.Parse(m.Groups[1].Value)}月{day}日");
            }
        }

        foreach (Match m in Regex.Matches(t, @"(?<![A-Z\d-])(?:20\d\d[-/])?(1[0-2]|0?[1-9])[-/](\d{1,2})(?![\d:])"))
        {
            facts.Add($"{int.Parse(m.Groups[1].Value)}月{int.Parse(m.Groups[2].Value)}日");
        }

        foreach (Match m in Regex.Matches(t, @"\d{1,2}:\d{2}"))
        {
            facts.Add(m.Value);
        }

        foreach (Match m in Regex.Matches(t, @"(?:APP|OPS)-\d+"))
        {
            facts.Add(m.Value);
        }

        foreach (var name in People.Where(t.Contains))
        {
            facts.Add(name);
        }

        return facts;
    }

    /// <summary>出处里写到的所有片段编号（「C3、C4」「[A2]」都认）。</summary>
    public static List<string> Ids(string source) => Regex.Matches(source, @"[A-Z]\d+").Select(m => m.Value).Distinct().ToList();

    /// <summary>说法里的事实，引用的片段里有没有（不调用模型）。</summary>
    public static FactCheck CheckFacts(string statement, IEnumerable<string> passageIds)
    {
        var cited = passageIds.Select(Sources.Find).OfType<Passage>().ToList();
        // 模型看到的每个片段上面都有文档标题和日期，所以标题、日期也算在引用的片段里
        var inCited = Facts(string.Join("\n", cited.Select(p => $"{Sources.Doc(p).Title}\n{Sources.Doc(p).Date}\n{p.Text}")));
        var facts = Facts(statement).Order().ToList();
        return new FactCheck(facts, facts.Where(f => !inCited.Contains(f)).ToList());
    }

    /// <summary>
    /// 出处只有编号、没有原文（ids-only）：编号要存在，说法里的事实要都在这些片段里。
    /// 说法里没有能核对的事实时，只能判「无法自动核验」。
    /// </summary>
    public static ClaimCheck CheckIdsOnly(Claim c)
    {
        var ids = Ids(c.Source);
        var unknown = ids.Where(id => Sources.Find(id) is null).ToList();
        if (ids.Count == 0 || unknown.Count > 0)
        {
            return new ClaimCheck(c, false, null, ids.Count == 0 ? "出处里没有片段编号" : $"没有编号为 {string.Join("、", unknown)} 的片段");
        }

        var f = CheckFacts(c.Statement, ids);
        var matched = string.Join(",", ids);
        return f.Supported ? new ClaimCheck(c, true, matched, "")
            : !f.Checkable ? new ClaimCheck(c, false, matched, "说法里没有能自动核对的事实（日期、工单号、人名）")
            : new ClaimCheck(c, false, matched, $"{matched} 里没有：{string.Join("、", f.Missing)}");
    }

    /// <summary>2026-11-27 → 2026-11-27、11-27、11月27日、11 月 27 日。</summary>
    private static IEnumerable<string> DateForms(string date)
    {
        var parts = date.Split('-');
        var (m, d) = (int.Parse(parts[1]), int.Parse(parts[2]));
        return [date, $"{parts[1]}-{parts[2]}", $"{m}月{d}日", $"{m} 月 {d} 日"];
    }
}
