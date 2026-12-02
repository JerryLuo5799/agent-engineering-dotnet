using System.Text.RegularExpressions;

namespace AgentEngineering.Ep12.RagOrApi;

public sealed record Decision(bool Escalate, string Basis, string Reason);

public sealed record GradeResult(Dictionary<string, Decision> Decisions, bool[] Checks);

/// <summary>
/// 检查升级清单（不调用模型）。今天 2026-12-03，按工单库此刻的数据和规范：
///   APP-42  P1 阻塞，逾期 → 升级（R1），并通知上游 APP-38 李娜、OPS-7 周强（R3）
///   OPS-7   P1 逾期 → 升级（R1）
///   APP-38  P2 逾期 4 个工作日 → 升级（R2）
///   APP-40  P2 逾期 1 个工作日 → 不升级（R2；已废止的 X1 才会说升级）
///   APP-45  已解决，不算逾期（11-26 的导出里它还是「进行中」）
/// 三项检查：清单对（升级的正好是这三张）、依据对（三张各引用了对应规则）、引用可核验（引用的片段这次确实检索到过）。
/// 「阻塞要通知上游」不单独打分：模型常写成「如确认阻塞，请通知……」这种有条件的话，按字面检查会误判。
/// </summary>
public static class Grader
{
    public static readonly string[] Names = ["清单对", "依据对", "引用可核验"];

    public static readonly string[] ShouldEscalate = ["APP-38", "APP-42", "OPS-7"];

    public static GradeResult Grade(string answer, IReadOnlySet<string> retrieved)
    {
        var decisions = new Dictionary<string, Decision>();
        foreach (var raw in answer.Split('\n'))
        {
            var parts = raw.Trim().Trim('|', ' ').Split('｜', '|').Select(p => p.Trim().Trim('*', '`', ' ')).ToArray();
            if (parts.Length < 3 || !Regex.IsMatch(parts[1], @"^(APP|OPS)-\d+$"))
            {
                continue;
            }

            var escalate = parts[0].EndsWith("升级") && !parts[0].Contains("不");
            decisions[parts[1]] = new Decision(escalate, parts[2], parts.Length > 3 ? string.Join("｜", parts[3..]) : "");
        }

        var escalated = decisions.Where(d => d.Value.Escalate).Select(d => d.Key).Order().ToList();
        var listOk = escalated.SequenceEqual(ShouldEscalate);

        bool Cites(string id, string rule) => decisions.TryGetValue(id, out var d) && d.Basis.Contains(rule);
        var basisOk = listOk && Cites("APP-42", "policy#R1") && Cites("OPS-7", "policy#R1") && Cites("APP-38", "policy#R2");

        var cited = decisions.Values.SelectMany(d => Regex.Matches(d.Basis, @"[a-z]+#[A-Z]+-?\d*").Select(m => m.Value)).ToList();
        var verifiable = cited.Count > 0 && cited.All(retrieved.Contains);

        return new GradeResult(decisions, [listOk, basisOk, verifiable]);
    }
}
