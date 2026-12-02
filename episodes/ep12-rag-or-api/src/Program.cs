using System.Text.Json;
using AgentEngineering.Ep12.RagOrApi;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 12 期：RAG 和业务查询工具怎么选？
// 同一个问题「现在有哪些延期的工单需要升级？」，比较三种拿资料的方式：
//   rag   只有文档检索：知识库里是处理规范和一份 11-26 导出的工单资料
//   api   只有业务查询工具：查此刻的工单库，没有规范
//   both  两者都有：规范走检索，工单走业务查询
//
//   dotnet run --project src -- chunks            看切分出来的片段
//   dotnet run --project src -- search "问题"     看检索结果（不调用模型）
//   dotnet run --project src -- run <rag|api|both>   跑一遍：工具调用、检索命中、升级清单和检查结果
//   dotnet run --project src -- matrix 10        三种各跑 10 遍

Console.OutputEncoding = System.Text.Encoding.UTF8;
var today = new DateOnly(2026, 12, 3);
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
using var embeddings = new LocalEmbeddings(LocalEmbeddings.DefaultDirectory);
var kb = await KnowledgeBase.BuildAsync(embeddings,
    ("policy", Docs.Read("escalation-policy.md")),
    ("export", Docs.Read("ticket-export-2026-11-26.md")));
string[] modes = ["rag", "api", "both"];

const string Question = "现在有哪些延期的工单需要升级？列出升级清单，并写明依据。";
const string Instructions = """
    # 职责
    你是研发中心的项目助手。今天是 2026-12-03（周四）。

    # 工具使用
    先用工具查清楚再回答，不要凭印象。

    # 输出
    最后对每张逾期没解决的工单下结论，一张一行，格式：
    升级｜工单编号｜依据｜理由
    不升级｜工单编号｜依据｜理由
    依据写引用的文档片段 id（例如 policy#G1），没有可引用的片段就写「无」。阻塞的工单要通知的人写在理由里。
    """;

switch (args.FirstOrDefault())
{
    case "chunks":
        foreach (var c in kb.Chunks)
        {
            Console.WriteLine($"{c.Id,-14} {c.Title}");
        }

        break;
    case "search":
        foreach (var h in await kb.SearchAsync(args[1]))
        {
            Console.WriteLine($"{h.Score:0.000}  {h.Id,-14} {h.Title}");
        }

        break;
    case "run":
        await RunOnce(args[1], verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

async Task<bool[]> RunOnce(string mode, bool verbose)
{
    var run = new RunRecorder(runsRoot);
    var http = 0;
    var client = ChatClientFactory.Create(ModelSettings.Load(), exchange =>
    {
        http++;
        run.SaveFile($"http-{http:00}-request.json", exchange.RequestBody);
        run.SaveFile($"http-{http:00}-response.json", exchange.ResponseBody);
    });

    // 每次都从样例数据重建一份工单库，别的期改过的状态不影响这里
    var store = new TicketStore(Path.Combine(RepoPaths.Root, ".data", "ep12", "tickets.db"));
    store.Reset();
    var tickets = new TicketTools(store, today);
    kb.Searches.Clear();
    IList<AITool> tools = mode switch
    {
        "rag" => [kb.Tool()],
        "api" => tickets.All(),
        "both" => [kb.Tool(), .. tickets.All()],
        _ => throw new ArgumentException(mode),
    };
    var functions = tools.OfType<AIFunction>().ToDictionary(f => f.Name);
    run.Record("run.start", new { mode, question = Question, tools = functions.Keys, model = ModelSettings.Load().Model });

    List<ChatMessage> messages = [new(ChatRole.System, Instructions), new(ChatRole.User, Question)];
    var answer = "";
    const int MaxCalls = 6;
    for (var call = 1; call <= MaxCalls; call++)
    {
        var last = call == MaxCalls;
        if (last)
        {
            // 最后一次不给工具，要求按已经查到的资料直接下结论
            messages.Add(new ChatMessage(ChatRole.User, "工具次数已用完。请根据已经查到的资料，按规定格式给出结论。"));
        }

        var response = await client.GetResponseAsync(messages, last ? null : new ChatOptions { Tools = tools });
        messages.AddRange(response.Messages);
        var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        if (requested.Count == 0 || last)
        {
            answer = response.Text.Trim();
            break;
        }

        foreach (var c in requested)
        {
            var before = kb.Searches.Count;
            var result = await functions[c.Name].InvokeAsync(new AIFunctionArguments(c.Arguments));
            run.Record("tool.result", new { c.Name, arguments = c.Arguments, result });
            if (verbose)
            {
                Console.WriteLine($"-- 工具：{c.Name} {JsonSerializer.Serialize(c.Arguments, RunRecorder.Json)}");
                foreach (var h in kb.Searches.Skip(before))
                {
                    Console.WriteLine($"   命中 {h.Score:0.000} {h.Id,-14} {h.Title}");
                }

                if (c.Name == "list_overdue_tickets")
                {
                    foreach (var t in tickets.LastOverdue)
                    {
                        Console.WriteLine($"   {t.Id,-7} {t.Status} {t.Priority} {t.Assignee} 截止 {t.DueDate} 逾期 {t.OverdueWorkdays} 个工作日{(t.DependsOn.Count > 0 ? " 依赖 " + string.Join("、", t.DependsOn) : "")}");
                    }
                }
            }

            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(c.CallId, result)]));
        }
    }

    var retrieved = kb.Searches.Select(h => h.Id).ToHashSet();
    var grade = Grader.Grade(answer, retrieved);
    run.Record("run.end", new { answer, retrieved, grade.Decisions, checks = grade.Checks });
    if (verbose)
    {
        Console.WriteLine("== 回答：");
        Console.WriteLine("   " + answer.ReplaceLineEndings("\n   "));
        Console.WriteLine($"   检查：{string.Join(" ", Grader.Names.Select((n, i) => (grade.Checks[i] ? "✓" : "✗") + n))}");
        Console.WriteLine($"   实际请求：runs/{run.RunId}/");
    }

    Console.WriteLine($"RESULT run={run.RunId} mode={mode} escalate={string.Join(",", grade.Decisions.Where(d => d.Value.Escalate).Select(d => d.Key).Order())} checks={string.Join("", grade.Checks.Select(c => c ? "1" : "0"))}");
    return grade.Checks;
}

async Task Matrix(int n)
{
    var rows = new List<(string Mode, bool[] Checks)>();
    for (var i = 0; i < n; i++)
    {
        foreach (var mode in modes)
        {
            rows.Add((mode, await RunOnce(mode, verbose: false)));
        }
    }

    Console.WriteLine();
    Console.WriteLine($"== 汇总（每种 {n} 遍）");
    Console.WriteLine($"{"做法",-6} {string.Join(" ", Grader.Names.Select(c => c.PadRight(10)))} 全对");
    foreach (var g in rows.GroupBy(r => r.Mode))
    {
        var per = Enumerable.Range(0, Grader.Names.Length).Select(i => $"{g.Count(r => r.Checks[i])}/{g.Count()}".PadRight(12));
        Console.WriteLine($"{g.Key,-6} {string.Join(" ", per)} {g.Count(r => r.Checks.All(c => c))}/{g.Count()}");
    }
}
