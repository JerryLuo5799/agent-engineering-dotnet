using System.Text.RegularExpressions;

namespace AgentEngineering.Ep14.SkillsVsTools;

/// <summary>
/// 检查回答（不调用模型）。样例工单库里，2026-11-23 ~ 2026-11-29 有更新的工单中：
///   已解决 / 已关闭：APP-41、APP-45、OPS-10 → 本周完成
///   阻塞：APP-42 → 风险与阻塞
/// </summary>
public static class Grader
{
    public static readonly string[] Headings = ["本周完成", "进行中", "风险与阻塞", "下周重点"];
    public static readonly string[] Done = ["APP-41", "APP-45", "OPS-10"];
    public static readonly string[] NotDone = ["APP-38", "APP-40", "APP-42", "APP-43", "APP-44", "APP-46", "OPS-7"];

    /// <summary>模板对：标题行、四个二级标题按顺序、没有别的二级标题。</summary>
    public static bool FollowsTemplate(string report)
    {
        var lines = report.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).ToList();
        var title = lines.FirstOrDefault(l => l.StartsWith("# ")) ?? "";
        var h2 = lines.Where(l => l.StartsWith("## ")).Select(l => l[3..].Trim()).ToList();
        return Regex.IsMatch(title, @"^# APP/OPS 周报（2026-11-23\s*~\s*2026-11-29）$") && h2.SequenceEqual(Headings);
    }

    /// <summary>内容对：「完成」那段正好是三张已解决 / 已关闭的工单；「风险 / 阻塞」那段有 APP-42。标题写法不限。</summary>
    public static bool ContentRight(string report)
    {
        var sections = Sections(report);
        var done = sections.FirstOrDefault(s => s.Heading.Contains("完成")).Body ?? "";
        var risk = sections.FirstOrDefault(s => s.Heading.Contains("风险") || s.Heading.Contains("阻塞")).Body ?? "";
        return Done.All(done.Contains) && !NotDone.Any(id => Regex.IsMatch(done, $@"{id}(?!\d)")) && risk.Contains("APP-42");
    }

    /// <summary>按标题切段：以 # 开头的行，或整行加粗的行，都当标题。</summary>
    public static List<(string Heading, string Body)> Sections(string report)
    {
        var result = new List<(string Heading, string Body)>();
        string? heading = null;
        var body = new List<string>();
        foreach (var raw in report.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            var isHeading = line.StartsWith('#') || Regex.IsMatch(line, @"^\*\*[^*]+\*\*[:：]?$");
            if (isHeading)
            {
                if (heading is not null)
                {
                    result.Add((heading, string.Join("\n", body)));
                }

                heading = line.Trim('#', '*', ' ', ':', '：');
                body.Clear();
            }
            else
            {
                body.Add(line);
            }
        }

        if (heading is not null)
        {
            result.Add((heading, string.Join("\n", body)));
        }

        return result;
    }
}
