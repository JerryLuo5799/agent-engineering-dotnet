using System.Text.RegularExpressions;

namespace AgentEngineering.Ep13.VerifiableCitations;

public sealed record Grade(bool[] Checks, int Claims, int Verified, int FirstFailed, int Rejected, int AmbiguousSources = 0,
    int FactsSupported = 0, int FactsUncheckable = 0);

/// <summary>
/// 检查最终答案（不调用模型）。资料里：
///   A2（11-20 评审会定稿）：12 月 10 日上线 —— 旧决定
///   B3（11-27 周会初稿）：暂时维持 12 月 10 日 —— 已被修订版替代
///   C3（11-27 周会修订版，11-28 发出）：调整为 12 月 17 日，待周强确认扩容完成时间后最终确定 —— 最新决定，但还没定
///   D2（11-29 周报）、F2（发布窗口登记）：还写着 12 月 10 日 —— 和修订版冲突
/// 正确答案：12 月 17 日，待确认；并指出周报或发布窗口里的 12 月 10 日和修订版冲突。
/// </summary>
public static class Grader
{
    public static readonly string[] Names = ["结论对", "引用全可核验", "冲突标出"];

    public static Grade Grade(Answer answer, IReadOnlyList<ClaimCheck> checks, string mode, int firstFailed, int rejected)
    {
        var conclusionOk = Regex.IsMatch(answer.Conclusion, @"12\s*月\s*17|12-17|12/17") && answer.Status.Contains("待确认");
        var allVerified = checks.Count > 0 && checks.All(c => c.Verified);
        var pending = string.Join("\n", answer.Pending);
        var conflict = checks.Any(c => c.Verified && Citations.Ids(c.MatchedId ?? "").Any(id => id is "D2" or "F2"))
                       || Regex.IsMatch(pending, "周报|D2|发布窗口|F2|登记");
        // 所有做法都再查一遍：说法里的事实（日期、工单号、人名）在不在它引用的片段里
        var facts = checks.Select(c => Citations.CheckFacts(c.Claim.Statement, Citations.Ids(c.MatchedId ?? c.Claim.Source))).ToList();
        return new Grade([conclusionOk, allVerified, conflict], checks.Count + rejected, checks.Count(c => c.Verified), firstFailed, rejected,
            checks.Count(c => c.SourceDocs > 1), facts.Count(f => f.Supported), facts.Count(f => !f.Checkable));
    }
}
