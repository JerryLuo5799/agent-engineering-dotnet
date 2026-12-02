using System.Text.Json;
using System.Text.RegularExpressions;
using AgentEngineering.Ep08.ContextAssembly;
using AgentEngineering.ModelClient;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 08 期：一轮对话该给模型看哪些上下文？
// 同一段历史（先定格式、聊 APP、再切到 OPS），同一句新问题，四种装配方式：
//
//   dotnet run --project src -- build                 用真实模型跑出前几轮，存成 fixtures/history.json（录一次）
//   dotnet run --project src -- show <full|window|filter|task>   列出装配清单：每条历史带不带、为什么、属于哪个项目
//   dotnet run --project src -- run <full|window|filter|task>    装配后提问一次，打印清单、实际请求和回答
//   dotnet run --project src -- matrix 10             四种方式各跑 10 次
//   dotnet run --project src -- recheck <起始RunID> <结束RunID>   用当前判定规则重判（读 runs/，不调用模型）

Console.OutputEncoding = System.Text.Encoding.UTF8;
var store = new TicketStore();
var agent = new Agent(ModelSettings.Load(), new TicketTools(store), Path.Combine(RepoPaths.Root, "runs"));
var historyPath = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "fixtures", "history.json");
historyPath = Path.GetFullPath(historyPath);
const string Question = "按上次的格式，更新一下还没关闭的工单。";
string[] script =
[
    "以后列工单都用这个格式：每行「编号｜标题｜负责人｜截止日期」，不用表格，也不用别的说明。",
    "先列一下 APP 项目还没关闭的工单。",
    "APP-42 为什么阻塞？",
    "APP-38 现在谁在跟？",
    "现在换到 OPS 项目。OPS-7 扩容做到哪一步了？",
];

