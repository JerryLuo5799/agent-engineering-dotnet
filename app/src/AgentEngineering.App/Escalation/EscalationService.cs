using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using AgentEngineering.App.Agent;
using AgentEngineering.App.Context;
using AgentEngineering.App.Tools;
using Microsoft.Extensions.AI;

namespace AgentEngineering.App.Escalation;

public sealed record EscalationDecision(
    [property: Description("工单编号，只写编号，例如 APP-42，不要带标题")] string Ticket,
    [property: Description("升级 或 不升级")] string Action,
    [property: Description("理由，一两句话；阻塞的工单写明要通知的上游工单负责人")] string Reason,
    [property: Description("支撑这条决定的规范依据，每条都要有片段 id 和逐字原文")] List<Claim> Claims);

public sealed record EscalationAnswer(
    [property: Description("一句话结论，例如：共 3 张逾期工单，2 张需要升级")] string Conclusion,
    [property: Description("每张逾期且没解决的工单一条")] List<EscalationDecision> Decisions);

/// <summary>核验之后的一条决定：通过核验的依据；工单编号是不是真的查到过。</summary>
public sealed record VerifiedDecision(string Ticket, string Action, string Reason, List<ClaimCheck> Verified, bool TicketSeen);

/// <param name="Unverified">核验没通过、已经从依据里拿掉的引用，列为「未核验」。</param>
/// <param name="Rewritten">第一次核验没通过，让模型重写了一次。</param>
public sealed record EscalationResult(string RunId, string Conclusion, List<VerifiedDecision> Decisions, List<ClaimCheck> Unverified,
    bool Rewritten, int FirstPassFailed);

/// <summary>
/// 第 12 期（both）+ 第 13 期（checked）：「现在有哪些延期的工单需要升级？」
///   规范走 search_docs（切分 → 嵌入 → 检索，片段有 id），工单走业务查询（此刻的状态，逾期工作日数由应用算好）；
///   最终回答用结构化输出（结论 + 每张工单的决定 + 依据：说法、片段 id、逐字原文）；
///   应用按 Citations 核验，不通过的告诉模型重写一次，还不通过的拿掉并列为「未核验」。
/// 第 12 期实测：只有检索 10/10 把已解决的 APP-45 也列进来；只有业务查询 10/10 清单对但依据都写「无」；两者都有 10/10 全对。
/// </summary>
public sealed class EscalationService(AppServices app)
{
    public const string Question = "现在有哪些延期的工单需要升级？列出升级清单，并写明依据。";

    private const string TaskSection = """

        # 本次任务：升级清单
        1. 用 list_overdue_tickets 查此刻逾期、还没解决的工单（逾期工作日数系统已经按规范算好）。
        2. 用 search_docs 检索升级规则（P1、P2、P3 逾期怎么处理，阻塞的工单怎么办；可以检索多次）。标明「已废止」的规则不能用。
        3. 阻塞的工单升级时要通知它依赖的上游工单的负责人：用 get_ticket 查上游工单。
        4. 查完后，用几句话说明每张逾期工单该不该升级、依据哪条规则。
        """;

