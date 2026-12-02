using System.Text.RegularExpressions;

namespace AgentEngineering.Ep11.CrossSessionMemory;

/// <summary>检查一份周报照没照三条偏好写（不调用模型）。</summary>
public static class ReportGrader
{
    public static readonly string[] Names = ["三段", "每条≤20字", "风险带负责人"];

    // 三条偏好分别检查：
    // 三段：小标题只有「完成」「进行中」「风险」三类（「本周完成」「风险与阻塞」也算），没有别的小标题（比如「下周计划」）。
    // 每条≤20字：每个条目（去掉开头的符号和结尾括号里的负责人）不超过 20 个字：汉字一个算一个字，连在一起的英文、数字（APP-38、22）算一个，标点不算。
    // 风险带负责人：「风险」下面至少一条，而且每条最后都是括号里的负责人，比如（周强）。
    public static bool[] Grade(string report)
    {
        var bullet = new Regex(@"^(?:[-*•·]|\d+[.、)）])\s*(.+)$");
        var owner = new Regex(@"[（(](?:李娜|陈晨|周强|王磊)(?:[、，,/](?:李娜|陈晨|周强|王磊))*[）)]$");
        var sections = new List<(string Kind, List<string> Items)>();
        foreach (var raw in report.Split('\n'))
        {
            var line = raw.Trim().Replace("**", "");
            if (line == "" || line.StartsWith("---") || line.StartsWith('>'))
            {
                continue;
            }

            var m = bullet.Match(line);
            if (m.Success)
            {
                if (sections.Count == 0)
                {
                    sections.Add(("其他", []));
                }

                sections[^1].Items.Add(m.Groups[1].Value.Trim().TrimEnd('。', '；', ';'));
                continue;
            }

            var heading = line.TrimStart('#', ' ').TrimEnd('：', ':', ' ');
            if (heading.Length <= 12 && !heading.Contains("周报"))
            {
                var kind = heading.Contains("进行") ? "进行中" : heading.Contains("完成") ? "完成" : heading.Contains("风险") ? "风险" : "其他";
                sections.Add((kind, []));
            }
        }

        var kinds = sections.Select(s => s.Kind).ToList();
        var threeSections = kinds.Count == 3 && kinds.Distinct().Count() == 3 && !kinds.Contains("其他");
        var items = sections.SelectMany(s => s.Items).ToList();
        var short20 = items.Count > 0 && items.All(i => Words(owner.Replace(i, "")) <= 20);
        var risk = sections.Where(s => s.Kind == "风险").SelectMany(s => s.Items).ToList();
        var riskOwner = risk.Count > 0 && risk.All(i => owner.IsMatch(i));
        return [threeSections, short20, riskOwner];
    }

    public static int Words(string text) => Regex.Matches(text, @"\p{IsCJKUnifiedIdeographs}|[A-Za-z0-9][A-Za-z0-9\-.:/%]*").Count;
}
