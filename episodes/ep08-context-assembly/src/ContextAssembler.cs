using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace AgentEngineering.Ep08.ContextAssembly;

/// <summary>历史里的一条消息，带上保存时打的标签：第几轮、属于哪个项目、是不是用户的设定。</summary>
public sealed record HistoryEntry(int Turn, string Project, string Kind, ChatMessage Message)
{
    public int Chars => JsonSerializer.Serialize(Message, AIJsonUtilities.DefaultOptions).Length;
}

/// <summary>装配清单里的一项：这条消息带不带、为什么。</summary>
public sealed record ContextItem(int Turn, string Role, string Project, string Kind, int Chars, bool Included, string Reason, string Preview);

public static partial class History
{
    /// <summary>
    /// 保存时打标签（应用自己的规则，不靠模型）：
    /// 用户这句提到 APP / OPS 就是那个项目，没提就沿用上一轮；用户说「以后……格式」算设定。
    /// </summary>
    public static (string Project, string Kind) Tag(string userText, string previousProject)
    {
        var project = OpsRegex().IsMatch(userText) ? "OPS" : AppRegex().IsMatch(userText) ? "APP" : previousProject is "" ? "通用" : previousProject;
        var kind = PreferenceRegex().IsMatch(userText) ? "设定" : project != previousProject && previousProject is not ("" or "通用") ? "切换" : "对话";
        return (project, kind);
    }

    [GeneratedRegex(@"\bOPS\b|OPS-\d+")]
    private static partial Regex OpsRegex();

    [GeneratedRegex(@"\bAPP\b|APP-\d+")]
    private static partial Regex AppRegex();

    [GeneratedRegex("以后.*格式")]
    private static partial Regex PreferenceRegex();
}

/// <summary>
/// 装配方式：全量历史、固定窗口（最近 N 轮）、按任务过滤（filter），以及过滤之后再把任务状态写明（task）。
/// filter 是第一版的按任务装配：只挑消息。实测它不够，模型没看出「当前项目」，于是有了 task。
/// </summary>
public static class ContextAssembler
{
    public static readonly string[] Strategies = ["full", "window", "filter", "task"];
    public const int WindowTurns = 2;

    public static (List<ChatMessage> Context, List<ContextItem> Manifest, string CurrentProject) Assemble(string strategy, IReadOnlyList<HistoryEntry> history, string question)
    {
        var lastTurn = history.Max(e => e.Turn);
        var currentProject = History.Tag(question, history.Last().Project).Project;
        var manifest = new List<ContextItem>();
        var context = new List<ChatMessage>();
        if (strategy == "task")
        {
            // 任务状态：从带标签的历史里算出来，明明白白写给模型，而不是指望它自己从对话里推断。
            var format = history.FirstOrDefault(e => e.Kind == "设定" && e.Message.Role == ChatRole.User);
            var switchTurn = history.LastOrDefault(e => e.Kind == "切换")?.Turn;
            var state = $"""
                [会话状态]
                当前项目：{currentProject}{(switchTurn is null ? "" : $"（第 {switchTurn} 轮切换过来）")}。查询和回答只涉及这个项目。
                {(format is null ? "" : $"列工单的格式（第 {format.Turn} 轮用户设定）：{format.Message.Text}")}
                """;
            var stateMessage = new ChatMessage(ChatRole.System, state.Trim());
            context.Add(stateMessage);
            manifest.Add(new ContextItem(0, "system", currentProject, "状态", state.Length, true, "任务状态：当前项目 + 格式设定", Preview(stateMessage)));
        }

        foreach (var entry in history)
        {
            var (include, reason) = strategy switch
            {
                "full" => (true, "全量：历史都带"),
                "window" => entry.Turn > lastTurn - WindowTurns + 1
                    ? (true, $"最近 {WindowTurns} 轮（含这一轮）")
                    : (false, $"窗口外（第 {entry.Turn} 轮）"),
                "task" when entry.Kind == "设定" => (false, "已写进会话状态"),
                "filter" or "task" => Decide(entry, currentProject),
                _ => throw new ArgumentException($"未知装配方式 {strategy}"),
            };
            manifest.Add(new ContextItem(entry.Turn, entry.Message.Role.Value, entry.Project, entry.Kind, entry.Chars, include, reason, Preview(entry.Message)));
            if (include)
            {
                context.Add(entry.Message);
            }
        }

        return (context, manifest, currentProject);
    }

    /// <summary>按任务装配：用户的设定一直带；当前项目的整轮带上；别的项目的不带。</summary>
    private static (bool, string) Decide(HistoryEntry entry, string currentProject)
    {
        if (entry.Kind == "设定")
        {
            return entry.Message.Role == ChatRole.User ? (true, "用户的设定：列工单的格式") : (false, "设定的确认回复，不需要");
        }

        return entry.Project == currentProject
            ? (true, $"当前项目 {currentProject}")
            : (false, $"项目 {entry.Project}，当前是 {currentProject}");
    }

    public static string Preview(ChatMessage message)
    {
        var parts = message.Contents.Select(c => c switch
        {
            TextContent t when t.Text.Length > 0 => Shorten(t.Text, 34),
            FunctionCallContent f => $"调用 {f.Name}({string.Join(", ", f.Arguments?.Select(a => $"{a.Key}={a.Value}") ?? [])})",
            FunctionResultContent r => "结果 " + Shorten(JsonSerializer.Serialize(r.Result, AgentEngineering.RunLog.RunRecorder.Json), 40),
            _ => "",
        }).Where(s => s.Length > 0);
        return string.Join(" ", parts);
    }

    private static string Shorten(string text, int max)
    {
        var oneLine = text.ReplaceLineEndings(" ");
        return oneLine.Length <= max ? oneLine : oneLine[..max] + "…";
    }
}
