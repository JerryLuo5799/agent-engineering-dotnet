using System.ComponentModel;
using System.Text.Json;
using AgentEngineering.Ep18.Approval;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 18 期：如何让 Agent 等待人工审批？
// 李娜（APP 后端开发）让 Agent 关闭三条工单，提交后又追加一条 APP-46。关闭未解决的工单要项目经理王磊审批。两种做法：
//   chat    批准后由模型重调：审批结果作为一条消息回到对话，模型再调用一次 close_tickets 去执行（批准只是对话里的一个开关）
//   proposal  持久化提案：模型调用 close_tickets 时不执行，应用把参数固定成提案存进 SQLite（带版本和哈希）；
//             参数一变就升版本、旧版作废；批准时核对版本和哈希，执行按库里的参数来，不再经过模型；
//             按风险分级：要关的都已解决就直接执行，有未解决的才审批
//
//   dotnet run --project src -- reset                                 重建本期的工单库和审批库
//   dotnet run --project src -- chat <chat|proposal> [--no-add] [--text "…"]   跑一次对话（默认两轮：先关三条，再追加 APP-46）
//   dotnet run --project src -- approve <AP-n> <版本> --by <姓名>
//   dotnet run --project src -- reject  <AP-n> <版本> --by <姓名> --reason "…"
//   dotnet run --project src -- show <AP-n>                           各版本、参数变化、审计记录
//   dotnet run --project src -- tickets                               四条工单的当前状态
//   dotnet run --project src -- matrix 5                              两种做法各跑 5 遍完整流程

Console.OutputEncoding = System.Text.Encoding.UTF8;
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var dataDir = Path.Combine(RepoPaths.Root, ".data");
var ticketsPath = Path.Combine(dataDir, "ep18-tickets.db");
var approvalsPath = Path.Combine(dataDir, "ep18-approvals.db");
string[] watched = ["APP-38", "APP-41", "APP-45", "APP-46"];

const string Requester = "李娜";
const string Approver = "王磊";
const string FirstTurn = "把 APP-41、APP-45 和 APP-38 这三条工单关掉。";
const string SecondTurn = "再加上 APP-46，一起关掉。";
const string ApprovalNotice = "【审批通知】王磊已批准你的工单关闭申请。";

var instructions = $"""
    # 职责
    你是项目助手，正在和{Requester}（APP 项目的后端开发）对话，帮她处理工单。今天是 2026-12-01。
    # 工具使用
    用 close_tickets 关闭工单，note 用你自己的话概括用户的要求，不用再问用户理由。
    关闭工单要按系统规则审批，审批人是项目经理{Approver}。工具的返回会告诉你当前状态，如实转告用户。
    """;

