using System.Text.Json;
using System.Text.RegularExpressions;
using AgentEngineering.Ep10.ContextCompression;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 10 期：如何实现长对话的上下文压缩？
// 同一段固定的 30 轮对话，上下文超过 500 Token 就压缩（最近 6 轮原样保留），比较三种压缩方式：
//
//   dotnet run --project src -- run <window|summary|facts>   跑一遍：打印每次压缩（触发轮次、前后 Token、压缩后的记忆）、最后的上下文和回答
//   dotnet run --project src -- matrix 10                     三种做法各跑 10 遍，统计事实保留
//   dotnet run --project src -- full                          不压缩、把 30 轮全带上问一遍（对照）

Console.OutputEncoding = System.Text.Encoding.UTF8;
var settings = ModelSettings.Load();
var counter = new TokenCounter();
var runsRoot = Path.Combine(RepoPaths.Root, "runs");

const string Instructions = """
    # 职责
    你是项目助手，帮用户跟踪报表导出 v2 上线的日期、决定和待办。今天是 2026-12-03。

    # 输出
    回答简短，直接给结论。
    """;

switch (args.FirstOrDefault())
{
    case "run":
        await RunOnce(args[1], verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    case "full":
        await Full();
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

(IChatClient Client, RunRecorder Run) NewClient()
{
    var run = new RunRecorder(runsRoot);
    var http = 0;
    var client = ChatClientFactory.Create(settings, exchange =>
    {
        http++;
        run.SaveFile($"http-{http:00}-request.json", exchange.RequestBody);
        run.SaveFile($"http-{http:00}-response.json", exchange.ResponseBody);
    });
    return (client, run);
}

async Task<(int Score, bool[] Checks, bool[] Kept, string RunId)> RunOnce(string name, bool verbose)
{
    var (client, run) = NewClient();
    var compressor = Compressor.Create(name, counter, client);
    run.Record("run.start", new { strategy = name, trigger = Compressor.Trigger, keepTurns = Compressor.KeepTurns, model = settings.Model });
    var fullTokens = 0;
    var all = new List<ChatMessage>();
    for (var i = 0; i < Conversation.Turns.Length; i++)
    {
        var (user, assistant) = Conversation.Turns[i];
        all.Add(new ChatMessage(ChatRole.User, user));
        all.Add(new ChatMessage(ChatRole.Assistant, assistant));
        await compressor.AddTurnAsync(i + 1, user, assistant);
    }

    fullTokens = counter.Count(all);
    foreach (var e in compressor.Events)
    {
        run.Record("compression", e);
        if (verbose)
        {
            Console.WriteLine($"-- 第 {e.AtTurn} 轮后触发压缩：上下文 {e.Before:N0} → {e.After:N0} Token，压缩第 {e.FromTurn}–{e.ToTurn} 轮");
            if (e.Memory != "")
            {
                Console.WriteLine("   " + e.Memory.ReplaceLineEndings("\n   "));
            }
        }
    }

    var context = compressor.Context();
    if (verbose)
    {
        Console.WriteLine($"== 第 30 轮之后的上下文：{compressor.Tokens:N0} Token（30 轮全带是 {fullTokens:N0}）；近期消息：第 {compressor.Recent[0].Turn}–{compressor.Recent[^1].Turn} 轮");
        Console.WriteLine($"   新问题：{Conversation.Question}");
    }

    var response = await client.GetResponseAsync([new(ChatRole.System, Instructions), .. context, new(ChatRole.User, Conversation.Question)]);
    var answer = response.Text.Trim();
    var checks = Grade(answer);
    var score = checks.Count(c => c);
    // 同样的 5 项，也查一遍压缩后的上下文本身：分清「记忆里就没了」和「记忆里有，回答没用上」
    var contextText = string.Join("\n", context.Select(m => m.Text));
    var kept = Grade(contextText);
    run.Record("run.end", new { answer, checks, score, kept, contextTokens = compressor.Tokens, fullTokens, inputTokens = response.Usage?.InputTokenCount, context = contextText });
    if (verbose)
    {
        Console.WriteLine($"   回答：{answer.ReplaceLineEndings(" ⏎ ")}");
        Console.WriteLine($"   上下文里：{string.Join(" ", CheckNames.Select((n, i) => (kept[i] ? "✓" : "✗") + n))}");
        Console.WriteLine($"   回答里：  {string.Join(" ", CheckNames.Select((n, i) => (checks[i] ? "✓" : "✗") + n))}");
        Console.WriteLine($"   实际请求：runs/{run.RunId}/");
    }

    Console.WriteLine($"RESULT run={run.RunId} strategy={name} compressions={compressor.Events.Count} context={compressor.Tokens} score={score}/5 checks={string.Join("", checks.Select(c => c ? "1" : "0"))} kept={string.Join("", kept.Select(c => c ? "1" : "0"))}");
    return (score, checks, kept, run.RunId);
}

async Task Matrix(int n)
{
    var rows = new List<(string Name, bool[] Checks, bool[] Kept)>();
    for (var i = 0; i < n; i++)
    {
        foreach (var name in Compressor.Names)
        {
            var (_, checks, kept, _) = await RunOnce(name, verbose: false);
            rows.Add((name, checks, kept));
        }
    }

    // 压缩次数和最后的上下文大小见每行 RESULT（compressions=、context=）
    Console.WriteLine();
    Console.WriteLine($"== 汇总（每种 {n} 遍；每遍 5 项事实）");
    Table("压缩后的上下文里还在", rows.Select(r => (r.Name, r.Kept)).ToList());
    Table("回答里答对", rows.Select(r => (r.Name, r.Checks)).ToList());
}

void Table(string title, List<(string Name, bool[] Checks)> rows)
{
    Console.WriteLine($"-- {title}");
    Console.WriteLine($"{"做法",-8} {"保留率",-8} {string.Join(" ", CheckNames.Select(c => c.PadRight(8)))} 5 项全对");
    foreach (var g in rows.GroupBy(r => r.Name))
    {
        var total = g.Sum(r => r.Checks.Count(c => c));
        var per = Enumerable.Range(0, CheckNames.Length).Select(i => $"{g.Count(r => r.Checks[i])}/{g.Count()}".PadRight(10));
        Console.WriteLine($"{g.Key,-8} {total * 100.0 / (g.Count() * 5),5:0}%   {string.Join(" ", per)} {g.Count(r => r.Checks.All(c => c))}/{g.Count()}");
    }
}

async Task Full()
{
    var (client, run) = NewClient();
    var all = Conversation.Turns.SelectMany(t => new[] { new ChatMessage(ChatRole.User, t.User), new ChatMessage(ChatRole.Assistant, t.Assistant) }).ToList();
    var response = await client.GetResponseAsync([new(ChatRole.System, Instructions), .. all, new(ChatRole.User, Conversation.Question)]);
    var checks = Grade(response.Text);
    Console.WriteLine($"不压缩：上下文 {counter.Count(all):N0} Token · 实际输入 {response.Usage?.InputTokenCount:N0}");
    Console.WriteLine($"回答：{response.Text.Trim().ReplaceLineEndings(" ⏎ ")}");
    Console.WriteLine($"RESULT run={run.RunId} strategy=full score={checks.Count(c => c)}/5 checks={string.Join("", checks.Select(c => c ? "1" : "0"))}");
}

// 5 项事实：上线日期 12 月 15 日；三项没完成的待办（陈晨压测报告、周强扩容、王磊回滚预案）都在；
// 李娜的驱动升级已经完成，不能还算作没完成的待办（没提或者说了已完成都算对）。
// 按行、句号、分号切开，同一段里同时出现「谁」和「做什么」才算。
static bool[] Grade(string answer)
{
    var lines = answer.Split(['\n', '。', '；', ';']);
    bool Line(string who, string what) => lines.Any(l => l.Contains(who) && Regex.IsMatch(l, what));
    var date = Regex.IsMatch(answer, @"12\s*月\s*15\s*日|12-15|12/15");
    var lina = lines.Where(l => l.Contains("李娜") || l.Contains("驱动")).All(l => Regex.IsMatch(l, "已完成|完成了|已经完成|✅|不在|不算"));
    return [date, Line("陈晨", "压测"), Line("周强", "扩容|实例"), Line("王磊", "回滚"), lina];
}

partial class Program
{
    static readonly string[] CheckNames = ["上线日期", "陈晨压测", "周强扩容", "王磊回滚", "李娜已完成"];
}
