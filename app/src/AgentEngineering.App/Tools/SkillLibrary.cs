using System.ComponentModel;
using System.Globalization;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Tools;

/// <summary>
/// 一个 Skill：一个文件夹，SKILL.md 开头写 name、description，正文是任务指令；同一文件夹里可以放模板（template.md）。
/// </summary>
public sealed record Skill(string Name, string Description, string Instructions, string Template);

/// <summary>
/// 第 14 期：按需加载的 Skill。系统指令里只列名字和一句描述（名录），模型要做对应任务时才调用 load_skill 取回指令和模板——
/// 第 14 期实测：全部写进系统指令（inline）输入 Token 多、和任务无关的问题也被带偏；按需加载两种问题都答对。
/// 工具暴露业务操作，Skill 封装「这类任务怎么做」。
/// 指令里的日期（今天、周报覆盖的那一周）按 app 的「今天」渲染，不写死。
/// </summary>
public sealed class SkillLibrary
{
    public const string LoadName = "load_skill";
    public const string LoadDescription = "加载一个 Skill，返回它的完整指令和模板。开始做某类任务前，先加载对应的 Skill。";

    public IReadOnlyList<Skill> All { get; }

    public SkillLibrary(string directory, DateOnly today)
    {
        All = Directory.GetDirectories(directory).Order(StringComparer.Ordinal).Select(f => Load(f, today)).ToList();
    }

    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "Skills");

    public static Skill Load(string folder, DateOnly today)
    {
        var text = File.ReadAllText(Path.Combine(folder, "SKILL.md")).Replace("\r\n", "\n");
        // 开头 --- 之间是元数据，只认 name 和 description 两行
        var parts = text.Split("---\n", 3, StringSplitOptions.None);
        var meta = parts[1].Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(':', 2)).ToDictionary(kv => kv[0].Trim(), kv => kv[1].Trim());
        var templatePath = Path.Combine(folder, "template.md");
        var template = File.Exists(templatePath) ? File.ReadAllText(templatePath).Replace("\r\n", "\n").Trim() : "";
        return new Skill(meta["name"], meta["description"], Render(parts[2].Trim(), today), template);
    }

    /// <summary>周报覆盖上一个完整的自然周（周一到周日）。</summary>
    public static (DateOnly Start, DateOnly End) LastFullWeek(DateOnly today)
    {
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        return (monday.AddDays(-7), monday.AddDays(-1));
    }

    private static string Render(string text, DateOnly today)
    {
        var (start, end) = LastFullWeek(today);
        var weekday = "周" + "日一二三四五六"[(int)today.DayOfWeek];
        return text
            .Replace("%TODAY%", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("%WEEKDAY%", weekday, StringComparison.Ordinal)
            .Replace("%WEEK_START%", start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("%WEEK_END%", end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>名录：只有名字和一句描述，放进系统指令。</summary>
    public string Catalog() => string.Join("\n", All.Select(s => $"- {s.Name}：{s.Description}"));

    public string Content(string name)
    {
        var s = All.FirstOrDefault(x => x.Name == name);
        return s is null ? $"没有名为 {name} 的 Skill" : $"{s.Instructions}\n\n### template.md\n{s.Template}";
    }

    public AIFunction Tool(Action<string>? onLoad = null) => AIFunctionFactory.Create(
        ([Description("Skill 名字，见可用 Skill 列表")] string name) =>
        {
            onLoad?.Invoke(name);
            return Content(name);
        },
        name: LoadName,
        description: LoadDescription);
}
