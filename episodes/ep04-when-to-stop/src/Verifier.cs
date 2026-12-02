using System.Text.RegularExpressions;

namespace AgentEngineering.Ep04.WhenToStop;

/// <summary>
/// 通过条件：
///   1. Run 记录里写明了停止原因；
///   2. 模型调用次数没有超过预算；
///   3. 回答第一行是「风险最大：工单编号」（模型真的给出了回答，而不是一段没执行的调用）；
///   4. 回答里提到的每一个工单编号，都在某次工具回包里出现过（有出处，不是模型编的）。
/// </summary>
public static partial class Verifier
{
    public static List<string> Untraceable(RunResult result) =>
        TicketId().Matches(result.Answer).Select(m => m.Value).Distinct().Where(id => !result.ToolResultIds.Contains(id)).ToList();

    public static void Print(RunResult result, int? maxModelCalls)
    {
        var untraceable = Untraceable(result);
        Console.WriteLine();
        Console.WriteLine($"停止原因：{result.StopReason}");
        if (maxModelCalls is { } max)
        {
            Console.WriteLine(result.ModelCalls <= max
                ? $"✓ 模型调用 {result.ModelCalls} 次，没有超过预算 {max} 次"
                : $"✗ 模型调用 {result.ModelCalls} 次，超过预算 {max} 次");
        }

        var first = result.Answer.Trim().Split('\n')[0];
        Console.WriteLine(first.StartsWith("风险最大：", StringComparison.Ordinal)
            ? $"✓ 回答第一行：{first}"
            : $"✗ 回答第一行不是「风险最大：编号」：{Shorten(first)}");
        Console.WriteLine(untraceable.Count == 0
            ? "✓ 回答里提到的工单都能在工具回包里找到"
            : $"✗ 回答里提到的 {string.Join("、", untraceable)} 没有出现在任何工具回包里");
    }

    private static string Shorten(string s) => s.Length <= 60 ? s : s[..60] + "…";

    [GeneratedRegex(@"\b[A-Z]{2,5}-\d+\b")]
    private static partial Regex TicketId();
}
