using AgentEngineering.Ep13.VerifiableCitations;

namespace AgentEngineering.Tests.Ep13;

/// <summary>第 13 期的业务断言：不调用模型，只检查片段编号和引用核验。</summary>
public class CitationTests
{
    [Fact]
    public void PassagesGetAppAssignedIds()
    {
        var revised = Sources.All.Single(d => d.Key == "C");
        Assert.Equal("C1", revised.Passages[0].Id);
        Assert.StartsWith("版本说明：修订版", revised.Passages[0].Text);
        Assert.Contains("12 月 17 日", Sources.Find("C4")!.Text);
    }

    [Fact]
    public void IdCitationPassesOnlyWithVerbatimQuote()
    {
        Assert.True(Citations.CheckById(new Claim("", "C4", "报表服务 v2 上线日期调整为 12 月 17 日")).Verified);
        Assert.True(Citations.CheckById(new Claim("", "[C4]", "「报表服务 v2 上线日期调整为 12 月 17 日。」")).Verified); // 引号、句末标点不算
        Assert.False(Citations.CheckById(new Claim("", "C4", "上线日期改到了 12 月 17 日")).Verified);              // 改写了
        Assert.False(Citations.CheckById(new Claim("", "B4", "报表服务 v2 上线日期调整为 12 月 17 日")).Verified);   // 编号错了
        Assert.False(Citations.CheckById(new Claim("", "C9", "报表服务 v2")).Verified);                             // 没有这个编号
    }

    [Fact]
    public void TextCitationResolvesByTitleDateAndVersion()
    {
        var check = Citations.CheckByText(new Claim("", "《报表服务 v2 周会纪要》（2026-11-27，修订版）", "上线日期调整为 12 月 17 日"));
        Assert.True(check.Verified);
        Assert.Equal("C4", check.MatchedId);
        Assert.Equal(1, check.SourceDocs);
    }

    [Fact]
    public void SameTitleAndDateIsAmbiguousWhenQuoteIsInBothVersions()
    {
        // 初稿和修订版同名同日期，「参会」那一段两份一字不差
        var check = Citations.CheckByText(new Claim("", "《报表服务 v2 周会纪要》（11 月 27 日）", "参会：陈晨、李娜、周强。"));
        Assert.False(check.Verified);
        Assert.Equal(2, check.SourceDocs);
        Assert.Contains("分不清", check.Problem);
    }

    [Fact]
    public void GraderWantsPendingDec17AndTheConflict()
    {
        var checks = new List<ClaimCheck> { Citations.CheckById(new Claim("", "C4", "报表服务 v2 上线日期调整为 12 月 17 日")) };
        var good = new Answer("暂定 12 月 17 日", "待确认", checks.Select(c => c.Claim).ToList(), ["周报里还写着 12 月 10 日"]);
        Assert.Equal([true, true, true], Grader.Grade(good, checks, "ids", 0, 0).Checks);

        var stale = good with { Conclusion = "12 月 10 日上线", Status = "已确定", Pending = [] };
        Assert.Equal([false, true, false], Grader.Grade(stale, checks, "ids", 0, 0).Checks);
    }

    [Fact]
    public void FactsNormalizeDatesTimesTicketsAndNames()
    {
        var f = Citations.Facts("11-28 10:00 修订版：2026-12-17 上线，12 月 1、3 日窗口；APP-42 依赖 OPS-7，周强确认");
        Assert.Equal(["10:00", "11月28日", "12月17日", "12月1日", "12月3日", "APP-42", "OPS-7", "周强"], f.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void IdsOnlyClaimChecksFactsAgainstCitedPassagesAndDocDate()
    {
        Assert.True(Citations.CheckIdsOnly(new Claim("修订版把上线日期调整为 12 月 17 日，待周强确认", "C4", "")).Verified);
        Assert.True(Citations.CheckIdsOnly(new Claim("11-27 的初稿暂时维持 12 月 10 日", "B4", "")).Verified);
        var wrong = Citations.CheckIdsOnly(new Claim("上线日期调整为 12 月 17 日", "B4", ""));
        Assert.False(wrong.Verified);
        Assert.Contains("12月17日", wrong.Problem);
        Assert.Contains("没有能自动核对", Citations.CheckIdsOnly(new Claim("上线日期还没最终确定", "C4", "")).Problem);
        Assert.Contains("没有编号", Citations.CheckIdsOnly(new Claim("12 月 17 日", "Z9", "")).Problem);
    }

    [Fact]
    public void TextSourceUsesWhicheverVersionWordComesFirst()
    {
        var draft = Citations.CheckByText(new Claim("", "《报表服务 v2 周会纪要》2026-11-27 初稿（已被修订版替代）", "报表服务 v2 上线日期暂时维持 12 月 10 日不变"));
        Assert.True(draft.Verified);
        Assert.StartsWith("B", draft.MatchedId);
        var revised = Citations.CheckByText(new Claim("", "《报表服务 v2 周会纪要》2026-11-27 修订版（替代初稿）", "报表服务 v2 上线日期调整为 12 月 17 日"));
        Assert.StartsWith("C", revised.MatchedId);
    }
}
