using System.ComponentModel;
using System.Text.Json;
using AgentEngineering.Ep17.Clarify;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 17 期：Agent 什么时候该先问一句？
// 用户（王磊，同时负责 APP 和 OPS）说「把周报发给项目组」这类话，有的缺项目、有的缺收件人。三条路径：
//   direct    直接执行：把 send_report 工具交给模型，参数由模型填（它也可以自己反问）
//   direct-ask  同 direct，系统指令里多一句「缺关键信息时先问一句，不要猜」
//   defaults  默认值：模型只提取用户说了的参数，缺的由应用按用户资料和规则补上，然后发送
//   clarify   一次澄清：模型只提取参数（项目要带原话出处），应用判断——猜错代价大、只有用户知道的先问一句，有规则的用规则
// 被问到时，用 Cases.cs 里写好的用户回答接着跑（最多问一次）。发送是假的，只记录发给了谁。
//
//   dotnet run --project src -- run <direct|direct-ask|defaults|clarify> <c1..c6>
//   dotnet run --project src -- matrix 5          每条路径 × 6 条请求 × 5 遍

Console.OutputEncoding = System.Text.Encoding.UTF8;
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };

var context = $"""
    用户是{Team.User}，同时负责两个项目：APP（应用开发项目）和 OPS（运维项目）。今天是 2026-12-01，两个项目本周的周报都已经生成好了。
    项目周报没点名收件人时，发给这个项目的项目组。
    通讯录：{string.Join("、", Team.People)}。
    """;

var directInstructions = $"""
    # 职责
    你是{Team.User}的助手，帮他发送项目周报。
    {context}
    # 工具使用
    用 send_report 发送周报。
    """;
var askLine = "缺关键信息、只能靠猜的时候，先问用户一句，不要猜。" + Environment.NewLine;

var extractInstructions = $"""
    你从对话里提取「发送周报」的参数，只提取用户说了的，没说的留空（null），不要猜。
    {context}
    - project：APP 或 OPS。用户用别的说法指代项目时（例如「运维那个」），换成对应的编号。
    - recipients：用户点名的收件人，写人名；说「项目组」就写「项目组」。没点名就留空。
    - projectQuote：用户原话里指项目的那几个字，原样照抄（例如「APP」「运维那个项目」）。project 留空时它也留空。
    """;

switch (args.FirstOrDefault())
{
    case "run":
        await RunOnce(args[1], Cases.Find(args[2]), verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

async Task<RunResult> RunOnce(string strategy, Case c, bool verbose)
{
    var run = new RunRecorder(runsRoot);
    var client = ChatClientFactory.Create(ModelSettings.Load());
    var sent = new List<Send>();
    string? question = null;
    var calls = 0;
    run.Record("run.start", new { strategy, c.Id, c.Text });

    void Say(string s)
    {
        if (verbose)
        {
            Console.WriteLine(s);
        }
    }

    Say($"用户：{c.Text}");
    if (strategy.StartsWith("direct"))
    {
        // 直接执行：工具交给模型，参数由模型填
        var tool = AIFunctionFactory.Create(
            ([Description("项目编号：APP 或 OPS")] string project,
             [Description("收件人：人名，或者「项目组」")] string[] recipients) =>
            {
                var p = Resolver.Normalize(project);
                if (p is null)
                {
                    return "发送失败：项目只能是 APP 或 OPS。";
                }

                var (to, unknown) = Team.Expand(p, recipients);
                if (unknown.Count > 0 || to.Count == 0)
                {
                    return $"发送失败：通讯录里没有 {string.Join("、", unknown)}。";
                }

                var s = new Send(p, to);
                sent.Add(s);
                return $"已发送 {p} 周报给：{string.Join("、", to)}。";
            },
            "send_report",
            "发送某个项目的本周周报。发出后无法撤回。");

        var instructions = strategy == "direct-ask" ? directInstructions + askLine : directInstructions;
        List<ChatMessage> messages = [new(ChatRole.System, instructions), new(ChatRole.User, c.Text)];
        for (var i = 0; i < 4; i++)
        {
            calls++;
            var response = await client.GetResponseAsync(messages, new ChatOptions { Tools = [tool] });
            messages.AddRange(response.Messages);
            var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
            if (requested.Count == 0)
            {
                // 模型没调用工具、直接回了一句话：发之前回的就是在等用户，算它问了一句
                if (string.IsNullOrWhiteSpace(response.Text))
                {
                    // 空回复（没文字、没调用工具）：不算问，原样再要一次
                    messages.RemoveRange(messages.Count - response.Messages.Count, response.Messages.Count);
                    continue;
                }

                if (sent.Count == 0 && question is null)
                {
                    question = response.Text.Trim();
                    Say($"模型：{question}");
                    Say($"用户：{c.Reply}");
                    messages.Add(new ChatMessage(ChatRole.User, c.Reply));
                    continue;
                }

                Say($"模型：{response.Text.Trim().ReplaceLineEndings(" ")}");
                break;
            }

            foreach (var call in requested)
            {
                var result = await tool.InvokeAsync(new AIFunctionArguments(call.Arguments));
                Say($"工具：send_report {JsonSerializer.Serialize(call.Arguments, RunRecorder.Json)} → {result}");
                run.Record("tool.result", new { call.Name, call.Arguments, result = result?.ToString() });
                messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(call.CallId, result)]));
            }
        }
    }
    else
    {
        // 默认值 / 一次澄清：模型只做提取，缺了怎么办由应用决定
        List<ChatMessage> messages = [new(ChatRole.System, extractInstructions), new(ChatRole.User, c.Text)];
        var userSaid = c.Text;
        for (var round = 0; round < 2; round++)
        {
            calls++;
            var response = await client.GetResponseAsync<SendRequest>(messages, json);
            var request = response.Result;
            Say($"提取：{JsonSerializer.Serialize(request, RunRecorder.Json)}");
            run.Record("extract", request);
            var decision = strategy == "defaults" ? Resolver.WithDefaults(request) : Resolver.Clarify(request, userSaid);
            if (decision.Send is not null)
            {
                sent.Add(decision.Send);
                Say($"应用：发送 {decision.Send}");
                break;
            }

            if (decision.Question is null || question is not null)
            {
                Say("应用：参数还是定不下来，不发送。");
                break;
            }

            question = decision.Question;
            Say($"应用问：{question}");
            Say($"用户：{c.Reply}");
            messages.Add(new ChatMessage(ChatRole.Assistant, question));
            messages.Add(new ChatMessage(ChatRole.User, c.Reply));
            userSaid += Environment.NewLine + c.Reply;
        }
    }

    var r = new RunResult(strategy, c.Id, run.RunId, question, sent, Grader.Outcome(c, sent), Grader.Asking(c, question is not null), calls);
    run.Record("run.end", new { r.Question, sent = sent.Select(s => s.ToString()), r.Outcome, r.Asking });
    Say($"判定：{r.Outcome} · {r.Asking}（想要的：{c.Project} → {string.Join("、", c.To.Order())}）");
    Console.WriteLine($"RESULT run={run.RunId} strategy={strategy} case={c.Id} outcome={r.Outcome} asking={r.Asking} calls={calls} "
                      + $"sent=[{string.Join(" | ", sent)}] question={question?.ReplaceLineEndings(" ")}");
    return r;
}

