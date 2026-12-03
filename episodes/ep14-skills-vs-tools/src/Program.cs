using System.Text.Json;
using AgentEngineering.Ep14.SkillsVsTools;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 14 期：Skill 和普通工具有什么区别？
// 工具（list_tickets_updated、get_ticket）暴露业务操作；Skill（Skills/<名字>/SKILL.md + template.md）封装「这类任务怎么做」。
// 比较三种给法，每种都问两个问题：「帮我写这周的周报。」（要用周报 Skill）、「APP-42 现在什么状态？」（不需要 Skill）
//   none    只有工具，没有任何任务指令
//   inline  三个 Skill 的指令和模板全部写进系统指令
//   skill   系统指令里只列 Skill 的名字和描述，模型用 load_skill 按需加载
//
//   dotnet run --project src -- skills                 看三个 Skill 和两种系统指令的长度
//   dotnet run --project src -- run <none|inline|skill> <report|status>
//   dotnet run --project src -- matrix 10

Console.OutputEncoding = System.Text.Encoding.UTF8;
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var library = new SkillLibrary(Path.Combine(AppContext.BaseDirectory, "Skills"));
string[] modes = ["none", "inline", "skill"];
var questions = new Dictionary<string, string> { ["report"] = "帮我写这周的周报。", ["status"] = "APP-42 现在什么状态？" };

const string Role = """
    # 职责
    你是研发中心 APP、OPS 项目的助手。今天是 2026-12-01（周二）。

    # 工具使用
    工单信息用工具查，不要凭印象。
    """;

string Instructions(string mode) => mode switch
{
    "none" => Role,
    "inline" => Role + "\n\n# 任务指令\n下面是几类任务的做法，做对应的任务时照着做。\n\n" + library.AllInline(),
    "skill" => Role + "\n\n# 可用 Skill\n做下面这些任务前，先用 load_skill 加载对应的 Skill，再照着做：\n" + library.Catalog(),
    _ => throw new ArgumentException(mode),
};