    private const string FormatRequest = """
        请把上面的结论整理成结构化输出：conclusion 写一句话结论；decisions 里每张逾期且没解决的工单一条决定（升级 或 不升级）和理由。
        每条决定的依据只写规范片段 id（例如 policy#R1），quote 从这个片段里逐字摘录原文，不要改写；只引用你检索到的片段。
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public async IAsyncEnumerable<AgentEvent> RunAsync(Action<EscalationResult>? onResult = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (app.Knowledge is null)
        {
            throw new InvalidOperationException("升级清单需要 search_docs（规范检索）：没有找到 embedding 模型，见 README。");
        }

        await app.RunGate.WaitAsync(ct);
        try
        {
            var run = new AppRun(app.Options.RunsDir);
            var client = app.CreateClient(run);
            var host = await app.GetTicketHostAsync(ct);
            var toolbox = new ToolBox(host, app.Knowledge, null, null, run.RunId, ToolSet.QueriesOnly);
            var names = toolbox.Definitions.Select(t => t.Name).ToHashSet();
            var kb = app.Knowledge;

            var loop = new AgentLoop(client, toolbox, new TokenBudget(app.Counter), new StopPolicy(10, 80_000), run, app.ModelName, app.Options.ToolsMode)
            {
                Finalize = async (ctx, token) =>
                {
                    var result = await StructuredAsync(ctx, kb, toolbox.Sources, run.RunId, token);
                    onResult?.Invoke(result);
                    return new FinalOutput(Render(result), result);
                },
            };
            var input = new LoopInput(Instructions.Build(app.Options.Today, names, null, []) + TaskSection, [], [], Question);
            await foreach (var evt in loop.RunAsync(input, ct))
            {
                yield return evt;
            }
        }
        finally
        {
            app.RunGate.Release();
        }
    }

    private static async Task<EscalationResult> StructuredAsync(FinalizeContext ctx, KnowledgeBase kb, SourceTracker sources, string runId, CancellationToken ct)
    {
        var messages = new List<ChatMessage>(ctx.Messages) { new(ChatRole.User, FormatRequest) };
        var round = ctx.NextRound;
        ctx.Emit(EventTypes.ModelStarted, new { round, purpose = "结构化输出：结论 + 依据" });
        var response = await ctx.Client.GetResponseAsync<EscalationAnswer>(messages, Json, cancellationToken: ct);
        var answer = response.Result;
        var checks = CheckAll(answer, kb, sources);
        var firstFailed = checks.Count(c => !c.Verified);
        ctx.Emit("citation.checked", new { attempt = 1, claims = checks.Count, failed = firstFailed, problems = checks.Where(c => !c.Verified).Select(c => $"[{c.Claim.Source}] {c.Problem}") });

        var rewritten = false;
        if (firstFailed > 0)
        {
            // 第一次不通过：把问题逐条告诉模型，让它重写一次
            var feedback = "下面这些引用核验没通过，请改正后重新输出完整答案（source 必须是你检索到的片段 id，quote 必须是该片段里逐字存在的原文）：\n"
                           + string.Join("\n", checks.Where(c => !c.Verified).Select(c => $"- source={c.Claim.Source} quote=「{c.Claim.Quote}」：{c.Problem}"));
            messages.AddRange(response.Messages);
            messages.Add(new ChatMessage(ChatRole.User, feedback));
            round++;
            ctx.Emit(EventTypes.ModelStarted, new { round, purpose = "引用核验没通过，重写一次" });
            response = await ctx.Client.GetResponseAsync<EscalationAnswer>(messages, Json, cancellationToken: ct);
            answer = response.Result;
            checks = CheckAll(answer, kb, sources);
            rewritten = true;
            ctx.Emit("citation.checked", new { attempt = 2, claims = checks.Count, failed = checks.Count(c => !c.Verified), problems = checks.Where(c => !c.Verified).Select(c => $"[{c.Claim.Source}] {c.Problem}") });
        }

        return Build(runId, answer, checks, sources, rewritten, firstFailed);
    }

    private static List<ClaimCheck> CheckAll(EscalationAnswer answer, KnowledgeBase kb, SourceTracker sources) =>
        (answer.Decisions ?? []).SelectMany(d => d.Claims ?? [])
            .Select(c => Citations.Check(c, kb.Find, id => sources.ChunkIds.Contains(id))).ToList();

    /// <summary>核验不通过的依据从决定里拿掉，单独列为「未核验」。</summary>
    public static EscalationResult Build(string runId, EscalationAnswer answer, IReadOnlyList<ClaimCheck> checks, SourceTracker sources, bool rewritten, int firstFailed)
    {
        // checks 的顺序和各决定里依据的顺序一致（CheckAll 按这个顺序摊平）
        var next = 0;
        var decisions = (answer.Decisions ?? []).Select(d =>
        {
            // 模型有时在编号后面带上标题：只认其中的工单编号
            var ticket = System.Text.RegularExpressions.Regex.Match(d.Ticket ?? "", @"[A-Z]{2,5}-\d+").Value;
            ticket = ticket == "" ? (d.Ticket ?? "") : ticket;
            return new VerifiedDecision(ticket, d.Action, d.Reason,
                (d.Claims ?? []).Select(_ => checks[next++]).Where(c => c.Verified).ToList(),
                sources.TicketIds.Contains(ticket));
        }).ToList();
        return new EscalationResult(runId, answer.Conclusion, decisions, [.. checks.Where(c => !c.Verified)], rewritten, firstFailed);
    }

    public static string Render(EscalationResult r)
    {
        var lines = new List<string> { r.Conclusion };
        foreach (var d in r.Decisions)
        {
            var basis = d.Verified.Count == 0 ? "（依据未核验）" : string.Join("、", d.Verified.Select(v => v.MatchedId).Distinct());
            lines.Add($"{d.Action}｜{d.Ticket}｜{basis}｜{d.Reason}{(d.TicketSeen ? "" : "（注意：这次没有查到过这张工单）")}");
        }

        foreach (var u in r.Unverified)
        {
            lines.Add($"未核验：[{u.Claim.Source}]「{u.Claim.Quote}」——{u.Problem}");
        }

        return string.Join("\n", lines);
    }
}
