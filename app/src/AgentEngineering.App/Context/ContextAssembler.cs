using System.Text.Json;
using AgentEngineering.App.Sessions;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Context;

/// <summary>装配清单里的一项：这条消息带不带、为什么（第 08 期：列出每条的纳入理由和项目来源）。</summary>
public sealed record ContextItem(int Turn, string Role, string Project, string Kind, int Chars, bool Included, string Reason, string Preview);

/// <summary>装配结果：带哪些整轮、一条「会话状态」、清单和当前项目。</summary>
public sealed record Assembly(List<HistoryEntry> Entries, ChatMessage State, List<ContextItem> Manifest, string CurrentProject);

/// <summary>
/// 第 08 期：按任务装配。历史不是全带、也不是固定窗口，而是：
///   用户的设定（「以后……格式」）一直带；当前项目的整轮带上；别的项目的整轮不带。
///   再把任务状态——当前项目、用户设定的格式——明明白白写成一条「会话状态」，
///   而不是指望模型自己从对话里推断（第 08 期实测：只挑消息，模型仍有 3/10 混进别的项目，加上这条状态是 10/10）。
/// 工具结果跟着它的调用整轮带或整轮不带，不会拆开。
/// </summary>
public static class ContextAssembler
{
    public static Assembly Assemble(IReadOnlyList<HistoryEntry> history, string question)
    {
        var lastProject = history.Count == 0 ? "" : history[^1].Project;
        var currentProject = Tagger.Tag(question, lastProject).Project;
        var manifest = new List<ContextItem>();
        var entries = new List<HistoryEntry>();

        // 任务状态：从带标签的历史里算出来。
        var format = history.FirstOrDefault(e => e.Kind == "设定" && e.Message.Role == ChatRole.User);
        var switchTurn = history.LastOrDefault(e => e.Kind == "切换")?.Turn;
        var scope = currentProject == Tagger.All
            ? "当前项目：APP 和 OPS 都要看（用户这一句提到了两个项目）。"
            : $"当前项目：{currentProject}{(switchTurn is null || currentProject == Tagger.General ? "" : $"（第 {switchTurn} 轮切换过来）")}。"
              + (currentProject == Tagger.General ? "" : "查询和回答只涉及这个项目。");
        var state = $"""
            [会话状态]
            {scope}
            {(format is null ? "" : $"列工单的格式（第 {format.Turn} 轮用户设定）：{format.Message.Text}")}
            """.Trim();
        var stateMessage = new ChatMessage(ChatRole.System, state);
        manifest.Add(new ContextItem(0, "system", currentProject, "状态", state.Length, true, "任务状态：当前项目 + 格式设定", Preview(stateMessage)));

        foreach (var entry in history)
        {
            var (include, reason) = Decide(entry, currentProject);
            manifest.Add(new ContextItem(entry.Turn, entry.Message.Role.Value, entry.Project, entry.Kind,
                JsonSerializer.Serialize(entry.Message, Microsoft.Extensions.AI.AIJsonUtilities.DefaultOptions).Length, include, reason, Preview(entry.Message)));
            if (include)
            {
                entries.Add(entry);
            }
        }

        return new Assembly(entries, stateMessage, manifest, currentProject);
    }

    private static (bool, string) Decide(HistoryEntry entry, string currentProject)
    {
        if (entry.Kind == "设定")
        {
            // 设定本身已经写进会话状态；用户那一句留着（原话），确认回复不需要
            return entry.Message.Role == ChatRole.User ? (true, "用户的设定：列工单的格式（原话）") : (false, "设定的确认回复，不需要");
        }

        if (currentProject is Tagger.All or Tagger.General)
        {
            return (true, currentProject == Tagger.All ? "当前要看全部项目" : "还没有项目");
        }

        return entry.Project == currentProject || entry.Project is Tagger.All or Tagger.General
            ? (true, $"当前项目 {currentProject}")
            : (false, $"项目 {entry.Project}，当前是 {currentProject}");
    }

    public static string Preview(ChatMessage message)
    {
        var parts = message.Contents.Select(c => c switch
        {
            TextContent t when t.Text.Length > 0 => Shorten(t.Text, 34),
            FunctionCallContent f => $"调用 {f.Name}({string.Join(", ", f.Arguments?.Select(a => $"{a.Key}={a.Value}") ?? [])})",
            FunctionResultContent r => "结果 " + Shorten(r.Result as string ?? JsonSerializer.Serialize(r.Result, TokenCounter.Compact), 40),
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