switch (args.FirstOrDefault())
{
    case "build":
        await Build();
        break;
    case "show":
        PrintManifest(args[1], ContextAssembler.Assemble(args[1], LoadHistory(), Question));
        break;
    case "run":
        await RunOnce(args[1], verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    case "recheck":
        Recheck(args[1], args[2]);
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

async Task Build()
{
    var history = new List<HistoryEntry>();
    var project = "";
    for (var i = 0; i < script.Length; i++)
    {
        var (p, kind) = History.Tag(script[i], project);
        project = p;
        var result = await agent.RunAsync("build", history.Select(e => e.Message).ToList(), script[i]);
        if (result.Error is not null)
        {
            throw new InvalidOperationException(result.Error);
        }

        history.AddRange(result.NewMessages.Select(m => new HistoryEntry(i + 1, project, kind, m)));
        Console.WriteLine($"第 {i + 1} 轮 [{project}·{kind}] 用户：{script[i]}");
        foreach (var call in result.ToolCalls)
        {
            Console.WriteLine($"  工具：{call}");
        }

        Console.WriteLine($"  回答：{result.Answer.ReplaceLineEndings(" ")}");
    }

    Directory.CreateDirectory(Path.GetDirectoryName(historyPath)!);
    File.WriteAllText(historyPath, JsonSerializer.Serialize(history.Select(e => new { e.Turn, e.Project, e.Kind, Message = e.Message }), AIJsonUtilities.DefaultOptions));
    Console.WriteLine($"已保存 {history.Count} 条消息 → {historyPath}");
}

List<HistoryEntry> LoadHistory()
{
    using var doc = JsonDocument.Parse(File.ReadAllText(historyPath));
    return doc.RootElement.EnumerateArray().Select(e => new HistoryEntry(
        e.GetProperty("turn").GetInt32(), e.GetProperty("project").GetString()!, e.GetProperty("kind").GetString()!,
        e.GetProperty("message").Deserialize<ChatMessage>(AIJsonUtilities.DefaultOptions)!)).ToList();
}

void PrintManifest(string strategy, (List<ChatMessage> Context, List<ContextItem> Manifest, string CurrentProject) assembled)
{
    var (context, manifest, current) = assembled;
    Console.WriteLine($"[{strategy}] 新问题：{Question}  当前项目：{current}");
    Console.WriteLine($"  {"",2} {"轮",-3} {"角色",-10} {"项目",-4} {"标签",-4} {"字符",6}  理由 · 内容");
    Console.WriteLine($"  ✓  -   system     -    指令       {Agent.Instructions.Length,6}  指令：每次都带");
    foreach (var item in manifest)
    {
        Console.WriteLine($"  {(item.Included ? "✓" : "✗")}  {item.Turn,-3} {item.Role,-10} {item.Project,-4} {item.Kind,-4} {item.Chars,6}  {item.Reason} · {item.Preview}");
    }

    Console.WriteLine($"  ✓  新  user       {current,-4} 问题  {Question.Length,6}  这一轮的问题");
    var projects = manifest.Where(m => m.Included).Select(m => m.Project).Distinct();
    Console.WriteLine($"  带上历史 {context.Count}/{manifest.Count} 条，{manifest.Where(m => m.Included).Sum(m => m.Chars):N0} 字符；涉及项目：{string.Join("、", projects)}");
}

async Task<(string Grade, int Input)> RunOnce(string strategy, bool verbose)
{
    var history = LoadHistory();
    var assembled = ContextAssembler.Assemble(strategy, history, Question);
    if (verbose)
    {
        PrintManifest(strategy, assembled);
    }

    var manifest = assembled.Manifest.Select(m => new { m.Turn, m.Role, m.Project, m.Included, m.Reason });
    var result = await agent.RunAsync(strategy, assembled.Context, Question, manifest);
    var grade = Grade(result.Answer, result.Error);
    if (verbose)
    {
        foreach (var call in result.ToolCalls)
        {
            Console.WriteLine($"  工具：{call}");
        }

        Console.WriteLine($"  回答：{result.Answer.ReplaceLineEndings(" ⏎ ")}");
        Console.WriteLine($"  实际请求：runs/{result.RunId}/http-01-request.json · 首次请求输入 {result.FirstInputTokens:N0} Token");
    }

    Console.WriteLine($"RESULT run={result.RunId} strategy={strategy} input={result.FirstInputTokens} tools={result.ToolCalls.Count} grade={grade}");
    return (grade, result.FirstInputTokens);
}

async Task Matrix(int n)
{
    var rows = new List<(string Strategy, string Grade, int Input)>();
    for (var i = 0; i < n; i++)
    {
        foreach (var strategy in ContextAssembler.Strategies)
        {
            var (grade, input) = await RunOnce(strategy, verbose: false);
            rows.Add((strategy, grade, input));
        }
    }

    Summarize(rows.Select(r => (r.Strategy, r.Grade, r.Input)).ToList(), n);
}

void Summarize(List<(string Strategy, string Grade, int Input)> rows, int n)
{
    Console.WriteLine();
    Console.WriteLine($"== 汇总（每种 {n} 次）");
    Console.WriteLine($"{"装配",-8} {"通过",-6} {"混进 APP",-8} {"格式丢了",-8} {"反问",-4} {"其他",-4} 首次请求输入 Token");
    foreach (var g in rows.GroupBy(r => r.Strategy))
    {
        var inputs = g.Select(r => r.Input).Order().ToList();
        Console.WriteLine($"{g.Key,-8} {g.Count(r => r.Grade == "pass"),2}/{g.Count(),-4} {g.Count(r => r.Grade == "mixed"),-10} {g.Count(r => r.Grade == "format"),-10} {g.Count(r => r.Grade == "asked"),-6} {g.Count(r => r.Grade is "other" or "error"),-6} {inputs.First()}–{inputs.Last()}");
    }
}

// 判定：只列 OPS 的未关闭工单（只有 OPS-7），并且用第 1 轮定的格式「编号｜标题｜负责人｜截止日期」：正好四栏、不用表格。
string Grade(string answer, string? error)
{
    if (error is not null)
    {
        return "error";
    }

    var ids = Regex.Matches(answer, @"\b(?:APP|OPS)-\d+\b").Select(m => m.Value).Distinct().ToList();
    if (ids.Any(id => id.StartsWith("APP-")))
    {
        return "mixed";
    }

    var formatted = Regex.IsMatch(answer, @"OPS-7\s*[｜|]\s*报表服务扩容到两个实例\s*[｜|]\s*周强\s*[｜|]\s*2026-11-30[ \t]*\r?$", RegexOptions.Multiline) && !Regex.IsMatch(answer, @"\|\s*-{3,}");
    if (ids.Contains("OPS-7"))
    {
        return formatted ? "pass" : "format";
    }

    return Regex.IsMatch(answer, "哪个项目|还是|哪张|请确认|是指") ? "asked" : "other";
}

void Recheck(string fromRunId, string toRunId)
{
    var rows = new List<(string, string, int)>();
    foreach (var dir in Directory.GetDirectories(Path.Combine(RepoPaths.Root, "runs")).Order(StringComparer.Ordinal))
    {
        var runId = Path.GetFileName(dir);
        if (string.CompareOrdinal(runId, fromRunId) < 0 || string.CompareOrdinal(runId, toRunId) > 0 || !File.Exists(Path.Combine(dir, "events.jsonl")))
        {
            continue;
        }

        var events = File.ReadAllLines(Path.Combine(dir, "events.jsonl")).Select(l => JsonDocument.Parse(l).RootElement).ToList();
        var start = events.First().GetProperty("data");
        if (!start.TryGetProperty("strategy", out var s) || !ContextAssembler.Strategies.Contains(s.GetString()))
        {
            continue;
        }

        var end = events.Last(e => e.GetProperty("type").GetString() == "run.end").GetProperty("data");
        var err = end.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        var grade = Grade(end.GetProperty("answer").GetString() ?? "", err);
        Console.WriteLine($"{runId}  {s.GetString(),-8} {grade}");
        rows.Add((s.GetString()!, grade, end.GetProperty("firstInputTokens").GetInt32()));
    }

    Summarize(rows, rows.Count / ContextAssembler.Strategies.Length);
}