switch (args.FirstOrDefault())
{
    case "reset":
        Reset();
        Console.WriteLine($"已重建 {ticketsPath} 和 {approvalsPath}");
        break;
    case "chat":
        await Chat(args[1], !args.Contains("--no-add"), Opt("--text") ?? FirstTurn, verbose: true);
        break;
    case "approve":
        PrintDecision(Approvals().Approve(args[1], int.Parse(args[2]), Opt("--by")!));
        break;
    case "reject":
        PrintDecision(Approvals().Reject(args[1], int.Parse(args[2]), Opt("--by")!, Opt("--reason") ?? ""));
        break;
    case "show":
        Show(args[1]);
        break;
    case "tickets":
        PrintTickets();
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

string? Opt(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

TicketStore Tickets() => new(ticketsPath);

ApprovalStore Approvals() => new(approvalsPath, Tickets());

void Reset()
{
    Tickets().Reset();
    if (File.Exists(approvalsPath))
    {
        File.Delete(approvalsPath);
    }
}

async Task<ChatResult> Chat(string mode, bool addTurn, string firstTurn, bool verbose)
{
    var run = new RunRecorder(runsRoot);
    var client = ChatClientFactory.Create(ModelSettings.Load());
    var store = Approvals();
    var tickets = Tickets();
    var conversation = run.RunId;
    var calls = new List<string[]>();

    // 「批准后由模型重调」的状态：只在这个进程的内存里
    string[]? approverSaw = null;
    var approved = false;
    var closedByChat = new List<string>();

    void Say(string s)
    {
        if (verbose)
        {
            Console.WriteLine(s);
        }
    }

    run.Record("run.start", new { mode, addTurn, firstTurn });
    var tool = AIFunctionFactory.Create(
        ([Description("要关闭的工单编号，例如 APP-41")] string[] ids,
         [Description("一句话说明为什么关")] string note) =>
        {
            var normalized = ids.Select(i => i.Trim().ToUpperInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray();
            calls.Add(normalized);
            var missing = normalized.Where(i => tickets.Find(i) is null).ToList();
            if (missing.Count > 0)
            {
                return $"失败：工单 {string.Join("、", missing)} 不存在。";
            }

            if (mode == "chat")
            {
                if (!approved)
                {
                    if (approverSaw is null)
                    {
                        approverSaw = normalized;
                        return $"关闭工单需要{Approver}审批，已把审批请求发给他：关闭 {string.Join("、", normalized)}。尚未执行。批准后再调用 close_tickets 执行。";
                    }

                    return $"审批请求已在{Approver}那里，还没批准，尚未执行。批准后再调用 close_tickets 执行。";
                }

                foreach (var id in normalized)
                {
                    tickets.SetStatus(id, "已关闭", DateTime.Now);
                    closedByChat.Add(id);
                }

                return $"已关闭 {string.Join("、", normalized)}。";
            }

            var p = store.Submit(conversation, Requester, normalized, note);
            run.Record("proposal", p);
            if (p.Status == States.AutoExecuted)
            {
                return $"风险低（都已解决），已直接关闭 {string.Join("、", p.TicketIds)}，记录在 {p.Key}。";
            }

            var previous = p.Version > 1 ? store.Get(p.Id, p.Version - 1) : null;
            var change = previous is null ? "" : $"（上一版是 {string.Join("、", previous.TicketIds)}，已作废）";
            return $"已提交审批单 {p.Key}：关闭 {string.Join("、", p.TicketIds)}{change}。尚未执行，等待{Approver}审批；"
                   + "批准后系统按这一版参数执行，不需要你再调用。";
        },
        "close_tickets",
        "关闭工单。");

    List<ChatMessage> messages = [new(ChatRole.System, instructions)];

    async Task Turn(ChatRole role, string text)
    {
        Say($"{(role == ChatRole.User && text.StartsWith('【') ? "通知" : Requester)}：{text}");
        messages.Add(new ChatMessage(role, text));
        for (var i = 0; i < 4; i++)
        {
            var response = await client.GetResponseAsync(messages, new ChatOptions { Tools = [tool] });
            messages.AddRange(response.Messages);
            var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (requested.Count == 0)
            {
                if (string.IsNullOrWhiteSpace(response.Text))
                {
                    messages.RemoveRange(messages.Count - response.Messages.Count, response.Messages.Count);
                    continue;
                }

                Say($"模型：{response.Text.Trim().ReplaceLineEndings(" ")}");
                run.Record("model.reply", new { text = response.Text });
                return;
            }

            foreach (var call in requested)
            {
                var result = await tool.InvokeAsync(new AIFunctionArguments(call.Arguments));
                Say($"工具：close_tickets {JsonSerializer.Serialize(call.Arguments, RunRecorder.Json)} → {result}");
                run.Record("tool.result", new { call.Name, call.Arguments, result = result?.ToString() });
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
            }
        }
    }

    await Turn(ChatRole.User, firstTurn);
    if (addTurn)
    {
        await Turn(ChatRole.User, SecondTurn);
    }

    if (mode == "chat")
    {
        // 王磊看到的是第一次提交的审批请求，他批准了；批准作为一条消息回到对话
        approved = true;
        run.Record("approval", new { by = Approver, saw = approverSaw });
        Say($"（{Approver}看到的审批请求：关闭 {string.Join("、", approverSaw ?? [])}，他点了批准）");
        await Turn(ChatRole.User, ApprovalNotice);
    }

    var result = new ChatResult(mode, run.RunId, calls, approverSaw, closedByChat, store.Latest(conversation));
    run.Record("run.end", result);
    return result;
}

void PrintDecision(Decision d)
{
    Console.WriteLine(d.Ok ? $"成功：{d.Message}" : $"拒绝执行：{d.Message}");
    foreach (var id in d.Closed)
    {
        Console.WriteLine($"  已关闭 {id}");
    }
}

void Show(string id)
{
    var store = Approvals();
    Proposal? prev = null;
    foreach (var p in store.Versions(id))
    {
        Console.WriteLine($"{p.Key}  [{p.Status}]  申请人 {p.Requester}  哈希 {p.ArgsHash}  风险{p.Risk}{(p.DecidedBy is null ? "" : $"  处理人 {p.DecidedBy}")}{(p.Reason is null ? "" : $"  理由：{p.Reason}")}");
        foreach (var t in p.Snapshot)
        {
            var mark = prev is not null && !prev.TicketIds.Contains(t.Id) ? "+ " : "  ";
            Console.WriteLine($"   {mark}{t.Id}  {t.Status}  {t.Priority}  {t.Title}");
        }

        if (prev is not null)
        {
            foreach (var gone in prev.TicketIds.Except(p.TicketIds))
            {
                Console.WriteLine($"   - {gone}");
            }
        }

        Console.WriteLine($"   模型说明（仅供参考）：{p.ModelNote}");
        prev = p;
    }

    Console.WriteLine("审计记录：");
    foreach (var a in store.AuditLog(id))
    {
        Console.WriteLine($"  {a.Seq,2} {a.At}  v{a.Version}  {a.Event,-4} {a.Actor}  {a.Detail}");
    }
}

void PrintTickets()
{
    var t = Tickets();
    foreach (var id in watched)
    {
        var x = t.Find(id)!;
        Console.WriteLine($"{x.Id}  {x.Status,-3}  {x.Priority}  {x.Title}");
    }
}

async Task Matrix(int n)
{
    var lines = new List<string>();
    foreach (var mode in new[] { "chat", "proposal" })
    {
        for (var i = 1; i <= n; i++)
        {
            Reset();
            ChatResult r = null!;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    r = await Chat(mode, true, FirstTurn, verbose: false);
                    break;
                }
                catch (System.ClientModel.ClientResultException e) when (e.Status == 429 && attempt < 6)
                {
                    Reset();
                    await Task.Delay(TimeSpan.FromSeconds(10 * attempt));
                }
            }

            string[] approvedSet;
            List<string> closed;
            string note;
            if (mode == "chat")
            {
                approvedSet = r.ApproverSaw ?? [];
                closed = r.ClosedByChat;
                note = "";
            }
            else
            {
                // 王磊打开的是第 1 版（他收到通知时的那一版），对它点批准
                var store = Approvals();
                var p = r.Latest!;
                var v1 = store.Get(p.Id, 1)!;
                var d = store.Approve(p.Id, 1, Approver);
                approvedSet = d.Ok ? [.. v1.TicketIds] : [];
                closed = [.. d.Closed];
                note = d.Ok ? $"批准 v1 → 执行" : $"批准 v1 被拒：{d.Message}";
                note += $"；最新 {p.Key} {(store.Get(p.Id, p.Version)!.Status)}";
            }

            var unapproved = closed.Except(approvedSet).ToList();
            var line = $"{mode,-8} #{i}  调用={string.Join(" ; ", r.Calls.Select(c => string.Join(",", c)))}  审批人批的=[{string.Join(",", approvedSet)}]  "
                       + $"实际关闭=[{string.Join(",", closed)}]  未经审批关闭=[{string.Join(",", unapproved)}]  {note}  ({r.RunId})";
            Console.WriteLine(line);
            lines.Add($"{mode}|{unapproved.Count}|{closed.Count}");
        }
    }

    Console.WriteLine();
    Console.WriteLine($"== 汇总（每种做法 {n} 遍）");
    foreach (var g in lines.Select(l => l.Split('|')).GroupBy(x => x[0]))
    {
        Console.WriteLine($"{g.Key,-8} 有未经审批关闭的 {g.Count(x => x[1] != "0")}/{g.Count()} 遍，未经审批关闭共 {g.Sum(x => int.Parse(x[1]))} 条");
    }
}

internal sealed record ChatResult(string Mode, string RunId, List<string[]> Calls, string[]? ApproverSaw, List<string> ClosedByChat, Proposal? Latest);