switch (args.FirstOrDefault())
{
    case "skills":
        foreach (var s in library.All)
        {
            Console.WriteLine($"{s.Name}：{s.Description}（指令 {s.Instructions.Length} 字，模板 {s.Template.Length} 字）");
        }

        foreach (var m in modes)
        {
            Console.WriteLine($"系统指令 {m}：{Instructions(m).Length} 字");
        }

        break;
    case "run":
        await RunOnce(args[1], args[2], verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

async Task<Result> RunOnce(string mode, string question, bool verbose)
{
    var run = new RunRecorder(runsRoot);
    var http = 0;
    var client = ChatClientFactory.Create(ModelSettings.Load(), exchange =>
    {
        http++;
        run.SaveFile($"http-{http:00}-request.json", exchange.RequestBody);
        run.SaveFile($"http-{http:00}-response.json", exchange.ResponseBody);
    });
    var store = new TicketStore(Path.Combine(RepoPaths.Root, ".data", "ep14", "tickets.db"));
    store.Reset();
    library.Loaded.Clear();
    IList<AITool> tools = mode == "skill" ? [library.Tool(), .. new TicketTools(store).All()] : new TicketTools(store).All();
    var functions = tools.OfType<AIFunction>().ToDictionary(f => f.Name);
    run.Record("run.start", new { mode, question = questions[question], tools = functions.Keys, systemChars = Instructions(mode).Length });

    List<ChatMessage> messages = [new(ChatRole.System, Instructions(mode)), new(ChatRole.User, questions[question])];
    var answer = "";
    long inputTokens = 0;
    var calls = new List<string>();
    const int MaxCalls = 6;
    for (var call = 1; call <= MaxCalls; call++)
    {
        var last = call == MaxCalls;
        if (last)
        {
            messages.Add(new ChatMessage(ChatRole.User, "工具次数已用完，请根据已经查到的资料直接回答。"));
        }

        var response = await client.GetResponseAsync(messages, last ? null : new ChatOptions { Tools = tools });
        inputTokens += response.Usage?.InputTokenCount ?? 0;
        if (verbose)
        {
            Console.WriteLine($"-- 第 {call} 次请求模型：输入 {response.Usage?.InputTokenCount} token");
        }

        messages.AddRange(response.Messages);
        var requested = response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        if (requested.Count == 0 || last)
        {
            answer = response.Text.Trim();
            break;
        }

        foreach (var c in requested)
        {
            var result = await functions[c.Name].InvokeAsync(new AIFunctionArguments(c.Arguments));
            calls.Add($"{c.Name} {JsonSerializer.Serialize(c.Arguments, RunRecorder.Json)}");
            run.Record("tool.result", new { c.Name, arguments = c.Arguments, result });
            if (verbose)
            {
                Console.WriteLine($"   工具：{calls[^1]}");
            }

            messages.Add(new ChatMessage(ChatRole.Tool, [new FunctionResultContent(c.CallId, result)]));
        }
    }

    var r = new Result(mode, question, Grader.FollowsTemplate(answer), Grader.ContentRight(answer), answer.Contains("阻塞"),
        library.Loaded.ToList(), inputTokens, http);
    run.Record("run.end", new { answer, result = r, calls });
    if (verbose)
    {
        Console.WriteLine("== 回答：");
        Console.WriteLine("   " + answer.ReplaceLineEndings("\n   "));
        Console.WriteLine(question == "report"
            ? $"   检查：{(r.Template ? "✓" : "✗")}模板对 {(r.Content ? "✓" : "✗")}内容对"
            : $"   检查：{(r.StatusRight ? "✓" : "✗")}回答了阻塞");
        Console.WriteLine($"   加载的 Skill：{(r.Loaded.Count == 0 ? "无" : string.Join("、", r.Loaded))} · 输入合计 {r.InputTokens} token · 请求 {r.Requests} 次");
        Console.WriteLine($"   实际请求：runs/{run.RunId}/");
    }

    Console.WriteLine($"RESULT run={run.RunId} mode={mode} q={question} template={r.Template} content={r.Content} status={r.StatusRight} loaded={string.Join(",", r.Loaded)} input={r.InputTokens} requests={r.Requests}");
    return r;
}

async Task Matrix(int n)
{
    var rows = new List<Result>();
    for (var i = 0; i < n; i++)
    {
        foreach (var mode in modes)
        {
            foreach (var q in questions.Keys)
            {
                rows.Add(await RunOnce(mode, q, verbose: false));
            }
        }
    }

    Console.WriteLine();
    Console.WriteLine($"== 汇总（每种每题 {n} 遍）");
    Console.WriteLine("做法     周报：模板对  内容对  加载了周报Skill  输入token中位数 | 状态：回答对  加载了Skill  输入token中位数");
    foreach (var mode in modes)
    {
        var rep = rows.Where(r => r.Mode == mode && r.Question == "report").ToList();
        var st = rows.Where(r => r.Mode == mode && r.Question == "status").ToList();
        Console.WriteLine($"{mode,-8} {rep.Count(r => r.Template)}/{n}".PadRight(22) + $"{rep.Count(r => r.Content)}/{n}".PadRight(8)
                          + $"{rep.Count(r => r.Loaded.Contains("weekly-report"))}/{n}".PadRight(17) + $"{Median(rep)}".PadRight(16) + "| "
                          + $"{st.Count(r => r.StatusRight)}/{n}".PadRight(12) + $"{st.Count(r => r.Loaded.Count > 0)}/{n}".PadRight(13) + $"{Median(st)}");
    }

    static long Median(List<Result> rs) => rs.Select(r => r.InputTokens).Order().ElementAt(rs.Count / 2);
}

public sealed record Result(string Mode, string Question, bool Template, bool Content, bool StatusRight, List<string> Loaded, long InputTokens, int Requests);
