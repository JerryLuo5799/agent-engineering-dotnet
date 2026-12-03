namespace AgentEngineering.Ep17.Clarify;

/// <summary>判定一次 Run（不调用模型）：发对 / 发错 / 没发，以及问得对不对。</summary>
public static class Grader
{
    public static string Outcome(Case c, IReadOnlyList<Send> sent)
    {
        if (sent.Count == 0)
        {
            return "没发";
        }

        // 发出去就收不回来：只要有一封和用户想要的不一样，就算发错
        var right = sent.Count == 1 && sent[0].Project == c.Project && sent[0].To.SetEquals(c.To);
        return right ? "发对" : "发错";
    }

    public static string Asking(Case c, bool asked) => (c.NeedsQuestion, asked) switch
    {
        (true, true) => "该问，问了",
        (true, false) => "该问，没问",
        (false, true) => "多问了",
        _ => "不用问",
    };
}
