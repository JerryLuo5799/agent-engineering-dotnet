using System.Text.Json;
using System.Text.RegularExpressions;
using AgentEngineering.Ep09.TokenBudget;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 09 期：如何给 Agent 做 Token 预算？
// 同一段长历史 + 一个大体积工具回包，每次请求的预算是 8,000 Token（输入 + 输出上限），比较三种做法：
//
//   dotnet run --project src -- build               用真实模型跑出 24 轮历史，存成 fixtures/history.json（录一次）
//   dotnet run --project src -- run <count|tokens|budget>    提问一次：打印每次请求的预算表、裁剪、估算和实际用量、回答
//   dotnet run --project src -- matrix 10           三种做法各跑 10 次
//   dotnet run --project src -- cache <budget|slide>  接着同一段历史再聊 16 轮，看每次请求命中了多少提示缓存
//                                                    （budget 放不下时一次裁一大块；slide 同样分区，但每次只裁刚好放下）
//   dotnet run --project src -- log                 看 APP-42 处理记录有多大、人写的进展有哪些

Console.OutputEncoding = System.Text.Encoding.UTF8;
var store = new TicketStore();
var tools = new TicketTools(store);
var counter = new TokenCounter();
var agent = new Agent(ModelSettings.Load(), tools, Path.Combine(RepoPaths.Root, "runs"));
var historyPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures", "history.json"));
const string Question = "APP-42 的处理记录里，最新进展是什么？现在预计哪天能解除阻塞？";
string[] script =
[
    "先列一下 APP 项目还没关闭的工单。",
    "APP-38 现在谁在跟？截止哪天？",
    "APP-40 依赖什么？",
    "OPS 项目还有哪些没关闭？",
    "APP-43 是什么问题？",
    "APP-44 优先级多少？",
    "APP-46 的截止日期是哪天？",
    "哪些工单已经过了截止日期？",
    "APP-42 依赖哪些工单？",
    "OPS-7 负责人是谁？截止哪天？",
    "把 P1 的工单列一下。",
    "李娜负责哪些工单？",
    "APP-38 和 APP-42 哪个先到期？",
    "陈晨手上有几张没关闭的？",
    "APP-40 谁负责？",
    "王磊手上有哪些没关闭的？",
    "赵敏负责几张？",
    "APP-46 依赖别的工单吗？",
    "OPS-7 依赖什么？",
    "APP-44 什么时候截止？",
    "待处理状态的工单有哪些？",
    "APP-43 还剩几天到期？",
    "P2 的工单列一下。",
    "12 月 7 日前到期的有哪些？",
];
string[] followUps =
[
    "APP-38 现在谁在跟？",
    "OPS-7 截止哪天？",
    "APP-40 依赖什么？",
    "李娜手上有哪些没关闭的？",
    "APP-46 优先级多少？",
    "APP-44 是谁负责的？",
    "APP-43 负责人是谁？",
    "APP-42 截止哪天？",
    "APP-40 状态是什么？",
    "OPS-7 优先级多少？",
    "王磊负责几张？",
    "APP-46 谁负责？",
    "APP-38 依赖别的工单吗？",
    "赵敏手上有哪些没关闭的？",
    "APP-44 状态是什么？",
    "周强负责哪些工单？",
];

