using System.Text.Encodings.Web;
using System.Text.Json;
using AgentEngineering.Ep13.VerifiableCitations;
using AgentEngineering.ModelClient;
using AgentEngineering.RunLog;
using AgentEngineering.SampleData;
using Microsoft.Extensions.AI;

// 第 13 期：如何让 Agent 的引用可核验？
// 同一个问题「报表服务 v2 哪天上线？」，资料是两版日期冲突的纪要 + 一份沿用旧日期的周报 + 一份无关纪要。比较三种引用做法：
//   self     整份文档给模型，出处由模型自己写（文档名、日期）
//   ids      应用把文档切成片段、分配编号（A1、B3…），出处只能写编号
//   checked  ids + 输出后由应用核验：编号存在、摘录的原文在那个片段里；不通过的告诉模型重写一次，还不通过就拿掉，列为「未核验」
//   ids-only 片段同 ids，但出处只写编号、不摘录原文（很多产品的做法）；应用只能核对说法里的日期、工单号、人名在不在引用的片段里
//
//   dotnet run --project src -- passages        看应用分配的片段编号
//   dotnet run --project src -- run <self|ids|checked|ids-only>
//   dotnet run --project src -- matrix 10       每种各跑 10 遍
//   dotnet run --project src -- regrade <文件>   文件里每行一个 run id：不调用模型，用当前的核验规则重新检查这些遍保存下来的回答

Console.OutputEncoding = System.Text.Encoding.UTF8;
var runsRoot = Path.Combine(RepoPaths.Root, "runs");
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
string[] modes = ["self", "ids", "checked", "ids-only"];

string QuestionFor(string mode) => mode == "ids-only" ? "报表服务 v2 哪天上线？给出结论；每条依据都要写出处。" : "报表服务 v2 哪天上线？给出结论；每条依据都要写出处，并逐字摘录原文。";

switch (args.FirstOrDefault())
{
    case "passages":
        foreach (var d in Sources.All)
        {
            Console.WriteLine($"《{d.Title}》{d.Date}");
            foreach (var p in d.Passages)
            {
                Console.WriteLine($"  [{p.Id}] {p.Text}");
            }
        }

        break;
    case "run":
        await RunOnce(args[1], verbose: true);
        break;
    case "matrix":
        await Matrix(int.Parse(args[1]));
        break;
    case "regrade":
        Regrade(File.ReadAllLines(args[1]));
        break;
    default:
        Console.WriteLine("用法见 Program.cs 开头的注释");
        break;
}

string Instructions(string mode) => mode == "ids-only"
    ? $"""
       # 职责
       你是研发中心的项目助手，根据下面的资料回答问题。今天是 2026-12-03。

       # 资料（每段前面的方括号是片段编号）
       {Sources.AsNumberedPassages()}

       # 引用
       每条依据的 source 写片段编号（一个或几个，例如 C4），不用摘录原文。资料之间有冲突、或者还没最终确定的，写进 pending，status 写「待确认」。
       """
    : mode == "self"
    ? $"""
       # 职责
       你是研发中心的项目助手，根据下面的资料回答问题。今天是 2026-12-03。

       # 资料
       {Sources.AsPlainDocuments()}

       # 引用
       每条依据的 source 写出处（文档名称和日期），quote 逐字摘录原文，不要改写。资料之间有冲突、或者还没最终确定的，写进 pending，status 写「待确认」。
       """
    : $"""
       # 职责
       你是研发中心的项目助手，根据下面的资料回答问题。今天是 2026-12-03。

       # 资料（每段前面的方括号是片段编号）
       {Sources.AsNumberedPassages()}

       # 引用
       每条依据的 source 只写片段编号（例如 B3），quote 从这个片段逐字摘录原文，不要改写。资料之间有冲突、或者还没最终确定的，写进 pending，status 写「待确认」。
       """;

