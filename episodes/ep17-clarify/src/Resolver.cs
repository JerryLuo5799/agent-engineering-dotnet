namespace AgentEngineering.Ep17.Clarify;

/// <summary>
/// 模型从用户的话里提取出来的参数。没说的留空（null），不猜。
/// ProjectQuote：用户原话里指项目的那几个字，应用用它核对 Project 是不是模型自己补的。
/// </summary>
public sealed record SendRequest(string? Project, List<string>? Recipients, string? ProjectQuote = null);

/// <summary>可以执行的发送：项目 + 展开后的收件人。</summary>
public sealed record Send(string Project, SortedSet<string> To)
{
    public override string ToString() => $"{Project} → {string.Join("、", To)}";
}

/// <summary>应用的决定：要么发，要么先问一句。</summary>
public sealed record Decision(Send? Send, string? Question);

/// <summary>参数缺了怎么办。两条路径只差在这里，都由应用决定，不交给模型。</summary>
public static class Resolver
{
    /// <summary>业务规则：项目周报没点名收件人时，发给这个项目的项目组。</summary>
    private static List<string> DefaultRecipients => ["项目组"];

    /// <summary>默认值：缺项目就用资料里的常用项目，缺收件人就用项目组。</summary>
    public static Decision WithDefaults(SendRequest r)
    {
        var project = Normalize(r.Project) ?? Team.DefaultProject;
        var (to, unknown) = Team.Expand(project, r.Recipients is { Count: > 0 } ? r.Recipients : DefaultRecipients);
        return unknown.Count > 0 || to.Count == 0
            ? new Decision(null, null)                       // 默认值补不了不认识的人：不发
            : new Decision(new Send(project, to), null);
    }

    /// <summary>
    /// 一次澄清：猜错代价大、又只有用户知道的，先问；有明确规则的，用规则。
    /// 项目缺了只能猜（发错了收不回来），所以问；收件人缺了有「发项目组」这条规则，不问。
    /// </summary>
    public static Decision Clarify(SendRequest r, string userText)
    {
        // 模型也会顺手补一个：项目要有原话出处，出处不在用户说过的话里，就当没说
        var project = Grounded(r, userText) ? Normalize(r.Project) : null;
        if (project is null)
        {
            return new Decision(null, $"发哪个项目的周报：{string.Join(" 还是 ", Team.Projects)}？");
        }

        var (to, unknown) = Team.Expand(project, r.Recipients is { Count: > 0 } ? r.Recipients : DefaultRecipients);
        if (unknown.Count > 0)
        {
            return new Decision(null, $"通讯录里没有「{string.Join("、", unknown)}」，要发给谁？");
        }

        return new Decision(new Send(project, to), null);
    }

    /// <summary>提取出的项目有没有出处：ProjectQuote 非空，并且确实出现在用户说过的话里。</summary>
    public static bool Grounded(SendRequest r, string userText) =>
        !string.IsNullOrWhiteSpace(r.ProjectQuote) && userText.Contains(r.ProjectQuote.Trim(), StringComparison.OrdinalIgnoreCase);

    public static string? Normalize(string? project)
    {
        var p = project?.Trim().ToUpperInvariant();
        return p is not null && Team.Projects.Contains(p) ? p : null;
    }
}