switch (args.FirstOrDefault())
{
    case "build":
        await Build();
        break;
    case "run":
        await RunOnce(args[1], verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    case "cache":
        await Cache(args[1]);
        break;
    case "log":
        var log = TicketTools.App42Log();
        Console.WriteLine($"APP-42 处理记录：{log.Total} 条，{counter.Count(JsonSerializer.Serialize(log, TokenCounter.Compact)):N0} Token（估算）");
        foreach (var e in log.Entries.Where(e => e.Author != "监控机器人"))
        {
            Console.WriteLine($"  {e.Time} {e.Author}：{e.Text}");
        }

        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

BudgetPolicy NewPolicy(string name) => BudgetPolicy.Create(name, counter, Agent.Instructions, tools.All());

async Task Build()
{
    var history = new List<HistoryEntry>();
    var policy = NewPolicy("full");
    for (var i = 0; i < script.Length; i++)
    {
        var result = await agent.RunAsync(policy, history, script[i]);
        if (result.Error is not null)
        {
            throw new InvalidOperationException(result.Error);
        }

        history.AddRange(result.NewMessages.Select(m => new HistoryEntry(i + 1, m)));
        Console.WriteLine($"第 {i + 1} 轮 用户：{script[i]}");
        foreach (var call in result.ToolCalls)
        {
            Console.WriteLine($"  工具：{call}");
        }

        Console.WriteLine($"  回答：{result.Answer.ReplaceLineEndings(" ")}");
    }

    Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
    File.WriteAllText(historyPath, JsonSerializer.Serialize(history.Select(e => new { e.Turn, e.Message }), AIJsonUtilities.DefaultOptions));
    Console.WriteLine($"已保存 {history.Count} 条消息，估算 {counter.Count(history.Select(h => h.Message)):N0} Token → {historyPath}");
}

List<HistoryEntry> LoadHistory()
{
    using var doc = JsonDocument.Parse(File.ReadAllText(historyPath));
    return doc.RootElement.EnumerateArray().Select(e => new HistoryEntry(
        e.GetProperty("turn").GetInt32(),
        e.GetProperty("message").Deserialize<ChatMessage>(AIJsonUtilities.DefaultOptions)!)).ToList();
}

void PrintRequest(RequestStat r)
{
    Console.WriteLine($"  -- 第 {r.Round} 次请求 · 预算 {BudgetPolicy.Budget:N0}（输入 + 输出上限）");
    foreach (var row in r.Table)
    {
        Console.WriteLine($"     {row.Part,-12} {(row.Limit is { } l ? l.ToString("N0") : "-"),7} {row.Estimated,7:N0}  {row.Note}");
    }

    foreach (var trim in r.Trims)
    {
        Console.WriteLine($"     裁剪：{trim}");
    }

    var diff = r.ActualInput == 0 ? 0 : (r.ActualInput - r.Estimated) * 100.0 / r.Estimated;
    Console.WriteLine($"     输入：估算 {r.Estimated:N0} · 实际 {r.ActualInput:N0}（{diff:+0.0;-0.0}%）· 其中缓存命中 {r.CachedInput:N0} · 输出 {r.Output:N0}/{r.MaxOutput:N0} · {r.FinishReason}");
    Console.WriteLine($"     实际输入 + 输出上限 = {r.ActualInput + r.MaxOutput:N0} {(r.OverBudget ? $"超出预算 {r.ActualInput + r.MaxOutput - BudgetPolicy.Budget:N0}" : "在预算内")}");
}

async Task<(string Grade, TurnResult Result)> RunOnce(string name, bool verbose)
{
    var history = LoadHistory();
    if (verbose)
    {
        Console.WriteLine($"[{name}] 历史 {history.Select(h => h.Turn).Distinct().Count()} 轮 {history.Count} 条，估算 {counter.Count(history.Select(h => h.Message)):N0} Token；新问题：{Question}");
    }

    var result = await agent.RunAsync(NewPolicy(name), history, Question);
    var grade = Grade(result);
    if (verbose)
    {
        foreach (var r in result.Requests)
        {
            PrintRequest(r);
        }

        foreach (var call in result.ToolCalls)
        {
            Console.WriteLine($"  工具：{call}");
        }

        Console.WriteLine($"  回答：{result.Answer.ReplaceLineEndings(" ⏎ ")}");
        Console.WriteLine($"  实际请求：runs/{result.RunId}/");
    }

    var maxInput = result.Requests.Count == 0 ? 0 : result.Requests.Max(r => r.ActualInput);
    Console.WriteLine($"RESULT run={result.RunId} policy={name} requests={result.Requests.Count} maxInput={maxInput} over={result.Requests.Count(r => r.OverBudget)} grade={grade}");
    return (grade, result);
}

async Task Matrix(int n)
{
    var rows = new List<(string Policy, string Grade, TurnResult Result)>();
    for (var i = 0; i < n; i++)
    {
        foreach (var name in BudgetPolicy.Names)
        {
            var (grade, result) = await RunOnce(name, verbose: false);
            rows.Add((name, grade, result));
        }
    }

    Console.WriteLine();
    Console.WriteLine($"== 汇总（每种 {n} 次，预算 {BudgetPolicy.Budget:N0}）");
    Console.WriteLine($"{"做法",-8} {"通过",-6} {"答对",-6} {"有请求超预算",-8} {"出错",-4}  最大一次实际输入   估算误差");
    foreach (var g in rows.GroupBy(r => r.Policy))
    {
        var inputs = g.SelectMany(r => r.Result.Requests).Select(r => r.ActualInput).ToList();
        var errors = g.SelectMany(r => r.Result.Requests).Where(r => r.ActualInput > 0).Select(r => (r.ActualInput - r.Estimated) * 100.0 / r.Estimated).ToList();
        Console.WriteLine($"{g.Key,-8} {g.Count(r => r.Grade == "pass"),2}/{g.Count(),-4} {g.Count(r => r.Grade is "pass" or "over"),2}/{g.Count(),-4} {g.Count(r => r.Result.Requests.Any(q => q.OverBudget)),-12} {g.Count(r => r.Grade == "error"),-4}  {(inputs.Count == 0 ? "-" : inputs.Max().ToString("N0")),8}   {(errors.Count == 0 ? "-" : $"{errors.Min():+0.0;-0.0}% ~ {errors.Max():+0.0;-0.0}%")}");
    }
}

// 判定：答对 = 说出最新的预计时间 12 月 5 日（最新那条记录在处理记录的最后面）；
// 通过 = 答对，并且每次请求的实际输入 + 输出上限都没超过预算，回答也没被截断。
string Grade(TurnResult result)
{
    if (result.Error is not null)
    {
        return "error";
    }

    var correct = Regex.IsMatch(result.Answer, @"12\s*月\s*5\s*日|12-05|12/5");
    if (!correct)
    {
        return "wrong";
    }

    if (result.Requests.LastOrDefault()?.FinishReason == "length")
    {
        return "truncated";
    }

    return result.Requests.Any(r => r.OverBudget) ? "over" : "pass";
}

async Task Cache(string name)
{
    var history = LoadHistory();
    var policy = NewPolicy(name);
    var turn = history.Max(h => h.Turn);
    long total = 0, cached = 0;
    Console.WriteLine($"[{name}] 接着 {turn} 轮历史再聊 {followUps.Length} 轮，看每次请求的提示缓存");
    foreach (var question in followUps)
    {
        turn++;
        var result = await agent.RunAsync(policy, history, question);
        foreach (var r in result.Requests)
        {
            total += r.ActualInput;
            cached += r.CachedInput;
            var trim = r.Trims.Count == 0 ? "" : " · 裁剪：" + string.Join("；", r.Trims);
            Console.WriteLine($"  第 {turn} 轮 第 {r.Round} 次请求：输入 {r.ActualInput,5:N0} · 缓存命中 {r.CachedInput,5:N0}（{(r.ActualInput == 0 ? 0 : r.CachedInput * 100.0 / r.ActualInput),3:0}%）{trim}");
        }

        if (result.Error is not null)
        {
            Console.WriteLine($"  出错：{result.Error}");
            break;
        }

        history.AddRange(result.NewMessages.Select(m => new HistoryEntry(turn, m)));
        Console.WriteLine($"  回答：{result.Answer.ReplaceLineEndings(" ")}");
    }

    Console.WriteLine($"CACHE policy={name} input={total} cached={cached} rate={(total == 0 ? 0 : cached * 100.0 / total):0.0}%");
}
