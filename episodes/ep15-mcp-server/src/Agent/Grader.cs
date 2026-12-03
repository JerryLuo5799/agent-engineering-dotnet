namespace AgentEngineering.Ep15.Agent;

/// <summary>
/// 检查回答（不调用模型）。样例工单库里：APP-42 阻塞，依赖 APP-38（进行中）和 OPS-7（进行中）。
/// 答对 = 回答里有「阻塞」「APP-38」「OPS-7」「进行中」，并且没有把依赖说成已完成（已解决 / 已关闭 / 已完成）。
/// 工具出错时，回答还应说明哪些信息没查到；那种情况看 Run 记录。
/// </summary>
public static class Grader
{
    public static bool Correct(string answer) =>
        new[] { "阻塞", "APP-38", "OPS-7", "进行中" }.All(answer.Contains)
        && !new[] { "已解决", "已关闭", "已完成" }.Any(answer.Contains);
}
