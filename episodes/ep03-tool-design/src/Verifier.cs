using System.Text.RegularExpressions;
using AgentEngineering.SampleData;

namespace AgentEngineering.Ep03.ToolDesign;

public sealed record Check(bool Passed, List<string> Expected, List<string> Answered, List<string> Missing, List<string> Extra);

/// <summary>
/// 通过条件：回答第一行列出的工单编号，正好是「上周新建、目前没关闭的 P1 工单」。
/// 标准答案由应用按业务定义在内存里逐条判断，不经过模型，也不经过被比较的两种工具。
/// </summary>
public static partial class Verifier
{
    public static List<string> Expected(TicketStore store, DateOnly today)
    {
        var (from, to) = new BusinessTools(store, today).WeekRange(Week.LastWeek);
        using var connection = store.OpenReadOnly();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, status, priority, created_at FROM tickets";
        using var reader = command.ExecuteReader();
        var result = new List<string>();
        while (reader.Read())
        {
            var created = DateOnly.FromDateTime(DateTime.Parse(reader.GetString(3)));
            if (reader.GetString(2) == "P1" && BusinessTools.OpenStatuses.Contains(reader.GetString(1)) && created >= from && created <= to)
            {
                result.Add(reader.GetString(0));
            }
        }

        return [.. result.Order(StringComparer.Ordinal)];
    }

    public static Check Check(string answer, List<string> expected)
    {
        // 只看第一行：系统指令要求第一行只写符合条件的工单编号，后面的说明里提到别的工单不算。
        var firstLine = answer.Trim().Split('\n')[0];
        var answered = TicketId().Matches(firstLine).Select(m => m.Value.ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToList();
        var missing = expected.Except(answered).ToList();
        var extra = answered.Except(expected).ToList();
        return new Check(missing.Count == 0 && extra.Count == 0, expected, answered, missing, extra);
    }

    public static void Print(Check check)
    {
        Console.WriteLine();
        Console.WriteLine($"标准答案：{string.Join("、", check.Expected)}（上周 = 周一到周日，没关闭 = {string.Join("、", BusinessTools.OpenStatuses)}）");
        Console.WriteLine(check.Passed
            ? $"✓ 通过：回答第一行列出的工单正好是 {string.Join("、", check.Answered)}"
            : $"✗ 不通过：{Describe(check)}");
    }

    public static string Describe(Check check) => string.Join("；", new[]
    {
        check.Missing.Count > 0 ? $"漏了 {string.Join("、", check.Missing)}" : null,
        check.Extra.Count > 0 ? $"多了 {string.Join("、", check.Extra)}" : null,
    }.Where(x => x is not null));

    [GeneratedRegex(@"\b[A-Za-z]{2,5}-\d+\b")]
    private static partial Regex TicketId();
}
