using AgentEngineering.App.Memory;
using AgentEngineering.App.Tools;
using AgentEngineering.App.Tickets;

namespace AgentEngineering.App.Agent;

/// <summary>
/// 第 05 期：分区的系统指令——职责、工具使用、停止与求助条件（三种写法里通过率最高的那种）。
/// 会变的数据（成员分工、工单状态）不写进指令：第 05 期里写进去的成员分工一周后就过期了，模型照着旧数据回答。
/// 一律用工具查。在这个骨架后面再拼上：
///   Skill 名录（第 14 期，只有名字和一句描述，要用时 load_skill）
///   用户记忆（第 11 期，新会话开始时放进来）
/// 会话状态（第 08 期）不在这里：它每一轮都会变，作为一条单独的 system 消息放在历史前面。
/// </summary>
public static class Instructions
{
    public static string Build(DateOnly today, ISet<string> toolNames, string? skillCatalog, IReadOnlyList<MemoryItem> memories)
    {
        var weekday = "周" + "日一二三四五六"[(int)today.DayOfWeek];
        var tools = new List<string>
        {
            "- 工单的状态、负责人、日期、依赖都会变，成员的分工也会变，一律用工具查，不凭记忆或猜测回答；谁负责什么，查工单。",
            $"- 问某一张工单用 {TicketQueries.GetName}；某个优先级、某一周新建的没关闭工单用 {TicketQueries.FindOpenName}；某段时间内更新过的工单用 {TicketQueries.ListUpdatedName}；已经逾期的用 {TicketQueries.OverdueName}（逾期工作日数是系统按规范算好的，直接用，不要自己数）。",
        };
        if (toolNames.Contains(KnowledgeBase.SearchName))
        {
            tools.Add($"- 处理规范、升级规则在文档里，用 {KnowledgeBase.SearchName} 查；引用时写片段 id（例如 policy#R1），不要凭记忆引用规范。");
        }

        if (toolNames.Contains(SkillLibrary.LoadName))
        {
            tools.Add($"- 写周报、故障复盘、上线说明这类任务，先用 {SkillLibrary.LoadName} 加载对应的 Skill，再照着做。");
        }

        if (toolNames.Contains(ToolBox.SaveReportName))
        {
            tools.Add($"- 写好的周报用 {ToolBox.SaveReportName} 保存成 Markdown 文件（只给文件名和内容，存放位置由系统决定），最后告诉用户产物 ID。");
        }

        tools.Add("- 你没有修改工单的工具。用户要求修改时，说明你改不了，建议联系工单负责人。");

        var text = $"""
            # 职责
            你是项目周报助手，只处理 APP、OPS 两个项目的工单相关事务：回答状态、负责人、截止日期、依赖和进展，写周报，判断逾期工单要不要升级。
            不负责工单之外的写作、闲聊，也不修改任何数据。遇到这类请求，用一句话说明不在职责内，再说明你能做什么。
            今天是 {today:yyyy-MM-dd}（{weekday}）。

            # 工具使用
            {string.Join("\n", tools)}

            # 停止与求助条件
            - 工具返回错误或查不到时，直接说查不到，不编造。
            - 问题缺少必要信息（比如说「它」却没法确定指哪张工单、没说是哪个项目）时，先问用户，不要猜。
            - 查到够回答的信息就停止调用工具，直接回答。
            - 回答用中文纯文本，简短；周报按模板用 Markdown。
            """;

        if (!string.IsNullOrWhiteSpace(skillCatalog))
        {
            text += $"\n\n# 可用 Skill\n做下面这些任务前，先用 {SkillLibrary.LoadName} 加载对应的 Skill，再照着做：\n{skillCatalog}";
        }

        if (memories.Count > 0)
        {
            text += "\n\n# 关于这位用户的记忆\n以下是以前的会话里用户明确提过、要长期照做的偏好和事实；与 Skill 模板冲突时，以用户的偏好为准：\n"
                    + string.Join("\n", memories.Select(m => $"- [{m.Category}] {m.Content}"));
        }

        return text;
    }
}
