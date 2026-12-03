using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep14.SkillsVsTools;

/// <summary>
/// 一个 Skill：一个文件夹，SKILL.md 开头写 name、description，正文是任务指令；同一文件夹里可以放模板（template.md）等文件。
/// </summary>
public sealed record Skill(string Name, string Description, string Instructions, string Template);

/// <summary>
/// 读取 Skills/ 下的所有 Skill，提供两种用法：
///   inline：全部指令和模板一次放进系统指令；
///   按需加载：系统指令里只列名字和描述，模型需要时调用 load_skill 取回指令和模板。
/// </summary>
public sealed class SkillLibrary
{
    public IReadOnlyList<Skill> All { get; }

    public List<string> Loaded { get; } = [];

    public SkillLibrary(string directory)
    {
        All = Directory.GetDirectories(directory).Order().Select(Load).ToList();
    }

    public static Skill Load(string folder)
    {
        var text = File.ReadAllText(Path.Combine(folder, "SKILL.md")).Replace("\r\n", "\n");
        // 开头 --- 之间是元数据，只认 name 和 description 两行
        var parts = text.Split("---\n", 3, StringSplitOptions.None);
        var meta = parts[1].Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split(':', 2)).ToDictionary(kv => kv[0].Trim(), kv => kv[1].Trim());
        var templatePath = Path.Combine(folder, "template.md");
        var template = File.Exists(templatePath) ? File.ReadAllText(templatePath).Replace("\r\n", "\n").Trim() : "";
        return new Skill(meta["name"], meta["description"], parts[2].Trim(), template);
    }

    /// <summary>inline：所有 Skill 的指令和模板。</summary>
    public string AllInline() => string.Join("\n\n", All.Select(s => $"## {s.Name}\n{s.Instructions}\n\n### template.md\n{s.Template}"));

    /// <summary>按需加载：只有名字和一句描述。</summary>
    public string Catalog() => string.Join("\n", All.Select(s => $"- {s.Name}：{s.Description}"));

    public AITool Tool() => AIFunctionFactory.Create(
        ([Description("Skill 名字，见可用 Skill 列表")] string name) =>
        {
            Loaded.Add(name);
            var s = All.FirstOrDefault(x => x.Name == name);
            return s is null ? $"没有名为 {name} 的 Skill" : $"{s.Instructions}\n\n### template.md\n{s.Template}";
        },
        name: "load_skill",
        description: "加载一个 Skill，返回它的完整指令和模板。开始做某类任务前，先加载对应的 Skill。");
}