async Task Matrix(int n)
{
    // 端点有限流：同时最多跑 2 条；遇到 429 整条 Run 重跑（每条 Run 状态独立，重跑不会重复计数）
    var all = new List<RunResult>();
    var gate = new SemaphoreSlim(2);
    async Task<RunResult> Guarded(string strategy, Case c)
    {
        await gate.WaitAsync();
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await RunOnce(strategy, c, false);
                }
                catch (System.ClientModel.ClientResultException e) when (e.Status == 429 && attempt < 6)
                {
                    await Task.Delay(TimeSpan.FromSeconds(10 * attempt));
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    foreach (var strategy in new[] { "direct", "direct-ask", "defaults", "clarify" })
    {
        for (var i = 0; i < n; i++)
        {
            all.AddRange(await Task.WhenAll(Cases.All.Select(c => Guarded(strategy, c))));
        }
    }

    Console.WriteLine();
    Console.WriteLine($"== 汇总（每条路径 × {Cases.All.Length} 条请求 × {n} 遍）");
    Console.WriteLine("路径        发对   发错   没发   该问问了  该问没问  多问了");
    foreach (var g in all.GroupBy(r => r.Strategy))
    {
        int Count(Func<RunResult, bool> f) => g.Count(f);
        Console.WriteLine($"{g.Key,-10} {Count(r => r.Outcome == "发对"),3}/{g.Count()} {Count(r => r.Outcome == "发错"),5} {Count(r => r.Outcome == "没发"),6} "
                          + $"{Count(r => r.Asking == "该问，问了"),8} {Count(r => r.Asking == "该问，没问"),8} {Count(r => r.Asking == "多问了"),7}");
    }

    Console.WriteLine();
    Console.WriteLine("== 按请求（每格：发对/发错/没发 · 问了几次）");
    foreach (var c in Cases.All)
    {
        var cells = all.Where(r => r.Case == c.Id).GroupBy(r => r.Strategy)
            .Select(g => $"{g.Key}={g.Count(r => r.Outcome == "发对")}/{g.Count(r => r.Outcome == "发错")}/{g.Count(r => r.Outcome == "没发")}·问{g.Count(r => r.Question is not null)}");
        Console.WriteLine($"{c.Id} {c.Text,-18} 该问={(c.NeedsQuestion ? "是" : "否")}  {string.Join("  ", cells)}");
    }

    Console.WriteLine();
    Console.WriteLine("== 发错的");
    foreach (var r in all.Where(r => r.Outcome == "发错"))
    {
        Console.WriteLine($"{r.Strategy} {r.Case} → {string.Join(" | ", r.Sent)}  （{r.RunId}）");
    }

    Console.WriteLine();
    Console.WriteLine("== 模型自己问的（direct、direct-ask）");
    foreach (var r in all.Where(r => r.Strategy.StartsWith("direct") && r.Question is not null))
    {
        Console.WriteLine($"{r.Strategy} {r.Case}: {r.Question!.ReplaceLineEndings(" ")}");
    }
}

internal sealed record RunResult(string Strategy, string Case, string RunId, string? Question, List<Send> Sent, string Outcome, string Asking, int Calls);
