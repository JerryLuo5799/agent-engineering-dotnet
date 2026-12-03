namespace AgentEngineering.Ep16.Artifacts;

/// <summary>
/// 下游找到的文件对不对（不调用模型）。样例工单库里，11-23 ~ 11-29 有更新的工单中，
/// APP-45 只会出现在 APP 周报里，OPS-10 只会出现在 OPS 周报里（两者没有依赖关系）。
/// </summary>
public static class Grader
{
    public static string Check(string project, IReadOnlyList<string> files, Func<string, string> read)
    {
        if (files.Count == 0)
        {
            return "没找到";
        }

        if (files.Count > 1)
        {
            return $"多个（{files.Count}）";
        }

        string text;
        try
        {
            text = read(files[0]);
        }
        catch (Exception)
        {
            return "文件读不出来";
        }

        var (own, other) = project == "APP" ? ("APP-45", "OPS-10") : ("OPS-10", "APP-45");
        return text.Contains(own) && !text.Contains(other) ? "对" : text.Contains(other) ? "内容是别的项目" : "内容不对";
    }
}