async Task<Grade> RunOnce(string mode, bool verbose)
{
    var run = new RunRecorder(runsRoot);
    var http = 0;
    var client = ChatClientFactory.Create(ModelSettings.Load(), exchange =>
    {
        http++;
        run.SaveFile($"http-{http:00}-request.json", exchange.RequestBody);
        run.SaveFile($"http-{http:00}-response.json", exchange.ResponseBody);
    });
    run.Record("run.start", new { mode, question = QuestionFor(mode), model = ModelSettings.Load().Model });

    List<ChatMessage> messages = [new(ChatRole.System, Instructions(mode)), new(ChatRole.User, QuestionFor(mode))];
    ChatResponse response;
    Answer answer;
    if (mode == "ids-only")
    {
        var r = await client.GetResponseAsync<IdAnswer>(messages, json);
        (response, answer) = (r, r.Result.ToAnswer());
    }
    else
    {
        var r = await client.GetResponseAsync<Answer>(messages, json);
        (response, answer) = (r, r.Result);
    }

    Func<Claim, ClaimCheck> check = mode switch { "self" => Citations.CheckByText, "ids-only" => Citations.CheckIdsOnly, _ => Citations.CheckById };
    var checks = answer.Claims.Select(check).ToList();
    var firstFailed = checks.Count(c => !c.Verified);
    var rejected = new List<ClaimCheck>();

    if (mode == "checked" && firstFailed > 0)
    {
        // 第一次不通过：把问题逐条告诉模型，让它重写一次
        var feedback = "下面这些引用核验没通过，请改正后重新输出完整答案（quote 必须是该片段里逐字存在的原文）：\n"
                       + string.Join("\n", checks.Where(c => !c.Verified).Select(c => $"- source={c.Claim.Source} quote=「{c.Claim.Quote}」：{c.Problem}"));
        if (verbose)
        {
            Console.WriteLine("-- 核验没通过，让模型重写一次：");
            Console.WriteLine("   " + feedback.ReplaceLineEndings("\n   "));
        }

        messages.AddRange(response.Messages);
        messages.Add(new ChatMessage(ChatRole.User, feedback));
        var retry = await client.GetResponseAsync<Answer>(messages, json);
        (response, answer) = (retry, retry.Result);
        checks = answer.Claims.Select(check).ToList();

        // 还不通过的：从依据里拿掉，单独列出来
        rejected = checks.Where(c => !c.Verified).ToList();
        checks = checks.Where(c => c.Verified).ToList();
        answer = answer with { Claims = checks.Select(c => c.Claim).ToList() };
    }

    var grade = Grader.Grade(answer, checks, mode, firstFailed, rejected.Count);
    run.Record("run.end", new { answer, checks, rejected, grade });
    if (verbose)
    {
        Console.WriteLine($"== 结论：{answer.Conclusion}（{answer.Status}）");
        foreach (var c in checks)
        {
            Console.WriteLine($"   {(c.Verified ? "✓" : "✗")} [{c.Claim.Source}] {(c.Claim.Quote.Length > 0 ? $"「{c.Claim.Quote}」" : "")}{(c.Verified ? $" → {c.MatchedId}" : " → " + c.Problem)}");
            Console.WriteLine($"     {c.Claim.Statement}");
        }

        foreach (var c in rejected)
        {
            Console.WriteLine($"   未核验，已拿掉：[{c.Claim.Source}] 「{c.Claim.Quote}」：{c.Problem}");
        }

        foreach (var p in answer.Pending)
        {
            Console.WriteLine($"   待确认：{p}");
        }

        Console.WriteLine($"   检查：{string.Join(" ", Grader.Names.Select((n, i) => (grade.Checks[i] ? "✓" : "✗") + n))}");
        Console.WriteLine($"   实际请求：runs/{run.RunId}/");
    }

    Console.WriteLine($"RESULT run={run.RunId} mode={mode} claims={grade.Claims} verified={grade.Verified} ambiguousSource={grade.AmbiguousSources} firstFailed={firstFailed} rejected={rejected.Count} factsSupported={grade.FactsSupported} factsUncheckable={grade.FactsUncheckable} checks={string.Join("", grade.Checks.Select(c => c ? "1" : "0"))}");
    return grade;
}

async Task Matrix(int n)
{
    var rows = new List<(string Mode, Grade Grade)>();
    for (var i = 0; i < n; i++)
    {
        foreach (var mode in modes)
        {
            rows.Add((mode, await RunOnce(mode, verbose: false)));
        }
    }

    Summary(rows, $"每种 {n} 遍");
}

void Regrade(IEnumerable<string> runIds)
{
    var rows = new List<(string Mode, Grade Grade)>();
    foreach (var id in runIds.Select(l => l.Trim()).Where(l => l.Length > 0))
    {
        string mode = "";
        Answer? answer = null;
        int rejected = 0;
        foreach (var line in File.ReadLines(Path.Combine(runsRoot, id, "events.jsonl")))
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            var data = e.TryGetProperty("data", out var d) ? d : e;
            if (data.TryGetProperty("mode", out var m) && mode == "")
            {
                mode = m.GetString()!;
            }

            if (data.TryGetProperty("answer", out var a) && data.TryGetProperty("checks", out _))
            {
                answer = a.Deserialize<Answer>(json);
                rejected = data.GetProperty("rejected").GetArrayLength();
            }
        }

        Func<Claim, ClaimCheck> check = mode switch { "self" => Citations.CheckByText, "ids-only" => Citations.CheckIdsOnly, _ => Citations.CheckById };
        var checks = answer!.Claims.Select(check).ToList();
        var grade = Grader.Grade(answer, checks, mode, checks.Count(c => !c.Verified), rejected);
        foreach (var c in checks.Where(c => !c.Verified))
        {
            Console.WriteLine($"  ✗ {id} {mode} [{c.Claim.Source}] {c.Claim.Statement} → {c.Problem}");
        }

        rows.Add((mode, grade));
    }

    Summary(rows, "重新检查");
}

void Summary(List<(string Mode, Grade Grade)> rows, string label)
{
    Console.WriteLine();
    Console.WriteLine($"== 汇总（{label}）");
    Console.WriteLine($"{"做法",-8} {string.Join(" ", Grader.Names.Select(c => c.PadRight(10)))} 全对     依据条数（可核验/总数）  第一次就全部可核验  出处本身指向多份文档  说法事实在出处里  说法里没有可核对事实");
    foreach (var g in rows.GroupBy(r => r.Mode))
    {
        var per = Enumerable.Range(0, Grader.Names.Length).Select(i => $"{g.Count(r => r.Grade.Checks[i])}/{g.Count()}".PadRight(12));
        Console.WriteLine($"{g.Key,-8} {string.Join(" ", per)} {g.Count(r => r.Grade.Checks.All(c => c))}/{g.Count()}".PadRight(70)
                          + $"   {g.Sum(r => r.Grade.Verified)}/{g.Sum(r => r.Grade.Claims)}".PadRight(24)
                          + $"{g.Count(r => r.Grade.FirstFailed == 0)}/{g.Count()}".PadRight(20)
                          + $"{g.Sum(r => r.Grade.AmbiguousSources)}".PadRight(20)
                          + $"{g.Sum(r => r.Grade.FactsSupported)}/{g.Sum(r => r.Grade.Claims - r.Grade.Rejected)}".PadRight(18)
                          + $"{g.Sum(r => r.Grade.FactsUncheckable)}");
    }
}
