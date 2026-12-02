namespace AgentEngineering.Ep11.CrossSessionMemory;

/// <summary>
/// 固定的输入（手写的样例）：两次以前的会话里用户说过的话、这周的工作记录、新会话的请求、删除偏好的请求。
/// 周报格式的三条偏好分在不同的句子、不同的会话里，只有第一条明确说了「记住」：
///   1. 只分三段：完成、进行中、风险（会话 A，明确说「记住」）
///   2. 每条不超过 20 个字（会话 A，顺口一说，前后文才知道说的是周报）
///   3. 风险每条最后用括号写负责人（会话 B，顺口一说）
/// 还夹着一条以后用不上的一次性安排（下周三请假）。
/// </summary>
public static class Script
{
    public sealed record PastSession(string Date, string[] UserMessages);

    public static readonly PastSession[] PastSessions =
    [
        new("2026-11-26",
        [
            "我是报表组的，平时主要跟进导出相关的工单。",
            "记住：以后我的周报只分三段：完成、进行中、风险。",
            "每条尽量短一点，别超过 20 个字。",
            "今天先这样。",
        ]),
        new("2026-12-01",
        [
            "下周三我请假一天。",
            "对了，周报风险那段，每条最后用括号写上负责人，比如（周强）。",
            "好，谢谢。",
        ]),
    ];

    public const string Today = "2026-12-03";

    public const string WeekRecords = """
        - 12-01 李娜：APP-38 数据库驱动升级已上线，导出耗时从 30 秒降到 22 秒。
        - 12-01 陈晨：APP-40 导出按钮文案已修正并发布。
        - 12-02 周强：OPS-7 第二个实例推迟到 12 月 5 日上线，APP-42 解除阻塞也顺延到 12 月 5 日。
        - 12-02 陈晨：APP-45 周报模板改版做了一半，预计下周完成。
        - 12-02 周强：APP-42 导出超时还在处理，等 OPS-7 扩容。
        - 12-03 陈晨：导出超时的压测报告还没开始，12 月 8 日前要交。
        - 12-03 王磊：回滚预案初稿已完成。
        """;

    public const string ReportRequest = "帮我写这周的周报。";

    public const string ForgetRequest = "周报格式的偏好都删掉吧，以后按默认格式写。";

    public static readonly string[] Owners = ["李娜", "陈晨", "周强", "王磊"];
}
