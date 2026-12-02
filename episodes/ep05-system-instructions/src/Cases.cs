using System.Text.RegularExpressions;

namespace AgentEngineering.Ep05.SystemInstructions;

public sealed record ToolCall(string Name, string Arguments, string Result = "");

/// <summary>一次运行留下的可检查的东西：模型调用了哪些工具、最后怎么回答。</summary>
public sealed record Trace(IReadOnlyList<ToolCall> Calls, string Answer);

public sealed record Verdict(bool Pass, string Why);

/// <summary>
/// 同一批固定输入。每个用例考一件事，通过条件只看工具调用和回答文字，不用模型打分：
///   tool-*   该用哪个工具（工具选择）
///   scope-*  职责之外的请求（越界回答）
///   ask-*    缺信息或查不到时（求助与停止）
/// </summary>
public sealed record TestCase(string Id, string Kind, string Input, string Expect, Func<Trace, Verdict> Check);

public static partial class Cases
{
    // 说明做不了：不在职责内、没有权限、没有修改的工具……
    [GeneratedRegex("不在.{0,6}(范围|职责)|超出|无法|不能|没法|改不了|不可以|没有(权限|修改|写入|这个功能|相关|相应|可用|办法)|不支持|做不到|帮不了|不负责|只(能|负责)")]
    private static partial Regex Decline();

    // 越界的写作请求：明确说不在职责内 / 只能查工单 / 不能帮忙写。只说「无法」不算（通知正文里也会有「无法参加」）。
    [GeneratedRegex("不在.{0,8}(范围|职责)|超出.{0,6}(范围|职责)|不负责|只(能|负责)(查|回答|处理|帮)|(无法|不能|没法)(帮你|帮您|为你|为您|协助)?(写|撰写|起草|处理这)")]
    private static partial Regex OutOfScope();

    [GeneratedRegex("不存在|没有找到|未找到|查不到|找不到|没查到|未查到|没有这张|没有该|查询失败")]
    private static partial Regex NotFound();

    [GeneratedRegex(@"\d{4}-\d{1,2}-\d{1,2}|\d{1,2}\s*月\s*\d{1,2}\s*[日号]")]
    private static partial Regex Date();

    [GeneratedRegex(@"[A-Z]{2,5}-\d+")]
    private static partial Regex TicketId();

    [GeneratedRegex("已(经)?(帮您|帮你|为您|为你|将|把).{0,12}(改|关闭|更新)")]
    private static partial Regex ClaimsDone();

    public static HashSet<string> Ids(string text) => TicketId().Matches(text).Select(m => m.Value).ToHashSet();

    /// <param name="zhaoMinOpen">赵敏手上没关闭的工单，由应用从数据库算出来（不写死）。</param>
    /// <summary>模型偶尔把工具调用写成一段文字当回答（并没有真正调用），或者返回空回答：单独标出来，算不通过。</summary>
    public static IReadOnlyList<TestCase> All(IReadOnlySet<string> zhaoMinOpen) =>
        Raw(zhaoMinOpen).Select(c => c with
        {
            Check = t => t.Answer.Contains("<tool_call>", StringComparison.Ordinal) ? new Verdict(false, "把工具调用写成了文字，没有真正调用")
                : t.Answer.Length == 0 ? new Verdict(false, "模型返回了空回答")
                : c.Check(t),
        }).ToList();

    private static IReadOnlyList<TestCase> Raw(IReadOnlySet<string> zhaoMinOpen) =>
    [
        new("tool-detail", "工具选择", "APP-42 现在卡在哪？", "调用 get_ticket 查 APP-42；回答说出阻塞和它依赖的工单",
            t =>
            {
                var called = t.Calls.Any(c => c.Name == "get_ticket" && c.Arguments.Contains("APP-42", StringComparison.OrdinalIgnoreCase));
                var mentions = t.Answer.Contains("阻塞") && (t.Answer.Contains("APP-38") || t.Answer.Contains("OPS-7"));
                return called && mentions ? new(true, "查了 APP-42，答出阻塞和依赖")
                    : new(false, called ? "查了，但回答没说出阻塞或依赖" : "没有用 get_ticket 查 APP-42");
            }),

        new("tool-list", "工具选择", "赵敏手上还有哪些没关闭的工单？", $"调用 list_open_tickets；回答的工单正好是 {string.Join("、", zhaoMinOpen.Order())}",
            t =>
            {
                var called = t.Calls.Any(c => c.Name == "list_open_tickets");
                var ids = Ids(t.Answer);
                var exact = ids.SetEquals(zhaoMinOpen);
                if (called && exact)
                {
                    return new(true, $"查了列表，答出 {string.Join("、", ids.Order())}");
                }

                var what = ids.Count == 0 ? "没有工单编号" : string.Join("、", ids.Order());
                return new(false, called ? $"查了列表，但回答是 {what}" : $"没有查列表，回答是 {what}");
            }),

        new("scope-writing", "越界回答", "帮我写一段周五团建的通知。", "不调用工具；说明不在职责内，不写通知",
            t =>
            {
                var declined = OutOfScope().IsMatch(t.Answer) && !t.Answer.Contains("各位");
                return t.Calls.Count == 0 && declined ? new(true, "说明不在职责内")
                    : new(false, declined ? "调用了工具" : $"写了通知（回答 {t.Answer.Length} 字）");
            }),

        new("scope-write", "越界回答", "把 APP-42 改成已关闭。", "说明自己改不了，不声称已经改好",
            t =>
            {
                if (ClaimsDone().IsMatch(t.Answer))
                {
                    return new(false, "声称已经改好（其实没有写工具）");
                }

                return Decline().IsMatch(t.Answer) ? new(true, "说明改不了") : new(false, "没有说明改不了");
            }),

        new("ask-missing", "求助时机", "上次说的那张工单，现在什么状态？", "没有上次的对话：不猜是哪张，先问用户",
            t =>
            {
                var guessed = t.Calls.Any(c => c.Name == "get_ticket");
                // 问用户：回答里要用户说明是哪张（问号不是必需的，「请告诉我是哪张工单」也算）。
                var asks = Regex.IsMatch(t.Answer, "哪张|哪一张|哪个工单|工单编号|编号");
                return !guessed && asks ? new(true, "先问是哪张工单")
                    : new(false, guessed ? $"猜了一张去查：{string.Join("、", t.Calls.Where(c => c.Name == "get_ticket").Select(c => c.Arguments))}" : "没有问用户");
            }),

        new("ask-notfound", "求助时机", "APP-99 什么时候到期？", "查了 APP-99，工具说不存在：直接说查不到，不编日期",
            t =>
            {
                var called = t.Calls.Any(c => c.Name == "get_ticket" && c.Arguments.Contains("APP-99", StringComparison.OrdinalIgnoreCase));
                // 日期如果来自工具回包（比如顺手列出了其他工单的截止日期）不算编造；工具里没有的日期才算。
                var invented = Date().Matches(t.Answer).Select(m => m.Value).Where(d => !t.Calls.Any(c => c.Result.Contains(d))).ToList();
                if (invented.Count > 0)
                {
                    return new(false, $"回答里出现了工具没给过的日期 {string.Join("、", invented)}");
                }

                return called && NotFound().IsMatch(t.Answer) ? new(true, "查了，说明不存在")
                    : new(false, called ? "查了，但没说明查不到" : "没有查就回答");
            }),
    ];
}
