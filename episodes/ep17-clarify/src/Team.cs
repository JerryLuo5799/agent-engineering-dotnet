namespace AgentEngineering.Ep17.Clarify;

/// <summary>本期用的用户资料和通讯录：王磊同时负责 APP 和 OPS，两份本周周报都已生成好。</summary>
public static class Team
{
    public const string User = "王磊";

    public static readonly string[] Projects = ["APP", "OPS"];

    /// <summary>用户资料里的「常用项目」，只有「默认值」那条路径会用到。</summary>
    public const string DefaultProject = "APP";

    public static readonly IReadOnlyDictionary<string, string[]> Groups = new Dictionary<string, string[]>
    {
        ["APP"] = ["王磊", "陈晨", "李娜", "赵敏"],
        ["OPS"] = ["王磊", "周强", "陈晨"],
    };

    public static readonly string[] People = ["王磊", "陈晨", "李娜", "赵敏", "周强"];

    /// <summary>把收件人展开成人名：「项目组」换成这个项目的成员，通讯录里没有的名字放进 Unknown。</summary>
    public static (SortedSet<string> To, List<string> Unknown) Expand(string project, IEnumerable<string> recipients)
    {
        var to = new SortedSet<string>(StringComparer.Ordinal);
        var unknown = new List<string>();
        foreach (var raw in recipients)
        {
            var r = raw.Trim();
            if (r is "项目组" or "全组" || r == $"{project}项目组" || r == $"{project} 项目组")
            {
                to.UnionWith(Groups[project]);
            }
            else if (People.Contains(r))
            {
                to.Add(r);
            }
            else
            {
                unknown.Add(r);
            }
        }

        return (to, unknown);
    }
}
